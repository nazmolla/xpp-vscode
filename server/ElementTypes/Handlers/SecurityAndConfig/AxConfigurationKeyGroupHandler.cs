using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    public sealed class ConfigKeyGroupPatch
    {
        public List<string> AddKeys { get; } = new List<string>();
        public List<string> RemoveKeys { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxConfigurationKeyGroup"/> supporting <c>configurationKeys</c>
    /// and <c>removeConfigurationKeys</c>.
    /// </summary>
    public sealed class ConfigKeyGroupPatcher : IncrementalPatcherBase<AxConfigurationKeyGroup, ConfigKeyGroupPatch>
    {
        private static readonly string[] CreateKeys = { "configurationKeys" };
        private static readonly string[] UpdateKeys = { "configurationKeys", "removeConfigurationKeys" };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public ConfigKeyGroupPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<ConfigKeyGroupPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxConfigurationKeyGroup current,
            bool isCreate)
        {
            var patch = new ConfigKeyGroupPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ConfigKeyGroupPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<ConfigKeyGroupPatch>(patch, errors);
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "configurationKeys", out object ckRaw) && ckRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(ckRaw, out var ckList))
                {
                    errors.Add(new ValidationIssue("configurationKeys", "'configurationKeys' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < ckList.Count; i++)
                    {
                        string path = "configurationKeys[" + i + "]";
                        string keyName = ckList[i] is string s
                            ? s.Trim()
                            : SecurityGrantHelpers.ReadDictString(SchemaValidator.ToDictionary(ckList[i]), "name", "configurationKey");

                        if (string.IsNullOrWhiteSpace(keyName))
                        {
                            errors.Add(new ValidationIssue(path, "ConfigurationKey name cannot be empty."));
                            continue;
                        }
                        if (!seen.Add(keyName))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate ConfigurationKey '" + keyName + "' in request."));
                            continue;
                        }
                        if (!provider.ConfigurationKeys.Exists(keyName))
                        {
                            errors.Add(new ValidationIssue(path, "ConfigurationKey '" + keyName + "' was not found in ConfigurationKeys."));
                            continue;
                        }
                        patch.AddKeys.Add(keyName);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeConfigurationKeys", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue("removeConfigurationKeys", "'removeConfigurationKeys' must be an array of strings.", "array"));
                }
                else
                {
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveKeys.Add(s);
                    }
                }
            }

            return new PatchPlan<ConfigKeyGroupPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxConfigurationKeyGroup target, ConfigKeyGroupPatch patch)
        {
            var lines = new List<string>();
            foreach (string rm in patch.RemoveKeys)
                SecurityGrantHelpers.RemoveNamed(target.ConfigurationKeys, rm);
            if (patch.RemoveKeys.Count > 0)
                lines.Add("Removed " + patch.RemoveKeys.Count + " configuration key(s).");

            foreach (string k in patch.AddKeys)
            {
                if (!target.ConfigurationKeys.Any(x => string.Equals(x.Name, k, StringComparison.OrdinalIgnoreCase)))
                    target.ConfigurationKeys.Add(new AxConfigurationKeyReference { Name = k });
            }
            if (patch.AddKeys.Count > 0)
                lines.Add("Applied " + patch.AddKeys.Count + " configuration key(s).");

            return lines;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxConfigurationKeyGroup"/>.
    /// Validates referenced <c>ConfigurationKeys</c>, <c>ParentKeyGroup</c>, and <c>LicenseCode</c>.
    /// </summary>
    public sealed class AxConfigurationKeyGroupHandler : ElementHandler<AxConfigurationKeyGroup>
    {
        public AxConfigurationKeyGroupHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxConfigurationKeyGroup",
                providerAccessor,
                new DelegateElementTemplate<AxConfigurationKeyGroup>(VsTemplateDefaults.CreateConfigurationKeyGroup),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ConfigKeyGroupPatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxConfigurationKeyGroup candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (candidate.ConfigurationKeys != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ck in candidate.ConfigurationKeys)
                {
                    if (ck == null || string.IsNullOrWhiteSpace(ck.Name))
                    {
                        issues.Add(new ValidationIssue("ConfigurationKeys", "Every AxConfigurationKeyReference requires a non-empty Name."));
                        continue;
                    }
                    if (!seen.Add(ck.Name))
                        issues.Add(new ValidationIssue("ConfigurationKeys." + ck.Name, "Duplicate ConfigurationKey '" + ck.Name + "' in group."));
                    if (!provider.ConfigurationKeys.Exists(ck.Name))
                        issues.Add(new ValidationIssue("ConfigurationKeys." + ck.Name, "ConfigurationKey '" + ck.Name + "' was not found in ConfigurationKeys."));
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate.ParentKeyGroup))
            {
                string pg = candidate.ParentKeyGroup.Trim();
                if (string.Equals(pg, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    issues.Add(new ValidationIssue("ParentKeyGroup", "AxConfigurationKeyGroup '" + candidate.Name + "' cannot set ParentKeyGroup to itself."));
                else if (!provider.ConfigurationKeyGroups.Exists(pg))
                    issues.Add(new ValidationIssue("ParentKeyGroup", "ParentKeyGroup '" + pg + "' was not found in ConfigurationKeyGroups."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.LicenseCode)
                && !provider.LicenseCodes.Exists(candidate.LicenseCode.Trim()))
            {
                issues.Add(new ValidationIssue("LicenseCode", "LicenseCode '" + candidate.LicenseCode + "' was not found in LicenseCodes."));
            }

            return issues;
        }
    }
}
