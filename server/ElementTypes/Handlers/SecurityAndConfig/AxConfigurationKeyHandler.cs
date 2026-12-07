using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>
    /// First-class handler for <see cref="AxConfigurationKey"/> with full <c>Create</c>, <c>Update</c>, and <c>Read</c>.
    /// Validates <c>ParentKey</c> existence + cycle freedom in <c>ConfigurationKeys</c>, <c>LicenseCode</c> existence
    /// in <c>LicenseCodes</c>, and runs <c>AxConfigurationKeyValidator</c>.
    /// </summary>
    public sealed class AxConfigurationKeyHandler : ElementHandler<AxConfigurationKey>
    {
        public AxConfigurationKeyHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxConfigurationKey",
                providerAccessor,
                new DelegateElementTemplate<AxConfigurationKey>(VsTemplateDefaults.CreateConfigurationKey),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxConfigurationKey candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!string.IsNullOrWhiteSpace(candidate.ParentKey))
            {
                string parentName = candidate.ParentKey.Trim();
                if (string.Equals(parentName, candidate.Name, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue("ParentKey", "AxConfigurationKey '" + candidate.Name + "' cannot set ParentKey to itself."));
                }
                else
                {
                    AxConfigurationKey parent = provider.ConfigurationKeys.Read(parentName);
                    if (parent == null)
                    {
                        issues.Add(new ValidationIssue("ParentKey", "ParentKey '" + parentName + "' was not found in ConfigurationKeys."));
                    }
                    else
                    {
                        // Check parent chain for cycles.
                        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { candidate.Name };
                        AxConfigurationKey cursor = parent;
                        while (cursor != null)
                        {
                            if (!visited.Add(cursor.Name))
                            {
                                issues.Add(new ValidationIssue("ParentKey", "Setting ParentKey '" + parentName + "' introduces a ConfigurationKey parent cycle."));
                                break;
                            }
                            cursor = string.IsNullOrWhiteSpace(cursor.ParentKey)
                                ? null
                                : provider.ConfigurationKeys.Read(cursor.ParentKey);
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate.LicenseCode)
                && !provider.LicenseCodes.Exists(candidate.LicenseCode.Trim()))
            {
                issues.Add(new ValidationIssue(
                    "LicenseCode",
                    "LicenseCode '" + candidate.LicenseCode + "' was not found in LicenseCodes."));
            }

            return issues;
        }
    }
}
