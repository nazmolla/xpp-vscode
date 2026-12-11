using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Extensions.Reports;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.Host.Reports;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    public sealed class ReportDataSetPatchSpec
    {
        public string Name { get; set; }
        public DataSourceType DataSourceType { get; set; }
        public string Source { get; set; }
        public bool DynamicFilters { get; set; }
        public List<string> SelectedFields { get; set; }
        internal List<ReportSchemaField> ResolvedFields { get; set; }
        internal List<ReportSchemaField> ResolvedParameters { get; set; }
    }

    public sealed class ReportAutoDesignRegionSpec
    {
        public string Name { get; set; }
        public string DataSet { get; set; }
        public bool IsList { get; set; }
        public string Title { get; set; }
        public string StyleTemplate { get; set; }
    }

    public sealed class ReportAutoDesignPatchSpec
    {
        public string Name { get; set; }
        public string Title { get; set; }
        public string LayoutTemplate { get; set; }
        public List<ReportAutoDesignRegionSpec> Regions { get; } = new List<ReportAutoDesignRegionSpec>();
    }

    public sealed class ReportPrecisionDesignPatchSpec
    {
        public string Name { get; set; }
        public string NormalizedRdl { get; set; }
        public string StyleTemplate { get; set; }
        public int NormalizedLabelCount { get; set; }
        public XDocument ParsedDoc { get; set; }
    }

    internal sealed class ReportSchemaField
    {
        public string Name;
        public string Alias;
        public string Type;
        public string Caption;
        public bool MultiValue;
        public bool IsEnum;
    }

    public sealed class ReportPatch
    {
        public List<ReportDataSetPatchSpec> DataSets { get; } = new List<ReportDataSetPatchSpec>();
        public List<string> RemoveDataSets { get; } = new List<string>();
        public List<ReportAutoDesignPatchSpec> AutoDesigns { get; } = new List<ReportAutoDesignPatchSpec>();
        public List<ReportPrecisionDesignPatchSpec> PrecisionDesigns { get; } = new List<ReportPrecisionDesignPatchSpec>();
        public List<string> RemoveDesigns { get; } = new List<string>();
        public List<AxReportParameter> Parameters { get; } = new List<AxReportParameter>();
        public List<string> RemoveParameters { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxReport"/> supporting <c>dataSets</c> (RDP <c>"Class.Table"</c>,
    /// <c>Query</c>, <c>EnumProvider</c>), <c>removeDataSets</c>, <c>autoDesigns</c>, <c>precisionDesigns</c>
    /// (validating RDL XML and normalizing bare <c>@Label</c> values to <c>=Labels!@...</c>), <c>removeDesigns</c>,
    /// <c>parameters</c>, and <c>removeParameters</c>.
    /// </summary>
    public sealed class ReportIncrementalPatcher : IncrementalPatcherBase<AxReport, ReportPatch>
    {
        private const string ReportsExtNamespace = "Microsoft.Dynamics.AX.Metadata.Extensions.Reports.";
        private const string DynamicParameterType = "Microsoft.Dynamics.AX.Framework.Services.Client.QueryMetadata";

        private static readonly string[] CreateKeys =
        {
            "dataSets", "autoDesigns", "precisionDesigns", "parameters"
        };

        private static readonly string[] UpdateKeys =
        {
            "dataSets", "removeDataSets",
            "autoDesigns", "precisionDesigns", "removeDesigns",
            "parameters", "removeParameters"
        };

        private static readonly string[] FrameworkParameters =
        {
            "AX_PartitionKey", "AX_CompanyName", "AX_UserContext", "AX_RenderingCulture", "AX_ReportContext"
        };

        private static readonly Regex SelectQueryRegex =
            new Regex(@"^\s*SELECT\s+(?<fields>.+?)\s+FROM\s+(?<source>[\w.]+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private readonly Func<IMetadataProvider> _providerAccessor;

        public ReportIncrementalPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<ReportPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxReport current,
            bool isCreate)
        {
            var patch = new ReportPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ReportPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<ReportPatch>(patch, errors);
            }

            // 1. dataSets
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "dataSets", out object dsRaw) && dsRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(dsRaw, out var dsList))
                {
                    errors.Add(new ValidationIssue("dataSets", "'dataSets' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dsList.Count; i++)
                    {
                        string path = "dataSets[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(dsList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Dataset entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        string dsTypeStr = SecurityGrantHelpers.ReadDictString(dict, "dataSourceType", "type");
                        string rawSource = SecurityGrantHelpers.ReadDictString(dict, "source", "query");

                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Report dataset requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate dataset '" + name + "' in request."));
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(rawSource))
                        {
                            errors.Add(new ValidationIssue(path + ".source", "Dataset '" + name + "' requires 'source' (or 'query'), e.g. 'MyDP.MyTmp' or 'CustTransQuery'."));
                            continue;
                        }

                        string cleanSource = NormalizeDataSetSource(rawSource);
                        DataSourceType dsType;
                        if (string.IsNullOrWhiteSpace(dsTypeStr))
                        {
                            dsType = cleanSource.IndexOf('.') > 0 ? DataSourceType.ReportDataProvider : DataSourceType.Query;
                        }
                        else if (!Enum.TryParse(dsTypeStr, ignoreCase: true, out dsType) || !Enum.IsDefined(typeof(DataSourceType), dsType))
                        {
                            errors.Add(new ValidationIssue(
                                path + ".dataSourceType",
                                "Invalid DataSourceType '" + dsTypeStr + "'.",
                                allowedValues: new[] { "ReportDataProvider", "Query", "EnumProvider" }));
                            continue;
                        }

                        bool dynFilters = false;
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "dynamicFilters", out object dynRaw) && dynRaw != null)
                        {
                            if (dynRaw is bool b) dynFilters = b;
                            else bool.TryParse(dynRaw.ToString(), out dynFilters);
                        }

                        List<string> selectedFields = null;
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "fields", out object fRaw) && fRaw != null
                            && SchemaValidator.TryToObjectList(fRaw, out var fItems))
                        {
                            selectedFields = fItems.Select(x => x?.ToString()?.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                        }

                        if (!TryAnalyzeDataSetSchema(provider, dsType, cleanSource, out var fields, out var parameters, out string schemaErr))
                        {
                            errors.Add(new ValidationIssue(path + ".source", schemaErr));
                            continue;
                        }

                        if (selectedFields != null && selectedFields.Count > 0)
                        {
                            var keep = new HashSet<string>(selectedFields, StringComparer.OrdinalIgnoreCase);
                            fields = fields.Where(f => keep.Contains(f.Name) || keep.Contains(f.Alias)).ToList();
                            if (fields.Count == 0)
                            {
                                errors.Add(new ValidationIssue(path + ".fields", "None of the selected fields exist on '" + cleanSource + "'."));
                                continue;
                            }
                        }

                        patch.DataSets.Add(new ReportDataSetPatchSpec
                        {
                            Name = name,
                            DataSourceType = dsType,
                            Source = cleanSource,
                            DynamicFilters = dynFilters,
                            SelectedFields = selectedFields,
                            ResolvedFields = fields,
                            ResolvedParameters = parameters
                        });
                    }
                }
            }

            var effectiveDataSets = new HashSet<string>(
                (current?.DataSets ?? Enumerable.Empty<AxReportDataSet>()).Select(d => d.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (var addedDs in patch.DataSets)
                effectiveDataSets.Add(addedDs.Name);

            // 2. autoDesigns
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "autoDesigns", out object adRaw) && adRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(adRaw, out var adList))
                {
                    errors.Add(new ValidationIssue("autoDesigns", "'autoDesigns' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < adList.Count; i++)
                    {
                        string path = "autoDesigns[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(adList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Auto design entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name") ?? "Report";
                        string layoutTmpl = SecurityGrantHelpers.ReadDictString(dict, "layoutTemplate");
                        if (!string.IsNullOrWhiteSpace(layoutTmpl) && !provider.ReportLayoutTemplates.Exists(layoutTmpl))
                        {
                            errors.Add(new ValidationIssue(path + ".layoutTemplate", "AxReportLayoutTemplate '" + layoutTmpl + "' was not found."));
                            continue;
                        }

                        var spec = new ReportAutoDesignPatchSpec
                        {
                            Name = name,
                            Title = SecurityGrantHelpers.ReadDictString(dict, "title"),
                            LayoutTemplate = layoutTmpl,
                        };

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "regions", out object regRaw) && regRaw != null
                            && SchemaValidator.TryToObjectList(regRaw, out var regList))
                        {
                            for (int j = 0; j < regList.Count; j++)
                            {
                                string rPath = path + ".regions[" + j + "]";
                                var rDict = SchemaValidator.ToDictionary(regList[j]);
                                if (rDict == null)
                                {
                                    errors.Add(new ValidationIssue(rPath, "Auto design region must be an object.", "object"));
                                    continue;
                                }
                                string dsName = SecurityGrantHelpers.ReadDictString(rDict, "dataSet");
                                if (string.IsNullOrWhiteSpace(dsName) || !effectiveDataSets.Contains(dsName))
                                {
                                    errors.Add(new ValidationIssue(rPath + ".dataSet", "Dataset '" + dsName + "' does not exist on the report."));
                                    continue;
                                }
                                string layout = SecurityGrantHelpers.ReadDictString(rDict, "layout") ?? "Table";
                                bool isList = string.Equals(layout, "List", StringComparison.OrdinalIgnoreCase);
                                if (!isList && !string.Equals(layout, "Table", StringComparison.OrdinalIgnoreCase))
                                {
                                    errors.Add(new ValidationIssue(rPath + ".layout", "Auto design region layout must be 'Table' or 'List'."));
                                    continue;
                                }
                                spec.Regions.Add(new ReportAutoDesignRegionSpec
                                {
                                    Name = SecurityGrantHelpers.ReadDictString(rDict, "name"),
                                    DataSet = dsName,
                                    IsList = isList,
                                    Title = SecurityGrantHelpers.ReadDictString(rDict, "title"),
                                    StyleTemplate = SecurityGrantHelpers.ReadDictString(rDict, "styleTemplate"),
                                });
                            }
                        }

                        patch.AutoDesigns.Add(spec);
                    }
                }
            }

            // 3. precisionDesigns
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "precisionDesigns", out object pdRaw) && pdRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(pdRaw, out var pdList))
                {
                    errors.Add(new ValidationIssue("precisionDesigns", "'precisionDesigns' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < pdList.Count; i++)
                    {
                        string path = "precisionDesigns[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(pdList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Precision design entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Precision design requires 'name'."));
                            continue;
                        }

                        string rawRdl = null;
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "rdl", out object rdlVal) && rdlVal is string rStr)
                            rawRdl = rStr;
                        else if (SecurityGrantHelpers.TryGetRequestValue(dict, "text", out object txtVal) && txtVal is string tStr)
                            rawRdl = tStr;

                        if (string.IsNullOrWhiteSpace(rawRdl))
                            rawRdl = RdlPreview.BlankDesign;

                        XDocument doc = RdlPreview.Parse(rawRdl, out string rdlProblem);
                        if (doc == null)
                        {
                            errors.Add(new ValidationIssue(path + ".rdl", rdlProblem));
                            continue;
                        }

                        int normalizedCount = RdlPreview.NormalizeBareLabels(doc);
                        string normalizedRdl = normalizedCount > 0
                            ? (doc.Declaration != null
                                ? doc.Declaration + Environment.NewLine + doc.ToString(SaveOptions.DisableFormatting)
                                : doc.ToString(SaveOptions.DisableFormatting))
                            : rawRdl.TrimStart('\uFEFF');

                        patch.PrecisionDesigns.Add(new ReportPrecisionDesignPatchSpec
                        {
                            Name = name,
                            NormalizedRdl = normalizedRdl,
                            StyleTemplate = SecurityGrantHelpers.ReadDictString(dict, "styleTemplate"),
                            NormalizedLabelCount = normalizedCount,
                            ParsedDoc = doc
                        });
                    }
                }
            }

            // 4. parameters
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "parameters", out object paramRaw) && paramRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(paramRaw, out var paramList))
                {
                    errors.Add(new ValidationIssue("parameters", "'parameters' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < paramList.Count; i++)
                    {
                        string path = "parameters[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(paramList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Report parameter entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Report parameter requires 'name'."));
                            continue;
                        }

                        string dataType = SecurityGrantHelpers.ReadDictString(dict, "dataType", "type") ?? "System.String";
                        ParameterVisibility visibility = ParameterVisibility.Visible;
                        string visStr = SecurityGrantHelpers.ReadDictString(dict, "userVisibility", "visibility");
                        if (!string.IsNullOrWhiteSpace(visStr)
                            && (!Enum.TryParse(visStr, ignoreCase: true, out visibility) || !Enum.IsDefined(typeof(ParameterVisibility), visibility)))
                        {
                            errors.Add(new ValidationIssue(path + ".userVisibility", "Invalid ParameterVisibility '" + visStr + "'.", allowedValues: Enum.GetNames(typeof(ParameterVisibility))));
                            continue;
                        }

                        var rp = new AxReportParameter
                        {
                            Name = name,
                            DataType = dataType,
                            PromptString = SecurityGrantHelpers.ReadDictString(dict, "promptString", "prompt", "label"),
                            UserVisibility = visibility,
                            AllowBlank = ReadOptBool(dict, "allowBlank"),
                            Nullable = ReadOptBool(dict, "nullable"),
                            MultiValue = ReadOptBool(dict, "multiValue"),
                        };
                        patch.Parameters.Add(rp);
                    }
                }
            }

            ReadRemovals(rawRequest, "removeDataSets", patch.RemoveDataSets, errors);
            ReadRemovals(rawRequest, "removeDesigns", patch.RemoveDesigns, errors);
            ReadRemovals(rawRequest, "removeParameters", patch.RemoveParameters, errors);

            return new PatchPlan<ReportPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxReport target, ReportPatch patch)
        {
            var lines = new List<string>();
            if (target.DefaultParameterGroup == null)
                target.DefaultParameterGroup = new AxReportParameterGroup { Name = "Parameters" };

            foreach (string rmDs in patch.RemoveDataSets)
                SecurityGrantHelpers.RemoveNamed(target.DataSets, rmDs);
            foreach (string rmDesign in patch.RemoveDesigns)
                SecurityGrantHelpers.RemoveNamed(target.Designs, rmDesign);
            foreach (string rmParam in patch.RemoveParameters)
                SecurityGrantHelpers.RemoveNamed(target.DefaultParameterGroup.ReportParameterBases, rmParam);

            foreach (var dsSpec in patch.DataSets)
            {
                var ds = target.DataSets.FirstOrDefault(d => string.Equals(d.Name, dsSpec.Name, StringComparison.OrdinalIgnoreCase));
                if (ds == null)
                {
                    ds = new AxReportDataSet { Name = dsSpec.Name };
                    target.DataSets.Add(ds);
                }

                ds.DataSourceType = dsSpec.DataSourceType;
                ds.DynamicFilters = dsSpec.DynamicFilters;
                ds.Query = dsSpec.DataSourceType == DataSourceType.EnumProvider
                    ? dsSpec.Source
                    : "SELECT " + (dsSpec.SelectedFields == null || dsSpec.SelectedFields.Count == 0
                        ? "*"
                        : string.Join(",", dsSpec.ResolvedFields.Select(f => f.Alias)))
                      + " FROM " + dsSpec.Source;

                ds.Fields.Clear();
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in dsSpec.ResolvedFields)
                {
                    AxReportDataSetField field = (f.Alias ?? string.Empty).EndsWith("()", StringComparison.Ordinal)
                        ? new AxReportDataSetCalculatedField()
                        : new AxReportDataSetField();
                    field.Alias = f.Alias ?? f.Name;
                    field.Name = MakeUniqueName(f.Name ?? f.Alias, usedNames);
                    field.Caption = f.Caption ?? field.Name;
                    field.DataType = string.IsNullOrEmpty(f.Type) ? "System.String" : f.Type;
                    if (f.IsEnum) field.DisableAutoCreateInDataRegion = true;
                    usedNames.Add(field.Name);
                    ds.Fields.Add(field);
                }

                SyncParametersIntoReport(target, ds, dsSpec.DataSourceType, dsSpec.Source, dsSpec.ResolvedParameters);
                lines.Add("Applied dataset '" + ds.Name + "' (" + ds.Fields.Count + " field(s), " + ds.Parameters.Count + " parameter(s)).");
            }

            foreach (var p in patch.Parameters)
            {
                var ex = target.DefaultParameterGroup.ReportParameterBases
                    .FirstOrDefault(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                if (ex != null)
                    target.DefaultParameterGroup.ReportParameterBases.Remove(ex);
                target.DefaultParameterGroup.ReportParameterBases.Add(p);
            }
            if (patch.Parameters.Count > 0)
                lines.Add("Applied " + patch.Parameters.Count + " report parameter(s).");

            foreach (var adSpec in patch.AutoDesigns)
            {
                var existing = target.Designs.FirstOrDefault(d => string.Equals(d.Name, adSpec.Name, StringComparison.OrdinalIgnoreCase));
                AxReportAutoDesign auto = existing as AxReportAutoDesign;
                if (auto == null)
                {
                    if (existing != null) target.Designs.Remove(existing);
                    auto = new AxReportAutoDesign
                    {
                        Name = adSpec.Name,
                        LayoutTemplate = string.IsNullOrWhiteSpace(adSpec.LayoutTemplate) ? "ReportLayoutStyleTemplate" : adSpec.LayoutTemplate,
                        PageSize = new AxReportSize { Width = "8.5in", Height = "11in" },
                        InteractiveSize = new AxReportSize { Width = "8.5in", Height = "11in" },
                        Margin = new AxReportMargin { Left = "0.5in", Right = "0.5in", Top = "0.5in", Bottom = "0.5in" },
                    };
                    target.Designs.Add(auto);
                }
                else if (!string.IsNullOrWhiteSpace(adSpec.LayoutTemplate))
                {
                    auto.LayoutTemplate = adSpec.LayoutTemplate;
                }

                if (!string.IsNullOrWhiteSpace(adSpec.Title))
                {
                    auto.Title = adSpec.Title.StartsWith("@", StringComparison.Ordinal) ? "=Labels!" + adSpec.Title : adSpec.Title;
                }

                var takenRegions = new HashSet<string>(auto.DataRegions.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var regSpec in adSpec.Regions)
                {
                    var ds = target.DataSets.First(d => string.Equals(d.Name, regSpec.DataSet, StringComparison.OrdinalIgnoreCase));
                    string rName = !string.IsNullOrWhiteSpace(regSpec.Name)
                        ? regSpec.Name
                        : MakeUniqueName(regSpec.IsList ? "List1" : "Table1", takenRegions);
                    takenRegions.Add(rName);

                    var existingReg = auto.DataRegions.FirstOrDefault(r => string.Equals(r.Name, rName, StringComparison.OrdinalIgnoreCase));
                    if (existingReg != null) auto.DataRegions.Remove(existingReg);

                    var visibleFields = ds.Fields.Where(f => !f.DisableAutoCreateInDataRegion).ToList();
                    if (regSpec.IsList)
                    {
                        var listReg = new AxReportList
                        {
                            Name = rName,
                            DataSet = ds.Name,
                            StyleTemplate = string.IsNullOrWhiteSpace(regSpec.StyleTemplate) ? "ListStyleTemplate" : regSpec.StyleTemplate,
                            Title = regSpec.Title ?? string.Empty,
                            Data = new AxReportListData { Name = "Data" }
                        };
                        foreach (var f in visibleFields)
                            listReg.Data.Fields.Add(new AxReportListFieldData { Name = f.Name, Expression = "=Fields!" + f.Name + ".Value" });
                        auto.DataRegions.Add(listReg);
                    }
                    else
                    {
                        var tblReg = new AxReportTable
                        {
                            Name = rName,
                            DataSet = ds.Name,
                            StyleTemplate = string.IsNullOrWhiteSpace(regSpec.StyleTemplate) ? "TableStyleTemplate" : regSpec.StyleTemplate,
                            RepeatHeaderOnEachPage = true,
                            Title = regSpec.Title ?? string.Empty,
                            Data = new AxReportTableData { Name = "Data" }
                        };
                        foreach (var f in visibleFields)
                            tblReg.Data.DetailData.Add(new AxReportTableDetailData { Name = f.Name, Expression = "=Fields!" + f.Name + ".Value" });
                        auto.DataRegions.Add(tblReg);
                    }
                }

                lines.Add("Applied auto design '" + auto.Name + "'.");
            }

            foreach (var pdSpec in patch.PrecisionDesigns)
            {
                var existing = target.Designs.FirstOrDefault(d => string.Equals(d.Name, pdSpec.Name, StringComparison.OrdinalIgnoreCase));
                AxReportPrecisionDesign prec = existing as AxReportPrecisionDesign;
                if (prec == null)
                {
                    if (existing != null) target.Designs.Remove(existing);
                    prec = new AxReportPrecisionDesign { Name = pdSpec.Name };
                    target.Designs.Add(prec);
                }

                prec.Text = pdSpec.NormalizedRdl;
                if (!string.IsNullOrWhiteSpace(pdSpec.StyleTemplate))
                    prec.StyleTemplate = pdSpec.StyleTemplate;

                int importedImages = ImportRdlEmbeddedImages(target, pdSpec.ParsedDoc);
                lines.Add("Applied precision design '" + prec.Name + "'"
                    + (pdSpec.NormalizedLabelCount > 0 ? " (normalized " + pdSpec.NormalizedLabelCount + " bare @Label value(s))" : "")
                    + (importedImages > 0 ? " (" + importedImages + " embedded image(s))" : "") + ".");
            }

            return lines;
        }

        internal static string NormalizeDataSetSource(string rawQueryOrSource)
        {
            if (string.IsNullOrWhiteSpace(rawQueryOrSource)) return string.Empty;
            var m = SelectQueryRegex.Match(rawQueryOrSource);
            return m.Success ? m.Groups["source"].Value.Trim() : rawQueryOrSource.Trim();
        }

        private static bool TryAnalyzeDataSetSchema(
            IMetadataProvider provider,
            DataSourceType dsType,
            string source,
            out List<ReportSchemaField> fields,
            out List<ReportSchemaField> parameters,
            out string error)
        {
            fields = new List<ReportSchemaField>();
            parameters = new List<ReportSchemaField>();
            error = null;

            if (dsType == DataSourceType.EnumProvider)
            {
                if (provider.Enums.Read(source) == null)
                {
                    error = "AxEnum '" + source + "' was not found in Enums.";
                    return false;
                }
                fields.Add(new ReportSchemaField { Name = "Name", Alias = "Name", Type = "System.String", Caption = "@SYS31438" });
                fields.Add(new ReportSchemaField { Name = "Value", Alias = "Value", Type = "System.Int32", Caption = "@SYS41043" });
                fields.Add(new ReportSchemaField { Name = "Label", Alias = "Label", Type = "System.String", Caption = "@SYS25058" });
                foreach (string fp in FrameworkParameters)
                    parameters.Add(new ReportSchemaField { Name = fp, Alias = fp, Type = "System.String" });
                return true;
            }

            if (dsType == DataSourceType.ReportDataProvider)
            {
                int dot = source.IndexOf('.');
                if (dot <= 0 || dot == source.Length - 1)
                {
                    error = "ReportDataProvider dataset source must be 'Class.Table' (e.g. 'SalesInvoiceDP.SalesInvoiceTmp').";
                    return false;
                }

                string className = source.Substring(0, dot);
                string tableName = source.Substring(dot + 1);

                AxClass rdpClass = provider.Classes.Read(className);
                if (rdpClass == null)
                {
                    error = "RDP class '" + className + "' was not found in Classes.";
                    return false;
                }
                AxTable rdpTable = provider.Tables.Read(tableName);
                if (rdpTable == null)
                {
                    error = "RDP temporary table '" + tableName + "' was not found in Tables.";
                    return false;
                }

                // Prefer Microsoft's AxReportProviderMetadata analyzer; fall back to direct table field inspection if uncompiled X++ AST lacks ReturnType metadata yet.
                try
                {
                    if (TryRunPlatformSchemaAnalyzer(provider, "ReportDataProvider", source, out fields, out parameters) && fields.Count > 0)
                        return true;
                }
                catch
                {
                    // Fall back to direct AxTable metadata schema below.
                }

                fields = ExtractTableReportFields(provider, rdpTable);
                parameters = FrameworkParameters.Select(fp => new ReportSchemaField { Name = fp, Alias = fp, Type = "System.String" }).ToList();
                return true;
            }

            if (dsType == DataSourceType.Query)
            {
                AxQuery q = provider.Queries.Read(source);
                if (q == null)
                {
                    error = "AxQuery '" + source + "' was not found in Queries.";
                    return false;
                }

                try
                {
                    if (TryRunPlatformSchemaAnalyzer(provider, "Query", source, out fields, out parameters) && fields.Count > 0)
                        return true;
                }
                catch
                {
                }

                if (q is AxQuerySimple qs && qs.DataSources.Count > 0)
                {
                    var rootTbl = provider.Tables.Read(qs.DataSources[0].Table);
                    if (rootTbl != null)
                        fields = ExtractTableReportFields(provider, rootTbl);
                }
                parameters = FrameworkParameters.Select(fp => new ReportSchemaField { Name = fp, Alias = fp, Type = "System.String" }).ToList();
                return true;
            }

            error = "Unsupported DataSourceType '" + dsType + "'. Use ReportDataProvider, Query, or EnumProvider.";
            return false;
        }

        private static bool TryRunPlatformSchemaAnalyzer(
            IMetadataProvider provider,
            string dsType,
            string source,
            out List<ReportSchemaField> fields,
            out List<ReportSchemaField> parameters)
        {
            fields = new List<ReportSchemaField>();
            parameters = new List<ReportSchemaField>();

            Assembly extAsm = typeof(IReportDataInfoProvider).Assembly;
            object model;

            if (dsType == "ReportDataProvider")
            {
                int dot = source.IndexOf('.');
                Type metaType = extAsm.GetType(ReportsExtNamespace + "AxReportProviderMetadata", throwOnError: true);
                object inst = CallMember(metaType, null, "GetInstance", provider);
                object analyzer = CallMember(metaType, inst, "GetSchemaAnalyzer", source.Substring(0, dot), source.Substring(dot + 1), new RdpDataInfoProvider(provider));
                model = ReadProp(analyzer, "Model");
            }
            else
            {
                var query = provider.Queries.Read(source);
                Type analyzerType = extAsm.GetType(ReportsExtNamespace + "AxQuerySchemaAnalyzer", throwOnError: true);
                object analyzer = Activator.CreateInstance(analyzerType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { source, provider }, null);
                object wrapper = CallMember(extAsm.GetType(ReportsExtNamespace + "QueryWrapper", throwOnError: true), null, "Create", query, provider);
                CallMember(analyzerType, analyzer, "ParseQueryMetadata", wrapper);
                model = ReadProp(analyzer, "Model");
            }

            if (model == null) return false;
            Type parseUtil = extAsm.GetType(ReportsExtNamespace + "AxQueryParseUtility", throwOnError: true);

            ReportSchemaField MapElem(object e) => new ReportSchemaField
            {
                Name = ReadProp(e, "Name") as string,
                Alias = ReadProp(e, "Alias") as string,
                Type = (ReadProp(e, "Type") as Type)?.FullName ?? "System.String",
                Caption = ReadProp(e, "Caption") as string,
                MultiValue = ReadProp(e, "MultiValue") is bool mv && mv,
                IsEnum = (bool)CallMember(parseUtil, null, "IsNameEnum", (ReadProp(e, "Alias") as string) ?? string.Empty),
            };

            var rawFields = ((IEnumerable)ReadProp(model, "Fields") ?? Array.Empty<object>()).Cast<object>();
            fields = rawFields.Where(e => (bool)CallMember(e.GetType(), e, "IsDataSetFieldCompatible")).Select(MapElem).ToList();
            parameters = (((IEnumerable)ReadProp(model, "Parameters") ?? Array.Empty<object>()).Cast<object>()).Select(MapElem).ToList();
            return true;
        }

        private sealed class RdpDataInfoProvider : IReportDataInfoProvider
        {
            private readonly IMetadataProvider _provider;
            public RdpDataInfoProvider(IMetadataProvider provider) { _provider = provider; }

            public IEnumerable<Tuple<string, string, string>> GetReportDataInfoForClass(AxClass axclass)
            {
                var result = new List<Tuple<string, string, string>>();
                Type metaType = typeof(IReportDataInfoProvider).Assembly.GetType(ReportsExtNamespace + "AxReportProviderClassMetadata", throwOnError: true);
                for (AxClass c = axclass; c != null; c = string.IsNullOrEmpty(c.Extends) ? null : _provider.Classes.Read(c.Extends))
                {
                    foreach (AxMethod method in c.Methods)
                    {
                        var attr = method.Attributes.Cast<AxAttribute>().FirstOrDefault(a =>
                            a.Name.Replace("Attribute", string.Empty).Equals("SRSReportDataSet", StringComparison.OrdinalIgnoreCase));
                        if (attr == null || method.ReturnType == null || method.ReturnType.Type.ToString() != "Record")
                            continue;
                        string table = CallMember(metaType, null, "GetAttributeValue", attr) as string;
                        if (!string.IsNullOrEmpty(table))
                            result.Add(Tuple.Create(table, method.ReturnType.TypeName, method.Name));
                    }
                }
                return result;
            }
        }

        private static List<ReportSchemaField> ExtractTableReportFields(IMetadataProvider provider, AxTable table)
        {
            var list = new List<ReportSchemaField>();
            string aliasPrefix = table.Name + ".1.";
            foreach (var f in table.Fields ?? Enumerable.Empty<AxTableField>())
            {
                if (f is AxTableFieldContainer) continue;
                list.Add(new ReportSchemaField
                {
                    Name = f.Name,
                    Alias = aliasPrefix + f.Name,
                    Type = MapFieldClrType(f),
                    Caption = string.IsNullOrEmpty(f.Label) ? f.Name : f.Label,
                    IsEnum = f is AxTableFieldEnum,
                });
            }
            return list;
        }

        private static string MapFieldClrType(AxTableField f)
        {
            if (f is AxTableFieldInt) return "System.Int32";
            if (f is AxTableFieldInt64) return "System.Int64";
            if (f is AxTableFieldReal) return "System.Decimal";
            if (f is AxTableFieldDate || f is AxTableFieldUtcDateTime) return "System.DateTime";
            if (f is AxTableFieldGuid) return "System.Guid";
            if (f is AxTableFieldEnum) return "System.Int32";
            return "System.String";
        }

        private static void SyncParametersIntoReport(
            AxReport report,
            AxReportDataSet dataSet,
            DataSourceType dsType,
            string source,
            List<ReportSchemaField> parameters)
        {
            var group = report.DefaultParameterGroup ?? (report.DefaultParameterGroup = new AxReportParameterGroup { Name = "Parameters" });
            dsSetClearAndRebuild(report, group, dataSet, dsType, source, parameters);
        }

        private static void dsSetClearAndRebuild(
            AxReport report,
            AxReportParameterGroup group,
            AxReportDataSet dataSet,
            DataSourceType dsType,
            string source,
            List<ReportSchemaField> parameters)
        {
            dataSet.Parameters.Clear();
            foreach (var p in parameters ?? Enumerable.Empty<ReportSchemaField>())
            {
                if (p.Name == "ReportProviderDynamicFilter")
                {
                    if (dataSet.DynamicFilters)
                        AddDynamicFilterParameter(group, dataSet, source.Split('.')[0]);
                    continue;
                }

                bool isFramework = FrameworkParameters.Contains(p.Name, StringComparer.OrdinalIgnoreCase);
                string rpName = p.Name;
                var existingRp = group.ReportParameterBases.OfType<AxReportParameter>()
                    .FirstOrDefault(r => string.Equals(r.Name, rpName, StringComparison.OrdinalIgnoreCase));

                if (existingRp == null)
                {
                    existingRp = new AxReportParameter
                    {
                        Name = rpName,
                        DataType = string.IsNullOrEmpty(p.Type) ? "System.String" : p.Type,
                        MultiValue = p.MultiValue,
                        PromptString = p.Caption,
                        UserVisibility = isFramework ? ParameterVisibility.Hidden : ParameterVisibility.Visible,
                        AllowBlank = isFramework && !string.Equals(p.Name, "AX_CompanyName", StringComparison.OrdinalIgnoreCase),
                        Nullable = isFramework && !string.Equals(p.Name, "AX_CompanyName", StringComparison.OrdinalIgnoreCase),
                    };
                    group.ReportParameterBases.Add(existingRp);
                }

                dataSet.Parameters.Add(new AxReportDataSetParameter
                {
                    Name = p.Name,
                    Alias = p.Alias ?? p.Name,
                    DataType = string.IsNullOrEmpty(p.Type) ? "System.String" : p.Type,
                    MultiValue = p.MultiValue,
                    Parameter = existingRp.Name
                });
            }

            if (dsType == DataSourceType.Query && dataSet.DynamicFilters)
                AddDynamicFilterParameter(group, dataSet, dataSet.Name);
        }

        private static void AddDynamicFilterParameter(AxReportParameterGroup group, AxReportDataSet dataSet, string stem)
        {
            string paramName = stem + "_DynamicParameter";
            if (!group.ReportParameterBases.Any(r => string.Equals(r.Name, paramName, StringComparison.OrdinalIgnoreCase)))
            {
                group.ReportParameterBases.Add(new AxReportParameter
                {
                    Name = paramName,
                    DataType = DynamicParameterType,
                    AllowBlank = true,
                    Nullable = true,
                    UserVisibility = ParameterVisibility.Visible
                });
            }
            if (!dataSet.Parameters.Any(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase)))
            {
                dataSet.Parameters.Add(new AxReportDataSetParameter
                {
                    Name = paramName,
                    Alias = paramName,
                    DataType = DynamicParameterType,
                    Parameter = paramName
                });
            }
        }

        internal static int ImportRdlEmbeddedImages(AxReport report, XDocument doc)
        {
            if (doc?.Root == null) return 0;
            int count = 0;
            foreach (var imgElem in doc.Root.Elements().Where(e => e.Name.LocalName == "EmbeddedImages")
                         .Elements().Where(e => e.Name.LocalName == "EmbeddedImage"))
            {
                string name = imgElem.Attribute("Name")?.Value;
                string data = imgElem.Elements().FirstOrDefault(e => e.Name.LocalName == "ImageData")?.Value;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(data))
                    continue;
                var ex = report.EmbeddedImages.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                if (ex == null)
                {
                    ex = new AxReportEmbeddedImage { Name = name };
                    report.EmbeddedImages.Add(ex);
                }
                ex.MimeType = imgElem.Elements().FirstOrDefault(e => e.Name.LocalName == "MIMEType")?.Value ?? "image/png";
                ex.Base64Data = data;
                count++;
            }
            return count;
        }

        private static object CallMember(Type type, object target, string method, params object[] args)
        {
            var m = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                .First(x => x.Name == method && x.GetParameters().Length == args.Length);
            try { return m.Invoke(target, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }

        private static object ReadProp(object target, string name) =>
            target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(target);

        private static string MakeUniqueName(string wanted, HashSet<string> used)
        {
            if (!used.Contains(wanted)) return wanted;
            string stem = wanted.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            for (int i = 2; ; i++)
            {
                string candidate = stem + i;
                if (!used.Contains(candidate)) return candidate;
            }
        }

        private static bool ReadOptBool(IReadOnlyDictionary<string, object> dict, string key)
        {
            if (!SecurityGrantHelpers.TryGetRequestValue(dict, key, out object raw) || raw == null)
                return false;
            if (raw is bool b) return b;
            return bool.TryParse(raw.ToString(), out bool parsed) && parsed;
        }

        private static void ReadRemovals(
            IReadOnlyDictionary<string, object> rawRequest,
            string key,
            List<string> target,
            List<ValidationIssue> errors)
        {
            if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, key, out object raw) || raw == null)
                return;
            if (!SchemaValidator.TryToObjectList(raw, out var items))
            {
                errors.Add(new ValidationIssue(key, "'" + key + "' must be an array of strings.", "array"));
                return;
            }
            foreach (object item in items)
            {
                string s = item?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(s)) target.Add(s);
            }
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxReport"/> (replaces <c>CreateViaProvider</c>).
    /// Validates RDP classes/tables, queries, enums, layout &amp; style templates, precision RDL XML
    /// (auto-normalizing bare <c>@Label</c> values), and embedded images, runs <c>AxReportValidator</c>,
    /// and serves a context-bounded <c>Read</c> summary without dumping megabytes of raw RDL XML.
    /// </summary>
    public sealed class AxReportHandler : ElementHandler<AxReport>
    {
        private const int MaxInlineRdlCharsOnRead = 512;
        private const int MaxFieldsPerDataSetOnLargeReport = 40;
        private readonly Func<IMetadataProvider> _providerAccessor;

        public AxReportHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReport",
                providerAccessor,
                new DelegateElementTemplate<AxReport>(VsTemplateDefaults.CreateReport),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ReportIncrementalPatcher(providerAccessor))
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxReport candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (candidate.DefaultParameterGroup == null)
                candidate.DefaultParameterGroup = new AxReportParameterGroup { Name = "Parameters" };
            else if (string.IsNullOrWhiteSpace(candidate.DefaultParameterGroup.Name))
                candidate.DefaultParameterGroup.Name = "Parameters";

            var dataSetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.DataSets != null)
            {
                for (int i = 0; i < candidate.DataSets.Count; i++)
                {
                    var ds = candidate.DataSets[i];
                    string dsPath = "DataSets[" + i + "]";
                    if (ds == null || string.IsNullOrWhiteSpace(ds.Name))
                    {
                        issues.Add(new ValidationIssue(dsPath + ".Name", "AxReportDataSet requires a non-empty Name."));
                        continue;
                    }
                    dataSetNames.Add(ds.Name);

                    if (!string.IsNullOrWhiteSpace(ds.DataSource)
                        && !provider.ReportExternalDataSources.Exists(ds.DataSource.Trim()))
                    {
                        issues.Add(new ValidationIssue(
                            dsPath + ".DataSource",
                            "AxReportExternalDataSource '" + ds.DataSource + "' was not found in ReportExternalDataSources."));
                    }

                    if (!string.IsNullOrWhiteSpace(ds.Query))
                    {
                        string src = ReportIncrementalPatcher.NormalizeDataSetSource(ds.Query);
                        if (ds.DataSourceType == DataSourceType.ReportDataProvider)
                        {
                            int dot = src.IndexOf('.');
                            if (dot <= 0 || dot == src.Length - 1)
                            {
                                issues.Add(new ValidationIssue(dsPath + ".Query", "RDP dataset Query source '" + src + "' must be 'Class.Table'."));
                            }
                            else
                            {
                                string clsName = src.Substring(0, dot);
                                string tblName = src.Substring(dot + 1);
                                if (!provider.Classes.Exists(clsName))
                                    issues.Add(new ValidationIssue(dsPath + ".Query", "RDP class '" + clsName + "' was not found in Classes."));
                                if (!provider.Tables.Exists(tblName) && !provider.Views.Exists(tblName))
                                    issues.Add(new ValidationIssue(dsPath + ".Query", "RDP table '" + tblName + "' was not found in Tables."));
                            }
                        }
                        else if (ds.DataSourceType == DataSourceType.Query)
                        {
                            if (!provider.Queries.Exists(src))
                                issues.Add(new ValidationIssue(dsPath + ".Query", "AxQuery '" + src + "' was not found in Queries."));
                        }
                        else if (ds.DataSourceType == DataSourceType.EnumProvider)
                        {
                            if (!provider.Enums.Exists(src))
                                issues.Add(new ValidationIssue(dsPath + ".Query", "AxEnum '" + src + "' was not found in Enums."));
                        }
                    }
                }
            }

            if (candidate.Designs != null)
            {
                for (int i = 0; i < candidate.Designs.Count; i++)
                {
                    var d = candidate.Designs[i];
                    string dPath = "Designs[" + i + "]";
                    if (d == null || string.IsNullOrWhiteSpace(d.Name))
                    {
                        issues.Add(new ValidationIssue(dPath + ".Name", "AxReportDesign requires a non-empty Name."));
                        continue;
                    }

                    if (d is AxReportAutoDesign auto)
                    {
                        if (!string.IsNullOrWhiteSpace(auto.LayoutTemplate)
                            && !provider.ReportLayoutTemplates.Exists(auto.LayoutTemplate.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                dPath + ".LayoutTemplate",
                                "AxReportLayoutTemplate '" + auto.LayoutTemplate + "' was not found in ReportLayoutTemplates."));
                        }

                        if (auto.DataRegions != null)
                        {
                            for (int j = 0; j < auto.DataRegions.Count; j++)
                            {
                                var reg = auto.DataRegions[j];
                                string rPath = dPath + ".DataRegions[" + j + "]";
                                if (reg == null) continue;
                                if (!string.IsNullOrWhiteSpace(reg.DataSet) && !dataSetNames.Contains(reg.DataSet))
                                {
                                    issues.Add(new ValidationIssue(
                                        rPath + ".DataSet",
                                        "DataRegion '" + reg.Name + "' references unknown dataset '" + reg.DataSet + "'."));
                                }
                                ValidateRegionStyleTemplate(provider, reg, rPath + ".StyleTemplate", issues);
                            }
                        }
                    }
                    else if (d is AxReportPrecisionDesign prec)
                    {
                        // A precision design's StyleTemplate may name a layout, table or list style template
                        // (standard reports use TableStyleTemplate).
                        string precStyle = prec.StyleTemplate?.Trim();
                        if (!string.IsNullOrWhiteSpace(precStyle)
                            && !provider.ReportLayoutTemplates.Exists(precStyle)
                            && !provider.ReportTableStyleTemplates.Exists(precStyle)
                            && !provider.ReportListStyleTemplates.Exists(precStyle))
                        {
                            issues.Add(new ValidationIssue(
                                dPath + ".StyleTemplate",
                                "Style template '" + prec.StyleTemplate + "' was not found among the report layout, table or list style templates."));
                        }

                        if (!string.IsNullOrWhiteSpace(prec.Text))
                        {
                            XDocument doc = RdlPreview.Parse(prec.Text, out string rdlErr);
                            if (doc == null)
                            {
                                issues.Add(new ValidationIssue(dPath + ".Text", rdlErr));
                            }
                            else
                            {
                                int norm = RdlPreview.NormalizeBareLabels(doc);
                                if (norm > 0)
                                {
                                    prec.Text = doc.Declaration != null
                                        ? doc.Declaration + Environment.NewLine + doc.ToString(SaveOptions.DisableFormatting)
                                        : doc.ToString(SaveOptions.DisableFormatting);
                                }
                                ReportIncrementalPatcher.ImportRdlEmbeddedImages(candidate, doc);
                            }
                        }
                    }
                }
            }

            if (candidate.EmbeddedImages != null)
            {
                for (int i = 0; i < candidate.EmbeddedImages.Count; i++)
                {
                    var img = candidate.EmbeddedImages[i];
                    string imgPath = "EmbeddedImages[" + i + "]";
                    if (img == null || string.IsNullOrWhiteSpace(img.Name))
                    {
                        issues.Add(new ValidationIssue(imgPath + ".Name", "AxReportEmbeddedImage requires a non-empty Name."));
                        continue;
                    }
                    ReportStyleValidationHelpers.ValidateEmbeddedImage(img.MimeType, img.Base64Data, imgPath, issues);
                }
            }

            return issues;
        }

        public override ReadObjectResult Read(string objectName)
        {
            var provider = _providerAccessor();
            if (provider == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "Metadata provider is not available." };

            AxReport report = provider.Reports?.Read(objectName);
            if (report == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "AxReport '" + objectName + "' not found." };

            string modelName = provider.Reports.GetModelInfo(objectName)?.FirstOrDefault()?.Name;

            int totalFields = (report.DataSets ?? Enumerable.Empty<AxReportDataSet>()).Sum(d => d.Fields?.Count ?? 0);
            int fieldCap = totalFields > 150 ? MaxFieldsPerDataSetOnLargeReport : int.MaxValue;

            // Build bounded, GDI-safe JSON representation (never walking ExposedImage Bitmap or dumping megabytes of RDL Text).
            var boundedGraph = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Name"] = report.Name,
                ["Title"] = report.Title,
                ["DataSets"] = (report.DataSets ?? Enumerable.Empty<AxReportDataSet>()).Select(ds =>
                {
                    var allFields = (ds.Fields ?? Enumerable.Empty<AxReportDataSetField>()).ToList();
                    var dsObj = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["Name"] = ds.Name,
                        ["DataSourceType"] = ds.DataSourceType.ToString(),
                        ["Query"] = ds.Query,
                        ["DynamicFilters"] = ds.DynamicFilters,
                        ["FieldCount"] = allFields.Count,
                        ["Fields"] = allFields.Take(fieldCap).Select(f => new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["Name"] = f.Name,
                            ["Alias"] = f.Alias,
                            ["DataType"] = string.IsNullOrEmpty(f.DataType) ? "System.String" : f.DataType,
                            ["Caption"] = f.Caption,
                        }).ToList(),
                        ["Parameters"] = (ds.Parameters ?? Enumerable.Empty<AxReportDataSetParameter>()).Select(p => new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["Name"] = p.Name,
                            ["Alias"] = p.Alias,
                            ["Parameter"] = p.Parameter,
                            ["DataType"] = string.IsNullOrEmpty(p.DataType) ? "System.String" : p.DataType,
                        }).ToList(),
                    };
                    if (allFields.Count > fieldCap)
                        dsObj["TruncatedFieldCount"] = allFields.Count - fieldCap;
                    return dsObj;
                }).ToList(),
                ["Parameters"] = (report.Parameters ?? Enumerable.Empty<IParserReportParameter>()).OfType<AxReportParameter>().Select(p => new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["Name"] = p.Name,
                    ["DataType"] = p.DataType,
                    ["UserVisibility"] = p.UserVisibility.ToString(),
                    ["MultiValue"] = p.MultiValue,
                    ["AllowBlank"] = p.AllowBlank,
                    ["Nullable"] = p.Nullable,
                    ["PromptString"] = p.PromptString,
                }).ToList(),
                ["Designs"] = (report.Designs ?? Enumerable.Empty<AxReportDesign>()).Select(d =>
                {
                    var dd = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["$type"] = d.GetType().Name,
                        ["Name"] = d.Name,
                    };
                    if (d is AxReportPrecisionDesign prec)
                    {
                        string rdl = prec.Text ?? string.Empty;
                        dd["RdlLength"] = rdl.Length;
                        dd["StyleTemplate"] = prec.StyleTemplate;
                        dd["Text"] = rdl.Length <= MaxInlineRdlCharsOnRead
                            ? rdl
                            : "<RDL omitted (" + rdl.Length + " chars); use xpp_get_report_design to read full RDL>";
                    }
                    else if (d is AxReportAutoDesign auto)
                    {
                        dd["Title"] = auto.Title;
                        dd["LayoutTemplate"] = auto.LayoutTemplate;
                        dd["DataRegions"] = (auto.DataRegions ?? Enumerable.Empty<AxReportDataRegion>()).Select(r =>
                        {
                            var regDict = new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                ["$type"] = r.GetType().Name,
                                ["Name"] = r.Name,
                                ["DataSet"] = r.DataSet,
                            };
                            if (r is AxReportTable tbl && tbl.Data?.DetailData != null)
                            {
                                regDict["Data"] = new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    ["Name"] = tbl.Data.Name,
                                    ["DetailData"] = tbl.Data.DetailData.Take(50).Select(col => new Dictionary<string, object>(StringComparer.Ordinal)
                                    {
                                        ["$type"] = col.GetType().Name,
                                        ["Name"] = col.Name,
                                        ["Expression"] = (col as AxReportTableDetailData)?.Expression,
                                    }).ToList(),
                                };
                            }
                            return regDict;
                        }).ToList();
                    }
                    return dd;
                }).ToList(),
                ["EmbeddedImages"] = (report.EmbeddedImages ?? Enumerable.Empty<AxReportEmbeddedImage>()).Select(img => new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["Name"] = img.Name,
                    ["MimeType"] = img.MimeType,
                    ["Base64Length"] = (img.Base64Data ?? string.Empty).Length,
                }).ToList(),
            };

            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DataSetCount"] = (report.DataSets?.Count ?? 0).ToString(),
                ["DesignCount"] = (report.Designs?.Count ?? 0).ToString(),
                ["ParameterCount"] = (report.Parameters?.Count() ?? 0).ToString(),
                ["EmbeddedImageCount"] = (report.EmbeddedImages?.Count ?? 0).ToString(),
            };
            if (!string.IsNullOrEmpty(report.Title))
                props["Title"] = report.Title;
            if (report.Designs != null && report.Designs.Count > 0)
            {
                props["Designs"] = string.Join(",", report.Designs.Select(d =>
                    d.Name + "(" + (d is AxReportPrecisionDesign ? "Precision" : "Auto") + ")"));
            }

            return new ReadObjectResult
            {
                Success = true,
                ObjectType = ObjectType,
                ObjectName = objectName,
                ModelName = modelName,
                TypedMetadataJson = serializer.Serialize(boundedGraph),
                Properties = props,
                Message = "AxReport '" + report.Name + "' (" + props["DataSetCount"] + " dataset(s), "
                    + props["ParameterCount"] + " parameter(s), " + props["DesignCount"] + " design(s); "
                    + "use xpp_get_report_design to inspect full precision RDL)."
            };
        }

        private static void ValidateRegionStyleTemplate(
            IMetadataProvider provider,
            AxReportDataRegion region,
            string path,
            List<ValidationIssue> issues)
        {
            if (region is AxReportTable tbl && !string.IsNullOrWhiteSpace(tbl.StyleTemplate)
                && !provider.ReportTableStyleTemplates.Exists(tbl.StyleTemplate.Trim()))
            {
                issues.Add(new ValidationIssue(path, "AxReportTableStyleTemplate '" + tbl.StyleTemplate + "' was not found."));
            }
            else if (region is AxReportList lst && !string.IsNullOrWhiteSpace(lst.StyleTemplate)
                && !provider.ReportListStyleTemplates.Exists(lst.StyleTemplate.Trim()))
            {
                issues.Add(new ValidationIssue(path, "AxReportListStyleTemplate '" + lst.StyleTemplate + "' was not found."));
            }
            else if (region is AxReportMatrix mtx && !string.IsNullOrWhiteSpace(mtx.StyleTemplate)
                && !provider.ReportMatrixStyleTemplates.Exists(mtx.StyleTemplate.Trim()))
            {
                issues.Add(new ValidationIssue(path, "AxReportMatrixStyleTemplate '" + mtx.StyleTemplate + "' was not found."));
            }
            else if (region is AxReportPieDoughnutChart pie && !string.IsNullOrWhiteSpace(pie.StyleTemplate)
                && !provider.ReportPieDoughnutChartStyleTemplates.Exists(pie.StyleTemplate.Trim()))
            {
                issues.Add(new ValidationIssue(path, "AxReportPieDoughnutChartStyleTemplate '" + pie.StyleTemplate + "' was not found."));
            }
            else if (region is AxReportXYChart xy && !string.IsNullOrWhiteSpace(xy.StyleTemplate)
                && !provider.ReportXYChartStyleTemplates.Exists(xy.StyleTemplate.Trim()))
            {
                issues.Add(new ValidationIssue(path, "AxReportXYChartStyleTemplate '" + xy.StyleTemplate + "' was not found."));
            }
        }
    }
}
