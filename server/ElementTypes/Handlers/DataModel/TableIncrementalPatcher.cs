using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class TableFieldPatchEntry
    {
        public string Name { get; set; }
        public string BaseKind { get; set; }
        public bool ExplicitFieldType { get; set; }
        public string ExtendedDataType { get; set; }
        public string EnumType { get; set; }
        public string Label { get; set; }
        public string HelpText { get; set; }
        public Dictionary<string, string> Properties { get; set; }
    }

    public sealed class TableIndexPatchEntry
    {
        public string Name { get; set; }
        public bool AllowDuplicates { get; set; }
        public bool AlternateKey { get; set; }
        public List<string> Fields { get; set; } = new List<string>();
    }

    public sealed class TableFieldGroupPatchEntry
    {
        public string Name { get; set; }
        public string Label { get; set; }
        public bool? AutoPopulate { get; set; }
        public List<string> Fields { get; set; } = new List<string>();
    }

    public sealed class TableRelationConstraintPatchEntry
    {
        public string ConstraintKind { get; set; }
        public string Name { get; set; }
        public string Field { get; set; }
        public string RelatedField { get; set; }
        public int? Value { get; set; }
        public string ValueStr { get; set; }
    }

    public sealed class TableRelationPatchEntry
    {
        public string Name { get; set; }
        public string RelatedTable { get; set; }
        public Dictionary<string, string> Properties { get; set; }
        public List<TableRelationConstraintPatchEntry> Constraints { get; set; } = new List<TableRelationConstraintPatchEntry>();
    }

    public sealed class TableMappingPatchEntry
    {
        public string Name { get; set; }
        public string MappingTable { get; set; }
        public List<KeyValuePair<string, string>> Connections { get; set; } = new List<KeyValuePair<string, string>>();
    }

    public sealed class TableDeleteActionPatchEntry
    {
        public string Name { get; set; }
        public string Table { get; set; }
        public DeleteAction DeleteAction { get; set; } = DeleteAction.Restricted;
        public string Relation { get; set; }
    }

    public sealed class TableFieldModificationPatchEntry
    {
        public string Name { get; set; }
        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class TablePatch
    {
        public string BaseTableName { get; set; }
        public List<TableFieldPatchEntry> AddFields { get; } = new List<TableFieldPatchEntry>();
        public List<TableFieldPatchEntry> UpdateFields { get; } = new List<TableFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
        public List<TableIndexPatchEntry> Indexes { get; } = new List<TableIndexPatchEntry>();
        public List<string> RemoveIndexes { get; } = new List<string>();
        public List<TableFieldGroupPatchEntry> FieldGroups { get; } = new List<TableFieldGroupPatchEntry>();
        public List<string> RemoveFieldGroups { get; } = new List<string>();
        public List<TableRelationPatchEntry> Relations { get; } = new List<TableRelationPatchEntry>();
        public List<string> RemoveRelations { get; } = new List<string>();
        public List<TableMappingPatchEntry> Mappings { get; } = new List<TableMappingPatchEntry>();
        public List<string> RemoveMappings { get; } = new List<string>();
        public List<TableDeleteActionPatchEntry> DeleteActions { get; } = new List<TableDeleteActionPatchEntry>();
        public List<string> RemoveDeleteActions { get; } = new List<string>();
        public List<TableFieldModificationPatchEntry> FieldModifications { get; } = new List<TableFieldModificationPatchEntry>();
        public List<string> RemoveFieldModifications { get; } = new List<string>();
    }

    /// <summary>
    /// Shared SOLID incremental patcher for both <see cref="AxTable"/> and <see cref="AxTableExtension"/>.
    /// Enforces field base-type immutability, EDT base-type matching, <c>removed-fields.json</c> history,
    /// index/relation removal dependency checks, automatic field-group cleanup, mappings, and delete actions.
    /// </summary>
    public sealed class TableIncrementalPatcher
        : IIncrementalPatcher<AxTable, TablePatch>,
          IIncrementalPatcher<AxTableExtension, TablePatch>
    {
        private static readonly string[] TableCreateKeyList =
            { "fields", "indexes", "fieldGroups", "relations", "mappings", "deleteActions" };

        private static readonly string[] TableUpdateKeyList =
        {
            "fields", "updateFields", "removeFields",
            "indexes", "removeIndexes",
            "fieldGroups", "removeFieldGroups",
            "relations", "removeRelations",
            "mappings", "removeMappings",
            "deleteActions", "removeDeleteActions"
        };

        private static readonly string[] ExtensionCreateKeyList =
            { "fields", "indexes", "fieldGroups", "relations", "mappings", "fieldModifications" };

        private static readonly string[] ExtensionUpdateKeyList =
        {
            "fields", "updateFields", "removeFields",
            "indexes", "removeIndexes",
            "fieldGroups", "removeFieldGroups",
            "relations", "removeRelations",
            "mappings", "removeMappings",
            "fieldModifications", "removeFieldModifications"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IRemovedFieldsStore _removedFieldsStore;
        private readonly ExtensionModificationCatalog _extensionCatalog;
        private readonly bool _isExtension;

        public TableIncrementalPatcher(
            Func<IMetadataProvider> providerAccessor,
            IMetadataGraphMapper graphMapper,
            IRemovedFieldsStore removedFieldsStore = null,
            ExtensionModificationCatalog extensionCatalog = null,
            bool isExtension = false)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _removedFieldsStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();
            _extensionCatalog = extensionCatalog ?? new ExtensionModificationCatalog();
            _isExtension = isExtension;

            var cKeys = isExtension ? ExtensionCreateKeyList : TableCreateKeyList;
            var uKeys = isExtension ? ExtensionUpdateKeyList : TableUpdateKeyList;
            SupportedCreateKeys = new ReadOnlyCollection<string>(cKeys);
            SupportedUpdateKeys = new ReadOnlyCollection<string>(uKeys);
            SupportedKeys = new ReadOnlyCollection<string>(cKeys.Union(uKeys, StringComparer.OrdinalIgnoreCase).ToList());
        }

        public IReadOnlyCollection<string> SupportedCreateKeys { get; }
        public IReadOnlyCollection<string> SupportedUpdateKeys { get; }
        public IReadOnlyCollection<string> SupportedKeys { get; }

        public PatchPlan<TablePatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxTable current, bool isCreate) =>
            BindAndValidateCore(
                rawRequest,
                objectName: current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "",
                baseTableName: current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "",
                isExtension: false,
                isCreate: isCreate,
                ownFields: current?.Fields,
                ownIndexes: current?.Indexes,
                ownFieldGroups: current?.FieldGroups,
                ownRelations: current?.Relations,
                ownMappings: current?.Mappings,
                ownDeleteActions: current?.DeleteActions,
                ownFieldMods: null);

        public PatchPlan<TablePatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxTableExtension current, bool isCreate)
        {
            string extName = current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "";
            DataModelReferenceLookup.TrySplitExtensionName(extName, out string baseTable, out _);
            return BindAndValidateCore(
                rawRequest,
                objectName: extName,
                baseTableName: baseTable ?? extName,
                isExtension: true,
                isCreate: isCreate,
                ownFields: current?.Fields,
                ownIndexes: current?.Indexes,
                ownFieldGroups: current?.FieldGroups,
                ownRelations: current?.Relations,
                ownMappings: current?.Mappings,
                ownDeleteActions: null,
                ownFieldMods: current?.FieldModifications);
        }

        public IReadOnlyList<string> Apply(AxTable target, TablePatch patch) =>
            ApplyCore(
                target.Fields,
                target.Indexes,
                target.FieldGroups,
                target.Relations,
                target.Mappings,
                target.DeleteActions,
                ownFieldMods: null,
                patch: patch);

        public IReadOnlyList<string> Apply(AxTableExtension target, TablePatch patch) =>
            ApplyCore(
                target.Fields,
                target.Indexes,
                target.FieldGroups,
                target.Relations,
                target.Mappings,
                ownDeleteActions: null,
                ownFieldMods: target.FieldModifications,
                patch: patch);

        public IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            AxTable target,
            bool isCreate,
            out IReadOnlyList<string> reportLines)
        {
            var plan = BindAndValidate(rawRequest, target, isCreate);
            return ExecutePlan(plan, p => Apply(target, p), out reportLines);
        }

        public IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            AxTableExtension target,
            bool isCreate,
            out IReadOnlyList<string> reportLines)
        {
            var plan = BindAndValidate(rawRequest, target, isCreate);
            return ExecutePlan(plan, p => Apply(target, p), out reportLines);
        }

        private static IReadOnlyList<ValidationIssue> ExecutePlan(
            PatchPlan<TablePatch> plan,
            Func<TablePatch, IReadOnlyList<string>> applier,
            out IReadOnlyList<string> reportLines)
        {
            if (!plan.IsValid)
            {
                reportLines = Array.Empty<string>();
                return plan.Errors;
            }

            var applied = applier(plan.Patch) ?? Array.Empty<string>();
            if (plan.Warnings.Count == 0)
            {
                reportLines = applied;
            }
            else
            {
                var combined = new List<string>(plan.Warnings.Count + applied.Count);
                foreach (string w in plan.Warnings) combined.Add("WARNING: " + w);
                combined.AddRange(applied);
                reportLines = combined;
            }
            return Array.Empty<ValidationIssue>();
        }

        private PatchPlan<TablePatch> BindAndValidateCore(
            IReadOnlyDictionary<string, object> rawRequest,
            string objectName,
            string baseTableName,
            bool isExtension,
            bool isCreate,
            KeyedObjectCollection<AxTableField> ownFields,
            KeyedObjectCollection<AxTableIndex> ownIndexes,
            KeyedObjectCollection<AxTableFieldGroup> ownFieldGroups,
            KeyedObjectCollection<AxTableRelation> ownRelations,
            KeyedObjectCollection<AxTableMapping> ownMappings,
            KeyedObjectCollection<AxTableDeleteAction> ownDeleteActions,
            KeyedObjectCollection<AxExtensionModification> ownFieldMods)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new TablePatch { BaseTableName = baseTableName };

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<TablePatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            // 1. Parse removals first.
            ParseRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);
            ParseRemovals(rawRequest, "removeIndexes", patch.RemoveIndexes, errors);
            ParseRemovals(rawRequest, "removeFieldGroups", patch.RemoveFieldGroups, errors);
            ParseRemovals(rawRequest, "removeRelations", patch.RemoveRelations, errors);
            ParseRemovals(rawRequest, "removeMappings", patch.RemoveMappings, errors);
            if (!isExtension)
                ParseRemovals(rawRequest, "removeDeleteActions", patch.RemoveDeleteActions, errors);
            else
                ParseRemovals(rawRequest, "removeFieldModifications", patch.RemoveFieldModifications, errors);

            // 2. Parse fields & updateFields.
            ParseFieldList(rawRequest, "fields", patch.AddFields, provider, errors);
            if (!isCreate)
                ParseFieldList(rawRequest, "updateFields", patch.UpdateFields, provider, errors);

            // 3. Parse indexes, fieldGroups, relations, mappings, deleteActions / fieldModifications.
            ParseIndexes(rawRequest, patch.Indexes, errors);
            ParseFieldGroups(rawRequest, patch.FieldGroups, errors);
            ParseRelations(rawRequest, patch.Relations, errors);
            ParseMappings(rawRequest, patch.Mappings, errors);
            if (!isExtension)
                ParseDeleteActions(rawRequest, patch.DeleteActions, errors);
            else
                ParseFieldModifications(rawRequest, patch.FieldModifications, errors);

            if (errors.Count > 0)
                return new PatchPlan<TablePatch>(patch, errors, warnings);

            // 4. Validate ownership, base-type immutability, EDT matching, removed-fields.json, and removal dependencies!
            var ownFieldByName = (ownFields ?? Enumerable.Empty<AxTableField>())
                .Where(f => f != null && !string.IsNullOrEmpty(f.Name))
                .ToDictionary(f => f.Name, f => f, StringComparer.OrdinalIgnoreCase);

            var effectiveFields = DataModelReferenceLookup.GetEffectiveTableFields(
                    provider,
                    baseTableName,
                    unsavedTable: !isExtension ? null : null)
                ?? new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ownFieldByName)
                effectiveFields[kv.Key] = kv.Value;

            var removingFields = new HashSet<string>(patch.RemoveFields, StringComparer.OrdinalIgnoreCase);

            foreach (string rf in removingFields)
            {
                if (!ownFieldByName.ContainsKey(rf))
                {
                    errors.Add(new ValidationIssue(
                        "removeFields",
                        "Field '" + rf + "' " + (effectiveFields.ContainsKey(rf)
                            ? "is not defined by '" + objectName + "' (it belongs to the base table or another extension)."
                            : "does not exist on '" + objectName + "'.")));
                }
            }

            var seenAddedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < patch.AddFields.Count; i++)
            {
                var f = patch.AddFields[i];
                string fPath = "fields[" + i + "]";
                if (!seenAddedFields.Add(f.Name))
                {
                    errors.Add(new ValidationIssue(fPath + ".name", "Duplicate field name '" + f.Name + "' in request."));
                    continue;
                }

                if (effectiveFields.ContainsKey(f.Name) && !removingFields.Contains(f.Name))
                {
                    errors.Add(new ValidationIssue(
                        fPath + ".name",
                        "Field '" + f.Name + "' already exists on '" + baseTableName + "'"
                        + (ownFieldByName.ContainsKey(f.Name) ? "; modify it via 'updateFields'." : " (defined by the base table or another extension).")));
                    continue;
                }

                string prevType = removingFields.Contains(f.Name) && ownFieldByName.TryGetValue(f.Name, out var removedSameReq)
                    ? DataModelReferenceLookup.GetTableFieldBaseKind(removedSameReq)
                    : _removedFieldsStore.GetPreviousBaseType(baseTableName, f.Name);

                if (!string.IsNullOrEmpty(prevType) && !string.Equals(prevType, f.BaseKind, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(
                        fPath + ".fieldType",
                        "Field '" + baseTableName + "." + f.Name + "' previously existed as '" + prevType
                        + "'; re-adding it as '" + f.BaseKind + "' breaks database synchronization (SQL column cannot change base type). Choose a new field name."));
                }

                ValidateFieldReferencesAndProps(f, f.BaseKind, fPath, provider, errors);
            }

            for (int i = 0; i < patch.UpdateFields.Count; i++)
            {
                var u = patch.UpdateFields[i];
                string uPath = "updateFields[" + i + "]";
                if (!ownFieldByName.TryGetValue(u.Name, out var existingField))
                {
                    errors.Add(new ValidationIssue(
                        uPath + ".name",
                        effectiveFields.ContainsKey(u.Name)
                            ? "Field '" + u.Name + "' is not defined by '" + objectName + "' (base table or another extension)."
                            : "Field '" + u.Name + "' not found on '" + objectName + "'."));
                    continue;
                }

                if (removingFields.Contains(u.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Field '" + u.Name + "' cannot be both updated and removed."));
                    continue;
                }

                string currentKind = DataModelReferenceLookup.GetTableFieldBaseKind(existingField);
                if (u.ExplicitFieldType && !string.Equals(u.BaseKind, currentKind, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(
                        uPath + ".fieldType",
                        "Field '" + u.Name + "' base type cannot change ('" + currentKind + "' -> '" + u.BaseKind
                        + "'): database synchronization cannot convert the column. Add a new field with another name and remove this one."));
                    continue;
                }

                ValidateFieldReferencesAndProps(u, currentKind, uPath, provider, errors);
            }

            // Check index & relation dependencies for removed fields.
            if (!isCreate && removingFields.Count > 0)
            {
                var droppedIndexes = new HashSet<string>(
                    patch.RemoveIndexes.Concat(patch.Indexes.Select(ix => ix.Name)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var idx in ownIndexes ?? Enumerable.Empty<AxTableIndex>())
                {
                    if (idx == null || droppedIndexes.Contains(idx.Name)) continue;
                    foreach (var idxField in idx.Fields ?? Enumerable.Empty<AxTableIndexField>())
                    {
                        string df = idxField?.DataField ?? idxField?.Name;
                        if (!string.IsNullOrEmpty(df) && removingFields.Contains(df))
                        {
                            errors.Add(new ValidationIssue(
                                "removeFields",
                                "Field '" + df + "' is referenced by index '" + idx.Name + "'; remove the index (removeIndexes) or replace it (indexes) without '" + df + "'."));
                        }
                    }
                }

                var droppedRelations = new HashSet<string>(
                    patch.RemoveRelations.Concat(patch.Relations.Select(r => r.Name)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var rel in ownRelations ?? Enumerable.Empty<AxTableRelation>())
                {
                    if (rel == null || droppedRelations.Contains(rel.Name)) continue;
                    foreach (var c in (rel.Constraints ?? Enumerable.Empty<AxTableRelationConstraint>()).OfType<AxTableRelationConstraintField>())
                    {
                        if (!string.IsNullOrEmpty(c.Field) && removingFields.Contains(c.Field))
                        {
                            errors.Add(new ValidationIssue(
                                "removeFields",
                                "Field '" + c.Field + "' is referenced by relation '" + rel.Name + "'; remove the relation (removeRelations) or replace it (relations)."));
                        }
                    }
                }
            }

            if (!isCreate)
            {
                CheckOwnCollectionRemoval(ownIndexes, patch.RemoveIndexes, "removeIndexes", errors);
                CheckOwnCollectionRemoval(ownFieldGroups, patch.RemoveFieldGroups, "removeFieldGroups", errors);
                CheckOwnCollectionRemoval(ownRelations, patch.RemoveRelations, "removeRelations", errors);
                CheckOwnCollectionRemoval(ownMappings, patch.RemoveMappings, "removeMappings", errors);
                if (!isExtension)
                    CheckOwnCollectionRemoval(ownDeleteActions, patch.RemoveDeleteActions, "removeDeleteActions", errors);
                else
                    CheckOwnCollectionRemoval(ownFieldMods, patch.RemoveFieldModifications, "removeFieldModifications", errors);
            }

            if (isExtension && patch.FieldModifications.Count > 0)
            {
                var allowedFieldMods = new HashSet<string>(_extensionCatalog.TableFieldModifications, StringComparer.OrdinalIgnoreCase);
                var baseTableFields = provider != null ? DataModelReferenceLookup.GetEffectiveTableFields(provider, baseTableName) : null;
                for (int i = 0; i < patch.FieldModifications.Count; i++)
                {
                    var fm = patch.FieldModifications[i];
                    string fmPath = "fieldModifications[" + i + "]";
                    if (ownFieldByName.ContainsKey(fm.Name) || seenAddedFields.Contains(fm.Name))
                    {
                        errors.Add(new ValidationIssue(
                            fmPath + ".name",
                            "Field '" + fm.Name + "' is defined by this extension; modify it directly with 'updateFields' instead of 'fieldModifications'."));
                        continue;
                    }
                    if (baseTableFields != null && !baseTableFields.ContainsKey(fm.Name))
                    {
                        errors.Add(new ValidationIssue(fmPath + ".name", "Field '" + fm.Name + "' not found on base table '" + baseTableName + "' or its extensions."));
                        continue;
                    }
                    foreach (string propKey in fm.Properties.Keys)
                    {
                        if (!allowedFieldMods.Contains(propKey))
                        {
                            errors.Add(new ValidationIssue(
                                fmPath + ".properties." + propKey,
                                "Property '" + propKey + "' cannot be modified on a table field by AxTableExtension.",
                                allowedValues: allowedFieldMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                        }
                    }
                }
            }

            return new PatchPlan<TablePatch>(patch, errors, warnings);
        }

        private IReadOnlyList<string> ApplyCore(
            KeyedObjectCollection<AxTableField> fields,
            KeyedObjectCollection<AxTableIndex> indexes,
            KeyedObjectCollection<AxTableFieldGroup> fieldGroups,
            KeyedObjectCollection<AxTableRelation> relations,
            KeyedObjectCollection<AxTableMapping> mappings,
            KeyedObjectCollection<AxTableDeleteAction> ownDeleteActions,
            KeyedObjectCollection<AxExtensionModification> ownFieldMods,
            TablePatch patch)
        {
            var report = new List<string>();

            // 1. Removals first.
            foreach (string name in patch.RemoveRelations)
            {
                var existing = FindNamed(relations, name);
                if (existing != null && relations.Remove(existing.Name))
                    report.Add("Relation removed: " + existing.Name);
            }
            foreach (string name in patch.RemoveFieldGroups)
            {
                var existing = FindNamed(fieldGroups, name);
                if (existing != null && fieldGroups.Remove(existing.Name))
                    report.Add("Field group removed: " + existing.Name);
            }
            foreach (string name in patch.RemoveIndexes)
            {
                var existing = FindNamed(indexes, name);
                if (existing != null && indexes.Remove(existing.Name))
                    report.Add("Index removed: " + existing.Name);
            }
            foreach (string name in patch.RemoveMappings)
            {
                var existing = FindNamed(mappings, name);
                if (existing != null && mappings.Remove(existing.Name))
                    report.Add("Mapping removed: " + existing.Name);
            }
            if (ownDeleteActions != null)
            {
                foreach (string name in patch.RemoveDeleteActions)
                {
                    var existing = FindNamed(ownDeleteActions, name);
                    if (existing != null && ownDeleteActions.Remove(existing.Name))
                        report.Add("Delete action removed: " + existing.Name);
                }
            }
            if (ownFieldMods != null)
            {
                foreach (string name in patch.RemoveFieldModifications)
                {
                    var existing = FindNamed(ownFieldMods, name);
                    if (existing != null && ownFieldMods.Remove(existing.Name))
                        report.Add("Field modification removed: " + existing.Name);
                }
            }

            if (fields != null && patch.RemoveFields.Count > 0)
            {
                var toRemove = patch.RemoveFields.Select(n => FindNamed(fields, n)).Where(f => f != null).ToList();
                _removedFieldsStore.RememberRemovedFields(patch.BaseTableName, toRemove);
                foreach (var f in toRemove)
                {
                    fields.Remove(f.Name);
                    report.Add("Field removed: " + f.Name + " (" + DataModelReferenceLookup.GetTableFieldBaseKind(f) + ")");
                    if (fieldGroups != null)
                    {
                        foreach (var grp in fieldGroups)
                        {
                            var member = grp?.Fields?.FirstOrDefault(m =>
                                string.Equals(m.DataField ?? m.Name, f.Name, StringComparison.OrdinalIgnoreCase));
                            if (member != null && grp.Fields.Remove(member.Name))
                                report.Add("  removed from field group " + grp.Name);
                        }
                    }
                }
            }

            // 2. Updates to own fields.
            foreach (var u in patch.UpdateFields)
            {
                var field = FindNamed(fields, u.Name);
                if (field == null) continue;
                ApplyFieldValues(field, u);
                report.Add("Field updated: " + field.Name);
            }

            // 3. Additions (and named replacements for indexes/fieldGroups/relations/mappings/deleteActions).
            foreach (var f in patch.AddFields)
            {
                var axField = DataModelReferenceLookup.InstantiateTableField(f.BaseKind, f.Name);
                ApplyFieldValues(axField, f);
                fields.Add(axField);
                report.Add("Field added: " + axField.Name + " (" + f.BaseKind + ")");
            }

            foreach (var ix in patch.Indexes)
            {
                var prev = FindNamed(indexes, ix.Name);
                if (prev != null) indexes.Remove(prev.Name);
                var axIdx = new AxTableIndex
                {
                    Name = ix.Name,
                    AllowDuplicates = ix.AllowDuplicates ? NoYes.Yes : NoYes.No,
                    AlternateKey = ix.AlternateKey && !ix.AllowDuplicates ? NoYes.Yes : NoYes.No
                };
                foreach (string fn in ix.Fields)
                    axIdx.Fields.Add(new AxTableIndexField { Name = fn, DataField = fn });
                indexes.Add(axIdx);
                report.Add((prev != null ? "Index replaced: " : "Index added: ") + ix.Name);
            }

            foreach (var fg in patch.FieldGroups)
            {
                var prev = FindNamed(fieldGroups, fg.Name);
                if (prev != null) fieldGroups.Remove(prev.Name);
                var axFg = new AxTableFieldGroup { Name = fg.Name };
                if (!string.IsNullOrEmpty(fg.Label)) axFg.Label = fg.Label;
                if (fg.AutoPopulate.HasValue) axFg.AutoPopulate = fg.AutoPopulate.Value ? NoYes.Yes : NoYes.No;
                foreach (string fn in fg.Fields)
                    axFg.Fields.Add(new AxTableFieldGroupField { Name = fn, DataField = fn });
                fieldGroups.Add(axFg);
                report.Add((prev != null ? "Field group replaced: " : "Field group added: ") + fg.Name);
            }

            foreach (var rel in patch.Relations)
            {
                var prev = FindNamed(relations, rel.Name);
                if (prev != null) relations.Remove(prev.Name);
                var axRel = new AxTableRelation
                {
                    Name = rel.Name,
                    RelatedTable = rel.RelatedTable
                };
                if (rel.Properties != null && rel.Properties.Count > 0)
                    _graphMapper.ApplyScalarProperties(axRel, rel.Properties);

                foreach (var c in rel.Constraints)
                {
                    if ("Fixed".Equals(c.ConstraintKind, StringComparison.OrdinalIgnoreCase))
                    {
                        var fc = new AxTableRelationConstraintFixed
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
                        var rfc = new AxTableRelationConstraintRelatedFixed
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
                        axRel.Constraints.Add(new AxTableRelationConstraintField
                        {
                            Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.Field ?? "") + "_" + (c.RelatedField ?? ""),
                            Field = c.Field,
                            RelatedField = c.RelatedField
                        });
                    }
                }
                relations.Add(axRel);
                report.Add((prev != null ? "Relation replaced: " : "Relation added: ") + rel.Name);
            }

            if (mappings != null)
            {
                foreach (var mp in patch.Mappings)
                {
                    string keyName = !string.IsNullOrEmpty(mp.Name) ? mp.Name : mp.MappingTable;
                    var prev = FindNamed(mappings, keyName);
                    if (prev != null) mappings.Remove(prev.Name);
                    var axMap = new AxTableMapping
                    {
                        Name = keyName,
                        MappingTable = mp.MappingTable
                    };
                    foreach (var conn in mp.Connections)
                    {
                        axMap.Connections.Add(new AxTableMappingConnection
                        {
                            MapField = conn.Key,
                            MapFieldTo = conn.Value
                        });
                    }
                    mappings.Add(axMap);
                    report.Add((prev != null ? "Mapping replaced: " : "Mapping added: ") + keyName);
                }
            }

            if (ownDeleteActions != null)
            {
                foreach (var da in patch.DeleteActions)
                {
                    string keyName = !string.IsNullOrEmpty(da.Name) ? da.Name : da.Table;
                    var prev = FindNamed(ownDeleteActions, keyName);
                    if (prev != null) ownDeleteActions.Remove(prev.Name);
                    ownDeleteActions.Add(new AxTableDeleteAction
                    {
                        Name = keyName,
                        Table = da.Table,
                        DeleteAction = da.DeleteAction,
                        Relation = da.Relation
                    });
                    report.Add((prev != null ? "Delete action replaced: " : "Delete action added: ") + keyName);
                }
            }

            if (ownFieldMods != null)
            {
                foreach (var fm in patch.FieldModifications)
                {
                    var mod = FindNamed(ownFieldMods, fm.Name);
                    if (mod == null)
                    {
                        mod = new AxExtensionModification { Name = fm.Name };
                        ownFieldMods.Add(mod);
                    }
                    foreach (var kv in fm.Properties)
                    {
                        var existingProp = mod.PropertyModifications.FirstOrDefault(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                        if (existingProp != null)
                            existingProp.Value = kv.Value;
                        else
                            mod.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                    }
                    report.Add("Field modification applied: " + fm.Name);
                }
            }

            return report;
        }

        private void ApplyFieldValues(AxTableField target, TableFieldPatchEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.ExtendedDataType))
                target.GetType().GetProperty("ExtendedDataType")?.SetValue(target, entry.ExtendedDataType);
            if (target is AxTableFieldEnum ef && !string.IsNullOrEmpty(entry.EnumType))
                ef.EnumType = entry.EnumType;
            if (entry.Label != null)
                target.Label = entry.Label;
            if (entry.HelpText != null)
                target.HelpText = entry.HelpText;
            if (entry.Properties != null && entry.Properties.Count > 0)
                _graphMapper.ApplyScalarProperties(target, entry.Properties);
        }

        private void ValidateFieldReferencesAndProps(
            TableFieldPatchEntry entry,
            string effectiveKind,
            string path,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            if (!string.IsNullOrWhiteSpace(entry.ExtendedDataType) && provider != null)
            {
                string edtKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, entry.ExtendedDataType, out _);
                if (edtKind == null)
                {
                    errors.Add(new ValidationIssue(path + ".extendedDataType", "EDT '" + entry.ExtendedDataType + "' not found."));
                }
                else if (!string.Equals(edtKind, effectiveKind, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(
                        path + ".extendedDataType",
                        "EDT '" + entry.ExtendedDataType + "' has base type '" + edtKind + "', which does not match field base type '" + effectiveKind + "'."));
                }
            }

            if (!string.IsNullOrWhiteSpace(entry.EnumType))
            {
                if (!string.Equals(effectiveKind, "Enum", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(path + ".enumType", "enumType can only be set on Enum fields (field is '" + effectiveKind + "')."));
                }
                else if (provider != null && !DataModelReferenceLookup.EnumExists(provider, entry.EnumType))
                {
                    errors.Add(new ValidationIssue(path + ".enumType", "Enum '" + entry.EnumType + "' not found."));
                }
            }

            if (entry.Properties != null && entry.Properties.Count > 0)
            {
                var sample = DataModelReferenceLookup.InstantiateTableField(effectiveKind, entry.Name);
                foreach (var kv in entry.Properties)
                {
                    if (string.Equals(kv.Key, "Name", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new ValidationIssue(path + ".properties.Name", "Field Name cannot be changed via properties."));
                        continue;
                    }
                    var prop = sample.GetType().GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop == null || !prop.CanWrite)
                    {
                        errors.Add(new ValidationIssue(path + ".properties." + kv.Key, sample.GetType().Name + " has no writable property '" + kv.Key + "'."));
                        continue;
                    }
                    Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (!string.IsNullOrEmpty(kv.Value) && !MetadataGraphMapper.TryConvertScalarOrEnum(kv.Value, underlying, out _, out string convErr))
                    {
                        errors.Add(new ValidationIssue(path + ".properties." + kv.Key, convErr, underlying.Name));
                    }
                }
            }
        }

        private static void ParseRemovals(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<string> target,
            List<ValidationIssue> errors)
        {
            var items = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(items[i]))
                    errors.Add(new ValidationIssue(key + "[" + i + "]", "Item name cannot be empty."));
                else
                    target.Add(items[i].Trim());
            }
        }

        private static void ParseFieldList(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<TableFieldPatchEntry> target,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Field 'name' is required."));
                    continue;
                }

                string rawFieldType = PatchJsonReader.ReadString(d, "fieldType", "FieldType", "$type")?.Trim();
                string edt = PatchJsonReader.ReadString(d, "extendedDataType", "ExtendedDataType")?.Trim();
                string enumType = PatchJsonReader.ReadString(d, "enumType", "EnumType")?.Trim();
                bool explicitType = !string.IsNullOrWhiteSpace(rawFieldType);

                string resolvedKind;
                if (explicitType)
                {
                    resolvedKind = DataModelReferenceLookup.NormalizeFieldBaseKind(rawFieldType);
                    if (resolvedKind == null)
                    {
                        errors.Add(new ValidationIssue(
                            itemPath + ".fieldType",
                            "Unknown fieldType '" + rawFieldType + "'.",
                            allowedValues: new[] { "String", "Int", "Int64", "Real", "Enum", "Date", "UtcDateTime", "Time", "Guid", "Container" }));
                        continue;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(edt) && provider != null)
                {
                    resolvedKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, edt, out _) ?? "String";
                }
                else if (!string.IsNullOrWhiteSpace(enumType))
                {
                    resolvedKind = "Enum";
                }
                else
                {
                    resolvedKind = "String";
                }

                target.Add(new TableFieldPatchEntry
                {
                    Name = name,
                    BaseKind = resolvedKind,
                    ExplicitFieldType = explicitType,
                    ExtendedDataType = edt,
                    EnumType = enumType,
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    HelpText = PatchJsonReader.ReadString(d, "helpText", "HelpText"),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                });
            }
        }

        private static void ParseIndexes(
            IReadOnlyDictionary<string, object> req,
            List<TableIndexPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "indexes", "indexes", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "indexes[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Index 'name' is required."));
                    continue;
                }

                bool allowDup = PatchJsonReader.ReadOptionalBool(d, "allowDuplicates", itemPath, errors) ?? false;
                bool altKey = PatchJsonReader.ReadOptionalBool(d, "alternateKey", itemPath, errors) ?? false;
                var fields = ExtractFieldNamesList(d, "fields", itemPath + ".fields", errors);

                target.Add(new TableIndexPatchEntry
                {
                    Name = name,
                    AllowDuplicates = allowDup,
                    AlternateKey = altKey,
                    Fields = fields
                });
            }
        }

        private static void ParseFieldGroups(
            IReadOnlyDictionary<string, object> req,
            List<TableFieldGroupPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "fieldGroups", "fieldGroups", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "fieldGroups[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Field group 'name' is required."));
                    continue;
                }

                target.Add(new TableFieldGroupPatchEntry
                {
                    Name = name,
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    AutoPopulate = PatchJsonReader.ReadOptionalBool(d, "autoPopulate", itemPath, errors),
                    Fields = ExtractFieldNamesList(d, "fields", itemPath + ".fields", errors)
                });
            }
        }

        private static void ParseRelations(
            IReadOnlyDictionary<string, object> req,
            List<TableRelationPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "relations", "relations", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "relations[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Relation 'name' is required."));
                    continue;
                }

                var rel = new TableRelationPatchEntry
                {
                    Name = name,
                    RelatedTable = PatchJsonReader.ReadString(d, "relatedTable", "RelatedTable")?.Trim(),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                };

                var cObjs = PatchJsonReader.ReadObjectArray(d, "constraints", itemPath + ".constraints", errors);
                if (cObjs != null)
                {
                    for (int cIdx = 0; cIdx < cObjs.Count; cIdx++)
                    {
                        var cd = cObjs[cIdx];
                        string cPath = itemPath + ".constraints[" + cIdx + "]";
                        string cType = PatchJsonReader.ReadString(cd, "$type", "constraintType", "type") ?? "Field";
                        if (cType.StartsWith("AxTableRelationConstraint", StringComparison.OrdinalIgnoreCase))
                            cType = cType.Substring("AxTableRelationConstraint".Length);

                        rel.Constraints.Add(new TableRelationConstraintPatchEntry
                        {
                            ConstraintKind = cType,
                            Name = PatchJsonReader.ReadString(cd, "name", "Name"),
                            Field = PatchJsonReader.ReadString(cd, "field", "Field")?.Trim(),
                            RelatedField = PatchJsonReader.ReadString(cd, "relatedField", "RelatedField")?.Trim(),
                            Value = PatchJsonReader.ReadOptionalInt(cd, "value", cPath, errors),
                            ValueStr = PatchJsonReader.ReadString(cd, "valueStr", "ValueStr")
                        });
                    }
                }

                target.Add(rel);
            }
        }

        private static void ParseMappings(
            IReadOnlyDictionary<string, object> req,
            List<TableMappingPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "mappings", "mappings", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "mappings[" + i + "]";
                string mappingTable = PatchJsonReader.ReadString(d, "mappingTable", "MappingTable", "map", "name", "Name")?.Trim();
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? mappingTable;
                if (string.IsNullOrWhiteSpace(mappingTable))
                {
                    errors.Add(new ValidationIssue(itemPath + ".mappingTable", "Mapping 'mappingTable' is required."));
                    continue;
                }

                var entry = new TableMappingPatchEntry
                {
                    Name = name,
                    MappingTable = mappingTable
                };

                var cObjs = PatchJsonReader.ReadObjectArray(d, "connections", itemPath + ".connections", errors);
                if (cObjs != null)
                {
                    for (int cIdx = 0; cIdx < cObjs.Count; cIdx++)
                    {
                        var cd = cObjs[cIdx];
                        string mapField = PatchJsonReader.ReadString(cd, "mapField", "MapField")?.Trim();
                        string mapFieldTo = PatchJsonReader.ReadString(cd, "mapFieldTo", "MapFieldTo")?.Trim();
                        if (string.IsNullOrWhiteSpace(mapField) || string.IsNullOrWhiteSpace(mapFieldTo))
                        {
                            errors.Add(new ValidationIssue(itemPath + ".connections[" + cIdx + "]", "Both 'mapField' and 'mapFieldTo' are required."));
                            continue;
                        }
                        entry.Connections.Add(new KeyValuePair<string, string>(mapField, mapFieldTo));
                    }
                }
                target.Add(entry);
            }
        }

        private static void ParseDeleteActions(
            IReadOnlyDictionary<string, object> req,
            List<TableDeleteActionPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "deleteActions", "deleteActions", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "deleteActions[" + i + "]";
                string table = PatchJsonReader.ReadString(d, "table", "Table")?.Trim();
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? table;
                if (string.IsNullOrWhiteSpace(table))
                {
                    errors.Add(new ValidationIssue(itemPath + ".table", "Delete action 'table' is required."));
                    continue;
                }

                DeleteAction actionKind = DeleteAction.Restricted;
                string rawKind = PatchJsonReader.ReadString(d, "deleteAction", "DeleteAction", "action");
                if (!string.IsNullOrWhiteSpace(rawKind))
                {
                    if (!Enum.TryParse(rawKind.Trim(), ignoreCase: true, out actionKind) || !Enum.IsDefined(typeof(DeleteAction), actionKind))
                    {
                        errors.Add(new ValidationIssue(
                            itemPath + ".deleteAction",
                            "Invalid DeleteAction '" + rawKind + "'.",
                            allowedValues: Enum.GetNames(typeof(DeleteAction))));
                        continue;
                    }
                }

                target.Add(new TableDeleteActionPatchEntry
                {
                    Name = name,
                    Table = table,
                    DeleteAction = actionKind,
                    Relation = PatchJsonReader.ReadString(d, "relation", "Relation")?.Trim()
                });
            }
        }

        private static void ParseFieldModifications(
            IReadOnlyDictionary<string, object> req,
            List<TableFieldModificationPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "fieldModifications", "fieldModifications", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "fieldModifications[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Field modification 'name' is required."));
                    continue;
                }
                var props = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors);
                if (props == null || props.Count == 0)
                {
                    errors.Add(new ValidationIssue(itemPath + ".properties", "Field modification 'properties' cannot be empty."));
                    continue;
                }
                target.Add(new TableFieldModificationPatchEntry { Name = name, Properties = props });
            }
        }

        private static List<string> ExtractFieldNamesList(
            IReadOnlyDictionary<string, object> parent,
            string key,
            string path,
            List<ValidationIssue> errors)
        {
            var list = new List<string>();
            if (!PatchJsonReader.TryGetRaw(parent, key, out object raw) || raw == null)
                return list;

            if (raw is string || raw is System.Collections.IDictionary || !(raw is System.Collections.IEnumerable seq))
            {
                errors.Add(new ValidationIssue(path, "Expected JSON array of field names.", "array"));
                return list;
            }

            int idx = 0;
            foreach (object item in seq)
            {
                if (item is string s && !string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s.Trim());
                }
                else if (PatchJsonReader.AsDictionary(item) is IReadOnlyDictionary<string, object> obj)
                {
                    string fn = PatchJsonReader.ReadString(obj, "dataField", "DataField", "name", "Name")?.Trim();
                    if (!string.IsNullOrWhiteSpace(fn))
                        list.Add(fn);
                    else
                        errors.Add(new ValidationIssue(path + "[" + idx + "]", "Field entry requires 'dataField' or 'name'."));
                }
                else
                {
                    errors.Add(new ValidationIssue(path + "[" + idx + "]", "Expected non-empty field name string."));
                }
                idx++;
            }
            return list;
        }

        private static void CheckOwnCollectionRemoval<T>(
            IEnumerable<T> collection,
            List<string> toRemove,
            string paramName,
            List<ValidationIssue> errors) where T : class
        {
            if (toRemove == null || toRemove.Count == 0) return;
            foreach (string name in toRemove)
            {
                if (FindNamed(collection, name) == null)
                    errors.Add(new ValidationIssue(paramName, "'" + name + "' is not defined by this object."));
            }
        }

        private static T FindNamed<T>(IEnumerable<T> items, string name) where T : class =>
            items?.FirstOrDefault(x =>
                string.Equals(x?.GetType().GetProperty("Name")?.GetValue(x) as string, name, StringComparison.OrdinalIgnoreCase));
    }
}
