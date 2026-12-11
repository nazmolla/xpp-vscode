using System;
using System.Collections.Generic;
using System.Linq;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>License and permission rules of menu items, shared by the menu item and menu item extension handlers.</summary>
    public interface IMenuItemLicenseRules
    {
        /// <summary>The license values standard menu items use.</summary>
        IReadOnlyList<string> StandardLicenses { get; }

        /// <summary>Error for a license value no standard menu item uses; null when fine.</summary>
        string LicenseValueError(string property, string value);

        /// <summary>Warning when the maintain license ranks below the view license; null when fine.</summary>
        string LicenseOrderWarning(string view, string maintain);

        /// <summary>The value of a license or permission property of a menu item (null when the platform lacks it).</summary>
        string Read(object item, string property);

        /// <summary>The *Permissions properties set to something other than Auto ("ReadPermissions=No").</summary>
        IEnumerable<string> SetPermissions(object item);
    }

    /// <summary>
    /// From a survey of the 18,423 standard menu items (10.0.2790.108): licenses are only None, SelfServe, Task, Universal,
    /// Activity, Enterprise or Server, and the *Permissions properties stay Auto on action and output items.
    /// </summary>
    public sealed class MenuItemLicenseRules : IMenuItemLicenseRules
    {
        private static readonly string[] Licenses = { "None", "SelfServe", "Task", "Universal", "Activity", "Enterprise", "Server" };

        private static readonly string[] PermissionProperties =
            { "ReadPermissions", "UpdatePermissions", "CreatePermissions", "CorrectPermissions", "DeletePermissions" };

        public IReadOnlyList<string> StandardLicenses => Licenses;

        /// <summary>Project, Finance, SCM, HR, Commerce, Functional exist on the enum but no standard menu item uses them.</summary>
        public string LicenseValueError(string property, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || Licenses.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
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

        /// <summary>Standard: ~25 of 18,423 items have both licenses set with maintain below view.</summary>
        public string LicenseOrderWarning(string view, string maintain)
        {
            if (Rank(view) == 0 || Rank(maintain) == 0 || Rank(maintain) >= Rank(view)) return null;
            return "MaintainUserLicense " + maintain + " ranks below ViewUserLicense " + view
                + ": maintaining an item normally needs at least the license of viewing it (usual pair: View Universal, Maintain Enterprise).";
        }

        public string Read(object item, string property) =>
            item?.GetType().GetProperty(property)?.GetValue(item)?.ToString();

        public IEnumerable<string> SetPermissions(object item) =>
            PermissionProperties.Where(p => { string v = Read(item, p); return !string.IsNullOrEmpty(v) && v != "Auto"; })
                .Select(p => p + "=" + Read(item, p));
    }
}
