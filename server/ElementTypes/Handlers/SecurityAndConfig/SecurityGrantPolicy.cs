using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>What a grant is attached to; decides which grant shapes are valid.</summary>
    public enum GrantTarget { MenuItem, ServiceOperation, DataEntity, Table }

    /// <summary>
    /// Grant rules of privileges, shared by the privilege handler, the security bridge actions and drag-and-drop:
    /// the default grant of a new entry point, the grant shapes standard uses, grant parsing and comparison.
    /// </summary>
    public interface ISecurityGrantPolicy
    {
        /// <summary>The grant an entry point of <paramref name="type"/> gets in privilege <paramref name="privilegeName"/> when none is given.</summary>
        AccessGrant DefaultGrantForEntryPoint(EntryPointType type, string privilegeName);

        /// <summary>Read only (the default of data entity permissions and display/output items).</summary>
        AccessGrant ReadGrant();

        bool IsViewPrivilegeName(string privilegeName);

        GrantTarget TargetOf(EntryPointType type);

        /// <summary>Null when the grant has a shape standard uses for <paramref name="target"/>, else what is wrong and what to use.</summary>
        string ValidateGrantShape(AccessGrant grant, GrantTarget target);

        /// <summary>Invoke is the only allowed permission of the grant.</summary>
        bool IsInvokeOnly(AccessGrant grant);

        /// <summary>Read, Update, Create and Delete allowed without Correct: full control that misses Correct.</summary>
        bool LacksCorrect(AccessGrant grant);

        /// <summary>Parses a grant (string or object) and checks its shape for the target.</summary>
        bool TryParseGrantFor(object raw, GrantTarget target, out AccessGrant grant, out string error);

        /// <summary>Parses "Read", "All", "Read,Update", "DenyRead" ... (no shape check).</summary>
        bool TryParseGrant(string value, out AccessGrant grant, out string error);

        /// <summary>"Read,Update", "DenyRead", "None".</summary>
        string GrantToString(AccessGrant grant);

        /// <summary>Same grant, compared after parsing both ("Read,Update" == "Update, Read").</summary>
        bool GrantsEqual(string expected, string actual);

        /// <summary>A warning when another entry point (by name) already targets the same object; null otherwise.</summary>
        string DuplicateEntryPointWarning(IEnumerable<AxSecurityEntryPointReference> entryPoints, AxSecurityEntryPointReference candidate);
    }

    public sealed class SecurityGrantPolicy : ISecurityGrantPolicy
    {
        /// <summary>
        /// The grant an entry point gets when none is given, as most standard objects do (survey of 10.0.2790.108):
        /// display/output items Read; action items Read in a View privilege (name ends with "View") and
        /// Correct,Create,Delete,Read,Update otherwise (Maintain/Process/Generate/Post/Approve privileges);
        /// service operations all six (1,068 of 1,076). Never Invoke alone.
        /// </summary>
        public AccessGrant DefaultGrantForEntryPoint(EntryPointType type, string privilegeName)
        {
            switch (type)
            {
                case EntryPointType.ServiceOperation:
                    var all = AccessGrant.ConstructGrantAll();
                    all.Invoke = AccessGrantPermission.Allow;
                    return all;
                case EntryPointType.MenuItemAction:
                    if (IsViewPrivilegeName(privilegeName))
                        return ReadGrant();
                    var maintain = AccessGrant.ConstructGrantAll();
                    maintain.Invoke = AccessGrantPermission.Unset;
                    return maintain;
                default:
                    return ReadGrant();
            }
        }

        public bool IsViewPrivilegeName(string privilegeName) =>
            !string.IsNullOrEmpty(privilegeName) && privilegeName.EndsWith("View", StringComparison.OrdinalIgnoreCase);

        public AccessGrant ReadGrant()
        {
            var grant = AccessGrant.Empty();
            grant.Read = AccessGrantPermission.Allow;
            return grant;
        }

        public GrantTarget TargetOf(EntryPointType type) =>
            type == EntryPointType.ServiceOperation ? GrantTarget.ServiceOperation : GrantTarget.MenuItem;

        /// <summary>
        /// Rejects grant shapes standard never uses: an empty grant (gives no access), Deny Read mixed with an Allow,
        /// and Invoke alone on a menu item or data entity (0 of 29,209 standard menu item entry points apart from one
        /// outlier, 0 of 11,719 data entity permissions). Invoke belongs inside a full grant, on service operations and
        /// on data entity method permissions. Returns null when the grant is acceptable.
        /// </summary>
        public string ValidateGrantShape(AccessGrant grant, GrantTarget target)
        {
            if (grant == null || Count(grant, AccessGrantPermission.Allow) + Count(grant, AccessGrantPermission.Deny) == 0)
                return "Grant is empty, so it gives no access. Use Read for view access or All (Read,Update,Create,Correct,Delete) for full access"
                    + (target == GrantTarget.ServiceOperation ? "; service operations use All,Invoke." : ".");
            if (grant.Read == AccessGrantPermission.Deny && Count(grant, AccessGrantPermission.Allow) > 0)
                return "Grant mixes DenyRead with allowed permissions (" + SecurityGrantHelpers.GrantToString(grant) + "); without Read nothing else can be used. "
                    + "Use a full Deny (DenyRead,DenyUpdate,DenyCreate,DenyCorrect,DenyDelete) or only Allow permissions.";
            if ((target == GrantTarget.MenuItem || target == GrantTarget.DataEntity) && IsInvokeOnly(grant))
                return "Invoke alone is not a valid grant for a " + (target == GrantTarget.MenuItem ? "menu item entry point" : "data entity permission")
                    + ". Use Read (View privileges) or All = Read,Update,Create,Correct,Delete (Maintain/Process privileges). "
                    + "Invoke is used only inside a full grant, on service operations and on data entity method permissions.";
            return null;
        }

        public bool IsInvokeOnly(AccessGrant grant) =>
            grant != null && grant.Invoke == AccessGrantPermission.Allow && Count(grant, AccessGrantPermission.Allow) == 1;

        /// <summary>0 of 30,285 standard entry points and 0 of 11,719 data entity permissions grant Read,Update,Create,Delete without Correct.</summary>
        public bool LacksCorrect(AccessGrant grant) =>
            grant != null && grant.Read == AccessGrantPermission.Allow && grant.Update == AccessGrantPermission.Allow
            && grant.Create == AccessGrantPermission.Allow && grant.Delete == AccessGrantPermission.Allow
            && grant.Correct == AccessGrantPermission.Unset;

        private static int Count(AccessGrant g, AccessGrantPermission p) =>
            (g.Read == p ? 1 : 0) + (g.Update == p ? 1 : 0) + (g.Create == p ? 1 : 0)
            + (g.Correct == p ? 1 : 0) + (g.Delete == p ? 1 : 0) + (g.Invoke == p ? 1 : 0);

        /// <summary>Parses a grant (string or object) and checks its shape for the target.</summary>
        public bool TryParseGrantFor(object raw, GrantTarget target, out AccessGrant grant, out string error)
        {
            if (!SecurityGrantHelpers.TryParseGrant(raw, out grant, out error)) return false;
            error = ValidateGrantShape(grant, target);
            return error == null;
        }

        public bool GrantsEqual(string expected, string actual)
        {
            if (!SecurityGrantHelpers.TryParseGrantString(expected, out AccessGrant e, out _)) return false;
            if (!SecurityGrantHelpers.TryParseGrantString(actual, out AccessGrant a, out _)) return false;
            return SecurityGrantHelpers.GrantToString(e) == SecurityGrantHelpers.GrantToString(a);
        }

        /// <summary>A warning when another entry point (by name) already targets the same object; null otherwise.</summary>
        public string DuplicateEntryPointWarning(IEnumerable<AxSecurityEntryPointReference> entryPoints, AxSecurityEntryPointReference candidate)
        {
            var other = entryPoints?.FirstOrDefault(e => e != null
                && !string.Equals(e.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
                && e.ObjectType == candidate.ObjectType
                && string.Equals(e.ObjectName, candidate.ObjectName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.ObjectChildName ?? "", candidate.ObjectChildName ?? "", StringComparison.OrdinalIgnoreCase));
            return other == null ? null
                : "Entry point '" + candidate.Name + "' targets the same " + candidate.ObjectType + " '" + candidate.ObjectName
                    + (string.IsNullOrEmpty(candidate.ObjectChildName) ? "" : "." + candidate.ObjectChildName)
                    + "' as entry point '" + other.Name + "'. Keep one entry point per target (change the grant of '" + other.Name + "' instead).";
        }

        public bool TryParseGrant(string value, out AccessGrant grant, out string error) =>
            SecurityGrantHelpers.TryParseGrantString(value, out grant, out error);

        public string GrantToString(AccessGrant grant) => SecurityGrantHelpers.GrantToString(grant);
    }
}
