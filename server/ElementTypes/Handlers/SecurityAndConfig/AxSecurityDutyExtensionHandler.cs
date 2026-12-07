using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>
    /// Extension validation rules for <see cref="AxSecurityDutyExtension"/> extending <see cref="AxSecurityDuty"/>.
    /// Validates <c>&lt;BaseDuty&gt;.&lt;Suffix&gt;</c> naming, base duty existence, privilege existence,
    /// no duplicate privileges already on the base duty or within the extension, and allowed property modifications.
    /// </summary>
    public sealed class DutyExtensionRuleSet : IExtensionRuleSet<AxSecurityDutyExtension, AxSecurityDuty>
    {
        public DutyExtensionRuleSet(ExtensionModificationCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxSecurityDutyExtension");
        }

        public string ExtensionObjectType => "AxSecurityDutyExtension";
        public string BaseObjectType => "AxSecurityDuty";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxSecurityDutyExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            var match = SecurityGrantHelpers.ExtensionNamePattern.Match(candidate?.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxSecurityDutyExtension name '" + candidate?.Name + "' must follow '<BaseDuty>.<Suffix>' format."));
                return issues;
            }

            string baseName = match.Groups["base"].Value;
            AxSecurityDuty baseDuty = provider?.SecurityDuties?.Read(baseName);
            if (baseDuty == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxSecurityDuty '" + baseName + "' was not found in SecurityDuties."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseDuty, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxSecurityDutyExtension candidate,
            AxSecurityDuty baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxSecurityDuty does not exist."));
                return issues;
            }

            var basePrivs = new HashSet<string>(
                (baseElement.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>())
                    .Select(p => p?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            var seenInExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Privileges != null)
            {
                foreach (var p in candidate.Privileges)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name))
                    {
                        issues.Add(new ValidationIssue("Privileges", "Every privilege reference in AxSecurityDutyExtension requires a non-empty Name."));
                        continue;
                    }
                    if (!seenInExt.Add(p.Name))
                    {
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "Duplicate privilege '" + p.Name + "' in AxSecurityDutyExtension."));
                        continue;
                    }
                    if (provider != null && !provider.SecurityPrivileges.Exists(p.Name))
                    {
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "SecurityPrivilege '" + p.Name + "' was not found in SecurityPrivileges."));
                        continue;
                    }
                    if (basePrivs.Contains(p.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "Privileges." + p.Name,
                            "Privilege '" + p.Name + "' is already assigned on base AxSecurityDuty '" + baseElement.Name + "'."));
                    }
                }
            }

            SecurityGrantHelpers.ValidatePropertyModifications(
                candidate.PropertyModifications,
                AllowedPropertyModifications,
                ExtensionObjectType,
                issues);

            return issues;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSecurityDutyExtension"/> with incremental <c>privileges</c> /
    /// <c>removeSecurityItems</c>, <see cref="DutyExtensionRuleSet"/> validation, and full <c>Read</c> support.
    /// </summary>
    public sealed class AxSecurityDutyExtensionHandler : ElementHandler<AxSecurityDutyExtension>
    {
        public AxSecurityDutyExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxSecurityDutyExtension",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityDutyExtension>(VsTemplateDefaults.CreateSecurityDutyExtension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new SecurityDutyPatcher<AxSecurityDutyExtension>(providerAccessor, ext => ext.Privileges),
                new DutyExtensionRuleSet(modificationCatalog ?? new ExtensionModificationCatalog()))
        {
        }

        protected override void EnrichReadResult(AxSecurityDutyExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            int dot = (element.Name ?? string.Empty).IndexOf('.');
            if (dot > 0)
                result.Properties["BaseDuty"] = element.Name.Substring(0, dot);

            var privNames = (element.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>())
                .Select(p => p.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

            result.Properties["PrivilegeCount"] = privNames.Count.ToString();
            if (privNames.Count > 0)
                result.Properties["Privileges"] = string.Join(",", privNames.Take(200));

            if (element.PropertyModifications != null)
            {
                foreach (var mod in element.PropertyModifications)
                {
                    if (mod != null && !string.IsNullOrEmpty(mod.Name))
                        result.Properties["Modified." + mod.Name] = mod.Value ?? string.Empty;
                }
            }

            result.Message = "AxSecurityDutyExtension '" + element.Name + "' (" + privNames.Count + " added privilege(s)).";
        }
    }
}
