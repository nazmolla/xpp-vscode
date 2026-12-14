using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// The one place that decides which platform validator WARNINGS mean the element is broken and must block a save
    /// (and make xpp_validate_object fail), and which stay advisory. Errors from the validators always block.
    ///
    /// Microsoft's Metadata.Validation logs several "the element does not work" results as warnings, mostly so that
    /// design-time states (workflow elements, action menu items) can still be saved in Visual Studio; the build then
    /// compiles them without complaint (metadata audit 2026-12-11, section 2). An agent has no such design-time state:
    /// an element saved without its provider class or with a class that lacks <c>main</c> never works.
    /// </summary>
    public interface IPlatformDiagnosticPolicy
    {
        /// <summary>True when an error, or a warning that means the element is broken.</summary>
        bool IsBlocking(string validatorName, DiagnosticItem diagnostic, object element, IMetadataProvider provider);

        /// <summary>Short reason appended to a blocking warning, or null.</summary>
        string BlockingReason(DiagnosticItem diagnostic);

        /// <summary>"[Moniker] path: message" (first line, bounded), plus why a warning blocks when <paramref name="blocking"/> is set.</summary>
        string Describe(DiagnosticItem d, bool blocking);
    }

    public sealed class PlatformDiagnosticPolicy : IPlatformDiagnosticPolicy
    {
        private readonly IClassHierarchy _classes;
        private readonly ITableMethodMembers _tableMethods;

        public PlatformDiagnosticPolicy(IClassHierarchy classes, ITableMethodMembers tableMethods)
        {
            _classes = classes ?? throw new ArgumentNullException(nameof(classes));
            _tableMethods = tableMethods ?? throw new ArgumentNullException(nameof(tableMethods));
        }

        /// <summary>Warning monikers that block, with the reason given to the agent.</summary>
        private static readonly Dictionary<string, string> BlockingMonikers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Workflow validators log these through AxWorkflowValidatorBase.LogWorkflowError (an error by name, a warning by
            // severity); the element is unusable without them.
            ["RequiredProperty"] = "the element does not work without this property",
            ["PropertyValueRequired"] = "the element does not work without this property value",
            ["WorkflowApprovalApproveOutcomeRequired"] = "an approval needs an enabled Approve outcome",
            // Not ClassDoesNotImplementInterface / ClassDoesNotInheritFrom: the validator reports them for every class that
            // has not been compiled yet, even correct ones; the workflow handlers check those from metadata themselves.
            // Action menu items (AxMenuItemValidator reports their class checks as warnings, flag 'type != AxMenuItemAction').
            ["MethodDoesNotExistOnClass"] = "the menu item runs the class through its static main(Args)",
            ["MethodMustBeStatic"] = "the menu item runs the class through its static main(Args)",
            ["InvalidMethodSignature"] = "the menu item runs the class through its static main(Args)",
            // String sizes above the platform maximum (AxEdtValidator, AxEdtExtensionValidator, AxTableValidator).
            ["InvalidIntegerValue"] = "the value is outside the range the platform accepts",
        };

        /// <summary>
        /// Validators whose "*DoesNotExist" warnings stay advisory: the form validators use them for custom control and
        /// extension properties resolved at run time (logAsError: false), the table collection validator for DEL_ tables.
        /// </summary>
        private static readonly HashSet<string> AdvisoryReferenceValidators = new HashSet<string>(StringComparer.Ordinal)
        {
            "AxFormValidator", "AxFormExtensionValidator", "AxTableCollectionValidator"
        };

        /// <summary>True when an error, or a warning that means the element is broken.</summary>
        public bool IsBlocking(string validatorName, DiagnosticItem diagnostic, object element, IMetadataProvider provider)
        {
            // A validator that crashed (e.g. a report validator that needs a business logic DLL from a build) says nothing
            // about the element.
            if (string.Equals(diagnostic?.Moniker, "UnhandledMetadataValidationException", StringComparison.Ordinal)) return false;
            // The table validator checks field group members against fields only (as an error); display/edit methods
            // of the table are valid members, as in standard field groups.
            if (string.Equals(diagnostic?.Moniker, "FieldDoesNotExist", StringComparison.Ordinal)
                && IsFieldGroupMethodMember(diagnostic.Path, element, provider))
                return false;
            if (PlatformValidationResult.IsErrorSeverity(diagnostic)) return true;
            if (!PlatformValidationResult.IsWarningSeverity(diagnostic)) return false;
            string moniker = diagnostic.Moniker ?? "";

            if (moniker == "MethodDoesNotExistOnClass" && element is AxMenuItem menuItem
                && IsFrameworkRunClass(menuItem.Object, provider))
                return false;
            if (BlockingMonikers.ContainsKey(moniker)) return true;
            return moniker.EndsWith("DoesNotExist", StringComparison.Ordinal)
                && !AdvisoryReferenceValidators.Contains(validatorName ?? "");
        }

        /// <summary>Short reason appended to a blocking warning, or null.</summary>
        public string BlockingReason(DiagnosticItem diagnostic)
        {
            if (diagnostic == null || !PlatformValidationResult.IsWarningSeverity(diagnostic)) return null;
            string moniker = diagnostic.Moniker ?? "";
            if (BlockingMonikers.TryGetValue(moniker, out string reason)) return reason;
            return moniker.EndsWith("DoesNotExist", StringComparison.Ordinal) ? "the referenced element must exist" : null;
        }

        /// <summary>"[Moniker] path: message" (first line, bounded), plus why a warning blocks when <paramref name="blocking"/> is set.</summary>
        public string Describe(DiagnosticItem d, bool blocking)
        {
            string message = (d.Message ?? "").Split(new[] { '\r', '\n' }, 2)[0].Trim();
            if (message.Length > 300) message = message.Substring(0, 300) + "...";
            return (string.IsNullOrEmpty(d.Moniker) ? "" : "[" + d.Moniker + "] ")
                + (string.IsNullOrEmpty(d.Path) ? "" : d.Path + ": ")
                + message
                + (blocking && BlockingReason(d) is string reason ? " (reported as a warning by the platform, but " + reason + ")" : "")
                + (!blocking && d.Moniker == "FieldDoesNotExist" && (d.Path ?? "").Contains("/FieldGroup")
                    ? " (the member is a display/edit method of the table, which field groups may list: nothing to fix)" : "");
        }

        /// <summary>
        /// A field group member that is a display or edit method of the table (as in standard field groups). The table
        /// validator reports it as a missing field (path ".../FieldGroups/&lt;group&gt;/Fields/&lt;member&gt;/DataField").
        /// </summary>
        private bool IsFieldGroupMethodMember(string path, object element, IMetadataProvider provider)
        {
            string table = element is AxTable t ? t.Name
                : element is AxTableExtension ext ? ext.Name?.Split('.')[0]
                : null;
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(path)) return false;
            string[] parts = path.Split('/');
            int fields = Array.FindLastIndex(parts, p => p == "Fields");
            if (fields < 2 || fields + 1 >= parts.Length || !parts[fields - 2].StartsWith("FieldGroup", StringComparison.Ordinal)) return false;
            return _tableMethods.IsTableMethod(provider, table, parts[fields + 1], element as AxTable);
        }

        /// <summary>
        /// A class an action menu item may point at without its own main: main inherited from a base class, custom API
        /// classes (ICustomAPI / [CustomAPI]) and Copilot chat actions (SysCopilotChatAction), which their frameworks run.
        /// Standard: of 4,498 class action items 4,357 have main on the class, 63 are custom API or Copilot action classes,
        /// 11 have neither.
        /// </summary>
        private bool IsFrameworkRunClass(string className, IMetadataProvider provider)
        {
            if (string.IsNullOrEmpty(className) || provider?.Classes == null) return false;
            var chain = _classes.MetadataChain(provider, className, out bool complete);
            foreach (AxClass cls in chain)
            {
                if (string.Equals(cls.Name, "SysCopilotChatAction", StringComparison.OrdinalIgnoreCase)) return true;
                if (cls.Methods != null && cls.Methods.Contains("main")) return true;
                if (cls.Implements != null && cls.Implements.Any(i => string.Equals(i, "ICustomAPI", StringComparison.OrdinalIgnoreCase)))
                    return true;
                if (cls.Attributes != null && cls.Attributes.Any(a => a?.Name != null
                        && (a.Name.StartsWith("CustomAPI", StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith("SysCopilotChat", StringComparison.OrdinalIgnoreCase))))
                    return true;
            }
            // The chain stops at a class that can't be read; SysCopilotChatAction counts by name.
            string unread = complete ? null : chain.Count == 0 ? className : chain[chain.Count - 1].Extends;
            return string.Equals(unread, "SysCopilotChatAction", StringComparison.OrdinalIgnoreCase);
        }
    }
}
