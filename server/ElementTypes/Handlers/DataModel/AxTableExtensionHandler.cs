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
    /// Extension rule set for <see cref="AxTableExtension"/> validating <c>&lt;BaseTable&gt;.&lt;Suffix&gt;</c> naming,
    /// base table existence, cross-extension duplicate names, allowed root &amp; field property modifications,
    /// and SQL column base-type immutability.
    /// </summary>
    public sealed class TableExtensionRuleSet : IExtensionRuleSet<AxTableExtension, AxTable>
    {
        private readonly ExtensionModificationCatalog _catalog;
        private readonly IRemovedFieldsStore _removedFieldsStore;

        public TableExtensionRuleSet(
            ExtensionModificationCatalog catalog = null,
            IRemovedFieldsStore removedFieldsStore = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
            _removedFieldsStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();
        }

        public string ExtensionObjectType => "AxTableExtension";
        public string BaseObjectType => "AxTable";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxTableExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxTableExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxTableExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxTableExtension name must be '<BaseTable>.<Suffix>' (e.g. 'CustTable.MyExtension')."));
                return issues;
            }

            AxTable baseTable = provider?.Tables?.Read(baseName);
            if (baseTable == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxTable '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseTable, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxTableExtension candidate, AxTable baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            string baseName = baseElement.Name;

            // Collect names already defined on the base table and OTHER extensions of the same base table.
            var takenFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var takenIndexes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var takenRelations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var takenFieldGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in baseElement.Fields ?? Enumerable.Empty<AxTableField>())
                if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "base table '" + baseName + "'";
            foreach (var ix in baseElement.Indexes ?? Enumerable.Empty<AxTableIndex>())
                if (ix != null && !string.IsNullOrEmpty(ix.Name)) takenIndexes[ix.Name] = "base table '" + baseName + "'";
            foreach (var r in baseElement.Relations ?? Enumerable.Empty<AxTableRelation>())
                if (r != null && !string.IsNullOrEmpty(r.Name)) takenRelations[r.Name] = "base table '" + baseName + "'";
            foreach (var fg in baseElement.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>())
                if (fg != null && !string.IsNullOrEmpty(fg.Name)) takenFieldGroups[fg.Name] = "base table '" + baseName + "'";

            AxTableExtension storedSelf = provider.TableExtensions.Read(candidate.Name);
            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), baseName))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var other = provider.TableExtensions.Read(extKey);
                if (other == null) continue;

                foreach (var f in other.Fields ?? Enumerable.Empty<AxTableField>())
                    if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "extension '" + extKey + "'";
                foreach (var ix in other.Indexes ?? Enumerable.Empty<AxTableIndex>())
                    if (ix != null && !string.IsNullOrEmpty(ix.Name)) takenIndexes[ix.Name] = "extension '" + extKey + "'";
                foreach (var r in other.Relations ?? Enumerable.Empty<AxTableRelation>())
                    if (r != null && !string.IsNullOrEmpty(r.Name)) takenRelations[r.Name] = "extension '" + extKey + "'";
                foreach (var fg in other.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>())
                    if (fg != null && !string.IsNullOrEmpty(fg.Name)) takenFieldGroups[fg.Name] = "extension '" + extKey + "'";
            }

            var storedOwnFieldKinds = (storedSelf?.Fields ?? Enumerable.Empty<AxTableField>())
                .Where(f => f != null && !string.IsNullOrEmpty(f.Name))
                .ToDictionary(f => f.Name, DataModelReferenceLookup.GetTableFieldBaseKind, StringComparer.OrdinalIgnoreCase);

            foreach (var f in candidate.Fields ?? Enumerable.Empty<AxTableField>())
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Name)) continue;
                if (takenFields.TryGetValue(f.Name, out string owner))
                {
                    issues.Add(new ValidationIssue("Fields[" + f.Name + "]", "Field '" + f.Name + "' already exists on " + owner + "."));
                    continue;
                }

                string candidateKind = DataModelReferenceLookup.GetTableFieldBaseKind(f);
                string prevKind = storedOwnFieldKinds.TryGetValue(f.Name, out string sk)
                    ? sk
                    : _removedFieldsStore.GetPreviousBaseType(baseName, f.Name);
                if (!string.IsNullOrEmpty(prevKind) && !string.Equals(prevKind, candidateKind, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(
                        "Fields[" + f.Name + "]",
                        "Field '" + baseName + "." + f.Name + "' cannot change base type ('" + prevKind + "' -> '" + candidateKind + "')."));
                }
            }

            foreach (var ix in candidate.Indexes ?? Enumerable.Empty<AxTableIndex>())
            {
                if (ix != null && !string.IsNullOrEmpty(ix.Name) && takenIndexes.TryGetValue(ix.Name, out string owner))
                    issues.Add(new ValidationIssue("Indexes[" + ix.Name + "]", "Index '" + ix.Name + "' already exists on " + owner + "."));
            }

            foreach (var r in candidate.Relations ?? Enumerable.Empty<AxTableRelation>())
            {
                if (r != null && !string.IsNullOrEmpty(r.Name) && takenRelations.TryGetValue(r.Name, out string owner))
                    issues.Add(new ValidationIssue("Relations[" + r.Name + "]", "Relation '" + r.Name + "' already exists on " + owner + "."));
            }

            foreach (var fg in candidate.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>())
            {
                if (fg != null && !string.IsNullOrEmpty(fg.Name) && takenFieldGroups.TryGetValue(fg.Name, out string owner))
                    issues.Add(new ValidationIssue("FieldGroups[" + fg.Name + "]", "Field group '" + fg.Name + "' already exists on " + owner + "."));
            }

            // Validate allowed root PropertyModifications (Learn "Modify table properties through extension").
            var allowedRoot = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name)) continue;
                if (!allowedRoot.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' of a table cannot be modified by a table extension (Microsoft allows only the listed properties; "
                        + "standard extensions change only CreatedBy/CreatedDateTime/ModifiedBy/ModifiedDateTime).",
                        allowedValues: allowedRoot.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    continue;
                }

                string value = mod.Value?.Trim();
                if (TrackingFieldOnBase(baseElement, mod.Name) && string.Equals(value, "No", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        mod.Name + " is Yes on '" + baseName + "'; an extension can set it to Yes but not back to No."));
                }
                else if ((string.Equals(mod.Name, "TitleField1", StringComparison.OrdinalIgnoreCase) || string.Equals(mod.Name, "TitleField2", StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrEmpty(value)
                    && !takenFields.ContainsKey(value)
                    && !(candidate.Fields ?? Enumerable.Empty<AxTableField>()).Any(f => string.Equals(f?.Name, value, StringComparison.OrdinalIgnoreCase))
                    && !DataModelReferenceLookup.IsSystemField(value, out _))
                {
                    issues.Add(new ValidationIssue("PropertyModifications[" + mod.Name + "]", "Field '" + value + "' not found on '" + baseName + "' or its extensions."));
                }
            }

            // Validate allowed FieldModifications.
            var allowedFieldMods = new HashSet<string>(_catalog.TableFieldModifications, StringComparer.OrdinalIgnoreCase);
            var ownFieldNames = new HashSet<string>(
                (candidate.Fields ?? Enumerable.Empty<AxTableField>()).Where(f => f != null && !string.IsNullOrEmpty(f.Name)).Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (var fMod in candidate.FieldModifications ?? Enumerable.Empty<AxExtensionModification>())
            {
                if (fMod == null || string.IsNullOrWhiteSpace(fMod.Name)) continue;
                if (ownFieldNames.Contains(fMod.Name))
                {
                    issues.Add(new ValidationIssue("FieldModifications[" + fMod.Name + "]", "An extension cannot modify its own field '" + fMod.Name + "' via FieldModifications; edit the field directly."));
                    continue;
                }
                if (!takenFields.ContainsKey(fMod.Name))
                {
                    issues.Add(new ValidationIssue("FieldModifications[" + fMod.Name + "]", "Field '" + fMod.Name + "' not found on base table '" + baseName + "' or its extensions."));
                    continue;
                }
                foreach (var pm in fMod.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                {
                    if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedFieldMods.Contains(pm.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "FieldModifications[" + fMod.Name + "]." + pm.Name,
                            "Field property '" + pm.Name + "' cannot be modified by AxTableExtension.",
                            allowedValues: allowedFieldMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            return issues;
        }

        private static bool TrackingFieldOnBase(AxTable baseTable, string property)
        {
            switch (property?.ToLowerInvariant())
            {
                case "createdby": return baseTable.CreatedBy == NoYes.Yes;
                case "createddatetime": return baseTable.CreatedDateTime == NoYes.Yes;
                case "modifiedby": return baseTable.ModifiedBy == NoYes.Yes;
                case "modifieddatetime": return baseTable.ModifiedDateTime == NoYes.Yes;
                default: return false;
            }
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxTableExtension"/> (<c>IMetadataProvider.TableExtensions</c>).
    /// </summary>
    public sealed class AxTableExtensionHandler : ElementHandler<AxTableExtension>
    {
        private readonly Func<IMetadataProvider> _localProviderRef;
        private readonly IRemovedFieldsStore _removedFieldsStore;

        public AxTableExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ITableMethodMembers tableMethods,
            IIndexFieldRules indexFields,
            ExtensionModificationCatalog extensionCatalog = null,
            IRemovedFieldsStore removedFieldsStore = null,
            TableIncrementalPatcher patcher = null,
            TableExtensionRuleSet ruleSet = null,
            IElementTemplate<AxTableExtension> template = null)
            : base(
                "AxTableExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxTableExtension>("AxTableExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new TableIncrementalPatcher(
                    providerAccessor,
                    graphMapper,
                    removedFieldsStore ?? new LocalAppDataRemovedFieldsStore(),
                    extensionCatalog,
                    isExtension: true),
                extensionRules: ruleSet ?? new TableExtensionRuleSet(extensionCatalog, removedFieldsStore))
        {
            _localProviderRef = providerAccessor;
            _tableMethods = tableMethods ?? throw new ArgumentNullException(nameof(tableMethods));
            _indexFields = indexFields ?? throw new ArgumentNullException(nameof(indexFields));
            _removedFieldsStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();
        }

        private readonly ITableMethodMembers _tableMethods;
        private readonly IIndexFieldRules _indexFields;

        public override MetaModelResult Update(ElementWriteInput input)
        {
            // If typedMetadata replaces Fields on update, remember any dropped fields in removed-fields.json before saving.
            var provider = input != null ? ResolveProviderSafe() : null;
            AxTableExtension before = provider?.TableExtensions?.Read(input?.ObjectName ?? "");

            var result = base.Update(input);
            if (result.Success && before?.Fields != null && DataModelReferenceLookup.TrySplitExtensionName(before.Name, out string baseTable, out _))
            {
                var after = provider?.TableExtensions?.Read(before.Name);
                if (after != null)
                {
                    var remaining = new HashSet<string>(
                        (after.Fields ?? Enumerable.Empty<AxTableField>()).Where(f => f != null && !string.IsNullOrEmpty(f.Name)).Select(f => f.Name),
                        StringComparer.OrdinalIgnoreCase);
                    var dropped = before.Fields.Where(f => f != null && !string.IsNullOrEmpty(f.Name) && !remaining.Contains(f.Name)).ToList();
                    if (dropped.Count > 0)
                        _removedFieldsStore.RememberRemovedFields(baseTable, dropped);
                }
            }
            return result;
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxTableExtension candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseTable, out _))
                return issues;

            var effectiveFields = DataModelReferenceLookup.GetEffectiveTableFields(provider, baseTable, unsavedExtension: candidate)
                ?? new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);
            // Field group members already stored were accepted before; display/edit methods of the table are valid members.
            AxTableExtension storedExtension = isCreate ? null : provider.TableExtensions.Read(candidate.Name);
            var storedMembers = new HashSet<string>(
                (storedExtension?.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>()).Where(g => g?.Fields != null)
                    .SelectMany(g => g.Fields.Where(f => f != null).Select(f => g.Name + "/" + (f.DataField ?? f.Name)))
                .Concat((storedExtension?.FieldGroupExtensions ?? Enumerable.Empty<AxTableFieldGroupExtension>()).Where(g => g?.Fields != null)
                    .SelectMany(g => g.Fields.Where(f => f != null).Select(f => g.Name + "/" + (f.DataField ?? f.Name)))),
                StringComparer.OrdinalIgnoreCase);
            bool IsValidMember(string group, string member) =>
                effectiveFields.ContainsKey(member) || DataModelReferenceLookup.IsSystemField(member, out _)
                || storedMembers.Contains(group + "/" + member) || _tableMethods.IsTableMethod(provider, baseTable, member);

            foreach (var field in candidate.Fields ?? Enumerable.Empty<AxTableField>())
            {
                if (field == null) continue;
                string fPath = "Fields[" + field.Name + "]";
                string fieldKind = DataModelReferenceLookup.GetTableFieldBaseKind(field);
                string edt = field.GetType().GetProperty("ExtendedDataType")?.GetValue(field) as string;
                if (!string.IsNullOrWhiteSpace(edt))
                {
                    string edtKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, edt, out _);
                    if (edtKind == null)
                        issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + edt + "' not found."));
                    else if (!string.Equals(edtKind, fieldKind, StringComparison.OrdinalIgnoreCase))
                        issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + edt + "' (" + edtKind + ") does not match field base type '" + fieldKind + "'."));
                }

                if (field is AxTableFieldEnum efEdt && string.IsNullOrWhiteSpace(efEdt.EnumType) && !string.IsNullOrWhiteSpace(efEdt.ExtendedDataType))
                    efEdt.EnumType = TableIncrementalPatcher.ResolveEdtEnumType(provider, efEdt.ExtendedDataType);

                if (field is AxTableFieldEnum ef && !string.IsNullOrWhiteSpace(ef.EnumType) && !DataModelReferenceLookup.EnumExists(provider, ef.EnumType))
                    issues.Add(new ValidationIssue(fPath + ".EnumType", "Enum '" + ef.EnumType + "' not found."));
            }

            foreach (var idx in candidate.Indexes ?? Enumerable.Empty<AxTableIndex>())
            {
                if (idx?.Fields == null) continue;
                foreach (var ixf in idx.Fields)
                {
                    string df = ixf?.DataField ?? ixf?.Name;
                    if (!string.IsNullOrWhiteSpace(df) && !effectiveFields.ContainsKey(df) && !DataModelReferenceLookup.IsSystemField(df, out _))
                        issues.Add(new ValidationIssue("Indexes[" + idx.Name + "].Fields", "Index field '" + df + "' not found on '" + baseTable + "' or its extensions."));
                }
            }
            issues.AddRange(_indexFields.Check(candidate.Indexes, effectiveFields, storedExtension?.Indexes,
                storedExtension == null ? null : DataModelReferenceLookup.GetEffectiveTableFields(provider, baseTable, unsavedExtension: storedExtension)));

            foreach (var fg in candidate.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>())
            {
                if (fg?.Fields == null) continue;
                foreach (var fgf in fg.Fields)
                {
                    string df = fgf?.DataField ?? fgf?.Name;
                    if (!string.IsNullOrWhiteSpace(df) && !IsValidMember(fg.Name, df))
                        issues.Add(new ValidationIssue("FieldGroups[" + fg.Name + "].Fields", "Field group member '" + df + "' is neither a field of '" + baseTable + "' or its extensions nor a display/edit method of the table."));
                }
            }

            foreach (var fge in candidate.FieldGroupExtensions ?? Enumerable.Empty<AxTableFieldGroupExtension>())
            {
                if (fge?.Fields == null) continue;
                foreach (var fgf in fge.Fields)
                {
                    string df = fgf?.DataField ?? fgf?.Name;
                    if (!string.IsNullOrWhiteSpace(df) && !IsValidMember(fge.Name, df))
                        issues.Add(new ValidationIssue("FieldGroupExtensions[" + fge.Name + "].Fields", "Field group member '" + df + "' is neither a field of '" + baseTable + "' or its extensions nor a display/edit method of the table."));
                }
            }

            AxTableHandler.ValidateTableRelationsCollection(candidate.Relations, baseTable, provider, issues, unsavedExtension: candidate);
            AxTableHandler.ValidateTableMappingsCollection(candidate.Mappings, baseTable, effectiveFields, provider, issues);

            return issues;
        }

        protected override void EnrichReadResult(AxTableExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
            result.Fields = DataModelReferenceLookup.ExtractTableFields(element.Fields);
            result.Indexes = DataModelReferenceLookup.ExtractTableIndexes(element.Indexes);
            result.FieldGroups = DataModelReferenceLookup.ExtractTableFieldGroups(element.FieldGroups);
            result.Relations = DataModelReferenceLookup.ExtractTableRelations(element.Relations);
        }

        private IMetadataProvider ResolveProviderSafe() => _localProviderRef?.Invoke();
    }
}
