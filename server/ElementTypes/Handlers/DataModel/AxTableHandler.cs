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
    /// <summary>
    /// First-class SOLID handler for <see cref="AxTable"/> (<c>IMetadataProvider.Tables</c>).
    /// </summary>
    public sealed class AxTableHandler : ElementHandler<AxTable>
    {
        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IRemovedFieldsStore _removedFieldsStore;

        public AxTableHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ITableMethodMembers tableMethods,
            IIndexFieldRules indexFields,
            IRemovedFieldsStore removedFieldsStore = null,
            TableIncrementalPatcher patcher = null,
            IElementTemplate<AxTable> template = null)
            : base(
                "AxTable",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxTable>("AxTable"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new TableIncrementalPatcher(
                    providerAccessor,
                    graphMapper,
                    removedFieldsStore ?? new LocalAppDataRemovedFieldsStore(),
                    isExtension: false))
        {
            _providerAccessor = providerAccessor;
            _tableMethods = tableMethods ?? throw new ArgumentNullException(nameof(tableMethods));
            _indexFields = indexFields ?? throw new ArgumentNullException(nameof(indexFields));
            _removedFieldsStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();
        }

        private readonly ITableMethodMembers _tableMethods;
        private readonly IIndexFieldRules _indexFields;

        private readonly System.Threading.AsyncLocal<ElementWriteInput> _activeInput = new System.Threading.AsyncLocal<ElementWriteInput>();
        private readonly System.Threading.AsyncLocal<AxTable> _existingBeforeUpdate = new System.Threading.AsyncLocal<AxTable>();

        public override MetaModelResult Create(ElementWriteInput input)
        {
            _activeInput.Value = input;
            _existingBeforeUpdate.Value = null;
            try { return base.Create(input); }
            finally { _activeInput.Value = null; }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            var provider = _providerAccessor?.Invoke();
            AxTable before = provider?.Tables?.Read(input?.ObjectName ?? "");
            _activeInput.Value = input;
            _existingBeforeUpdate.Value = before;
            MetaModelResult result;
            try { result = base.Update(input); }
            finally
            {
                _activeInput.Value = null;
                _existingBeforeUpdate.Value = null;
            }

            if (result.Success && before?.Fields != null)
            {
                var after = provider?.Tables?.Read(before.Name);
                if (after != null)
                {
                    var remaining = new HashSet<string>(
                        (after.Fields ?? Enumerable.Empty<AxTableField>()).Where(f => f != null && !string.IsNullOrEmpty(f.Name)).Select(f => f.Name),
                        StringComparer.OrdinalIgnoreCase);
                    var dropped = before.Fields.Where(f => f != null && !string.IsNullOrEmpty(f.Name) && !remaining.Contains(f.Name)).ToList();
                    if (dropped.Count > 0)
                        _removedFieldsStore.RememberRemovedFields(before.Name, dropped);
                }
            }

            return result;
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxTable candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            // Staging, TempDB, and InMemory tables forbid AllowRowVersionChangeTracking=Yes; clear VS regular-table template default unless explicitly requested.
            if (candidate.TableGroup == TableGroup.Staging || candidate.TableType != TableType.Regular)
            {
                var active = _activeInput.Value;
                bool explicitRowVer = (active?.Properties != null && active.Properties.Keys.Any(k => string.Equals(k, "AllowRowVersionChangeTracking", StringComparison.OrdinalIgnoreCase)))
                    || (!string.IsNullOrWhiteSpace(active?.TypedMetadataJson) && active.TypedMetadataJson.IndexOf("AllowRowVersionChangeTracking", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!explicitRowVer)
                    candidate.AllowRowVersionChangeTracking = NoYes.No;
            }

            if (!string.IsNullOrWhiteSpace(candidate.Extends))
            {
                if (string.Equals(candidate.Extends, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    issues.Add(new ValidationIssue("Extends", "Table '" + candidate.Name + "' cannot extend itself."));
                else if (!provider.Tables.Exists(candidate.Extends))
                    issues.Add(new ValidationIssue("Extends", "Base table '" + candidate.Extends + "' not found."));
            }

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.FormRef) && !DataModelReferenceLookup.DisplayOrAnyMenuItemExists(provider, candidate.FormRef))
                issues.Add(new ValidationIssue("FormRef", "Menu item '" + candidate.FormRef + "' not found for FormRef."));

            if (!string.IsNullOrWhiteSpace(candidate.ListPageRef) && !DataModelReferenceLookup.DisplayOrAnyMenuItemExists(provider, candidate.ListPageRef))
                issues.Add(new ValidationIssue("ListPageRef", "Menu item '" + candidate.ListPageRef + "' not found for ListPageRef."));

            if (!string.IsNullOrWhiteSpace(candidate.PreviewPartRef)
                && !DataModelReferenceLookup.DisplayOrAnyMenuItemExists(provider, candidate.PreviewPartRef)
                && !provider.InfoParts.Exists(candidate.PreviewPartRef)
                && !provider.FormParts.Exists(candidate.PreviewPartRef))
            {
                issues.Add(new ValidationIssue("PreviewPartRef", "Menu item or part '" + candidate.PreviewPartRef + "' not found for PreviewPartRef."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.ReportRef) && !DataModelReferenceLookup.DisplayOrAnyMenuItemExists(provider, candidate.ReportRef))
                issues.Add(new ValidationIssue("ReportRef", "Menu item '" + candidate.ReportRef + "' not found for ReportRef."));

            var effectiveFields = DataModelReferenceLookup.GetEffectiveTableFields(provider, candidate.Name, unsavedTable: candidate)
                ?? new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);

            // 1. Fields: Base-type immutability, ExtendedDataType, EnumType & ConfigurationKey
            AxTable storedSelf = !isCreate ? (_existingBeforeUpdate.Value ?? provider?.Tables?.Read(candidate.Name)) : null;
            var storedOwnFieldKinds = (storedSelf?.Fields ?? Enumerable.Empty<AxTableField>())
                .Where(f => f != null && !string.IsNullOrEmpty(f.Name))
                .ToDictionary(f => f.Name, DataModelReferenceLookup.GetTableFieldBaseKind, StringComparer.OrdinalIgnoreCase);

            if (candidate.Fields != null)
            {
                for (int i = 0; i < candidate.Fields.Count; i++)
                {
                    var field = candidate.Fields[i];
                    if (field == null) continue;
                    string fPath = "Fields[" + field.Name + "]";
                    string fieldKind = DataModelReferenceLookup.GetTableFieldBaseKind(field);

                    if (!string.IsNullOrEmpty(field.Name))
                    {
                        if (storedOwnFieldKinds.TryGetValue(field.Name, out string existingKind)
                            && !string.Equals(existingKind, fieldKind, StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(new ValidationIssue(
                                fPath,
                                "Field '" + candidate.Name + "." + field.Name + "' base type cannot change ('" + existingKind + "' -> '" + fieldKind
                                + "'): database synchronization cannot convert the column. Add a new field with another name and remove this one."));
                        }
                        else
                        {
                            string prevRemovedKind = _removedFieldsStore?.GetPreviousBaseType(candidate.Name, field.Name);
                            if (!string.IsNullOrEmpty(prevRemovedKind)
                                && !string.Equals(prevRemovedKind, fieldKind, StringComparison.OrdinalIgnoreCase))
                            {
                                issues.Add(new ValidationIssue(
                                    fPath,
                                    "Field '" + candidate.Name + "." + field.Name + "' previously existed as '" + prevRemovedKind
                                    + "'; re-adding it as '" + fieldKind + "' breaks database synchronization (SQL column cannot change base type). Choose a new field name."));
                            }
                        }
                    }

                    string edt = field.GetType().GetProperty("ExtendedDataType")?.GetValue(field) as string;
                    if (!string.IsNullOrWhiteSpace(edt))
                    {
                        string edtKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, edt, out _);
                        if (edtKind == null)
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + edt + "' not found."));
                        else if (!string.Equals(edtKind, fieldKind, StringComparison.OrdinalIgnoreCase))
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + edt + "' (" + edtKind + ") does not match field base type '" + fieldKind + "'."));
                    }

                    if (field is AxTableFieldEnum edtEnumField && string.IsNullOrWhiteSpace(edtEnumField.EnumType) && !string.IsNullOrWhiteSpace(edtEnumField.ExtendedDataType))
                        edtEnumField.EnumType = TableIncrementalPatcher.ResolveEdtEnumType(provider, edtEnumField.ExtendedDataType);

                    if (field is AxTableFieldEnum enumField && !string.IsNullOrWhiteSpace(enumField.EnumType)
                        && !DataModelReferenceLookup.EnumExists(provider, enumField.EnumType))
                    {
                        issues.Add(new ValidationIssue(fPath + ".EnumType", "Enum '" + enumField.EnumType + "' not found."));
                    }

                    if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, field.ConfigurationKey))
                        issues.Add(new ValidationIssue(fPath + ".ConfigurationKey", "ConfigurationKey '" + field.ConfigurationKey + "' not found."));
                }
            }

            // 2. TitleField1 & TitleField2
            if (!string.IsNullOrWhiteSpace(candidate.TitleField1)
                && !effectiveFields.ContainsKey(candidate.TitleField1)
                && !DataModelReferenceLookup.IsSystemField(candidate.TitleField1, out _))
            {
                issues.Add(new ValidationIssue("TitleField1", "Field '" + candidate.TitleField1 + "' not found on table '" + candidate.Name + "'."));
            }
            if (!string.IsNullOrWhiteSpace(candidate.TitleField2)
                && !effectiveFields.ContainsKey(candidate.TitleField2)
                && !DataModelReferenceLookup.IsSystemField(candidate.TitleField2, out _))
            {
                issues.Add(new ValidationIssue("TitleField2", "Field '" + candidate.TitleField2 + "' not found on table '" + candidate.Name + "'."));
            }

            // 3. Indexes & Index-referencing properties
            var knownIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.CreateRecIdIndex == NoYes.Yes)
                knownIndexes.Add("SurrogateKey");
            if (candidate.Indexes != null)
            {
                foreach (var idx in candidate.Indexes)
                {
                    if (idx == null) continue;
                    knownIndexes.Add(idx.Name);
                    if (idx.AlternateKey == NoYes.Yes && idx.AllowDuplicates == NoYes.Yes)
                        issues.Add(new ValidationIssue("Indexes[" + idx.Name + "]", "Index '" + idx.Name + "' cannot be an alternate key and allow duplicates: an alternate key is unique."));
                    foreach (var ixField in idx.Fields ?? Enumerable.Empty<AxTableIndexField>())
                    {
                        string df = ixField?.DataField ?? ixField?.Name;
                        if (!string.IsNullOrWhiteSpace(df)
                            && !effectiveFields.ContainsKey(df)
                            && !DataModelReferenceLookup.IsSystemField(df, out _))
                        {
                            issues.Add(new ValidationIssue("Indexes[" + idx.Name + "].Fields", "Index field '" + df + "' not found on table '" + candidate.Name + "'."));
                        }
                    }
                }
            }
            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), candidate.Name))
            {
                var ext = provider.TableExtensions.Read(extKey);
                if (ext?.Indexes != null)
                    foreach (var ix in ext.Indexes)
                        if (ix != null && !string.IsNullOrEmpty(ix.Name)) knownIndexes.Add(ix.Name);
            }

            CheckIndexReference(candidate.PrimaryIndex, "PrimaryIndex", knownIndexes, candidate.Name, issues);
            CheckIndexReference(candidate.ClusteredIndex, "ClusteredIndex", knownIndexes, candidate.Name, issues);
            CheckIndexReference(candidate.ReplacementKey, "ReplacementKey", knownIndexes, candidate.Name, issues);
            issues.AddRange(_indexFields.Check(candidate.Indexes, effectiveFields, storedSelf?.Indexes,
                storedSelf == null ? null : DataModelReferenceLookup.GetEffectiveTableFields(provider, storedSelf.Name, unsavedTable: storedSelf)));

            // 4. FieldGroups: members are fields or display/edit methods of the table. Members already stored in the group
            // were accepted before and are not re-checked, so an unrelated update (e.g. a new index) is never blocked by them.
            if (candidate.FieldGroups != null)
            {
                var storedMembers = new HashSet<string>(
                    (storedSelf?.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>())
                        .Where(g => g?.Fields != null)
                        .SelectMany(g => g.Fields.Where(f => f != null).Select(f => g.Name + "/" + (f.DataField ?? f.Name))),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var fg in candidate.FieldGroups)
                {
                    if (fg?.Fields == null) continue;
                    foreach (var fgField in fg.Fields)
                    {
                        string df = fgField?.DataField ?? fgField?.Name;
                        if (!string.IsNullOrWhiteSpace(df)
                            && !effectiveFields.ContainsKey(df)
                            && !DataModelReferenceLookup.IsSystemField(df, out _)
                            && !storedMembers.Contains(fg.Name + "/" + df)
                            && !_tableMethods.IsTableMethod(provider, candidate.Name, df, candidate))
                        {
                            issues.Add(new ValidationIssue("FieldGroups[" + fg.Name + "].Fields", "Field group member '" + df + "' is neither a field nor a display/edit method of table '" + candidate.Name + "'."));
                        }
                    }
                }
            }

            // 5. Relations & Constraints (across base + TableExtensions)
            ValidateTableRelationsCollection(candidate.Relations, candidate.Name, provider, issues, unsavedTable: candidate);

            // 6. Mappings (table -> AxMap)
            ValidateTableMappingsCollection(candidate.Mappings, candidate.Name, effectiveFields, provider, issues);

            // 7. DeleteActions
            if (candidate.DeleteActions != null)
            {
                foreach (var da in candidate.DeleteActions)
                {
                    if (da == null) continue;
                    string daPath = "DeleteActions[" + da.Name + "]";
                    if (string.IsNullOrWhiteSpace(da.Table) || !provider.Tables.Exists(da.Table))
                        issues.Add(new ValidationIssue(daPath + ".Table", "Related table '" + da.Table + "' not found."));
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxTable element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Fields = DataModelReferenceLookup.ExtractTableFields(element.Fields);
            result.Indexes = DataModelReferenceLookup.ExtractTableIndexes(element.Indexes);
            result.FieldGroups = DataModelReferenceLookup.ExtractTableFieldGroups(element.FieldGroups);
            result.Relations = DataModelReferenceLookup.ExtractTableRelations(element.Relations);
        }

        internal static void ValidateTableRelationsCollection(
            IEnumerable<AxTableRelation> relations,
            string ownerTableName,
            IMetadataProvider provider,
            List<ValidationIssue> issues,
            AxTable unsavedTable = null,
            AxTableExtension unsavedExtension = null)
        {
            if (relations == null) return;
            foreach (var rel in relations)
            {
                if (rel == null) continue;
                string rPath = "Relations[" + rel.Name + "]";
                if (string.IsNullOrWhiteSpace(rel.RelatedTable))
                {
                    issues.Add(new ValidationIssue(rPath + ".RelatedTable", "Relation '" + rel.Name + "' requires RelatedTable."));
                    continue;
                }
                if (!DataModelReferenceLookup.TableLikeExists(provider, rel.RelatedTable))
                {
                    issues.Add(new ValidationIssue(rPath + ".RelatedTable", "RelatedTable '" + rel.RelatedTable + "' not found."));
                    continue;
                }

                if (rel.Constraints == null) continue;
                foreach (var constraint in rel.Constraints)
                {
                    if (constraint is AxTableRelationConstraintField cf)
                    {
                        if (string.IsNullOrWhiteSpace(cf.Field)
                            || !DataModelReferenceLookup.TableOrViewHasField(provider, ownerTableName, cf.Field, out _, unsavedTable, unsavedExtension))
                        {
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + cf.Name + "].Field", "Constraint field '" + cf.Field + "' not found on '" + ownerTableName + "' or its extensions."));
                        }

                        AxTable sameUnsaved = string.Equals(rel.RelatedTable, ownerTableName, StringComparison.OrdinalIgnoreCase) ? unsavedTable : null;
                        AxTableExtension sameExt = string.Equals(rel.RelatedTable, ownerTableName, StringComparison.OrdinalIgnoreCase) ? unsavedExtension : null;
                        if (string.IsNullOrWhiteSpace(cf.RelatedField)
                            || !DataModelReferenceLookup.TableOrViewHasField(provider, rel.RelatedTable, cf.RelatedField, out _, sameUnsaved, sameExt))
                        {
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + cf.Name + "].RelatedField", "Related field '" + cf.RelatedField + "' not found on '" + rel.RelatedTable + "' or its extensions."));
                        }
                    }
                    else if (constraint is AxTableRelationConstraintFixed cFixed)
                    {
                        if (string.IsNullOrWhiteSpace(cFixed.Field)
                            || !DataModelReferenceLookup.TableOrViewHasField(provider, ownerTableName, cFixed.Field, out _, unsavedTable, unsavedExtension))
                        {
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + cFixed.Name + "].Field", "Fixed constraint field '" + cFixed.Field + "' not found on '" + ownerTableName + "' or its extensions."));
                        }
                    }
                    else if (constraint is AxTableRelationConstraintRelatedFixed cRelFixed)
                    {
                        if (string.IsNullOrWhiteSpace(cRelFixed.RelatedField)
                            || !DataModelReferenceLookup.TableOrViewHasField(provider, rel.RelatedTable, cRelFixed.RelatedField, out _))
                        {
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + cRelFixed.Name + "].RelatedField", "RelatedFixed constraint field '" + cRelFixed.RelatedField + "' not found on '" + rel.RelatedTable + "' or its extensions."));
                        }
                    }
                }
            }
        }

        internal static void ValidateTableMappingsCollection(
            IEnumerable<AxTableMapping> mappings,
            string ownerTableName,
            Dictionary<string, AxTableField> effectiveTableFields,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (mappings == null) return;
            foreach (var mp in mappings)
            {
                if (mp == null) continue;
                string mPath = "Mappings[" + mp.Name + "]";
                if (string.IsNullOrWhiteSpace(mp.MappingTable) || !provider.Maps.Exists(mp.MappingTable))
                {
                    issues.Add(new ValidationIssue(mPath + ".MappingTable", "AxMap '" + mp.MappingTable + "' not found."));
                    continue;
                }

                var mapObj = provider.Maps.Read(mp.MappingTable);
                var mapFields = (mapObj?.Fields ?? Enumerable.Empty<AxMapBaseField>())
                    .Where(f => f != null && !string.IsNullOrEmpty(f.Name))
                    .ToDictionary(f => f.Name, f => f, StringComparer.OrdinalIgnoreCase);

                if (mp.Connections == null) continue;
                foreach (var conn in mp.Connections)
                {
                    if (conn == null) continue;
                    if (string.IsNullOrWhiteSpace(conn.MapField) || !mapFields.TryGetValue(conn.MapField, out var mf))
                    {
                        issues.Add(new ValidationIssue(mPath + ".Connections", "MapField '" + conn.MapField + "' not found on AxMap '" + mp.MappingTable + "'."));
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(conn.MapFieldTo))
                        continue;

                    string tableFieldKind = null;
                    if (effectiveTableFields != null && effectiveTableFields.TryGetValue(conn.MapFieldTo, out var tf))
                        tableFieldKind = DataModelReferenceLookup.GetTableFieldBaseKind(tf);
                    else if (!DataModelReferenceLookup.IsSystemField(conn.MapFieldTo, out tableFieldKind))
                    {
                        issues.Add(new ValidationIssue(mPath + ".Connections", "MapFieldTo '" + conn.MapFieldTo + "' not found on '" + ownerTableName + "' or its extensions."));
                        continue;
                    }

                    string mapFieldKind = DataModelReferenceLookup.GetMapFieldBaseKind(mf);
                    if (!string.IsNullOrEmpty(mapFieldKind) && !string.IsNullOrEmpty(tableFieldKind)
                        && !string.Equals(mapFieldKind, tableFieldKind, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new ValidationIssue(
                            mPath + ".Connections",
                            "MapField '" + conn.MapField + "' (" + mapFieldKind + ") is incompatible with '" + ownerTableName + "." + conn.MapFieldTo + "' (" + tableFieldKind + ")."));
                    }
                }
            }
        }

        private static void CheckIndexReference(
            string indexName,
            string propName,
            HashSet<string> knownIndexes,
            string tableName,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(indexName)) return;
            if (!knownIndexes.Contains(indexName.Trim()))
                issues.Add(new ValidationIssue(propName, "Index '" + indexName + "' not found on table '" + tableName + "'. " + propName
                    + " must name an index defined in the table's Indexes. To use RecId, leave " + propName
                    + " empty (the database uses the RecId index by default); otherwise create a unique index and name it here."));
        }
    }
}
