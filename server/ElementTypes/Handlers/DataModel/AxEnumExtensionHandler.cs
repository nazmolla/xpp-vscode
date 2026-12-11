using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// Incremental patcher for <see cref="AxEnumExtension"/> supporting <c>enumValues</c>, <c>updateEnumValues</c>, and <c>removeEnumValues</c>.
    /// </summary>
    public sealed class EnumExtensionPatcher : IncrementalPatcherBase<AxEnumExtension, EnumPatch>
    {
        private static readonly string[] CreateKeys = { "enumValues" };
        private static readonly string[] UpdateKeys = { "enumValues", "updateEnumValues", "removeEnumValues" };

        public EnumExtensionPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<EnumPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxEnumExtension current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new EnumPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<EnumPatch>(patch, errors, warnings);

            EnumIncrementalPatcher.ParseEnumValueEntries(rawRequest, "enumValues", patch.AddValues, errors);
            if (!isCreate)
            {
                EnumIncrementalPatcher.ParseEnumValueEntries(rawRequest, "updateEnumValues", patch.UpdateValues, errors);
                var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeEnumValues", "removeEnumValues", errors);
                if (removals != null)
                {
                    foreach (string rm in removals)
                    {
                        if (string.IsNullOrWhiteSpace(rm))
                            errors.Add(new ValidationIssue("removeEnumValues", "Enum value name cannot be empty."));
                        else
                            patch.RemoveValues.Add(rm.Trim());
                    }
                }
            }

            if (errors.Count > 0)
                return new PatchPlan<EnumPatch>(patch, errors, warnings);

            var ownByName = (current?.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                .Where(v => v != null && !string.IsNullOrEmpty(v.Name))
                .ToDictionary(v => v.Name, v => v, StringComparer.OrdinalIgnoreCase);

            var removingSet = new HashSet<string>(patch.RemoveValues, StringComparer.OrdinalIgnoreCase);
            foreach (string rm in removingSet)
            {
                if (!ownByName.ContainsKey(rm))
                    errors.Add(new ValidationIssue("removeEnumValues", "Enum value '" + rm + "' is not defined by '" + (current?.Name ?? "AxEnumExtension") + "'."));
            }

            var seenAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < patch.AddValues.Count; i++)
            {
                var add = patch.AddValues[i];
                if (!seenAdd.Add(add.Name))
                    errors.Add(new ValidationIssue("enumValues[" + i + "].name", "Duplicate enum value '" + add.Name + "' in request."));
                else if (ownByName.ContainsKey(add.Name) && !removingSet.Contains(add.Name))
                    errors.Add(new ValidationIssue("enumValues[" + i + "].name", "Enum value '" + add.Name + "' already exists in this extension; use 'updateEnumValues'."));
            }

            for (int i = 0; i < patch.UpdateValues.Count; i++)
            {
                var upd = patch.UpdateValues[i];
                if (!ownByName.ContainsKey(upd.Name))
                    errors.Add(new ValidationIssue("updateEnumValues[" + i + "].name", "Enum value '" + upd.Name + "' is not defined by this extension."));
            }

            if (patch.AddValues.Concat(patch.UpdateValues).Any(v => v.Value.HasValue))
                warnings.Add("Integer values of enum extension values are not stored: Microsoft assigns them during database synchronization "
                    + "(\"Add values to enums through extension\"), so code must not depend on them. The given 'value's were ignored.");

            return new PatchPlan<EnumPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxEnumExtension target, EnumPatch patch)
        {
            var report = new List<string>();
            var col = target.EnumValues;

            foreach (string rm in patch.RemoveValues)
            {
                var existing = col.FirstOrDefault(v => string.Equals(v.Name, rm, StringComparison.OrdinalIgnoreCase));
                if (existing != null && col.Remove(existing.Name))
                    report.Add("Enum value removed: " + existing.Name);
            }

            foreach (var upd in patch.UpdateValues)
            {
                var existing = col.FirstOrDefault(v => string.Equals(v.Name, upd.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null) continue;
                if (upd.Label != null) existing.Label = upd.Label;
                if (upd.ConfigurationKey != null) existing.ConfigurationKey = upd.ConfigurationKey;
                if (upd.CountryRegionCodes != null) existing.CountryRegionCodes = upd.CountryRegionCodes;
                report.Add("Enum value updated: " + existing.Name);
            }

            foreach (var add in patch.AddValues)
            {
                var ev = new AxEnumValue { Name = add.Name, Value = 0 };
                if (!string.IsNullOrEmpty(add.Label)) ev.Label = add.Label;
                if (!string.IsNullOrEmpty(add.ConfigurationKey)) ev.ConfigurationKey = add.ConfigurationKey;
                if (!string.IsNullOrEmpty(add.CountryRegionCodes)) ev.CountryRegionCodes = add.CountryRegionCodes;
                col.Add(ev);
                report.Add("Enum value added: " + ev.Name);
            }

            return report;
        }
    }

    /// <summary>
    /// Extension rule set for <see cref="AxEnumExtension"/> enforcing:
    /// - <c>&lt;BaseEnum&gt;.&lt;Suffix&gt;</c> naming &amp; base enum existence
    /// - <c>baseEnum.IsExtensible == true</c> (hard pre-save error when the base enum is not extensible!)
    /// - No duplicate enum value names across <c>baseEnum</c> and all <c>EnumExtensions</c>
    /// - <see cref="ExtensionModificationCatalog"/> allowed root property modifications
    /// </summary>
    public sealed class EnumExtensionRuleSet : IExtensionRuleSet<AxEnumExtension, AxEnum>
    {
        private readonly ExtensionModificationCatalog _catalog;

        public EnumExtensionRuleSet(ExtensionModificationCatalog catalog = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxEnumExtension";
        public string BaseObjectType => "AxEnum";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxEnumExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxEnumExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxEnumExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxEnumExtension name must be '<BaseEnum>.<Suffix>' (e.g. 'SalesStatus.MyExtension')."));
                return issues;
            }

            AxEnum baseEnum = DataModelReferenceLookup.ReadEnum(provider, baseName);
            if (baseEnum == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxEnum '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseEnum, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxEnumExtension candidate, AxEnum baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null)
                return issues;

            if (!baseElement.IsExtensible)
            {
                issues.Add(new ValidationIssue(
                    "IsExtensible",
                    "Base AxEnum '" + baseElement.Name + "' has IsExtensible=false and cannot be extended via AxEnumExtension."));
                return issues;
            }

            var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in baseElement.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                if (v != null && !string.IsNullOrEmpty(v.Name)) taken[v.Name] = "base enum '" + baseElement.Name + "'";

            if (provider?.EnumExtensions != null)
            {
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.EnumExtensions.GetPrimaryKeys(), baseElement.Name))
                {
                    if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var other = provider.EnumExtensions.Read(extKey);
                    if (other?.EnumValues == null) continue;
                    foreach (var v in other.EnumValues)
                        if (v != null && !string.IsNullOrEmpty(v.Name)) taken[v.Name] = "extension '" + extKey + "'";
                }
            }

            var seenSelf = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in candidate.EnumValues ?? Enumerable.Empty<AxEnumValue>())
            {
                if (ev == null || string.IsNullOrWhiteSpace(ev.Name)) continue;
                ev.Value = 0; // Extensible enum extension values always carry Value = 0 in AOT XML.
                if (!seenSelf.Add(ev.Name))
                    issues.Add(new ValidationIssue("EnumValues[" + ev.Name + "]", "Duplicate enum value '" + ev.Name + "' in extension."));
                else if (taken.TryGetValue(ev.Name, out string owner))
                    issues.Add(new ValidationIssue("EnumValues[" + ev.Name + "]", "Enum value '" + ev.Name + "' already exists on " + owner + "."));
            }

            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name)) continue;
                if (!allowed.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by AxEnumExtension.",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxEnumExtension"/> (<c>IMetadataProvider.EnumExtensions</c>).
    /// </summary>
    public sealed class AxEnumExtensionHandler : ElementHandler<AxEnumExtension>
    {
        public AxEnumExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog extensionCatalog = null,
            EnumExtensionPatcher patcher = null,
            EnumExtensionRuleSet ruleSet = null,
            IElementTemplate<AxEnumExtension> template = null)
            : base(
                "AxEnumExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxEnumExtension>("AxEnumExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new EnumExtensionPatcher(),
                extensionRules: ruleSet ?? new EnumExtensionRuleSet(extensionCatalog))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxEnumExtension candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            foreach (var ev in candidate.EnumValues ?? Enumerable.Empty<AxEnumValue>())
            {
                if (ev == null) continue;
                if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, ev.ConfigurationKey))
                    issues.Add(new ValidationIssue("EnumValues[" + ev.Name + "].ConfigurationKey", "ConfigurationKey '" + ev.ConfigurationKey + "' not found."));
            }
            return issues;
        }

        protected override void EnrichReadResult(AxEnumExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
            result.EnumValues = (element.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                .Where(v => v != null)
                .Select(v => new EnumValueDto { Name = v.Name, Value = v.Value, Label = v.Label })
                .ToList();
        }
    }
}
