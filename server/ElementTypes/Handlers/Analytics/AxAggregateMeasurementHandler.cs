using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Analytics
{
    public sealed class AggregateMeasurementPatch
    {
        public List<AxMeasureGroup> MeasureGroups { get; } = new List<AxMeasureGroup>();
        public List<string> RemoveMeasureGroups { get; } = new List<string>();
        public List<Tuple<string, AxMeasure>> Measures { get; } = new List<Tuple<string, AxMeasure>>();
        public List<string> RemoveMeasures { get; } = new List<string>();
        public List<Tuple<string, AxDimension>> Dimensions { get; } = new List<Tuple<string, AxDimension>>();
        public List<string> RemoveDimensions { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxAggregateMeasurement"/> supporting <c>measureGroups</c>,
    /// <c>removeMeasureGroups</c>, <c>measures</c>, <c>removeMeasures</c>, <c>dimensions</c>, and <c>removeDimensions</c>.
    /// </summary>
    public sealed class AggregateMeasurementPatcher : IncrementalPatcherBase<AxAggregateMeasurement, AggregateMeasurementPatch>
    {
        private static readonly string[] CreateKeys = { "measureGroups", "measures", "dimensions" };
        private static readonly string[] UpdateKeys =
        {
            "measureGroups", "removeMeasureGroups",
            "measures", "removeMeasures",
            "dimensions", "removeDimensions"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public AggregateMeasurementPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<AggregateMeasurementPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxAggregateMeasurement current,
            bool isCreate)
        {
            var patch = new AggregateMeasurementPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<AggregateMeasurementPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<AggregateMeasurementPatch>(patch, errors);
            }

            // 1. measureGroups
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "measureGroups", out object mgRaw) && mgRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(mgRaw, out var mgList))
                {
                    errors.Add(new ValidationIssue("measureGroups", "'measureGroups' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < mgList.Count; i++)
                    {
                        string path = "measureGroups[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(mgList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "MeasureGroup item must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        string table = SecurityGrantHelpers.ReadDictString(dict, "table");
                        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(table))
                            name = table;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "MeasureGroup requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate MeasureGroup '" + name + "' in request."));
                            continue;
                        }

                        var mg = new AxMeasureGroup
                        {
                            Name = name,
                            Table = table,
                            Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                            HelpText = SecurityGrantHelpers.ReadDictString(dict, "helpText"),
                        };

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "measures", out object nestedMeas) && nestedMeas != null
                            && SchemaValidator.TryToObjectList(nestedMeas, out var nmList))
                        {
                            for (int j = 0; j < nmList.Count; j++)
                            {
                                if (TryBindMeasure(nmList[j], path + ".measures[" + j + "]", errors, out AxMeasure m, out _))
                                    mg.Measures.Add(m);
                            }
                        }

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "dimensions", out object nestedDims) && nestedDims != null
                            && SchemaValidator.TryToObjectList(nestedDims, out var ndList))
                        {
                            for (int j = 0; j < ndList.Count; j++)
                            {
                                if (TryBindDimension(provider, ndList[j], path + ".dimensions[" + j + "]", errors, out AxDimension d, out _))
                                    mg.Dimensions.Add(d);
                            }
                        }

                        patch.MeasureGroups.Add(mg);
                    }
                }
            }

            // 2. top-level measures
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "measures", out object mRaw) && mRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(mRaw, out var mList))
                {
                    errors.Add(new ValidationIssue("measures", "'measures' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < mList.Count; i++)
                    {
                        if (TryBindMeasure(mList[i], "measures[" + i + "]", errors, out AxMeasure m, out string targetMg))
                            patch.Measures.Add(Tuple.Create(targetMg, m));
                    }
                }
            }

            // 3. top-level dimensions
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "dimensions", out object dRaw) && dRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(dRaw, out var dList))
                {
                    errors.Add(new ValidationIssue("dimensions", "'dimensions' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < dList.Count; i++)
                    {
                        if (TryBindDimension(provider, dList[i], "dimensions[" + i + "]", errors, out AxDimension d, out string targetMg))
                            patch.Dimensions.Add(Tuple.Create(targetMg, d));
                    }
                }
            }

            ReadRemovalList(rawRequest, "removeMeasureGroups", patch.RemoveMeasureGroups, errors);
            ReadRemovalList(rawRequest, "removeMeasures", patch.RemoveMeasures, errors);
            ReadRemovalList(rawRequest, "removeDimensions", patch.RemoveDimensions, errors);

            return new PatchPlan<AggregateMeasurementPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxAggregateMeasurement target, AggregateMeasurementPatch patch)
        {
            var lines = new List<string>();

            foreach (string rmMg in patch.RemoveMeasureGroups)
                SecurityGrantHelpers.RemoveNamed(target.MeasureGroups, rmMg);
            if (patch.RemoveMeasureGroups.Count > 0)
                lines.Add("Removed " + patch.RemoveMeasureGroups.Count + " measure group(s).");

            foreach (var mg in patch.MeasureGroups)
            {
                var ex = target.MeasureGroups.FirstOrDefault(g => string.Equals(g.Name, mg.Name, StringComparison.OrdinalIgnoreCase));
                if (ex != null)
                {
                    if (!string.IsNullOrEmpty(mg.Table)) ex.Table = mg.Table;
                    if (mg.Label != null) ex.Label = mg.Label;
                    if (mg.HelpText != null) ex.HelpText = mg.HelpText;
                    foreach (var m in mg.Measures) UpsertMeasure(ex, m);
                    foreach (var d in mg.Dimensions) UpsertDimension(ex, d);
                }
                else
                {
                    // Replace untouched blank template MeasureGroup1 when caller creates an explicit MeasureGroup.
                    if (target.MeasureGroups.Count == 1
                        && target.MeasureGroups[0].Name == "MeasureGroup1"
                        && string.IsNullOrEmpty(target.MeasureGroups[0].Table)
                        && target.MeasureGroups[0].Measures.Count == 0
                        && target.MeasureGroups[0].Dimensions.Count == 0)
                    {
                        target.MeasureGroups.Clear();
                    }
                    target.MeasureGroups.Add(mg);
                }
            }
            if (patch.MeasureGroups.Count > 0)
                lines.Add("Applied " + patch.MeasureGroups.Count + " measure group(s).");

            foreach (string rmM in patch.RemoveMeasures)
            {
                foreach (var mg in target.MeasureGroups)
                    SecurityGrantHelpers.RemoveNamed(mg.Measures, rmM);
            }
            if (patch.RemoveMeasures.Count > 0)
                lines.Add("Removed " + patch.RemoveMeasures.Count + " measure(s).");

            foreach (string rmD in patch.RemoveDimensions)
            {
                foreach (var mg in target.MeasureGroups)
                    SecurityGrantHelpers.RemoveNamed(mg.Dimensions, rmD);
            }
            if (patch.RemoveDimensions.Count > 0)
                lines.Add("Removed " + patch.RemoveDimensions.Count + " dimension reference(s).");

            foreach (var item in patch.Measures)
            {
                AxMeasureGroup mg = ResolveTargetMeasureGroup(target, item.Item1);
                UpsertMeasure(mg, item.Item2);
            }
            if (patch.Measures.Count > 0)
                lines.Add("Applied " + patch.Measures.Count + " measure(s).");

            foreach (var item in patch.Dimensions)
            {
                AxMeasureGroup mg = ResolveTargetMeasureGroup(target, item.Item1);
                UpsertDimension(mg, item.Item2);
            }
            if (patch.Dimensions.Count > 0)
                lines.Add("Applied " + patch.Dimensions.Count + " dimension reference(s).");

            return lines;
        }

        private static AxMeasureGroup ResolveTargetMeasureGroup(AxAggregateMeasurement target, string measureGroupName)
        {
            if (!string.IsNullOrWhiteSpace(measureGroupName))
            {
                var found = target.MeasureGroups.FirstOrDefault(g => string.Equals(g.Name, measureGroupName, StringComparison.OrdinalIgnoreCase));
                if (found != null) return found;
                var created = new AxMeasureGroup { Name = measureGroupName };
                target.MeasureGroups.Add(created);
                return created;
            }

            if (target.MeasureGroups.Count > 0)
                return target.MeasureGroups[0];

            var def = new AxMeasureGroup { Name = "MeasureGroup1" };
            target.MeasureGroups.Add(def);
            return def;
        }

        private static void UpsertMeasure(AxMeasureGroup mg, AxMeasure measure)
        {
            var ex = mg.Measures.FirstOrDefault(x => string.Equals(x.Name, measure.Name, StringComparison.OrdinalIgnoreCase));
            if (ex != null) mg.Measures.Remove(ex);
            mg.Measures.Add(measure);
        }

        private static void UpsertDimension(AxMeasureGroup mg, AxDimension dim)
        {
            var ex = mg.Dimensions.FirstOrDefault(x => string.Equals(x.Name, dim.Name, StringComparison.OrdinalIgnoreCase));
            if (ex != null) mg.Dimensions.Remove(ex);
            mg.Dimensions.Add(dim);
        }

        private static bool TryBindMeasure(
            object raw,
            string path,
            List<ValidationIssue> errors,
            out AxMeasure measure,
            out string measureGroupName)
        {
            measure = null;
            measureGroupName = null;
            var dict = SchemaValidator.ToDictionary(raw);
            if (dict == null)
            {
                errors.Add(new ValidationIssue(path, "Measure entry must be a JSON object.", "object"));
                return false;
            }

            string name = SecurityGrantHelpers.ReadDictString(dict, "name");
            string field = SecurityGrantHelpers.ReadDictString(dict, "field");
            measureGroupName = SecurityGrantHelpers.ReadDictString(dict, "measureGroup");
            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(field))
                name = field;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(new ValidationIssue(path + ".name", "Measure requires 'name'."));
                return false;
            }

            AggregateDefaultAggregate agg = AggregateDefaultAggregate.Sum;
            string aggStr = SecurityGrantHelpers.ReadDictString(dict, "defaultAggregate", "aggregate");
            if (!string.IsNullOrWhiteSpace(aggStr)
                && (!Enum.TryParse(aggStr, ignoreCase: true, out agg) || !Enum.IsDefined(typeof(AggregateDefaultAggregate), agg)))
            {
                errors.Add(new ValidationIssue(path + ".defaultAggregate", "Invalid AggregateDefaultAggregate '" + aggStr + "'.", allowedValues: Enum.GetNames(typeof(AggregateDefaultAggregate))));
                return false;
            }

            measure = new AxMeasure
            {
                Name = name,
                Field = field,
                DefaultAggregate = agg,
                Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                HelpText = SecurityGrantHelpers.ReadDictString(dict, "helpText"),
                ExchangeRateDateField = SecurityGrantHelpers.ReadDictString(dict, "exchangeRateDateField"),
            };
            return true;
        }

        private static bool TryBindDimension(
            IMetadataProvider provider,
            object raw,
            string path,
            List<ValidationIssue> errors,
            out AxDimension dimension,
            out string measureGroupName)
        {
            dimension = null;
            measureGroupName = null;

            if (raw is string simpleDim)
            {
                string dName = simpleDim.Trim();
                if (string.IsNullOrEmpty(dName))
                {
                    errors.Add(new ValidationIssue(path, "Dimension name cannot be empty."));
                    return false;
                }
                if (!provider.AggregateDimensions.Exists(dName))
                {
                    errors.Add(new ValidationIssue(path, "AxAggregateDimension '" + dName + "' was not found in AggregateDimensions."));
                    return false;
                }
                dimension = new AxDimension { Name = dName, DimensionName = dName, UseTableRelations = NoYes.Yes };
                return true;
            }

            var dict = SchemaValidator.ToDictionary(raw);
            if (dict == null)
            {
                errors.Add(new ValidationIssue(path, "Dimension entry must be a string name or JSON object.", "object"));
                return false;
            }

            string dimName = SecurityGrantHelpers.ReadDictString(dict, "dimensionName", "dimension");
            string name = SecurityGrantHelpers.ReadDictString(dict, "name");
            measureGroupName = SecurityGrantHelpers.ReadDictString(dict, "measureGroup");
            if (string.IsNullOrWhiteSpace(dimName) && !string.IsNullOrWhiteSpace(name))
                dimName = name;
            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dimName))
                name = dimName;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dimName))
            {
                errors.Add(new ValidationIssue(path + ".dimensionName", "Dimension entry requires 'dimensionName' (or 'name')."));
                return false;
            }

            if (!provider.AggregateDimensions.Exists(dimName))
            {
                errors.Add(new ValidationIssue(path + ".dimensionName", "AxAggregateDimension '" + dimName + "' was not found in AggregateDimensions."));
                return false;
            }

            NoYes useRel = NoYes.Yes;
            string useRelStr = SecurityGrantHelpers.ReadDictString(dict, "useTableRelations");
            if (!string.IsNullOrWhiteSpace(useRelStr)
                && (!Enum.TryParse(useRelStr, ignoreCase: true, out useRel) || !Enum.IsDefined(typeof(NoYes), useRel)))
            {
                errors.Add(new ValidationIssue(path + ".useTableRelations", "Invalid NoYes value '" + useRelStr + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                return false;
            }

            dimension = new AxDimension
            {
                Name = name,
                DimensionName = dimName,
                UseTableRelations = useRel,
                Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
            };

            return true;
        }

        private static void ReadRemovalList(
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
    /// First-class handler for <see cref="AxAggregateMeasurement"/>.
    /// Uses Visual Studio's <c>MeasureGroup1</c> default template, supports incremental <c>measureGroups</c> /
    /// <c>measures</c> / <c>dimensions</c>, validates measure group tables/views, measure fields, and
    /// <c>AggregateDimensions</c> references, and runs <c>AxMeasurementValidator</c>.
    /// </summary>
    public sealed class AxAggregateMeasurementHandler : ElementHandler<AxAggregateMeasurement>
    {
        public AxAggregateMeasurementHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxAggregateMeasurement",
                providerAccessor,
                new DelegateElementTemplate<AxAggregateMeasurement>(VsTemplateDefaults.CreateAggregateMeasurement),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new AggregateMeasurementPatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxAggregateMeasurement candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate.MeasureGroups == null) return issues;

            for (int i = 0; i < candidate.MeasureGroups.Count; i++)
            {
                var mg = candidate.MeasureGroups[i];
                string mgPath = "MeasureGroups[" + i + "]";
                if (mg == null || string.IsNullOrWhiteSpace(mg.Name))
                {
                    issues.Add(new ValidationIssue(mgPath + ".Name", "AxMeasureGroup requires a non-empty Name."));
                    continue;
                }

                HashSet<string> tableFields = null;
                if (!string.IsNullOrWhiteSpace(mg.Table))
                {
                    if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, mg.Table.Trim(), out tableFields))
                    {
                        issues.Add(new ValidationIssue(
                            mgPath + ".Table",
                            "Table, view, or entity '" + mg.Table + "' on MeasureGroup '" + mg.Name + "' was not found."));
                        tableFields = null;
                    }
                }

                if (mg.Measures != null)
                {
                    for (int j = 0; j < mg.Measures.Count; j++)
                    {
                        var m = mg.Measures[j];
                        string mPath = mgPath + ".Measures[" + j + "]";
                        if (m == null || string.IsNullOrWhiteSpace(m.Name))
                        {
                            issues.Add(new ValidationIssue(mPath + ".Name", "AxMeasure requires a non-empty Name."));
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(m.Field) && tableFields != null && !tableFields.Contains(m.Field.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                mPath + ".Field",
                                "Measure field '" + m.Field + "' was not found on '" + mg.Table + "'."));
                        }

                        if (!string.IsNullOrWhiteSpace(m.ExchangeRateDateField) && tableFields != null && !tableFields.Contains(m.ExchangeRateDateField.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                mPath + ".ExchangeRateDateField",
                                "ExchangeRateDateField '" + m.ExchangeRateDateField + "' was not found on '" + mg.Table + "'."));
                        }
                    }
                }

                if (mg.Dimensions != null)
                {
                    for (int j = 0; j < mg.Dimensions.Count; j++)
                    {
                        var dim = mg.Dimensions[j];
                        string dPath = mgPath + ".Dimensions[" + j + "]";
                        if (dim == null || string.IsNullOrWhiteSpace(dim.Name))
                        {
                            issues.Add(new ValidationIssue(dPath + ".Name", "AxDimension requires a non-empty Name."));
                            continue;
                        }

                        string targetDim = string.IsNullOrWhiteSpace(dim.DimensionName) ? dim.Name : dim.DimensionName.Trim();
                        dim.DimensionName = targetDim;

                        if (!provider.AggregateDimensions.Exists(targetDim))
                        {
                            issues.Add(new ValidationIssue(
                                dPath + ".DimensionName",
                                "AxAggregateDimension '" + targetDim + "' was not found in AggregateDimensions."));
                        }
                    }
                }

                if (mg.CalculatedMeasures != null)
                {
                    for (int j = 0; j < mg.CalculatedMeasures.Count; j++)
                    {
                        var cm = mg.CalculatedMeasures[j];
                        string cmPath = mgPath + ".CalculatedMeasures[" + j + "]";
                        if (cm == null) continue;
                        if (!string.IsNullOrWhiteSpace(cm.CalculatedMeasureTemplate)
                            && !provider.AggregateCalculatedMeasureTemplates.Exists(cm.CalculatedMeasureTemplate.Trim())
                            && !provider.AggregateCalculatedMeasureTemplateOtherPeriods.Exists(cm.CalculatedMeasureTemplate.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                cmPath + ".CalculatedMeasureTemplate",
                                "CalculatedMeasureTemplate '" + cm.CalculatedMeasureTemplate + "' was not found."));
                        }
                        if (!string.IsNullOrWhiteSpace(cm.ExtendedDataType) && !provider.Edts.Exists(cm.ExtendedDataType.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                cmPath + ".ExtendedDataType",
                                "EDT '" + cm.ExtendedDataType + "' was not found in Edts."));
                        }
                    }
                }
            }

            return issues;
        }
    }
}
