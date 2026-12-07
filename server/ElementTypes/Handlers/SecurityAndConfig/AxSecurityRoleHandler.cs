using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    public sealed class SecurityRolePatch
    {
        public List<AxSecurityDutyReference> Duties { get; } = new List<AxSecurityDutyReference>();
        public List<AxSecurityPrivilegeReference> Privileges { get; } = new List<AxSecurityPrivilegeReference>();
        public List<AxSecurityRoleReference> SubRoles { get; } = new List<AxSecurityRoleReference>();
        public List<AxSecurityDataEntityReference> DirectAccessPermissions { get; } = new List<AxSecurityDataEntityReference>();
        public List<string> RemoveItems { get; } = new List<string>();
    }

    /// <summary>
    /// Reusable incremental patcher for <see cref="AxSecurityRole"/> and <see cref="AxSecurityRoleExtension"/>
    /// supporting <c>duties</c>, <c>privileges</c>, <c>subRoles</c>, <c>directAccessPermissions</c>, and <c>removeSecurityItems</c>.
    /// </summary>
    public class SecurityRolePatcher<TAx> : IncrementalPatcherBase<TAx, SecurityRolePatch> where TAx : class
    {
        private static readonly string[] CreateKeys =
        {
            "duties", "privileges", "subRoles", "directAccessPermissions"
        };

        private static readonly string[] UpdateKeys =
        {
            "duties", "privileges", "subRoles", "directAccessPermissions", "removeSecurityItems"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly Func<TAx, KeyedObjectCollection<AxSecurityDutyReference>> _dutiesSelector;
        private readonly Func<TAx, KeyedObjectCollection<AxSecurityPrivilegeReference>> _privilegesSelector;
        private readonly Func<TAx, KeyedObjectCollection<AxSecurityRoleReference>> _subRolesSelector;
        private readonly Func<TAx, KeyedObjectCollection<AxSecurityDataEntityReference>> _directAccessSelector;

        public SecurityRolePatcher(
            Func<IMetadataProvider> providerAccessor,
            Func<TAx, KeyedObjectCollection<AxSecurityDutyReference>> dutiesSelector,
            Func<TAx, KeyedObjectCollection<AxSecurityPrivilegeReference>> privilegesSelector,
            Func<TAx, KeyedObjectCollection<AxSecurityRoleReference>> subRolesSelector,
            Func<TAx, KeyedObjectCollection<AxSecurityDataEntityReference>> directAccessSelector)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _dutiesSelector = dutiesSelector ?? throw new ArgumentNullException(nameof(dutiesSelector));
            _privilegesSelector = privilegesSelector ?? throw new ArgumentNullException(nameof(privilegesSelector));
            _subRolesSelector = subRolesSelector;
            _directAccessSelector = directAccessSelector;
        }

        public override PatchPlan<SecurityRolePatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx current,
            bool isCreate)
        {
            var patch = new SecurityRolePatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<SecurityRolePatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<SecurityRolePatch>(patch, errors);
            }

            // 1. duties
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "duties", out object dutiesRaw) && dutiesRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(dutiesRaw, out var dutyList))
                {
                    errors.Add(new ValidationIssue("duties", "'duties' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dutyList.Count; i++)
                    {
                        string path = "duties[" + i + "]";
                        if (!TryReadNamedRef(dutyList[i], "duty", path, errors, out string name, out NoYes enabled))
                            continue;
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate duty '" + name + "' in request."));
                            continue;
                        }
                        if (!provider.SecurityDuties.Exists(name))
                        {
                            errors.Add(new ValidationIssue(path, "SecurityDuty '" + name + "' was not found in SecurityDuties."));
                            continue;
                        }
                        patch.Duties.Add(new AxSecurityDutyReference { Name = name, Enabled = enabled });
                    }
                }
            }

            // 2. privileges
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "privileges", out object privsRaw) && privsRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(privsRaw, out var privList))
                {
                    errors.Add(new ValidationIssue("privileges", "'privileges' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < privList.Count; i++)
                    {
                        string path = "privileges[" + i + "]";
                        if (!TryReadNamedRef(privList[i], "privilege", path, errors, out string name, out NoYes enabled))
                            continue;
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate privilege '" + name + "' in request."));
                            continue;
                        }
                        if (!provider.SecurityPrivileges.Exists(name))
                        {
                            errors.Add(new ValidationIssue(path, "SecurityPrivilege '" + name + "' was not found in SecurityPrivileges."));
                            continue;
                        }
                        patch.Privileges.Add(new AxSecurityPrivilegeReference { Name = name, Enabled = enabled });
                    }
                }
            }

            // 3. subRoles
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "subRoles", out object subRaw) && subRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(subRaw, out var subList))
                {
                    errors.Add(new ValidationIssue("subRoles", "'subRoles' must be an array.", "array"));
                }
                else if (subList.Count > 0 && _subRolesSelector == null)
                {
                    errors.Add(new ValidationIssue(
                        "subRoles",
                        "AxSecurityRoleExtension does not expose a SubRoles collection in D365FO metadata; add duties or privileges on AxSecurityRoleExtension, or add SubRoles directly on a custom AxSecurityRole."));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < subList.Count; i++)
                    {
                        string path = "subRoles[" + i + "]";
                        if (!TryReadNamedRef(subList[i], "role", path, errors, out string name, out NoYes enabled))
                            continue;
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate sub-role '" + name + "' in request."));
                            continue;
                        }
                        if (!provider.SecurityRoles.Exists(name))
                        {
                            errors.Add(new ValidationIssue(path, "Sub-role '" + name + "' was not found in SecurityRoles."));
                            continue;
                        }
                        patch.SubRoles.Add(new AxSecurityRoleReference { Name = name, Enabled = enabled });
                    }
                }
            }

            // 4. directAccessPermissions
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "directAccessPermissions", out object dapRaw) && dapRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(dapRaw, out var dapList))
                {
                    errors.Add(new ValidationIssue("directAccessPermissions", "'directAccessPermissions' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < dapList.Count; i++)
                    {
                        string path = "directAccessPermissions[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(dapList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Direct access permission item must be an object.", "object"));
                            continue;
                        }
                        string tName = SecurityGrantHelpers.ReadDictString(dict, "name", "table");
                        if (string.IsNullOrWhiteSpace(tName) || !SecurityGrantHelpers.TableViewOrEntityExists(provider, tName, out _))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Table, view, or entity '" + tName + "' was not found."));
                            continue;
                        }
                        AccessGrant grant;
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object gRaw) && gRaw != null)
                        {
                            if (!SecurityGrantHelpers.TryParseGrant(gRaw, out grant, out string gErr))
                            {
                                errors.Add(new ValidationIssue(path + ".grant", gErr));
                                continue;
                            }
                        }
                        else
                        {
                            SecurityGrantHelpers.TryParseGrantString("Read", out grant, out _);
                        }
                        patch.DirectAccessPermissions.Add(new AxSecurityDataEntityReference { Name = tName, Grant = grant });
                    }
                }
            }

            // 5. removeSecurityItems
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeSecurityItems", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue("removeSecurityItems", "'removeSecurityItems' must be an array of strings.", "array"));
                }
                else
                {
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveItems.Add(s);
                    }
                }
            }

            return new PatchPlan<SecurityRolePatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(TAx target, SecurityRolePatch patch)
        {
            var lines = new List<string>();
            var duties = _dutiesSelector(target);
            var privs = _privilegesSelector(target);
            var subRoles = _subRolesSelector?.Invoke(target);
            var daps = _directAccessSelector?.Invoke(target);

            foreach (string rm in patch.RemoveItems)
            {
                SecurityGrantHelpers.RemoveNamed(duties, rm);
                SecurityGrantHelpers.RemoveNamed(privs, rm);
                SecurityGrantHelpers.RemoveNamed(subRoles, rm);
                SecurityGrantHelpers.RemoveNamed(daps, rm);
            }
            if (patch.RemoveItems.Count > 0)
                lines.Add("Removed " + patch.RemoveItems.Count + " security item(s).");

            if (duties != null)
            {
                foreach (var d in patch.Duties)
                {
                    var ex = duties.FirstOrDefault(x => string.Equals(x.Name, d.Name, StringComparison.OrdinalIgnoreCase));
                    if (ex != null) ex.Enabled = d.Enabled;
                    else duties.Add(d);
                }
                if (patch.Duties.Count > 0)
                    lines.Add("Applied " + patch.Duties.Count + " duty reference(s).");
            }

            if (privs != null)
            {
                foreach (var p in patch.Privileges)
                {
                    var ex = privs.FirstOrDefault(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                    if (ex != null) ex.Enabled = p.Enabled;
                    else privs.Add(p);
                }
                if (patch.Privileges.Count > 0)
                    lines.Add("Applied " + patch.Privileges.Count + " privilege reference(s).");
            }

            if (subRoles != null)
            {
                foreach (var sr in patch.SubRoles)
                {
                    var ex = subRoles.FirstOrDefault(x => string.Equals(x.Name, sr.Name, StringComparison.OrdinalIgnoreCase));
                    if (ex != null) ex.Enabled = sr.Enabled;
                    else subRoles.Add(sr);
                }
                if (patch.SubRoles.Count > 0)
                    lines.Add("Applied " + patch.SubRoles.Count + " sub-role reference(s).");
            }

            if (daps != null)
            {
                foreach (var dap in patch.DirectAccessPermissions)
                {
                    var ex = daps.FirstOrDefault(x => string.Equals(x.Name, dap.Name, StringComparison.OrdinalIgnoreCase));
                    if (ex != null) ex.Grant = dap.Grant;
                    else daps.Add(dap);
                }
                if (patch.DirectAccessPermissions.Count > 0)
                    lines.Add("Applied " + patch.DirectAccessPermissions.Count + " direct access permission(s).");
            }

            return lines;
        }

        private static bool TryReadNamedRef(
            object raw,
            string altKey,
            string path,
            List<ValidationIssue> errors,
            out string name,
            out NoYes enabled)
        {
            name = null;
            enabled = NoYes.Yes;

            if (raw is string s)
            {
                name = s.Trim();
            }
            else if (SchemaValidator.ToDictionary(raw) is IReadOnlyDictionary<string, object> dict)
            {
                name = SecurityGrantHelpers.ReadDictString(dict, "name", altKey);
                string enStr = SecurityGrantHelpers.ReadDictString(dict, "enabled");
                if (!string.IsNullOrWhiteSpace(enStr)
                    && (!Enum.TryParse(enStr, ignoreCase: true, out enabled) || !Enum.IsDefined(typeof(NoYes), enabled)))
                {
                    errors.Add(new ValidationIssue(path + ".enabled", "Invalid NoYes value '" + enStr + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                    return false;
                }
            }
            else
            {
                errors.Add(new ValidationIssue(path, "Reference item must be a string name or JSON object."));
                return false;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(new ValidationIssue(path, "Reference name cannot be empty."));
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Concrete incremental patcher for <see cref="AxSecurityRole"/>.
    /// </summary>
    public sealed class SecurityRolePatcher : SecurityRolePatcher<AxSecurityRole>
    {
        public SecurityRolePatcher(Func<IMetadataProvider> providerAccessor)
            : base(
                providerAccessor,
                r => r.Duties,
                r => r.Privileges,
                r => r.SubRoles,
                r => r.DirectAccessPermissions)
        {
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSecurityRole"/>.
    /// Validates duties, privileges, direct access permissions, and sub-roles (including cycle detection across the role hierarchy).
    /// </summary>
    public sealed class AxSecurityRoleHandler : ElementHandler<AxSecurityRole>
    {
        public AxSecurityRoleHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxSecurityRole",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityRole>(VsTemplateDefaults.CreateSecurityRole),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new SecurityRolePatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSecurityRole candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (candidate.Duties != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in candidate.Duties)
                {
                    if (d == null || string.IsNullOrWhiteSpace(d.Name))
                    {
                        issues.Add(new ValidationIssue("Duties", "Duty reference Name cannot be empty."));
                        continue;
                    }
                    if (!seen.Add(d.Name))
                        issues.Add(new ValidationIssue("Duties." + d.Name, "Duplicate duty '" + d.Name + "' on AxSecurityRole."));
                    if (!provider.SecurityDuties.Exists(d.Name))
                        issues.Add(new ValidationIssue("Duties." + d.Name, "SecurityDuty '" + d.Name + "' was not found in SecurityDuties."));
                }
            }

            if (candidate.Privileges != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in candidate.Privileges)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name))
                    {
                        issues.Add(new ValidationIssue("Privileges", "Privilege reference Name cannot be empty."));
                        continue;
                    }
                    if (!seen.Add(p.Name))
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "Duplicate privilege '" + p.Name + "' on AxSecurityRole."));
                    if (!provider.SecurityPrivileges.Exists(p.Name))
                        issues.Add(new ValidationIssue("Privileges." + p.Name, "SecurityPrivilege '" + p.Name + "' was not found in SecurityPrivileges."));
                }
            }

            if (candidate.SubRoles != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sr in candidate.SubRoles)
                {
                    if (sr == null || string.IsNullOrWhiteSpace(sr.Name))
                    {
                        issues.Add(new ValidationIssue("SubRoles", "SubRole reference Name cannot be empty."));
                        continue;
                    }
                    if (!seen.Add(sr.Name))
                        issues.Add(new ValidationIssue("SubRoles." + sr.Name, "Duplicate sub-role '" + sr.Name + "' on AxSecurityRole."));

                    if (string.Equals(sr.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new ValidationIssue("SubRoles." + sr.Name, "AxSecurityRole '" + candidate.Name + "' cannot include itself in SubRoles."));
                        continue;
                    }

                    if (!provider.SecurityRoles.Exists(sr.Name))
                    {
                        issues.Add(new ValidationIssue("SubRoles." + sr.Name, "Sub-role '" + sr.Name + "' was not found in SecurityRoles."));
                        continue;
                    }

                    if (TryFindSubRoleCycle(provider, candidate.Name, sr.Name, out List<string> cyclePath))
                    {
                        issues.Add(new ValidationIssue(
                            "SubRoles." + sr.Name,
                            "Adding sub-role '" + sr.Name + "' creates a role hierarchy cycle: " + string.Join(" -> ", cyclePath) + "."));
                    }
                }
            }

            if (candidate.DirectAccessPermissions != null)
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

            return issues;
        }

        protected override void EnrichReadResult(AxSecurityRole element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            var duties = (element.Duties ?? Enumerable.Empty<AxSecurityDutyReference>()).Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
            var privs = (element.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>()).Select(p => p.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
            var subRoles = (element.SubRoles ?? Enumerable.Empty<AxSecurityRoleReference>()).Select(r => r.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();

            result.Properties["DutyCount"] = duties.Count.ToString();
            result.Properties["PrivilegeCount"] = privs.Count.ToString();
            result.Properties["SubRoleCount"] = subRoles.Count.ToString();
            if (duties.Count > 0) result.Properties["Duties"] = string.Join(",", duties.Take(200));
            if (privs.Count > 0) result.Properties["Privileges"] = string.Join(",", privs.Take(200));
            if (subRoles.Count > 0) result.Properties["SubRoles"] = string.Join(",", subRoles.Take(200));

            result.Message = "AxSecurityRole '" + element.Name + "' (" + duties.Count + " duty/duties, "
                + privs.Count + " privilege(s), " + subRoles.Count + " sub-role(s)).";
        }

        internal static bool TryFindSubRoleCycle(
            IMetadataProvider provider,
            string rootRoleName,
            string candidateChildRole,
            out List<string> cyclePath)
        {
            var stack = new List<string> { rootRoleName };
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (DfsRoleReachable(provider, candidateChildRole, rootRoleName, stack, visited))
            {
                cyclePath = stack;
                return true;
            }
            cyclePath = null;
            return false;
        }

        private static bool DfsRoleReachable(
            IMetadataProvider provider,
            string currentRole,
            string targetRole,
            List<string> path,
            HashSet<string> visited)
        {
            path.Add(currentRole);
            if (string.Equals(currentRole, targetRole, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!visited.Add(currentRole))
            {
                path.RemoveAt(path.Count - 1);
                return false;
            }

            AxSecurityRole role = provider.SecurityRoles.Read(currentRole);
            if (role?.SubRoles != null)
            {
                foreach (var child in role.SubRoles)
                {
                    if (child == null || string.IsNullOrWhiteSpace(child.Name))
                        continue;
                    if (DfsRoleReachable(provider, child.Name, targetRole, path, visited))
                        return true;
                }
            }

            path.RemoveAt(path.Count - 1);
            return false;
        }
    }
}
