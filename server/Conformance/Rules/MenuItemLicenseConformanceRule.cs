using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>Licenses and *Permissions of menu items, judged by the license rules the menu item handlers use (issue #21).</summary>
    public sealed class MenuItemLicenseConformanceRule : IConformanceRule
    {
        public const string License = "menu-item-license";
        public const string LicenseOrder = "menu-item-license-order";
        public const string Permissions = "menu-item-permissions";

        private readonly IMenuItemLicenseRules _licenses;

        public MenuItemLicenseConformanceRule(IMenuItemLicenseRules licenses)
        {
            _licenses = licenses ?? throw new ArgumentNullException(nameof(licenses));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { License, LicenseOrder, Permissions };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxMenuItem item)) return;
            AxMenuItem template = NewItem(item);

            foreach (string property in new[] { "ViewUserLicense", "MaintainUserLicense" })
            {
                string error = _licenses.LicenseValueError(property, _licenses.Read(item, property));
                if (error == null) continue;
                // The value a new menu item of this kind gets (the most common standard pair).
                string standard = _licenses.Read(template, property);
                findings.Add(new ConformanceFinding(License, ConformanceSeverity.Error, property, error,
                    "0 of 18,423 standard menu items use Project, Finance, SCM, HR, Commerce or Functional; most set View Universal / Maintain Enterprise",
                    "Safe: set " + property + " to " + standard + " (the standard default; the license decides which users can be granted the item).",
                    () => { Set(item, property, standard); return property + " = " + standard; }));
            }

            string order = _licenses.LicenseOrderWarning(_licenses.Read(item, "ViewUserLicense"), _licenses.Read(item, "MaintainUserLicense"));
            if (order != null)
                findings.Add(new ConformanceFinding(LicenseOrder, ConformanceSeverity.Warning, "MaintainUserLicense", order,
                    "maintain below view on ~25 of 18,423 standard menu items",
                    "Manual: set the licenses the item needs (usually View Universal, Maintain Enterprise)."));

            if (item is AxMenuItemDisplay) return;
            var set = _licenses.SetPermissions(item).ToList();
            if (set.Count == 0) return;
            int denied = set.Count(s => s.EndsWith("=No", StringComparison.OrdinalIgnoreCase));
            string kind = item is AxMenuItemAction ? "action" : "output";
            findings.Add(new ConformanceFinding(Permissions, denied > 1 ? ConformanceSeverity.Error : ConformanceSeverity.Warning, set[0].Split('=')[0],
                string.Join(", ", set) + " on an " + kind + " menu item: standard " + kind + " items leave the *Permissions properties at Auto and control access with the privilege grant.",
                "no standard action item sets more than one *Permissions to No; UpdatePermissions 0 of 4,522 action items",
                "Safe: set " + string.Join(", ", set.Select(s => s.Split('=')[0])) + " back to Auto.",
                () =>
                {
                    foreach (string s in set) Set(item, s.Split('=')[0], "Auto");
                    return string.Join(", ", set.Select(s => s.Split('=')[0] + " = Auto"));
                }));
        }

        private static AxMenuItem NewItem(AxMenuItem item) =>
            item is AxMenuItemAction ? VsTemplateDefaults.CreateMenuItemAction("Template")
            : item is AxMenuItemOutput ? (AxMenuItem)VsTemplateDefaults.CreateMenuItemOutput("Template")
            : VsTemplateDefaults.CreateMenuItemDisplay("Template");

        private static void Set(object item, string property, string value)
        {
            var prop = item.GetType().GetProperty(property);
            if (prop == null || !prop.CanWrite) return;
            prop.SetValue(item, prop.PropertyType.IsEnum ? Enum.Parse(prop.PropertyType, value, true) : value);
        }
    }
}
