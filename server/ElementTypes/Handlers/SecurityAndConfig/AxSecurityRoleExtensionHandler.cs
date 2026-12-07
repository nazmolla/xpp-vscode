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
    /// Extension validation rules for <see cref="AxSecurityRoleExtension"/> extending <see cref="AxSecurityRole"/>.
    /// Validates <c>&lt;BaseRole&gt;.&lt;Suffix&gt;</c> naming, base role existence, duty/privilege/entity existence,
    /// no duplicate duties or privileges already on the base role, and allowed property modifications.
    /// </summary>
    public sealed class RoleExtensionRuleSet : IExtensionRuleSet<AxSecurityRoleExtension, AxSecurityRole>
    {
        public RoleExtensionRuleSet(ExtensionModificationCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxSecurityRoleExtension");
        }

        public string ExtensionObjectType => "AxSecurityRoleExtension";
        public string BaseObjectType => "AxSecurityRole";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxSecurityRoleExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            var match = SecurityGrantHelpers.ExtensionNamePattern.Match(candidate?.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxSecurityRoleExtension name '" + candidate?.Name + "' must follow '<BaseRole>.<Suffix>' format."));
                return issues;
            }

            string baseName = match.Groups["base"].Value;
            AxSecurityRole baseRole = provider?.SecurityRoles?.Read(baseName);
            if (baseRole == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxSecurityRole '" + baseName + "' was not found in SecurityRoles."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseRole, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxSecurityRoleExtension candidate,
            AxSecurityRole baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxSecurityRole does not exist."));
                return issues;
            }

            var baseDuties = new HashSet<string>(
                (baseElement.Duties ?? Enumerable.Empty<AxSecurityDutyReference>())
                    .Select(d => d?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            var basePrivs = new HashSet<string>(
                (baseElement.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>())
                    .Select(p => p?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            var seenDuties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Duties != null)
            {
                foreach (var d in candidate.Duties)
                {
                    if (d == null || string.IsNullOrWhiteSpace(d.Name))
                    {
                        issues.Add(new ValidationIssue("Duties", "Duty reference Name cannot be empty."));
                        continue;
                    }
                    if (!seenDuties.Add(d.Name))
                        issues.Add(new ValidationIssue("Duties." + d.Name, "Duplicate duty '" + d.Name + "' in AxSecurityRoleExtension."));
                    else if (provider != null && !provider.SecurityDuties.Exists(d.Name))
                        issues.Add(new ValidationIssue("Duties." + d.Name, "SecurityDuty '" + d.Name + "' was not found in SecurityDuties."));
                    else if (baseDuties.Contains(d.Name))
                        issues.Add(new ValidationIssue("Duties." + d.Name, "Duty '" + d.Name + "' is already assigned on base AxSecurityRole '" + baseElement.Name + "'."));
                }
            }

            var seenPrivs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Privileges != null)
            {
                foreach (var p in candidate.Privileges)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name))
                    {
                        issues.Add(new ValidationIssue("Privileges", "Privilege reference Name cannot be empty."));
                        continue;
                    }
                    if (!seenPrivs.Add(p.Name))
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "Duplicate privilege '" + p.Name + "' in AxSecurityRoleExtension."));
                    else if (provider != null && !provider.SecurityPrivileges.Exists(p.Name))
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "SecurityPrivilege '" + p.Name + "' was not found in SecurityPrivileges."));
                    else if (basePrivs.Contains(p.Name))
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "Privilege '" + p.Name + "' is already assigned on base AxSecurityRole '" + baseElement.Name + "'."));
                }
            }

            if (candidate.DirectAccessPermissions != null && provider != null)
            {
                foreach (var dap in candidate.DirectAccessPermissions)
                {
                    if (dap == null || string.IsNullOrWhiteSpace(dap.Name))
                    {
                        issues.Add(new ValidationIssue("DirectAccessPermissions", "DirectAccessPermission Name cannot be empty."));
                        continue;
                    }
                    if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, dap.Name, out _))
                        issues.Add(new ValidationIssue("DirectAccessPermissions." + dap.Name, "Table, view, or entity '" + dap.Name + "' was not found."));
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
    /// First-class handler for <see cref="AxSecurityRoleExtension"/> with incremental <c>duties</c>, <c>privileges</c>,
    /// <c>directAccessPermissions</c>, <c>removeSecurityItems</c>, <see cref="RoleExtensionRuleSet"/> validation, and full <c>Read</c>.
    /// </summary>
    public sealed class AxSecurityRoleExtensionHandler : ElementHandler<AxSecurityRoleExtension>
    {
        public AxSecurityRoleExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxSecurityRoleExtension",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityRoleExtension>(VsTemplateDefaults.CreateSecurityRoleExtension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new SecurityRolePatcher<AxSecurityRoleExtension>(
                    providerAccessor,
                    ext => ext.Duties,
                    ext => ext.Privileges,
                    subRolesSelector: null,
                    directAccessSelector: ext => ext.DirectAccessPermissions),
                new RoleExtensionRuleSet(modificationCatalog ?? new ExtensionModificationCatalog()))
        {
        }

        protected override void EnrichReadResult(AxSecurityRoleExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            int dot = (element.Name ?? string.Empty).IndexOf('.');
            if (dot > 0)
                result.Properties["BaseRole"] = element.Name.Substring(0, dot);

            var duties = (element.Duties ?? Enumerable.Empty<AxSecurityDutyReference>()).Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
            var privs = (element.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>()).Select(p => p.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();

            result.Properties["DutyCount"] = duties.Count.ToString();
            result.Properties["PrivilegeCount"] = privs.Count.ToString();
            if (duties.Count > 0) result.Properties["Duties"] = string.Join(",", duties.Take(200));
            if (privs.Count > 0) result.Properties["Privileges"] = string.Join(",", privs.Take(200));

            if (element.PropertyModifications != null)
            {
                foreach (var mod in element.PropertyModifications)
                {
                    if (mod != null && !string.IsNullOrEmpty(mod.Name))
                        result.Properties["Modified." + mod.Name] = mod.Value ?? string.Empty;
                }
            }

            result.Message = "AxSecurityRoleExtension '" + element.Name + "' (" + duties.Count + " added duty/duties, " + privs.Count + " added privilege(s)).";
        }
    }
}
