using System;
using System.Collections.Generic;
using System.Linq;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// License and permission rules for menu items and their extensions, from a survey of the 18,423 standard menu items
    /// (10.0.2790.108): licenses are only None, SelfServe, Task, Universal, Activity, Enterprise or Server, and the
    /// *Permissions properties stay Auto on action and output items.
    /// </summary>
    internal static class MenuItemRules
    {
        internal static readonly string[] StandardLicenses = { "None", "SelfServe", "Task", "Universal", "Activity", "Enterprise", "Server" };

        internal static readonly string[] PermissionProperties =
            { "ReadPermissions", "UpdatePermissions", "CreatePermissions", "CorrectPermissions", "DeletePermissions" };

        /// <summary>Error for a license value no standard menu item uses (Project, Finance, SCM, HR, Commerce, Functional); null when fine.</summary>
        internal static string LicenseValueError(string property, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || StandardLicenses.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
                return null;
            return property + " '" + value + "' is not a menu item license (no standard menu item uses it). Use Universal (Team Members) "
                + "for view access, Enterprise (Operations) or Activity for maintain access, SelfServe, Task, Server (runs without a user license) or None.";
        }

        // Ascending: what a user needs at least.
        private static int Rank(string license)
        {
            switch (license)
            {
                case "SelfServe": return 1;
                case "Task": return 2;
                case "Universal": return 3;
                case "Activity": return 4;
                case "Enterprise": return 5;
                default: return 0;
            }
        }

        /// <summary>Warning when both licenses are set and the maintain license ranks below the view license (standard: ~25 of 18,423).</summary>
        internal static string LicenseOrderWarning(string view, string maintain)
        {
            if (Rank(view) == 0 || Rank(maintain) == 0 || Rank(maintain) >= Rank(view)) return null;
            return "MaintainUserLicense " + maintain + " ranks below ViewUserLicense " + view
                + ": maintaining an item normally needs at least the license of viewing it (usual pair: View Universal, Maintain Enterprise).";
        }

        internal static string Read(object item, string property) =>
            item?.GetType().GetProperty(property)?.GetValue(item)?.ToString();

        /// <summary>Sets an enum property by name (used for template defaults); ignores properties or values this platform lacks.</summary>
        internal static void SetEnum(object item, string property, string value)
        {
            var prop = item?.GetType().GetProperty(property);
            if (prop == null || !prop.CanWrite) return;
            if (prop.PropertyType.IsEnum && Enum.GetNames(prop.PropertyType).Contains(value))
                prop.SetValue(item, Enum.Parse(prop.PropertyType, value));
            else if (prop.PropertyType == typeof(string))
                prop.SetValue(item, value);
        }

        /// <summary>The *Permissions properties set to something other than Auto.</summary>
        internal static IEnumerable<string> SetPermissions(object item) =>
            PermissionProperties.Where(p => { string v = Read(item, p); return !string.IsNullOrEmpty(v) && v != "Auto"; })
                .Select(p => p + "=" + Read(item, p));
    }
}
