using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class EnumValuePatchEntry
    {
        public string Name { get; set; }
        public int? Value { get; set; }
        public string Label { get; set; }
        public string ConfigurationKey { get; set; }
        public string CountryRegionCodes { get; set; }
    }

    public sealed class EnumPatch
    {
        public bool? IsExtensibleOverride { get; set; }
        public List<EnumValuePatchEntry> AddValues { get; } = new List<EnumValuePatchEntry>();
        public List<EnumValuePatchEntry> UpdateValues { get; } = new List<EnumValuePatchEntry>();
        public List<string> RemoveValues { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxEnum"/> supporting <c>enumValues</c>, <c>updateEnumValues</c>, and <c>removeEnumValues</c>.
    /// </summary>
    public sealed class EnumIncrementalPatcher : IncrementalPatcherBase<AxEnum, EnumPatch>
    {
        private static readonly string[] CreateKeys = { "enumValues" };
        private static readonly string[] UpdateKeys = { "enumValues", "updateEnumValues", "removeEnumValues" };

        public EnumIncrementalPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<EnumPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxEnum current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new EnumPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<EnumPatch>(patch, errors, warnings);

            if (PatchJsonReader.TryGetRaw(rawRequest, "properties", out object rawProps)
                && PatchJsonReader.AsDictionary(rawProps) is IReadOnlyDictionary<string, object> propsDict)
            {
                patch.IsExtensibleOverride = PatchJsonReader.ReadOptionalBool(propsDict, "IsExtensible", "properties", errors)
                                             ?? PatchJsonReader.ReadOptionalBool(propsDict, "isExtensible", "properties", errors);
            }

            ParseEnumValueEntries(rawRequest, "enumValues", patch.AddValues, errors);
            if (!isCreate)
            {
                ParseEnumValueEntries(rawRequest, "updateEnumValues", patch.UpdateValues, errors);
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

            var existingByName = (current?.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                .Where(v => v != null && !string.IsNullOrEmpty(v.Name))
                .ToDictionary(v => v.Name, v => v, StringComparer.OrdinalIgnoreCase);

            var removingSet = new HashSet<string>(patch.RemoveValues, StringComparer.OrdinalIgnoreCase);
            foreach (string rm in removingSet)
            {
                if (!existingByName.ContainsKey(rm))
                    errors.Add(new ValidationIssue("removeEnumValues", "Enum value '" + rm + "' not found on '" + (current?.Name ?? "AxEnum") + "'."));
            }

            var seenAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < patch.AddValues.Count; i++)
            {
                var add = patch.AddValues[i];
                if (!seenAdd.Add(add.Name))
                {
                    errors.Add(new ValidationIssue("enumValues[" + i + "].name", "Duplicate enum value '" + add.Name + "' in request."));
                    continue;
                }
                if (existingByName.ContainsKey(add.Name) && !removingSet.Contains(add.Name))
                {
                    errors.Add(new ValidationIssue(
                        "enumValues[" + i + "].name",
                        "Enum value '" + add.Name + "' already exists; use 'updateEnumValues' to modify it."));
                }
            }

            for (int i = 0; i < patch.UpdateValues.Count; i++)
            {
                var upd = patch.UpdateValues[i];
                if (!existingByName.ContainsKey(upd.Name))
                    errors.Add(new ValidationIssue("updateEnumValues[" + i + "].name", "Enum value '" + upd.Name + "' not found on '" + (current?.Name ?? "AxEnum") + "'."));
                else if (removingSet.Contains(upd.Name))
                    errors.Add(new ValidationIssue("updateEnumValues[" + i + "].name", "Enum value '" + upd.Name + "' cannot be both updated and removed."));
            }

            bool effectiveExtensible = patch.IsExtensibleOverride ?? (current != null && current.IsExtensible);
            if (current != null && effectiveExtensible && patch.AddValues.Any(v => v.Value.HasValue && v.Value.Value != 0))
            {
                warnings.Add("Extensible enums (IsExtensible=true) do not use explicit integer values at runtime; UseEnumValue is enforced to No.");
            }

            return new PatchPlan<EnumPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxEnum target, EnumPatch patch)
        {
            var report = new List<string>();
            bool effectiveExtensible = patch.IsExtensibleOverride ?? target.IsExtensible;
            var col = target.EnumValues;

            foreach (string rm in patch.RemoveValues)
            {
                var existing = FindValue(col, rm);
                if (existing != null && col.Remove(existing.Name))
                    report.Add("Enum value removed: " + existing.Name);
            }

            foreach (var upd in patch.UpdateValues)
            {
                var existing = FindValue(col, upd.Name);
                if (existing == null) continue;
                if (upd.Value.HasValue && !effectiveExtensible) existing.Value = upd.Value.Value;
                if (upd.Label != null) existing.Label = upd.Label;
                if (upd.ConfigurationKey != null) existing.ConfigurationKey = upd.ConfigurationKey;
                if (upd.CountryRegionCodes != null) existing.CountryRegionCodes = upd.CountryRegionCodes;
                report.Add("Enum value updated: " + existing.Name);
            }

            int nextAuto = col.Count == 0 ? 0 : col.Max(v => v.Value) + 1;
            foreach (var add in patch.AddValues)
            {
                var ev = new AxEnumValue
                {
                    Name = add.Name,
                    Value = effectiveExtensible ? 0 : (add.Value ?? nextAuto++)
                };
                if (!effectiveExtensible && ev.Value >= nextAuto)
                    nextAuto = ev.Value + 1;
                if (!string.IsNullOrEmpty(add.Label)) ev.Label = add.Label;
                if (!string.IsNullOrEmpty(add.ConfigurationKey)) ev.ConfigurationKey = add.ConfigurationKey;
                if (!string.IsNullOrEmpty(add.CountryRegionCodes)) ev.CountryRegionCodes = add.CountryRegionCodes;
                col.Add(ev);
                report.Add("Enum value added: " + ev.Name);
            }

            if (effectiveExtensible)
                target.UseEnumValue = NoYes.No;

            return report;
        }

        internal static void ParseEnumValueEntries(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<EnumValuePatchEntry> target,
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
                    errors.Add(new ValidationIssue(itemPath + ".name", "Enum value 'name' is required."));
                    continue;
                }

                target.Add(new EnumValuePatchEntry
                {
                    Name = name,
                    Value = PatchJsonReader.ReadOptionalInt(d, "value", itemPath, errors)
                            ?? PatchJsonReader.ReadOptionalInt(d, "Value", itemPath, errors),
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    ConfigurationKey = PatchJsonReader.ReadString(d, "configurationKey", "ConfigurationKey")?.Trim(),
                    CountryRegionCodes = PatchJsonReader.ReadString(d, "countryRegionCodes", "CountryRegionCodes")?.Trim()
                });
            }
        }

        private static AxEnumValue FindValue(KeyedObjectCollection<AxEnumValue> values, string name) =>
            values?.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxEnum"/> (<c>IMetadataProvider.Enums</c>).
    /// </summary>
    public sealed class AxEnumHandler : ElementHandler<AxEnum>
    {
        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;

        public AxEnumHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            EnumIncrementalPatcher patcher = null,
            IElementTemplate<AxEnum> template = null)
            : base(
                "AxEnum",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxEnum>("AxEnum"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new EnumIncrementalPatcher())
        {
            _providerAccessor = providerAccessor;
            _graphMapper = graphMapper;
        }

        public override ReadObjectResult Read(string objectName)
        {
            var res = base.Read(objectName);
            if (res.Success) return res;

            var provider = _providerAccessor?.Invoke();
            AxEnum kernelEnum = DataModelReferenceLookup.ReadEnum(provider, objectName);
            if (kernelEnum == null) return res;

            return new ReadObjectResult
            {
                Success = true,
                ObjectType = "AxEnum",
                ObjectName = kernelEnum.Name,
                ModelName = "ApplicationPlatform",
                TypedMetadataJson = _graphMapper.SerializeGraph(kernelEnum),
                EnumValues = (kernelEnum.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                    .Where(v => v != null)
                    .Select(v => new EnumValueDto { Name = v.Name, Value = v.Value, Label = v.Label })
                    .ToList()
            };
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxEnum candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            // D365FO compiler rule: extensible enums cannot use explicit enum values (UseEnumValue must be No, and every Value must be 0).
            if (candidate.IsExtensible)
            {
                candidate.UseEnumValue = NoYes.No;
                foreach (var ev in candidate.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                {
                    if (ev != null) ev.Value = 0;
                }
            }
            else if (candidate.UseEnumValue == NoYes.Yes && candidate.EnumValues != null)
            {
                var seenVals = new Dictionary<int, string>();
                foreach (var ev in candidate.EnumValues)
                {
                    if (ev == null) continue;
                    if (seenVals.TryGetValue(ev.Value, out string prevName))
                    {
                        issues.Add(new ValidationIssue(
                            "EnumValues[" + ev.Name + "].Value",
                            "Duplicate explicit enum integer value " + ev.Value + " shared by '" + prevName + "' and '" + ev.Name + "' on non-extensible enum."));
                    }
                    else
                    {
                        seenVals[ev.Value] = ev.Name;
                    }
                }
            }

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (candidate.EnumValues != null)
            {
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ev in candidate.EnumValues)
                {
                    if (ev == null) continue;
                    if (!seenNames.Add(ev.Name))
                        issues.Add(new ValidationIssue("EnumValues[" + ev.Name + "]", "Duplicate enum value name '" + ev.Name + "'."));

                    if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, ev.ConfigurationKey))
                        issues.Add(new ValidationIssue("EnumValues[" + ev.Name + "].ConfigurationKey", "ConfigurationKey '" + ev.ConfigurationKey + "' not found."));
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxEnum element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.EnumValues = (element.EnumValues ?? Enumerable.Empty<AxEnumValue>())
                .Where(v => v != null)
                .Select(v => new EnumValueDto { Name = v.Name, Value = v.Value, Label = v.Label })
                .ToList();
        }
    }
}
