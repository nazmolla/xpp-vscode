using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// Grants of a privilege's entry points and data entity permissions, judged by the grant policy the privilege handler
    /// uses (issue #21: Invoke alone on action menu items, maintain grants without Correct).
    /// </summary>
    public sealed class PrivilegeGrantConformanceRule : IConformanceRule
    {
        public const string GrantShape = "grant-shape";
        public const string GrantWithoutCorrect = "grant-without-correct";
        public const string DuplicateEntryPoint = "duplicate-entry-point";

        private const string ShapeStandard = "Invoke alone: 1 of 5,614 standard action menu item entry points, 0 of 11,719 data entity permissions; "
            + "no standard grant is empty or mixes DenyRead with allowed permissions";

        private readonly ISecurityGrantPolicy _grants;

        public PrivilegeGrantConformanceRule(ISecurityGrantPolicy grants)
        {
            _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { GrantShape, GrantWithoutCorrect, DuplicateEntryPoint };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxSecurityPrivilege privilege)) return;
            var entryPoints = privilege.EntryPoints?.Where(e => e != null).ToList() ?? new List<AxSecurityEntryPointReference>();
            var reportedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ep in entryPoints)
            {
                GrantTarget target = _grants.TargetOf(ep.ObjectType);
                string path = "EntryPoints." + ep.Name + ".Grant";
                CheckGrant(privilege.Name, ep.Grant, target, path, "entry point '" + ep.Name + "' (" + ep.ObjectType + " " + ep.ObjectName + ")",
                    () => _grants.DefaultGrantForEntryPoint(ep.ObjectType, privilege.Name), g => ep.Grant = g, findings);

                string duplicate = _grants.DuplicateEntryPointWarning(entryPoints, ep);
                string key = ep.ObjectType + "/" + ep.ObjectName + "/" + ep.ObjectChildName;
                if (duplicate != null && reportedTargets.Add(key))
                    findings.Add(new ConformanceFinding(DuplicateEntryPoint, ConformanceSeverity.Warning, "EntryPoints." + ep.Name, duplicate,
                        "standard privileges have one entry point per target",
                        "Manual: keep one of the entry points (xpp_update_object removeEntryPoints) and give it the grant you need."));
            }

            foreach (var permission in privilege.DataEntityPermissions?.Where(p => p != null) ?? Enumerable.Empty<AxSecurityDataEntityPermission>())
            {
                // An entity permission is full control (Correct,Create,Delete,Read,Update) in Maintain privileges and Read in View
                // ones: the defaults of an action menu item entry point.
                CheckGrant(privilege.Name, permission.Grant, GrantTarget.DataEntity, "DataEntityPermissions." + permission.Name + ".Grant",
                    "data entity permission '" + permission.Name + "'",
                    () => _grants.DefaultGrantForEntryPoint(EntryPointType.MenuItemAction, privilege.Name), g => permission.Grant = g, findings);
            }
        }

        private void CheckGrant(string privilegeName, AccessGrant grant, GrantTarget target, string path, string what,
            Func<AccessGrant> standardGrant, Action<AccessGrant> setGrant, ICollection<ConformanceFinding> findings)
        {
            string shape = _grants.ValidateGrantShape(grant, target);
            if (shape != null)
            {
                bool invokeOnly = target != GrantTarget.ServiceOperation && _grants.IsInvokeOnly(grant);
                if (invokeOnly)
                {
                    AccessGrant fixedGrant = standardGrant();
                    string text = _grants.GrantToString(fixedGrant);
                    findings.Add(new ConformanceFinding(GrantShape, ConformanceSeverity.Error, path, "The " + what + " grants Invoke alone: " + shape,
                        ShapeStandard,
                        "Safe: set the grant to " + text + " (" + (_grants.IsViewPrivilegeName(privilegeName) ? "View privilege" : "Maintain/Process privilege") + ").",
                        () => { setGrant(fixedGrant); return path + " = " + text; }));
                }
                else
                {
                    findings.Add(new ConformanceFinding(GrantShape, ConformanceSeverity.Error, path, "The " + what + " grant '" + _grants.GrantToString(grant) + "': " + shape,
                        ShapeStandard,
                        "Manual: decide the access the privilege gives and set the grant (xpp_update_object entryPoints/dataEntityPermissions with grant Read or All)."));
                }
                return;
            }

            // Full control always includes Correct (0 of 30,285 standard entry points and 0 of 11,719 entity permissions grant
            // Read,Update,Create,Delete without it); the tools' "maintain" once wrote exactly that.
            if (target != GrantTarget.ServiceOperation && _grants.LacksCorrect(grant))
            {
                findings.Add(new ConformanceFinding(GrantWithoutCorrect, ConformanceSeverity.Warning, path,
                    "The " + what + " grants " + _grants.GrantToString(grant) + " without Correct: standard full control is Read,Update,Create,Correct,Delete.",
                    "0 of 30,285 standard entry points and 0 of 11,719 data entity permissions grant Read,Update,Create,Delete without Correct",
                    "Safe: add Correct (the full control grant).",
                    () => { var changed = grant; changed.Correct = AccessGrantPermission.Allow; setGrant(changed); return path + " = " + _grants.GrantToString(changed); }));
            }
        }
    }
}
