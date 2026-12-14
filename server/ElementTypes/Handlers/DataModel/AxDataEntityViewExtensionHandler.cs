using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class DataEntityExtensionPatch
    {
        public List<DataEntityFieldPatchEntry> EntityFields { get; } = new List<DataEntityFieldPatchEntry>();
        public List<string> RemoveEntityFields { get; } = new List<string>();
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<DataEntityRelationPatchEntry> Relations { get; } = new List<DataEntityRelationPatchEntry>();
        public List<string> RemoveRelations { get; } = new List<string>();
        public List<TableFieldModificationPatchEntry> FieldModifications { get; } = new List<TableFieldModificationPatchEntry>();
        public List<string> RemoveFieldModifications { get; } = new List<string>();
        public Dictionary<string, string> PropertyModifications { get; set; }
        public bool SkipStagingTable { get; set; }
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxDataEntityViewExtension"/> supporting <c>entityFields</c>,
    /// <c>dataSources</c>, <c>relations</c>, <c>fieldModifications</c>, and <c>skipStagingTable</c>.
    /// </summary>
    public sealed class DataEntityExtensionPatcher : IncrementalPatcherBase<AxDataEntityViewExtension, DataEntityExtensionPatch>
    {
        private static readonly string[] CreateKeys =
            { "entityFields", "fields", "dataSources", "relations", "fieldModifications", "propertyModifications", "skipStagingTable" };

        private static readonly string[] UpdateKeys =
        {
            "entityFields", "fields", "removeEntityFields", "removeFields",
            "dataSources", "removeDataSources",
            "relations", "removeRelations",
            "fieldModifications", "removeFieldModifications",
            "propertyModifications", "skipStagingTable"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;

        public DataEntityExtensionPatcher(Func<IMetadataProvider> providerAccessor, IMetadataGraphMapper graphMapper)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override PatchPlan<DataEntityExtensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxDataEntityViewExtension current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new DataEntityExtensionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<DataEntityExtensionPatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            patch.SkipStagingTable = PatchJsonReader.ReadOptionalBool(rawRequest, "skipStagingTable", "$", errors) ?? false;

            ReadRemovals(rawRequest, "removeEntityFields", patch.RemoveEntityFields, errors);
            ReadRemovals(rawRequest, "removeFields", patch.RemoveEntityFields, errors);
            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeRelations", patch.RemoveRelations, errors);
            ReadRemovals(rawRequest, "removeFieldModifications", patch.RemoveFieldModifications, errors);

            DataEntityIncrementalPatcher.ParseEntityFields(rawRequest, "entityFields", patch.EntityFields, provider, errors);
            DataEntityIncrementalPatcher.ParseEntityFields(rawRequest, "fields", patch.EntityFields, provider, errors);
            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            foreach (var ds in patch.DataSources)
            {
                if (string.IsNullOrWhiteSpace(ds.ParentDataSource))
                    errors.Add(new ValidationIssue("dataSources[" + ds.Name + "].parentDataSource", "AxDataEntityViewExtension data source '" + ds.Name + "' requires 'parentDataSource' naming an existing data source on the entity."));
            }

            DataEntityIncrementalPatcher.ParseEntityRelations(rawRequest, "relations", patch.Relations, errors);

            var fmObjs = PatchJsonReader.ReadObjectArray(rawRequest, "fieldModifications", "fieldModifications", errors);
            if (fmObjs != null)
            {
                for (int i = 0; i < fmObjs.Count; i++)
                {
                    var d = fmObjs[i];
                    string fmPath = "fieldModifications[" + i + "]";
                    string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        errors.Add(new ValidationIssue(fmPath + ".name", "Field modification 'name' is required."));
                        continue;
                    }
                    var props = PatchJsonReader.ReadStringDictionary(d, "properties", fmPath, errors);
                    if (props == null || props.Count == 0)
                    {
                        errors.Add(new ValidationIssue(fmPath + ".properties", "Field modification 'properties' cannot be empty."));
                        continue;
                    }
                    patch.FieldModifications.Add(new TableFieldModificationPatchEntry { Name = name, Properties = props });
                }
            }

            patch.PropertyModifications = PatchJsonReader.ReadStringDictionary(rawRequest, "propertyModifications", "$", errors);

            return new PatchPlan<DataEntityExtensionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxDataEntityViewExtension target, DataEntityExtensionPatch patch)
        {
            var report = new List<string>();

            foreach (string rds in patch.RemoveDataSources)
            {
                var hit = target.DataSources.FirstOrDefault(d => string.Equals(d.Name, rds, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.DataSources.Remove(hit.Name))
                    report.Add("Data source removed: " + hit.Name);
            }

            foreach (var ds in patch.DataSources)
            {
                var prev = target.DataSources.FirstOrDefault(d => string.Equals(d.Name, ds.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.DataSources.Remove(prev.Name);
                var embedded = QueryMetadataBuilder.BuildEmbeddedDataSource(ds);
                target.DataSources.Add(new AxQueryExtensionEmbeddedDataSource
                {
                    DataSource = embedded,
                    Name = ds.Name,
                    Parent = ds.ParentDataSource
                });
                report.Add("Embedded data source added: " + ds.Name + " under " + ds.ParentDataSource);
            }

            foreach (string rf in patch.RemoveEntityFields)
            {
                var hit = target.Fields.FirstOrDefault(f => string.Equals(f.Name, rf, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Fields.Remove(hit.Name))
                    report.Add("Entity field removed: " + hit.Name);
            }

            foreach (var ef in patch.EntityFields)
            {
                var prev = target.Fields.FirstOrDefault(f => string.Equals(f.Name, ef.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Fields.Remove(prev.Name);
                target.Fields.Add(DataEntityIncrementalPatcher.InstantiateEntityField(ef, _graphMapper));
                report.Add((prev != null ? "Entity field updated: " : "Entity field added: ") + ef.Name);
            }

            foreach (string rr in patch.RemoveRelations)
            {
                var hit = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rr, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Relations.Remove(hit.Name))
                    report.Add("Entity relation removed: " + hit.Name);
            }

            foreach (var rel in patch.Relations)
            {
                var prev = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rel.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Relations.Remove(prev.Name);
                target.Relations.Add(DataEntityIncrementalPatcher.BuildEntityRelation(rel, _graphMapper));
                report.Add((prev != null ? "Entity relation replaced: " : "Entity relation added: ") + rel.Name);
            }

            foreach (string rfm in patch.RemoveFieldModifications)
            {
                var hit = target.FieldModifications.FirstOrDefault(m => string.Equals(m.Name, rfm, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.FieldModifications.Remove(hit.Name))
                    report.Add("Field modification removed: " + hit.Name);
            }

            foreach (var fm in patch.FieldModifications)
            {
                var mod = target.FieldModifications.FirstOrDefault(m => string.Equals(m.Name, fm.Name, StringComparison.OrdinalIgnoreCase));
                if (mod == null)
                {
                    mod = new AxExtensionModification { Name = fm.Name };
                    target.FieldModifications.Add(mod);
                }
                foreach (var kv in fm.Properties)
                {
                    var ep = mod.PropertyModifications.FirstOrDefault(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (ep != null) ep.Value = kv.Value;
                    else mod.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                }
                report.Add("Field modification applied: " + fm.Name);
            }

            if (patch.PropertyModifications != null)
            {
                foreach (var kv in patch.PropertyModifications)
                {
                    var ep = target.PropertyModifications.FirstOrDefault(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (ep != null) ep.Value = kv.Value;
                    else target.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                }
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
    /// Extension rule set for <see cref="AxDataEntityViewExtension"/> enforcing transitive
    /// <c>entity -&gt; view -&gt; table (+ extensions)</c> field resolution, cross-extension uniqueness,
    /// relation target/constraint validity, and <see cref="ExtensionModificationCatalog"/> modification rules.
    /// </summary>
    public sealed class DataEntityExtensionRuleSet : IExtensionRuleSet<AxDataEntityViewExtension, AxDataEntityView>
    {
        private readonly ExtensionModificationCatalog _catalog;
        private readonly IEntityFieldMappingRules _fieldMapping;
        private readonly IComputedFieldRules _computedFields;

        public DataEntityExtensionRuleSet(IEntityFieldMappingRules fieldMapping, IComputedFieldRules computedFields, ExtensionModificationCatalog catalog = null)
        {
            _fieldMapping = fieldMapping ?? throw new ArgumentNullException(nameof(fieldMapping));
            _computedFields = computedFields ?? throw new ArgumentNullException(nameof(computedFields));
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxDataEntityViewExtension";
        public string BaseObjectType => "AxDataEntityView";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxDataEntityViewExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxDataEntityViewExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxDataEntityViewExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxDataEntityViewExtension name must be '<BaseEntity>.<Suffix>' (e.g. 'CustCustomerV3Entity.MyExtension')."));
                return issues;
            }

            AxDataEntityView baseEntity = provider?.DataEntityViews?.Read(baseName);
            if (baseEntity == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxDataEntityView '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseEntity, provider);
        }

        /// <summary>Warnings for this extension's new or changed mapped fields that map a data-source field the entity already maps.</summary>
        public IReadOnlyList<string> DuplicateMappingWarnings(AxDataEntityViewExtension candidate, AxDataEntityViewExtension previous, IMetadataProvider provider)
        {
            if (candidate == null || provider == null || !DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
                return Array.Empty<string>();
            var baseEntity = provider.DataEntityViews.Read(baseName);
            if (baseEntity == null) return Array.Empty<string>();

            var others = new List<KeyValuePair<AxDataEntityViewMappedField, string>>();
            foreach (var f in (baseEntity.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewMappedField>())
                others.Add(new KeyValuePair<AxDataEntityViewMappedField, string>(f, "entity " + baseEntity.Name));
            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), baseName))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var other = provider.DataEntityViewExtensions.Read(extKey);
                foreach (var f in (other?.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewMappedField>())
                    others.Add(new KeyValuePair<AxDataEntityViewMappedField, string>(f, "extension " + extKey));
            }

            var newFields = new List<AxDataEntityViewMappedField>();
            foreach (var f in (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewMappedField>())
            {
                var before = previous?.Fields?.FirstOrDefault(p => string.Equals(p.Name, f.Name, StringComparison.OrdinalIgnoreCase)) as AxDataEntityViewMappedField;
                if (before != null && string.Equals(before.DataSource, f.DataSource, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(before.DataField, f.DataField, StringComparison.OrdinalIgnoreCase))
                    others.Add(new KeyValuePair<AxDataEntityViewMappedField, string>(f, null));
                else
                    newFields.Add(f);
            }
            return _fieldMapping.DuplicateMappingWarnings(newFields, others);
        }

        /// <summary>Advisory findings for this extension's computed columns (method parameters) and virtual fields (no postLoad sets them).</summary>
        public IReadOnlyList<string> ComputedAndVirtualFieldWarnings(AxDataEntityViewExtension candidate, IMetadataProvider provider)
        {
            if (candidate == null || provider == null || !DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
                return Array.Empty<string>();
            AxDataEntityView baseEntity;
            try { baseEntity = provider.DataEntityViews.Read(baseName); } catch { baseEntity = null; }
            if (baseEntity == null) return Array.Empty<string>();
            var fields = (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).ToList();
            var warnings = new List<string>();
            foreach (var computed in fields.OfType<AxDataEntityViewUnmappedField>().Where(u => u.IsComputedField == NoYes.Yes))
                warnings.AddRange(_computedFields.CheckComputedColumn(provider,
                    AxDataEntityViewHandler.ComputedColumn(baseEntity.Name, baseEntity.Methods, computed, isExtension: true)).Warnings);
            warnings.AddRange(_computedFields.VirtualFieldWarnings(provider, baseEntity.Name,
                fields.Where(_computedFields.IsVirtualField).Select(f => f.Name), null, isExtension: true));
            return warnings;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxDataEntityViewExtension candidate,
            AxDataEntityView baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(baseElement.ViewMetadata?.DataSources);
            var takenFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in baseElement.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
                if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "base entity '" + baseElement.Name + "'";

            var takenDs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string k in dsTables.Keys)
                takenDs[k] = "base entity '" + baseElement.Name + "'";

            var takenRelations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in baseElement.Relations ?? Enumerable.Empty<AxDataEntityViewRelation>())
                if (r != null && !string.IsNullOrEmpty(r.Name)) takenRelations[r.Name] = "base entity '" + baseElement.Name + "'";

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), baseElement.Name))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var other = provider.DataEntityViewExtensions.Read(extKey);
                if (other == null) continue;

                DataModelReferenceLookup.MergeExtensionDataSources(other.DataSources, dsTables);
                foreach (var eds in other.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
                    if (eds?.DataSource != null && !string.IsNullOrEmpty(eds.DataSource.Name))
                        takenDs[eds.DataSource.Name] = "extension '" + extKey + "'";

                foreach (var f in other.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
                    if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "extension '" + extKey + "'";

                foreach (var r in other.Relations ?? Enumerable.Empty<AxDataEntityViewRelation>())
                    if (r != null && !string.IsNullOrEmpty(r.Name)) takenRelations[r.Name] = "extension '" + extKey + "'";
            }

            // 1. Validate candidate DataSources
            foreach (var eds in candidate.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
            {
                if (eds?.DataSource == null) continue;
                string dsName = eds.DataSource.Name ?? eds.Name;
                if (takenDs.TryGetValue(dsName, out string owner))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "]", "DataSource '" + dsName + "' already exists on " + owner + "."));

                if (string.IsNullOrWhiteSpace(eds.Parent) || !dsTables.ContainsKey(eds.Parent))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Parent", "Parent data source '" + eds.Parent + "' not found on entity '" + baseElement.Name + "' or its extensions."));

                if (string.IsNullOrWhiteSpace(eds.DataSource.Table) || !DataModelReferenceLookup.QuerySourceExists(provider, eds.DataSource.Table))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Table", "Table '" + eds.DataSource.Table + "' not found."));
                else
                    DataModelReferenceLookup.MergeExtensionDataSources(new[] { eds }, dsTables);
            }

            // 2. Validate candidate Fields (transitive entity -> view -> table + extensions resolution)
            var effectiveEntityFields = new HashSet<string>(takenFields.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var f in candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Name)) continue;
                if (takenFields.TryGetValue(f.Name, out string owner))
                {
                    issues.Add(new ValidationIssue("Fields[" + f.Name + "]", "Field '" + f.Name + "' already exists on " + owner + "."));
                    continue;
                }
                effectiveEntityFields.Add(f.Name);

                if (f.Mandatory == AutoNoYes.Yes)
                {
                    issues.Add(new ValidationIssue(
                        "Fields[" + f.Name + "].Mandatory",
                        "Field '" + f.Name + "' is added by an extension and can't be Mandatory: imports and OData clients that already use entity '"
                        + baseElement.Name + "' don't send it and would start to fail (0 of 1,099 fields in standard entity extensions are mandatory). "
                        + "Leave 'mandatory' unset (or false) and give the field a default in code if it needs a value."));
                }
                if (f is AxDataEntityViewMappedField mapped)
                {
                    if (string.IsNullOrWhiteSpace(mapped.DataSource) || !dsTables.TryGetValue(mapped.DataSource, out string dsTable))
                    {
                        issues.Add(new ValidationIssue(
                            "Fields[" + f.Name + "].DataSource",
                            "DataSource '" + mapped.DataSource + "' is not on entity '" + baseElement.Name + "'. Available: "
                            + string.Join(", ", dsTables.Select(kv => kv.Key + " (" + kv.Value + ")")) + "."));
                        continue;
                    }

                    var resolved = DataModelReferenceLookup.ResolveSourceField(provider, dsTable, mapped.DataField);
                    if (!resolved.Found)
                    {
                        string kind = resolved.SourceKind ?? "table";
                        string extHint = kind == "entity" ? "AxDataEntityViewExtension" : kind == "view" ? "AxViewExtension" : "AxTableExtension";
                        issues.Add(new ValidationIssue(
                            "Fields[" + f.Name + "].DataField",
                            "Field '" + mapped.DataField + "' not found on " + kind + " '" + dsTable + "' (dataSource '" + mapped.DataSource
                            + "') or its extensions; add it via " + extHint + " first."));
                    }
                }
                else if (f is AxDataEntityViewUnmappedField unmapped)
                {
                    if (unmapped.IsComputedField == NoYes.Yes)
                        issues.AddRange(_computedFields.CheckComputedColumn(provider,
                            AxDataEntityViewHandler.ComputedColumn(baseElement.Name, baseElement.Methods, unmapped, isExtension: true)).Errors);
                    if (!string.IsNullOrWhiteSpace(unmapped.ExtendedDataType) && !DataModelReferenceLookup.EdtExists(provider, unmapped.ExtendedDataType))
                        issues.Add(new ValidationIssue("Fields[" + f.Name + "].ExtendedDataType", "EDT '" + unmapped.ExtendedDataType + "' not found."));
                    if (unmapped is AxDataEntityViewUnmappedFieldEnum ue
                        && !string.IsNullOrWhiteSpace(ue.EnumType)
                        && !DataModelReferenceLookup.EnumExists(provider, ue.EnumType))
                    {
                        issues.Add(new ValidationIssue("Fields[" + f.Name + "].EnumType", "Enum '" + ue.EnumType + "' not found."));
                    }
                }
            }

            // 3. Validate candidate Relations
            foreach (var r in candidate.Relations ?? Enumerable.Empty<AxDataEntityViewRelation>())
            {
                if (r != null && !string.IsNullOrEmpty(r.Name) && takenRelations.TryGetValue(r.Name, out string rOwner))
                    issues.Add(new ValidationIssue("Relations[" + r.Name + "]", "Relation '" + r.Name + "' already exists on " + rOwner + "."));
            }
            AxDataEntityViewHandler.ValidateEntityRelationsCollection(candidate.Relations, baseElement.Name, effectiveEntityFields, provider, issues);

            // 4. Validate PropertyModifications & FieldModifications
            var allowedRoot = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name)) continue;
                if (!allowedRoot.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by AxDataEntityViewExtension.",
                        allowedValues: allowedRoot.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }

            var allowedFieldMods = new HashSet<string>(_catalog.DataEntityFieldModifications, StringComparer.OrdinalIgnoreCase);
            var ownFieldSet = new HashSet<string>(
                (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).Where(f => f != null && !string.IsNullOrEmpty(f.Name)).Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (var fm in candidate.FieldModifications ?? Enumerable.Empty<AxExtensionModification>())
            {
                if (fm == null || string.IsNullOrWhiteSpace(fm.Name)) continue;
                if (ownFieldSet.Contains(fm.Name))
                {
                    issues.Add(new ValidationIssue("FieldModifications[" + fm.Name + "]", "Field '" + fm.Name + "' is defined by this extension; edit it directly in entityFields instead of fieldModifications."));
                    continue;
                }
                if (!takenFields.ContainsKey(fm.Name))
                {
                    issues.Add(new ValidationIssue("FieldModifications[" + fm.Name + "]", "Field '" + fm.Name + "' not found on entity '" + baseElement.Name + "' or its extensions."));
                    continue;
                }
                foreach (var pm in fm.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                {
                    if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedFieldMods.Contains(pm.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "FieldModifications[" + fm.Name + "]." + pm.Name,
                            "Field property '" + pm.Name + "' cannot be modified by AxDataEntityViewExtension.",
                            allowedValues: allowedFieldMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxDataEntityViewExtension"/> (<c>IMetadataProvider.DataEntityViewExtensions</c>),
    /// including automatic staging-table <see cref="AxTableExtension"/> synchronization unless <c>skipStagingTable == true</c>.
    /// </summary>
    public sealed class AxDataEntityViewExtensionHandler : ElementHandler<AxDataEntityViewExtension>
    {
        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly ISchemaValidator _schemaValidator;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IPlatformValidatorRunner _validatorRunner;
        private readonly DataEntityExtensionPatcher _patcher;
        private readonly DataEntityExtensionRuleSet _ruleSet;
        private readonly IElementTemplate<AxDataEntityViewExtension> _template;
        private readonly Action<string, string> _onCompanionElementCreated;
        private readonly IReadOutputWriter _readOutput;
        private readonly IDataModelReadShapes _readShapes;
        private readonly IDataEntityStagingTableBuilder _stagingBuilder;

        public AxDataEntityViewExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IEntityFieldMappingRules fieldMapping,
            IReadOutputWriter readOutput,
            IDataModelReadShapes readShapes,
            IComputedFieldRules computedFields,
            IDataEntityStagingTableBuilder stagingBuilder,
            ExtensionModificationCatalog extensionCatalog = null,
            DataEntityExtensionPatcher patcher = null,
            DataEntityExtensionRuleSet ruleSet = null,
            IElementTemplate<AxDataEntityViewExtension> template = null,
            Action<string, string> onCompanionElementCreated = null)
            : base(
                "AxDataEntityViewExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxDataEntityViewExtension>("AxDataEntityViewExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new DataEntityExtensionPatcher(providerAccessor, graphMapper),
                extensionRules: ruleSet ?? new DataEntityExtensionRuleSet(fieldMapping, computedFields, extensionCatalog))
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _validatorRunner = validatorRunner ?? throw new ArgumentNullException(nameof(validatorRunner));
            _patcher = patcher ?? new DataEntityExtensionPatcher(providerAccessor, graphMapper);
            _ruleSet = ruleSet ?? new DataEntityExtensionRuleSet(fieldMapping, computedFields, extensionCatalog);
            _template = template ?? VsTemplateDefaults.ForType<AxDataEntityViewExtension>("AxDataEntityViewExtension");
            _onCompanionElementCreated = onCompanionElementCreated;
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
            _readShapes = readShapes ?? throw new ArgumentNullException(nameof(readShapes));
            _stagingBuilder = stagingBuilder ?? throw new ArgumentNullException(nameof(stagingBuilder));
        }

        public override MetaModelResult Create(ElementWriteInput input) =>
            ExecuteAtomicWrite(input, isCreate: true);

        public override MetaModelResult Update(ElementWriteInput input) =>
            ExecuteAtomicWrite(input, isCreate: false);

        protected override void EnrichReadResult(AxDataEntityViewExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
            _readOutput.AddReadArray(result, "entityFields", _readShapes.EntityFieldsForRead(element.Fields));
            _readOutput.AddReadArray(result, "dataSources", (element.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
                .Where(d => d?.DataSource != null).Select(d => _readShapes.DataSourceForRead(d.DataSource, d.Parent)).ToList());
            _readOutput.AddReadArray(result, "relations", _readShapes.EntityRelationsForRead(element.Relations));
            _readOutput.AddReadArray(result, "fieldModifications", (element.FieldModifications ?? Enumerable.Empty<AxExtensionModification>())
                .Where(m => m != null).Select(m => new Dictionary<string, object>
                {
                    ["name"] = m.Name,
                    ["properties"] = DataModelReferenceLookup.ExtractPropertyModifications(m.PropertyModifications),
                }).ToList());
        }

        private MetaModelResult ExecuteAtomicWrite(ElementWriteInput input, bool isCreate)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            if (provider == null)
                return new MetaModelResult { Success = false, Message = "Metadata provider is not available." };
            if (input.SaveInfo == null)
                return new MetaModelResult { Success = false, Message = "ModelSaveInfo is required." };

            var subProvider = provider.DataEntityViewExtensions;
            AxDataEntityViewExtension existing = null;
            if (isCreate)
            {
                if (subProvider.Exists(input.ObjectName))
                    return new MetaModelResult { Success = false, Message = "AxDataEntityViewExtension '" + input.ObjectName + "' already exists. Nothing was saved." };
            }
            else
            {
                existing = subProvider.Read(input.ObjectName);
                if (existing == null)
                    return new MetaModelResult { Success = false, Message = "AxDataEntityViewExtension '" + input.ObjectName + "' not found." };
            }

            var schemaResult = !string.IsNullOrWhiteSpace(input.RawJson)
                ? _schemaValidator.ValidateRequest("AxDataEntityViewExtension", input.RawJson, isCreate)
                : _schemaValidator.ValidateRequestDictionary("AxDataEntityViewExtension", input.ParsedRequest, isCreate);
            if (!schemaResult.IsValid)
                return new MetaModelResult { Success = false, Message = schemaResult.FormatSummary() + " Nothing was saved." };

            AxDataEntityViewExtension candidate = isCreate
                ? _template.CreateNew(input.ObjectName, input.Properties)
                : ObjectCloner.MakeCopy(existing);

            var reportLines = new List<string>();
            try
            {
                if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson))
                {
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
                    if (serializer.DeserializeObject(input.TypedMetadataJson) is Dictionary<string, object> tmNode)
                    {
                        AutoInferMappedFieldDiscriminator(tmNode);
                        _graphMapper.ApplyGraph(candidate, tmNode);
                    }
                }

                if (input.ParsedRequest != null && input.ParsedRequest.Count > 0)
                {
                    var patchErrors = _patcher.ValidateAndApply(input.ParsedRequest, candidate, isCreate, out var patchReport);
                    if (patchErrors != null && patchErrors.Count > 0)
                        return new MetaModelResult { Success = false, Message = string.Join("; ", patchErrors.Select(e => e.Format())) + " Nothing was saved." };
                    if (patchReport != null) reportLines.AddRange(patchReport);
                }

                if (input.Properties != null && input.Properties.Count > 0)
                    _graphMapper.ApplyScalarProperties(candidate, input.Properties, isExtension: true);

                candidate.Name = input.ObjectName;
            }
            catch (Exception ex)
            {
                return new MetaModelResult { Success = false, Message = ex.Message + " Nothing was saved." };
            }

            var extIssues = _ruleSet.ValidateExtension(candidate, provider);
            if (extIssues.Count > 0)
                return new MetaModelResult { Success = false, Message = string.Join("; ", extIssues.Select(i => i.Format())) + " Nothing was saved." };
            foreach (string w in _ruleSet.DuplicateMappingWarnings(candidate, existing, provider))
                reportLines.Add("WARNING: " + w);
            foreach (string w in _ruleSet.ComputedAndVirtualFieldWarnings(candidate, provider))
                reportLines.Add("WARNING: " + w);

            // Prepare companion staging AxTableExtension in memory BEFORE running platform validators!
            bool skipStaging = PatchJsonReader.ReadOptionalBool(input.ParsedRequest, "skipStagingTable", "$", null) ?? false;
            var stagingPlan = PrepareStagingTableOverlay(candidate, existing, provider, input.TargetModel, skipStaging, _stagingBuilder);

            var overlays = stagingPlan.StagingCandidate != null
                ? new[] { new OverlayEntry("AxTableExtension", stagingPlan.StagingExtName, stagingPlan.StagingCandidate, input.TargetModel) }
                : null;

            var validation = _validatorRunner.ValidateCandidate(
                provider, "AxDataEntityViewExtension", input.ObjectName, candidate, existing, input.TargetModel, overlays);
            if (!validation.IsValid)
            {
                return new MetaModelResult
                {
                    Success = false,
                    Message = "Platform validation failed: " + string.Join("; ", validation.NewErrors.Select(d => d.Message)) + " Nothing was saved."
                };
            }

            // Persist candidate + companion staging table extension cleanly.
            if (isCreate)
                subProvider.Create(candidate, input.SaveInfo);
            else
                subProvider.Update(candidate, input.SaveInfo);

            if (stagingPlan.StagingCandidate != null && stagingPlan.StagingMutated)
            {
                if (stagingPlan.IsNewStagingExt)
                {
                    provider.TableExtensions.Create(stagingPlan.StagingCandidate, input.SaveInfo);
                    _onCompanionElementCreated?.Invoke("AxTableExtension", stagingPlan.StagingExtName);
                }
                else
                {
                    provider.TableExtensions.Update(stagingPlan.StagingCandidate, input.SaveInfo);
                }
            }

            var msg = new StringBuilder((isCreate ? "Created " : "Updated ") + "AxDataEntityViewExtension '" + input.ObjectName + "'.");
            foreach (string line in reportLines)
                msg.Append('\n').Append(line);
            if (!string.IsNullOrEmpty(stagingPlan.SummaryMessage))
                msg.Append('\n').Append(stagingPlan.SummaryMessage);

            return new MetaModelResult { Success = true, Message = msg.ToString() };
        }

        private sealed class StagingSyncPlan
        {
            public string StagingExtName;
            public AxTableExtension StagingCandidate;
            public bool IsNewStagingExt;
            public bool StagingMutated;
            public string SummaryMessage;
        }

        private static StagingSyncPlan PrepareStagingTableOverlay(
            AxDataEntityViewExtension candidate,
            AxDataEntityViewExtension previousOrNull,
            IMetadataProvider provider,
            ModelInfo targetModel,
            bool skipStaging,
            IDataEntityStagingTableBuilder stagingBuilder)
        {
            var plan = new StagingSyncPlan();
            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseEntityName, out string suffix))
                return plan;

            var baseEntity = provider.DataEntityViews.Read(baseEntityName);
            if (baseEntity == null) return plan;

            bool hasStagedFields = (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
                .Any(f => f is AxDataEntityViewMappedField || f is AxDataEntityViewUnmappedField);
            var removedNames = new List<string>();
            if (previousOrNull?.Fields != null)
            {
                var currentNames = new HashSet<string>(
                    (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).Select(f => f.Name),
                    StringComparer.OrdinalIgnoreCase);
                removedNames.AddRange(previousOrNull.Fields.Where(f => !currentNames.Contains(f.Name)).Select(f => f.Name));
            }

            if (!hasStagedFields && removedNames.Count == 0)
                return plan;

            if (skipStaging)
            {
                plan.SummaryMessage = "Staging table: skipped (skipStagingTable=true).";
                return plan;
            }

            string stagingTable = baseEntity.DataManagementStagingTable;
            if (baseEntity.DataManagementEnabled != NoYes.Yes || string.IsNullOrWhiteSpace(stagingTable))
            {
                plan.SummaryMessage = "Staging table: entity '" + baseEntity.Name + "' has no data management staging table; nothing to extend.";
                return plan;
            }

            if (!provider.Tables.Exists(stagingTable))
            {
                plan.SummaryMessage = "Staging table: '" + stagingTable + "' not found.";
                return plan;
            }

            string stagingExtName = stagingTable + "." + suffix;
            plan.StagingExtName = stagingExtName;
            var existingStagingExt = provider.TableExtensions.Read(stagingExtName);
            plan.IsNewStagingExt = existingStagingExt == null;
            var stagingExt = existingStagingExt != null
                ? ObjectCloner.MakeCopy(existingStagingExt)
                : new AxTableExtension { Name = stagingExtName };

            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(baseEntity.ViewMetadata?.DataSources);
            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), baseEntityName))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var other = provider.DataEntityViewExtensions.Read(extKey);
                if (other != null) DataModelReferenceLookup.MergeExtensionDataSources(other.DataSources, dsTables);
            }
            DataModelReferenceLookup.MergeExtensionDataSources(candidate.DataSources, dsTables);

            var existingStagingFields = DataModelReferenceLookup.GetEffectiveTableFields(provider, stagingTable, unsavedExtension: stagingExt)
                ?? new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);

            var added = new List<string>();
            var removed = new List<string>();

            foreach (string rm in removedNames)
            {
                var hit = stagingExt.Fields.FirstOrDefault(f => string.Equals(f.Name, rm, StringComparison.OrdinalIgnoreCase));
                if (hit != null && stagingExt.Fields.Remove(hit.Name))
                {
                    removed.Add(hit.Name);
                    plan.StagingMutated = true;
                }
            }

            foreach (var mapped in (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewMappedField>())
            {
                if (existingStagingFields.ContainsKey(mapped.Name))
                    continue;
                if (!dsTables.TryGetValue(mapped.DataSource, out string dsTable))
                    continue;
                var resolved = DataModelReferenceLookup.ResolveSourceField(provider, dsTable, mapped.DataField);
                if (resolved.UnderlyingTableField == null)
                    continue;

                var fieldCopy = ObjectCloner.MakeCopy(resolved.UnderlyingTableField);
                fieldCopy.Name = mapped.Name;
                fieldCopy.Mandatory = NoYes.No; // Staging fields are never Mandatory in D365FO.
                stagingExt.Fields.Add(fieldCopy);
                existingStagingFields[mapped.Name] = fieldCopy;
                added.Add(mapped.Name);
                plan.StagingMutated = true;
            }

            // Unmapped (computed and virtual) fields are staged too, as in standard staging tables.
            foreach (var unmapped in (candidate.Fields ?? Enumerable.Empty<AxDataEntityViewField>()).OfType<AxDataEntityViewUnmappedField>())
            {
                if (existingStagingFields.ContainsKey(unmapped.Name))
                    continue;
                var staged = stagingBuilder.UnmappedStagingField(unmapped);
                if (staged == null)
                    continue;
                stagingExt.Fields.Add(staged);
                existingStagingFields[unmapped.Name] = staged;
                added.Add(unmapped.Name);
                plan.StagingMutated = true;
            }

            if (plan.StagingMutated)
            {
                plan.StagingCandidate = stagingExt;
                var sb = new StringBuilder("Staging table '" + stagingTable + "': " + (plan.IsNewStagingExt ? "created " : "updated ") + "AxTableExtension '" + stagingExtName + "'");
                if (added.Count > 0) sb.Append("; fields added: ").Append(string.Join(", ", added));
                if (removed.Count > 0) sb.Append("; fields removed: ").Append(string.Join(", ", removed));
                sb.Append('.');
                plan.SummaryMessage = sb.ToString();
            }

            return plan;
        }

        private static void AutoInferMappedFieldDiscriminator(Dictionary<string, object> tmNode)
        {
            if (tmNode == null) return;
            if (!PatchJsonReader.TryGetRaw(tmNode, "Fields", out object rawFields) || !(rawFields is System.Collections.IEnumerable seq))
                return;

            foreach (object item in seq)
            {
                if (item is Dictionary<string, object> d
                    && PatchJsonReader.ReadString(d, "$type", "__type") == null
                    && PatchJsonReader.ReadString(d, "DataField", "dataField") != null)
                {
                    d["$type"] = nameof(AxDataEntityViewMappedField);
                }
            }
        }
    }
}
