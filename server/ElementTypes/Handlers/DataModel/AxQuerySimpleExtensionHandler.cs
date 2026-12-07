using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class QueryExtensionFieldPatchEntry
    {
        public string ParentDataSource { get; set; }
        public string Field { get; set; }
        public string Name { get; set; }
    }

    public sealed class QueryExtensionPatch
    {
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<string> RemoveRanges { get; } = new List<string>();
        public List<QueryExtensionFieldPatchEntry> Fields { get; } = new List<QueryExtensionFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxQuerySimpleExtension"/> supporting embedded <c>dataSources</c>,
    /// <c>ranges</c>, and <c>fields</c> + <c>remove*</c>.
    /// </summary>
    public sealed class QueryExtensionPatcher : IncrementalPatcherBase<AxQuerySimpleExtension, QueryExtensionPatch>
    {
        private static readonly string[] CreateKeys = { "dataSources", "ranges", "fields" };
        private static readonly string[] UpdateKeys = { "dataSources", "removeDataSources", "ranges", "removeRanges", "fields", "removeFields" };

        public QueryExtensionPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<QueryExtensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxQuerySimpleExtension current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new QueryExtensionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<QueryExtensionPatch>(patch, errors, warnings);

            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeRanges", patch.RemoveRanges, errors);
            ReadRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);

            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            ViewIncrementalPatcher.ParseViewRanges(rawRequest, "ranges", patch.Ranges, errors);
            foreach (var r in patch.Ranges)
            {
                if (string.IsNullOrWhiteSpace(r.DataSource))
                    errors.Add(new ValidationIssue("ranges.dataSource", "AxQuerySimpleExtension range '" + (r.Name ?? r.Field) + "' requires 'dataSource' (or 'parent') naming an existing query data source."));
            }

            var fObjs = PatchJsonReader.ReadObjectArray(rawRequest, "fields", "fields", errors);
            if (fObjs != null)
            {
                for (int i = 0; i < fObjs.Count; i++)
                {
                    var d = fObjs[i];
                    string fPath = "fields[" + i + "]";
                    string parent = PatchJsonReader.ReadString(d, "parent", "Parent", "dataSource", "DataSource")?.Trim();
                    string field = PatchJsonReader.ReadString(d, "field", "Field", "dataField", "DataField", "name", "Name")?.Trim();
                    string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? field;
                    if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(field))
                    {
                        errors.Add(new ValidationIssue(fPath, "Query extension field requires 'dataSource' ('parent') and 'field'."));
                        continue;
                    }
                    patch.Fields.Add(new QueryExtensionFieldPatchEntry
                    {
                        ParentDataSource = parent,
                        Field = field,
                        Name = name
                    });
                }
            }

            return new PatchPlan<QueryExtensionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxQuerySimpleExtension target, QueryExtensionPatch patch)
        {
            var report = new List<string>();

            foreach (string rds in patch.RemoveDataSources)
            {
                var hitEmb = target.DataSources.FirstOrDefault(x => string.Equals(x.Name, rds, StringComparison.OrdinalIgnoreCase));
                if (hitEmb != null && target.DataSources.Remove(hitEmb.Name))
                    report.Add("Embedded data source removed: " + hitEmb.Name);

                var hitRoot = target.RootDataSources.FirstOrDefault(x => string.Equals(x.Name, rds, StringComparison.OrdinalIgnoreCase));
                if (hitRoot != null && target.RootDataSources.Remove(hitRoot.Name))
                    report.Add("Root data source removed: " + hitRoot.Name);
            }

            foreach (var ds in patch.DataSources)
            {
                if (string.IsNullOrWhiteSpace(ds.ParentDataSource))
                {
                    var prevRoot = target.RootDataSources.FirstOrDefault(x => string.Equals(x.Name, ds.Name, StringComparison.OrdinalIgnoreCase));
                    if (prevRoot != null) target.RootDataSources.Remove(prevRoot.Name);
                    target.RootDataSources.Add(QueryMetadataBuilder.BuildRootDataSource(ds));
                    report.Add("Root data source added: " + ds.Name);
                }
                else
                {
                    var prevEmb = target.DataSources.FirstOrDefault(x => string.Equals(x.Name, ds.Name, StringComparison.OrdinalIgnoreCase));
                    if (prevEmb != null) target.DataSources.Remove(prevEmb.Name);
                    var emb = QueryMetadataBuilder.BuildEmbeddedDataSource(ds);
                    target.DataSources.Add(new AxQueryExtensionEmbeddedDataSource
                    {
                        DataSource = emb,
                        Name = ds.Name,
                        Parent = ds.ParentDataSource
                    });
                    report.Add("Embedded data source added: " + ds.Name + " under " + ds.ParentDataSource);
                }
            }

            foreach (string rr in patch.RemoveRanges)
            {
                var hit = target.Ranges.FirstOrDefault(x => string.Equals(x.Name, rr, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Ranges.Remove(hit.Name))
                    report.Add("Range removed: " + hit.Name);
            }

            foreach (var r in patch.Ranges)
            {
                string rName = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : r.Field;
                var prev = target.Ranges.FirstOrDefault(x => string.Equals(x.Name, rName, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Ranges.Remove(prev.Name);
                var qRange = new AxQuerySimpleDataSourceRange { Name = rName, Field = r.Field };
                if (r.Value != null) qRange.Value = r.Value;
                target.Ranges.Add(new AxQueryExtensionQueryDataSourceRange
                {
                    QueryDataSourceRange = qRange,
                    Name = rName,
                    Parent = r.DataSource
                });
                report.Add("Range added: " + rName + " on " + r.DataSource);
            }

            foreach (string rf in patch.RemoveFields)
            {
                var hit = target.Fields.FirstOrDefault(x => string.Equals(x.Name, rf, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Fields.Remove(hit.Name))
                    report.Add("Field removed: " + hit.Name);
            }

            foreach (var f in patch.Fields)
            {
                var prev = target.Fields.FirstOrDefault(x => string.Equals(x.Name, f.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Fields.Remove(prev.Name);
                target.Fields.Add(new AxQueryExtensionQueryDataSourceField
                {
                    QueryDataSourceField = new AxQuerySimpleDataSourceField { Name = f.Name, Field = f.Field },
                    Name = f.Name,
                    Parent = f.ParentDataSource
                });
                report.Add("Field added: " + f.Name + " on " + f.ParentDataSource);
            }

            return report;
        }

        private static void ReadRemovals(IReadOnlyDictionary<string, object> req, string key, List<string> target, List<ValidationIssue> errors)
        {
            var arr = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (arr == null) return;
            foreach (string s in arr)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    target.Add(s.Trim());
            }
        }
    }

    /// <summary>
    /// Extension rule set for <see cref="AxQuerySimpleExtension"/> enforcing:
    /// - Base query exists and is an <see cref="AxQuerySimple"/> (not <see cref="AxQueryComposite"/>)
    /// - Embedded <c>DataSources</c> anchor to a valid <c>Parent</c> data source on base query / extensions
    /// - <c>Ranges</c> and <c>Fields</c> reference valid data sources and fields
    /// - <see cref="ExtensionModificationCatalog"/> allowed root modifications (<c>Title</c>, <c>Description</c>, <c>Form</c>)
    /// </summary>
    public sealed class QueryExtensionRuleSet : IExtensionRuleSet<AxQuerySimpleExtension, AxQuery>
    {
        private readonly ExtensionModificationCatalog _catalog;

        public QueryExtensionRuleSet(ExtensionModificationCatalog catalog = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxQuerySimpleExtension";
        public string BaseObjectType => "AxQuery";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxQuerySimpleExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxQuerySimpleExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxQuerySimpleExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxQuerySimpleExtension name must be '<BaseQuery>.<Suffix>' (e.g. 'CustTable.MyExtension')."));
                return issues;
            }

            AxQuery baseQuery = provider?.Queries?.Read(baseName);
            if (baseQuery == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxQuery '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseQuery, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxQuerySimpleExtension candidate, AxQuery baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            if (!(baseElement is AxQuerySimple baseSimple))
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base query '" + baseElement.Name + "' is an " + baseElement.GetType().Name
                    + "; AxQuerySimpleExtension can only extend an AxQuerySimple."));
                return issues;
            }

            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(baseSimple.DataSources);
            var takenDs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string k in dsTables.Keys)
                takenDs[k] = "base query '" + baseSimple.Name + "'";

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.QuerySimpleExtensions.GetPrimaryKeys(), baseSimple.Name))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var other = provider.QuerySimpleExtensions.Read(extKey);
                if (other == null) continue;

                foreach (var kv in DataModelReferenceLookup.CollectQueryDataSourcesMap(other.RootDataSources))
                {
                    dsTables[kv.Key] = kv.Value;
                    takenDs[kv.Key] = "extension '" + extKey + "'";
                }
                DataModelReferenceLookup.MergeExtensionDataSources(other.DataSources, dsTables);
                foreach (var eds in other.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
                {
                    if (eds?.DataSource != null && !string.IsNullOrEmpty(eds.DataSource.Name))
                        takenDs[eds.DataSource.Name] = "extension '" + extKey + "'";
                }
            }

            // RootDataSources on candidate
            foreach (var rds in candidate.RootDataSources ?? Enumerable.Empty<AxQuerySimpleRootDataSource>())
            {
                if (rds == null || string.IsNullOrEmpty(rds.Name)) continue;
                if (takenDs.TryGetValue(rds.Name, out string owner))
                    issues.Add(new ValidationIssue("RootDataSources[" + rds.Name + "]", "DataSource '" + rds.Name + "' already exists on " + owner + "."));
                if (string.IsNullOrWhiteSpace(rds.Table) || !DataModelReferenceLookup.QuerySourceExists(provider, rds.Table))
                    issues.Add(new ValidationIssue("RootDataSources[" + rds.Name + "].Table", "Table '" + rds.Table + "' not found."));
                else
                    dsTables[rds.Name] = rds.Table;
            }

            // Embedded DataSources on candidate
            foreach (var eds in candidate.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
            {
                if (eds?.DataSource == null) continue;
                string dsName = eds.DataSource.Name ?? eds.Name;
                if (takenDs.TryGetValue(dsName, out string owner))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "]", "DataSource '" + dsName + "' already exists on " + owner + "."));

                if (string.IsNullOrWhiteSpace(eds.Parent) || !dsTables.ContainsKey(eds.Parent))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Parent", "Parent data source '" + eds.Parent + "' not found on query '" + baseSimple.Name + "' or its extensions."));

                if (string.IsNullOrWhiteSpace(eds.DataSource.Table) || !DataModelReferenceLookup.QuerySourceExists(provider, eds.DataSource.Table))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Table", "Table '" + eds.DataSource.Table + "' not found."));
                else
                    DataModelReferenceLookup.MergeExtensionDataSources(new[] { eds }, dsTables);
            }

            // Ranges on candidate
            foreach (var r in candidate.Ranges ?? Enumerable.Empty<AxQueryExtensionQueryDataSourceRange>())
            {
                if (r?.QueryDataSourceRange == null) continue;
                string rName = r.Name ?? r.QueryDataSourceRange.Name;
                if (string.IsNullOrWhiteSpace(r.Parent) || !dsTables.TryGetValue(r.Parent, out string pTable))
                {
                    issues.Add(new ValidationIssue("Ranges[" + rName + "].Parent", "Parent data source '" + r.Parent + "' not found on query '" + baseSimple.Name + "' or its extensions."));
                    continue;
                }
                string fld = r.QueryDataSourceRange.Field;
                string targetTbl = !string.IsNullOrWhiteSpace(r.QueryDataSourceRange.DerivedTable) ? r.QueryDataSourceRange.DerivedTable : pTable;
                if (!string.IsNullOrWhiteSpace(fld) && !DataModelReferenceLookup.TableOrViewHasField(provider, targetTbl, fld, out _))
                    issues.Add(new ValidationIssue("Ranges[" + rName + "].Field", "Field '" + fld + "' not found on '" + targetTbl + "' or its extensions."));
            }

            // Fields on candidate
            foreach (var f in candidate.Fields ?? Enumerable.Empty<AxQueryExtensionQueryDataSourceField>())
            {
                if (f?.QueryDataSourceField == null) continue;
                string fName = f.Name ?? f.QueryDataSourceField.Name;
                if (string.IsNullOrWhiteSpace(f.Parent) || !dsTables.TryGetValue(f.Parent, out string pTable))
                {
                    issues.Add(new ValidationIssue("Fields[" + fName + "].Parent", "Parent data source '" + f.Parent + "' not found on query '" + baseSimple.Name + "' or its extensions."));
                    continue;
                }
                string fld = f.QueryDataSourceField.Field ?? f.QueryDataSourceField.Name;
                string targetTbl = !string.IsNullOrWhiteSpace(f.QueryDataSourceField.DerivedTable) ? f.QueryDataSourceField.DerivedTable : pTable;
                if (!string.IsNullOrWhiteSpace(fld) && !DataModelReferenceLookup.TableOrViewHasField(provider, targetTbl, fld, out _))
                    issues.Add(new ValidationIssue("Fields[" + fName + "].Field", "Field '" + fld + "' not found on '" + targetTbl + "' or its extensions."));
            }

            // PropertyModifications (Title, Description, Form)
            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name)) continue;
                if (!allowed.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by AxQuerySimpleExtension.",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
                else if (string.Equals(mod.Name, "Form", StringComparison.OrdinalIgnoreCase)
                         && !string.IsNullOrWhiteSpace(mod.Value)
                         && !provider.Forms.Exists(mod.Value.Trim()))
                {
                    issues.Add(new ValidationIssue("PropertyModifications[Form]", "Form '" + mod.Value + "' not found."));
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxQuerySimpleExtension"/> (<c>IMetadataProvider.QuerySimpleExtensions</c>).
    /// </summary>
    public sealed class AxQuerySimpleExtensionHandler : ElementHandler<AxQuerySimpleExtension>
    {
        public AxQuerySimpleExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog extensionCatalog = null,
            QueryExtensionPatcher patcher = null,
            QueryExtensionRuleSet ruleSet = null,
            IElementTemplate<AxQuerySimpleExtension> template = null)
            : base(
                "AxQuerySimpleExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxQuerySimpleExtension>("AxQuerySimpleExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new QueryExtensionPatcher(),
                extensionRules: ruleSet ?? new QueryExtensionRuleSet(extensionCatalog))
        {
        }

        protected override void EnrichReadResult(AxQuerySimpleExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
        }
    }
}
