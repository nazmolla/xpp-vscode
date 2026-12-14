using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class DataEntityFieldPatchEntry
    {
        public string Name { get; set; }
        public bool IsMapped { get; set; } = true;
        public string UnmappedBaseKind { get; set; }
        public string DataSource { get; set; }
        public string DataField { get; set; }
        public bool? IsComputedField { get; set; }
        public string ComputedFieldMethod { get; set; }
        public string ExtendedDataType { get; set; }
        public string EnumType { get; set; }
        public string Label { get; set; }
        public string HelpText { get; set; }
        public bool? Mandatory { get; set; }
        public Dictionary<string, string> Properties { get; set; }
    }

    public sealed class DataEntityKeyPatchEntry
    {
        public string Name { get; set; }
        public List<string> Fields { get; } = new List<string>();
    }

    public sealed class DataEntityRelationPatchEntry
    {
        public string Name { get; set; }
        public string RelatedDataEntity { get; set; }
        public Dictionary<string, string> Properties { get; set; }
        public List<TableRelationConstraintPatchEntry> Constraints { get; } = new List<TableRelationConstraintPatchEntry>();
    }

    public sealed class DataEntityPatch
    {
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<DataEntityFieldPatchEntry> Fields { get; } = new List<DataEntityFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
        public List<DataEntityKeyPatchEntry> Keys { get; } = new List<DataEntityKeyPatchEntry>();
        public List<string> RemoveKeys { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<string> RemoveRanges { get; } = new List<string>();
        public List<DataEntityRelationPatchEntry> Relations { get; } = new List<DataEntityRelationPatchEntry>();
        public List<string> RemoveRelations { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxDataEntityView"/> supporting <c>dataSources</c>, <c>entityFields</c> / <c>fields</c>
    /// (all mapped &amp; unmapped <see cref="AxDataEntityViewBaseField"/> subtypes), <c>keys</c>, <c>ranges</c>, and <c>relations</c>.
    /// </summary>
    public sealed class DataEntityIncrementalPatcher : IncrementalPatcherBase<AxDataEntityView, DataEntityPatch>
    {
        private static readonly string[] CreateKeys = { "dataSources", "entityFields", "fields", "keys", "ranges", "relations" };
        private static readonly string[] UpdateKeys =
        {
            "dataSources", "removeDataSources",
            "entityFields", "fields", "removeEntityFields", "removeFields",
            "keys", "removeKeys",
            "ranges", "removeRanges",
            "relations", "removeRelations"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IEntityFieldMappingRules _fieldMapping;

        public DataEntityIncrementalPatcher(Func<IMetadataProvider> providerAccessor, IMetadataGraphMapper graphMapper, IEntityFieldMappingRules fieldMapping)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _fieldMapping = fieldMapping ?? throw new ArgumentNullException(nameof(fieldMapping));
        }

        public override PatchPlan<DataEntityPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxDataEntityView current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new DataEntityPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<DataEntityPatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeEntityFields", patch.RemoveFields, errors);
            ReadRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);
            ReadRemovals(rawRequest, "removeKeys", patch.RemoveKeys, errors);
            ReadRemovals(rawRequest, "removeRanges", patch.RemoveRanges, errors);
            ReadRemovals(rawRequest, "removeRelations", patch.RemoveRelations, errors);

            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            ParseEntityFields(rawRequest, "entityFields", patch.Fields, provider, errors);
            ParseEntityFields(rawRequest, "fields", patch.Fields, provider, errors);
            ParseKeys(rawRequest, patch.Keys, errors);
            ViewIncrementalPatcher.ParseViewRanges(rawRequest, "ranges", patch.Ranges, errors);
            ParseEntityRelations(rawRequest, "relations", patch.Relations, errors);

            if (errors.Count == 0)
            {
                QueryMetadataBuilder.ValidateDataSourcePatchNodes(
                    current?.ViewMetadata,
                    patch.DataSources,
                    patch.RemoveDataSources,
                    errors);

                var replaced = new HashSet<string>(patch.Fields.Select(f => f.Name).Concat(patch.RemoveFields), StringComparer.OrdinalIgnoreCase);
                var kept = (current?.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewMappedField>()
                    .Where(f => !replaced.Contains(f.Name))
                    .Select(f => new KeyValuePair<AxDataEntityViewMappedField, string>(f, null));
                var added = patch.Fields.Where(f => f.IsMapped)
                    .Select(f => new AxDataEntityViewMappedField { Name = f.Name, DataSource = f.DataSource, DataField = f.DataField });
                warnings.AddRange(_fieldMapping.DuplicateMappingWarnings(added, kept));
            }

            return new PatchPlan<DataEntityPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxDataEntityView target, DataEntityPatch patch)
        {
            var report = new List<string>();
            if (target.ViewMetadata == null)
                target.ViewMetadata = new AxQuerySimple { Name = "Metadata" };

            QueryMetadataBuilder.ApplyDataSourcesToQuery(target.ViewMetadata, patch.DataSources, patch.RemoveDataSources, report);

            foreach (string rf in patch.RemoveFields)
            {
                var hit = target.Fields.FirstOrDefault(f => string.Equals(f.Name, rf, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Fields.Remove(hit.Name))
                    report.Add("Entity field removed: " + hit.Name);
            }

            foreach (var ef in patch.Fields)
            {
                var prev = target.Fields.FirstOrDefault(f => string.Equals(f.Name, ef.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Fields.Remove(prev.Name);
                var axField = InstantiateEntityField(ef, _graphMapper);
                target.Fields.Add(axField);
                report.Add((prev != null ? "Entity field replaced: " : "Entity field added: ") + ef.Name);
            }

            foreach (string rk in patch.RemoveKeys)
            {
                var hit = target.Keys.FirstOrDefault(k => string.Equals(k.Name, rk, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Keys.Remove(hit.Name))
                    report.Add("Entity key removed: " + hit.Name);
            }

            foreach (var k in patch.Keys)
            {
                var prev = target.Keys.FirstOrDefault(x => string.Equals(x.Name, k.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Keys.Remove(prev.Name);
                var axKey = new AxDataEntityViewKey { Name = k.Name };
                foreach (string fn in k.Fields)
                    axKey.Fields.Add(new AxDataEntityViewKeyField { Name = fn, DataField = fn });
                target.Keys.Add(axKey);
                report.Add((prev != null ? "Entity key replaced: " : "Entity key added: ") + k.Name);
            }

            foreach (string rr in patch.RemoveRanges)
            {
                var hit = target.Ranges.FirstOrDefault(r => string.Equals(r.Name, rr, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Ranges.Remove(hit.Name))
                    report.Add("Entity range removed: " + hit.Name);
            }

            foreach (var r in patch.Ranges)
            {
                string rName = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : r.Field;
                if (!string.IsNullOrWhiteSpace(r.DataSource))
                {
                    var ds = QueryMetadataBuilder.FindDataSourceByName(target.ViewMetadata.DataSources, r.DataSource);
                    if (ds != null)
                    {
                        QueryMetadataBuilder.AddRangesToDataSource(ds, new[] { r });
                        report.Add("DataSource range added on " + ds.Name + ": " + rName);
                        continue;
                    }
                }
                var prev = target.Ranges.FirstOrDefault(x => string.Equals(x.Name, rName, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Ranges.Remove(prev.Name);
                var axRange = new AxDataEntityViewRange { Name = rName, Field = r.Field };
                if (r.Value != null) axRange.Value = r.Value;
                target.Ranges.Add(axRange);
                report.Add("Entity range added: " + rName);
            }

            foreach (string rrel in patch.RemoveRelations)
            {
                var hit = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rrel, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Relations.Remove(hit.Name))
                    report.Add("Entity relation removed: " + hit.Name);
            }

            foreach (var rel in patch.Relations)
            {
                var prev = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rel.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Relations.Remove(prev.Name);
                var axRel = BuildEntityRelation(rel, _graphMapper);
                target.Relations.Add(axRel);
                report.Add((prev != null ? "Entity relation replaced: " : "Entity relation added: ") + rel.Name);
            }

            return report;
        }

        internal static AxDataEntityViewField InstantiateEntityField(DataEntityFieldPatchEntry ef, IMetadataGraphMapper mapper)
        {
            AxDataEntityViewField field;
            if (ef.IsMapped)
            {
                field = new AxDataEntityViewMappedField
                {
                    Name = ef.Name,
                    DataSource = ef.DataSource,
                    DataField = ef.DataField
                };
            }
            else
            {
                AxDataEntityViewUnmappedField unmapped;
                switch (ef.UnmappedBaseKind)
                {
                    case "Int": unmapped = new AxDataEntityViewUnmappedFieldInt(); break;
                    case "Int64": unmapped = new AxDataEntityViewUnmappedFieldInt64(); break;
                    case "Real": unmapped = new AxDataEntityViewUnmappedFieldReal(); break;
                    case "Enum":
                        var ue = new AxDataEntityViewUnmappedFieldEnum();
                        if (!string.IsNullOrEmpty(ef.EnumType)) ue.EnumType = ef.EnumType;
                        unmapped = ue;
                        break;
                    case "Date": unmapped = new AxDataEntityViewUnmappedFieldDate(); break;
                    case "UtcDateTime": unmapped = new AxDataEntityViewUnmappedFieldUtcDateTime(); break;
                    case "Time": unmapped = new AxDataEntityViewUnmappedFieldTime(); break;
                    case "Guid": unmapped = new AxDataEntityViewUnmappedFieldGuid(); break;
                    case "Container": unmapped = new AxDataEntityViewUnmappedFieldContainer(); break;
                    default: unmapped = new AxDataEntityViewUnmappedFieldString(); break;
                }
                unmapped.Name = ef.Name;
                if (!string.IsNullOrEmpty(ef.ExtendedDataType))
                    unmapped.ExtendedDataType = ef.ExtendedDataType;
                if (!string.IsNullOrEmpty(ef.ComputedFieldMethod))
                {
                    unmapped.ComputedFieldMethod = ef.ComputedFieldMethod;
                    unmapped.IsComputedField = NoYes.Yes;
                }
                else if (ef.IsComputedField.HasValue)
                {
                    unmapped.IsComputedField = ef.IsComputedField.Value ? NoYes.Yes : NoYes.No;
                }
                field = unmapped;
            }

            if (ef.Label != null) field.Label = ef.Label;
            if (ef.HelpText != null) field.HelpText = ef.HelpText;
            if (ef.Mandatory.HasValue) field.Mandatory = ef.Mandatory.Value ? AutoNoYes.Yes : AutoNoYes.No;
            if (ef.Properties != null && ef.Properties.Count > 0)
                mapper.ApplyScalarProperties(field, ef.Properties);

            return field;
        }

        internal static AxDataEntityViewRelation BuildEntityRelation(DataEntityRelationPatchEntry rel, IMetadataGraphMapper mapper)
        {
            var axRel = new AxDataEntityViewRelation
            {
                Name = rel.Name,
                RelatedDataEntity = rel.RelatedDataEntity
            };
            if (rel.Properties != null && rel.Properties.Count > 0)
                mapper.ApplyScalarProperties(axRel, rel.Properties);

            foreach (var c in rel.Constraints)
            {
                if ("Fixed".Equals(c.ConstraintKind, StringComparison.OrdinalIgnoreCase))
                {
                    var fc = new AxDataEntityViewRelationConstraintFixed
                    {
                        Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.Field ?? "Fixed"),
                        Field = c.Field,
                        Value = c.Value ?? 0
                    };
                    if (!string.IsNullOrEmpty(c.ValueStr)) fc.ValueStr = c.ValueStr;
                    axRel.Constraints.Add(fc);
                }
                else if ("RelatedFixed".Equals(c.ConstraintKind, StringComparison.OrdinalIgnoreCase))
                {
                    var rfc = new AxDataEntityViewRelationConstraintRelatedFixed
                    {
                        Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.RelatedField ?? "RelatedFixed"),
                        RelatedField = c.RelatedField,
                        Value = c.Value ?? 0
                    };
                    if (!string.IsNullOrEmpty(c.ValueStr)) rfc.ValueStr = c.ValueStr;
                    axRel.Constraints.Add(rfc);
                }
                else
                {
                    axRel.Constraints.Add(new AxDataEntityViewRelationConstraintField
                    {
                        Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.Field ?? "") + "_" + (c.RelatedField ?? ""),
                        Field = c.Field,
                        RelatedField = c.RelatedField
                    });
                }
            }
            return axRel;
        }

        internal static void ParseEntityFields(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<DataEntityFieldPatchEntry> target,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string dataField = PatchJsonReader.ReadString(d, "dataField", "DataField")?.Trim();
                string dataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource")?.Trim();
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? dataField;
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Entity field 'name' is required."));
                    continue;
                }

                string rawType = PatchJsonReader.ReadString(d, "$type", "fieldType", "FieldType")?.Trim();
                string compMethod = PatchJsonReader.ReadString(d, "computedFieldMethod", "ComputedFieldMethod")?.Trim();
                bool? isComp = PatchJsonReader.ReadOptionalBool(d, "isComputedField", itemPath, errors);
                string kind = PatchJsonReader.ReadString(d, "kind", "Kind")?.Trim();
                if (!string.IsNullOrEmpty(kind))
                {
                    // 'kind' is what xpp_read_object shows; on input it must agree with the other keys.
                    bool computedKind = kind.Equals("computed", StringComparison.OrdinalIgnoreCase);
                    bool virtualKind = kind.Equals("virtual", StringComparison.OrdinalIgnoreCase);
                    if (!computedKind && !virtualKind)
                        errors.Add(new ValidationIssue(itemPath + ".kind", "kind '" + kind + "' is not known: 'computed' (SQL column from a static method) or 'virtual' (set in X++ postLoad); mapped fields have no kind."));
                    else if (!string.IsNullOrWhiteSpace(dataField))
                        errors.Add(new ValidationIssue(itemPath + ".kind", "Entity field '" + name + "' has a dataField (mapped) and kind '" + kind + "' (unmapped): remove one."));
                    else if (isComp.HasValue && isComp.Value != computedKind)
                        errors.Add(new ValidationIssue(itemPath + ".kind", "kind '" + kind + "' contradicts isComputedField " + isComp.Value.ToString().ToLowerInvariant() + "."));
                    else if (virtualKind && !string.IsNullOrWhiteSpace(compMethod))
                        errors.Add(new ValidationIssue(itemPath + ".kind", "A virtual field has no computedFieldMethod (its value is set in postLoad); use kind 'computed' for a computed column."));
                    else
                        isComp = computedKind;
                }
                string edt = PatchJsonReader.ReadString(d, "extendedDataType", "ExtendedDataType")?.Trim();
                string enumType = PatchJsonReader.ReadString(d, "enumType", "EnumType")?.Trim();

                bool isMapped = !string.IsNullOrWhiteSpace(dataField)
                    && (string.IsNullOrWhiteSpace(rawType)
                        || rawType.IndexOf("Mapped", StringComparison.OrdinalIgnoreCase) >= 0
                        && rawType.IndexOf("Unmapped", StringComparison.OrdinalIgnoreCase) < 0);

                string unmappedKind = "String";
                if (!isMapped)
                {
                    if (!string.IsNullOrWhiteSpace(rawType))
                    {
                        string cleaned = rawType;
                        if (cleaned.StartsWith("AxDataEntityViewUnmappedField", StringComparison.OrdinalIgnoreCase))
                            cleaned = cleaned.Substring("AxDataEntityViewUnmappedField".Length);
                        else if (cleaned.StartsWith("AxAggregateDataEntityUnmappedField", StringComparison.OrdinalIgnoreCase))
                            cleaned = cleaned.Substring("AxAggregateDataEntityUnmappedField".Length);
                        else if (cleaned.StartsWith("Unmapped", StringComparison.OrdinalIgnoreCase))
                            cleaned = cleaned.Substring("Unmapped".Length);
                        unmappedKind = string.IsNullOrWhiteSpace(cleaned) ? "String" : (DataModelReferenceLookup.NormalizeFieldBaseKind(cleaned) ?? "String");
                    }
                    else if (!string.IsNullOrWhiteSpace(edt) && provider != null)
                        unmappedKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, edt, out _) ?? "String";
                    else if (!string.IsNullOrWhiteSpace(enumType))
                        unmappedKind = "Enum";
                }
                else if (string.IsNullOrWhiteSpace(dataSource))
                {
                    errors.Add(new ValidationIssue(itemPath + ".dataSource", "Mapped entity field '" + name + "' requires 'dataSource'."));
                    continue;
                }

                target.Add(new DataEntityFieldPatchEntry
                {
                    Name = name,
                    IsMapped = isMapped,
                    UnmappedBaseKind = unmappedKind,
                    DataSource = dataSource,
                    DataField = dataField,
                    IsComputedField = isComp,
                    ComputedFieldMethod = compMethod,
                    ExtendedDataType = edt,
                    EnumType = enumType,
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    HelpText = PatchJsonReader.ReadString(d, "helpText", "HelpText"),
                    Mandatory = PatchJsonReader.ReadOptionalBool(d, "mandatory", itemPath, errors),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                });
            }
        }

        internal static void ParseEntityRelations(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<DataEntityRelationPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                string related = PatchJsonReader.ReadString(d, "relatedDataEntity", "RelatedDataEntity", "relatedTable", "RelatedTable")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Entity relation 'name' is required."));
                    continue;
                }

                var rel = new DataEntityRelationPatchEntry
                {
                    Name = name,
                    RelatedDataEntity = related,
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                };

                var cObjs = PatchJsonReader.ReadObjectArray(d, "constraints", itemPath + ".constraints", errors);
                if (cObjs != null)
                {
                    for (int cIdx = 0; cIdx < cObjs.Count; cIdx++)
                    {
                        var cd = cObjs[cIdx];
                        string cType = PatchJsonReader.ReadString(cd, "$type", "constraintType", "type") ?? "Field";
                        if (cType.StartsWith("AxDataEntityViewRelationConstraint", StringComparison.OrdinalIgnoreCase))
                            cType = cType.Substring("AxDataEntityViewRelationConstraint".Length);
                        rel.Constraints.Add(new TableRelationConstraintPatchEntry
                        {
                            ConstraintKind = cType,
                            Name = PatchJsonReader.ReadString(cd, "name", "Name"),
                            Field = PatchJsonReader.ReadString(cd, "field", "Field")?.Trim(),
                            RelatedField = PatchJsonReader.ReadString(cd, "relatedField", "RelatedField")?.Trim(),
                            Value = PatchJsonReader.ReadOptionalInt(cd, "value", itemPath + ".constraints[" + cIdx + "]", errors),
                            ValueStr = PatchJsonReader.ReadString(cd, "valueStr", "ValueStr")
                        });
                    }
                }
                target.Add(rel);
            }
        }

        private static void ParseKeys(
            IReadOnlyDictionary<string, object> req,
            List<DataEntityKeyPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "keys", "keys", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string kPath = "keys[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(kPath + ".name", "Key 'name' is required."));
                    continue;
                }
                var keyEntry = new DataEntityKeyPatchEntry { Name = name };
                if (PatchJsonReader.TryGetRaw(d, "fields", out object rawFields) && rawFields is System.Collections.IEnumerable seq && !(rawFields is string))
                {
                    foreach (object item in seq)
                    {
                        if (item is string fs && !string.IsNullOrWhiteSpace(fs))
                            keyEntry.Fields.Add(fs.Trim());
                        else if (PatchJsonReader.AsDictionary(item) is IReadOnlyDictionary<string, object> fd)
                        {
                            string fn = PatchJsonReader.ReadString(fd, "dataField", "DataField", "name", "Name")?.Trim();
                            if (!string.IsNullOrWhiteSpace(fn)) keyEntry.Fields.Add(fn);
                        }
                    }
                }
                target.Add(keyEntry);
            }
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
    /// First-class SOLID handler for <see cref="AxDataEntityView"/> (<c>IMetadataProvider.DataEntityViews</c>).
    /// </summary>
    public sealed class AxDataEntityViewHandler : ElementHandler<AxDataEntityView>
    {
        private readonly Action<string, string> _onCompanionElementCreated;
        private readonly IDataEntityPublicNames _publicNames;
        private readonly IDataEntityStagingTableBuilder _stagingBuilder;
        private readonly IReadOutputWriter _readOutput;
        private readonly IDataModelReadShapes _readShapes;
        private readonly IQueryJoinRules _joins;
        private readonly IComputedFieldRules _computedFields;

        // Staging table generated for the entity being saved (planned in ValidateReferences, created after the entity).
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AxDataEntityView, StagingPlan> _staging =
            new System.Runtime.CompilerServices.ConditionalWeakTable<AxDataEntityView, StagingPlan>();

        private sealed class StagingPlan
        {
            public AxTable Table;
            public List<string> NotStaged = new List<string>();
        }

        public AxDataEntityViewHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IDataEntityPublicNames publicNames,
            IDataEntityStagingTableBuilder stagingBuilder,
            IEntityFieldMappingRules fieldMapping,
            IReadOutputWriter readOutput,
            IDataModelReadShapes readShapes,
            IQueryJoinRules joins,
            IComputedFieldRules computedFields,
            DataEntityIncrementalPatcher patcher = null,
            IElementTemplate<AxDataEntityView> template = null,
            Action<string, string> onCompanionElementCreated = null)
            : base(
                "AxDataEntityView",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxDataEntityView>("AxDataEntityView"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new DataEntityIncrementalPatcher(providerAccessor, graphMapper, fieldMapping))
        {
            _onCompanionElementCreated = onCompanionElementCreated;
            _publicNames = publicNames ?? throw new ArgumentNullException(nameof(publicNames));
            _stagingBuilder = stagingBuilder ?? throw new ArgumentNullException(nameof(stagingBuilder));
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
            _readShapes = readShapes ?? throw new ArgumentNullException(nameof(readShapes));
            _joins = joins ?? throw new ArgumentNullException(nameof(joins));
            _computedFields = computedFields ?? throw new ArgumentNullException(nameof(computedFields));
        }

        internal static ComputedColumnReference ComputedColumn(string entityName, IEnumerable<AxMethod> methods, AxDataEntityViewUnmappedField field, bool isExtension) =>
            new ComputedColumnReference
            {
                IsEntity = true,
                IsExtension = isExtension,
                ElementName = entityName,
                FieldName = field.Name,
                Path = "Fields[" + field.Name + "].ComputedFieldMethod",
                Method = field.ComputedFieldMethod,
                ElementMethods = methods,
            };

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxDataEntityView candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            _staging.Remove(candidate);

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.FormRef) && !DataModelReferenceLookup.DisplayOrAnyMenuItemExists(provider, candidate.FormRef))
                issues.Add(new ValidationIssue("FormRef", "Menu item '" + candidate.FormRef + "' not found for FormRef."));

            foreach (bool collection in new[] { false, true })
            {
                string publicName = collection ? candidate.PublicCollectionName : candidate.PublicEntityName;
                string owner = _publicNames.FindOwner(provider, candidate.Name, publicName, collection);
                if (owner != null)
                {
                    string prop = collection ? "PublicCollectionName" : "PublicEntityName";
                    issues.Add(new ValidationIssue(prop, prop + " '" + publicName + "' is already used by data entity '" + owner
                        + "'. Public names identify the entity in OData (/data/<PublicCollectionName>) and must be unique (no two of the 4,766 standard "
                        + "public entities share one). Choose another name, e.g. with your prefix."));
                }
            }

            if (candidate.DataManagementEnabled == NoYes.Yes)
            {
                if (string.IsNullOrWhiteSpace(candidate.DataManagementStagingTable))
                    candidate.DataManagementStagingTable = _stagingBuilder.DefaultStagingName(candidate.Name);
                if (!provider.Tables.Exists(candidate.DataManagementStagingTable))
                {
                    var plan = new StagingPlan();
                    plan.Table = _stagingBuilder.BuildStagingTable(candidate, candidate.DataManagementStagingTable, provider, plan.NotStaged, out string stagingError);
                    if (plan.Table == null)
                        issues.Add(new ValidationIssue("DataManagementStagingTable", stagingError));
                    else
                        _staging.Add(candidate, plan);
                }
            }
            else if (!string.IsNullOrWhiteSpace(candidate.DataManagementStagingTable) && !provider.Tables.Exists(candidate.DataManagementStagingTable))
            {
                issues.Add(new ValidationIssue("DataManagementStagingTable", "Staging table '" + candidate.DataManagementStagingTable + "' not found."));
            }

            var dsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.ViewMetadata != null)
            {
                QueryMetadataBuilder.ValidateQuerySimpleDataSources(candidate.ViewMetadata, provider, "ViewMetadata", issues);
                foreach (var kv in DataModelReferenceLookup.CollectQueryDataSourcesMap(candidate.ViewMetadata.DataSources))
                    dsTables[kv.Key] = kv.Value;
            }

            var entityFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Fields != null)
            {
                foreach (var f in candidate.Fields)
                {
                    if (f == null) continue;
                    entityFieldNames.Add(f.Name);
                    string fPath = "Fields[" + f.Name + "]";

                    if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, f.ConfigurationKey))
                        issues.Add(new ValidationIssue(fPath + ".ConfigurationKey", "ConfigurationKey '" + f.ConfigurationKey + "' not found."));

                    if (f is AxDataEntityViewMappedField mapped)
                    {
                        if (string.IsNullOrWhiteSpace(mapped.DataSource) || !dsTables.TryGetValue(mapped.DataSource, out string dsTable))
                        {
                            issues.Add(new ValidationIssue(fPath + ".DataSource", "DataSource '" + mapped.DataSource + "' not found on entity '" + candidate.Name + "'."));
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(mapped.DataField)
                            || !DataModelReferenceLookup.ResolveSourceField(provider, dsTable, mapped.DataField).Found)
                        {
                            issues.Add(new ValidationIssue(fPath + ".DataField", "DataField '" + mapped.DataField + "' not found on '" + dsTable + "' or its extensions."));
                        }
                    }
                    else if (f is AxDataEntityViewUnmappedField unmapped)
                    {
                        if (unmapped.IsComputedField == NoYes.Yes)
                            issues.AddRange(_computedFields.CheckComputedColumn(provider, ComputedColumn(candidate.Name, candidate.Methods, unmapped, false)).Errors);
                        if (!string.IsNullOrWhiteSpace(unmapped.ExtendedDataType) && !DataModelReferenceLookup.EdtExists(provider, unmapped.ExtendedDataType))
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + unmapped.ExtendedDataType + "' not found."));
                        if (unmapped is AxDataEntityViewUnmappedFieldEnum ue
                            && !string.IsNullOrWhiteSpace(ue.EnumType)
                            && !DataModelReferenceLookup.EnumExists(provider, ue.EnumType))
                        {
                            issues.Add(new ValidationIssue(fPath + ".EnumType", "Enum '" + ue.EnumType + "' not found."));
                        }
                    }
                }
            }

            // Keys & PrimaryKey
            var keyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Keys != null)
            {
                foreach (var k in candidate.Keys)
                {
                    if (k == null) continue;
                    keyNames.Add(k.Name);
                    foreach (var kf in k.Fields ?? Enumerable.Empty<AxDataEntityViewKeyField>())
                    {
                        string df = kf?.DataField ?? kf?.Name;
                        if (!string.IsNullOrWhiteSpace(df) && !entityFieldNames.Contains(df) && !DataModelReferenceLookup.IsSystemField(df, out _))
                            issues.Add(new ValidationIssue("Keys[" + k.Name + "].Fields", "Key field '" + df + "' not found in entity '" + candidate.Name + "' Fields."));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate.PrimaryKey) && !keyNames.Contains(candidate.PrimaryKey))
                issues.Add(new ValidationIssue("PrimaryKey", "PrimaryKey '" + candidate.PrimaryKey + "' not found in entity Keys."));

            if (!string.IsNullOrWhiteSpace(candidate.PrimaryCompanyContext)
                && !entityFieldNames.Contains(candidate.PrimaryCompanyContext)
                && !string.Equals(candidate.PrimaryCompanyContext, "DataAreaId", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ValidationIssue("PrimaryCompanyContext", "PrimaryCompanyContext '" + candidate.PrimaryCompanyContext + "' not found in entity Fields."));
            }

            // Relations
            ValidateEntityRelationsCollection(candidate.Relations, candidate.Name, entityFieldNames, provider, issues);

            return issues;
        }

        protected override IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            AxDataEntityView candidate, IMetadataProvider provider, ElementWriteInput input, bool isCreate)
        {
            if (_staging.TryGetValue(candidate, out var plan) && plan.Table != null)
                return new[] { new OverlayEntry("AxTable", plan.Table.Name, plan.Table, input.TargetModel) };
            return null;
        }

        protected override void OnAfterCommit(AxDataEntityView committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (_staging.TryGetValue(committed, out var plan) && plan.Table != null)
            {
                _staging.Remove(committed);
                provider.Tables.Create(plan.Table, input.SaveInfo);
                _onCompanionElementCreated?.Invoke("AxTable", plan.Table.Name);
                reportLines.Add("Staging table '" + plan.Table.Name + "' created as Visual Studio's data entity wizard does: DefinitionGroup, ExecutionId, "
                    + "IsSelected, TransferStatus (field group ExtensionList) and the entity fields "
                    + string.Join(", ", plan.Table.Fields.Skip(4).Select(f => f.Name)) + "; index StagingIdx (primary index and replacement key), "
                    + "relation DataEntity to " + committed.Name + ", SaveDataPerCompany No."
                    + (plan.NotStaged.Count > 0 ? " Not staged (Int64/RecId reference or container): " + string.Join(", ", plan.NotStaged) + "." : ""));
            }

            foreach (string w in _joins.UnrelatedJoinWarnings(
                committed.ViewMetadata, provider, QueryMetadataBuilder.RequestedDataSourceNames(input.ParsedRequest)))
                reportLines.Add("WARNING: " + w);

            var fields = (committed.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).ToList();
            foreach (var computed in fields.OfType<AxDataEntityViewUnmappedField>().Where(u => u.IsComputedField == NoYes.Yes))
                foreach (string w in _computedFields.CheckComputedColumn(provider, ComputedColumn(committed.Name, committed.Methods, computed, false)).Warnings)
                    reportLines.Add("WARNING: " + w);
            foreach (string w in _computedFields.VirtualFieldWarnings(provider, committed.Name,
                fields.Where(_computedFields.IsVirtualField).Select(f => f.Name), committed.Methods, isExtension: false))
                reportLines.Add("WARNING: " + w);
        }

        protected override void EnrichReadResult(AxDataEntityView element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (element.ViewMetadata != null)
                _readOutput.AddReadArray(result, "dataSources", _readShapes.QueryDataSourcesForRead(element.ViewMetadata));
            _readOutput.AddReadArray(result, "entityFields", _readShapes.EntityFieldsForRead(element.Fields));
            _readOutput.AddReadArray(result, "keys", _readShapes.EntityKeysForRead(element.Keys));
            _readOutput.AddReadArray(result, "ranges", _readShapes.EntityRangesForRead(element.Ranges));
            _readOutput.AddReadArray(result, "relations", _readShapes.EntityRelationsForRead(element.Relations));
        }

        internal static void ValidateEntityRelationsCollection(
            IEnumerable<AxDataEntityViewRelation> relations,
            string ownerEntityName,
            HashSet<string> effectiveEntityFields,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (relations == null) return;
            foreach (var rel in relations)
            {
                if (rel == null) continue;
                string rPath = "Relations[" + rel.Name + "]";
                if (string.IsNullOrWhiteSpace(rel.RelatedDataEntity) || !provider.DataEntityViews.Exists(rel.RelatedDataEntity))
                {
                    issues.Add(new ValidationIssue(rPath + ".RelatedDataEntity", "RelatedDataEntity '" + rel.RelatedDataEntity + "' not found."));
                    continue;
                }

                var relatedFields = CollectEffectiveEntityFields(provider, rel.RelatedDataEntity);
                foreach (var c in (rel.Constraints ?? Enumerable.Empty<AxDataEntityViewRelationConstraint>()).OfType<AxDataEntityViewRelationConstraintField>())
                {
                    if (!string.IsNullOrWhiteSpace(c.Field)
                        && !effectiveEntityFields.Contains(c.Field)
                        && !DataModelReferenceLookup.IsSystemField(c.Field, out _))
                    {
                        issues.Add(new ValidationIssue(rPath + ".Constraints[" + c.Name + "].Field", "Field '" + c.Field + "' not found on entity '" + ownerEntityName + "'."));
                    }
                    if (!string.IsNullOrWhiteSpace(c.RelatedField)
                        && !relatedFields.Contains(c.RelatedField)
                        && !DataModelReferenceLookup.IsSystemField(c.RelatedField, out _))
                    {
                        issues.Add(new ValidationIssue(rPath + ".Constraints[" + c.Name + "].RelatedField", "RelatedField '" + c.RelatedField + "' not found on entity '" + rel.RelatedDataEntity + "'."));
                    }
                }
            }
        }

        internal static HashSet<string> CollectEffectiveEntityFields(IMetadataProvider provider, string entityName)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entity = provider?.DataEntityViews?.Read(entityName);
            if (entity?.Fields != null)
            {
                foreach (var f in entity.Fields)
                    if (f != null && !string.IsNullOrEmpty(f.Name)) set.Add(f.Name);
            }
            if (provider?.DataEntityViewExtensions != null)
            {
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), entityName))
                {
                    var ext = provider.DataEntityViewExtensions.Read(extKey);
                    if (ext?.Fields == null) continue;
                    foreach (var f in ext.Fields)
                        if (f != null && !string.IsNullOrEmpty(f.Name)) set.Add(f.Name);
                }
            }
            return set;
        }
    }
}
