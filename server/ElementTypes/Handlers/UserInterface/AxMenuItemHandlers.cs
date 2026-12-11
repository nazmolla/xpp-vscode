using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// Shared generic SOLID handler base for all 3 menu item types (<see cref="AxMenuItemDisplay"/>,
    /// <see cref="AxMenuItemAction"/>, <see cref="AxMenuItemOutput"/>), providing full <c>Create</c>,
    /// <c>Update</c> (closing the missing <c>Update</c> gap), <c>Read</c>, and complete target reference validation.
    /// </summary>
    public abstract class AxMenuItemHandler<TAx> : ElementHandler<TAx> where TAx : AxMenuItem
    {
        private readonly IMenuItemLicenseRules _licenses;
        private readonly IClassHierarchy _classes;

        protected AxMenuItemHandler(
            string objectType,
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            IClassHierarchy classes,
            IElementTemplate<TAx> template = null)
            : base(
                objectType,
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<TAx>(objectType),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _licenses = licenses ?? throw new ArgumentNullException(nameof(licenses));
            _classes = classes ?? throw new ArgumentNullException(nameof(classes));
        }

        // Notes about defaults filled in during validation, reported after the save. Writes run one at a time (bridge lock).
        private readonly List<string> _notes = new List<string>();

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            TAx candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            _notes.Clear();

            ValidateKindRules(candidate, provider, issues);

            // 1. Validate Object & ReportDesign for ObjectType
            if (!string.IsNullOrWhiteSpace(candidate.Object))
            {
                ValidateMenuItemTargetObject(
                    candidate.ObjectType,
                    candidate.Object,
                    candidate.ReportDesign,
                    "Object",
                    "ReportDesign",
                    provider,
                    issues);
            }
            else if (!string.IsNullOrWhiteSpace(candidate.ReportDesign))
            {
                issues.Add(new ValidationIssue("ReportDesign", "ReportDesign '" + candidate.ReportDesign + "' requires 'Object' to name an AxReport."));
            }

            // 2. Validate EnumTypeParameter & EnumParameter
            if (!string.IsNullOrWhiteSpace(candidate.EnumTypeParameter))
            {
                ValidateEnumParameterPair(
                    candidate.EnumTypeParameter,
                    candidate.EnumParameter,
                    "EnumTypeParameter",
                    "EnumParameter",
                    provider,
                    issues);
            }
            else if (!string.IsNullOrWhiteSpace(candidate.EnumParameter))
            {
                issues.Add(new ValidationIssue("EnumParameter", "EnumParameter '" + candidate.EnumParameter + "' requires 'EnumTypeParameter'."));
            }

            // 3. Validate Query
            if (!string.IsNullOrWhiteSpace(candidate.Query) && !provider.Queries.Exists(candidate.Query))
                issues.Add(new ValidationIssue("Query", "Query '" + candidate.Query + "' not found."));

            // 4. Validate LinkedPermissionObject
            if (!string.IsNullOrWhiteSpace(candidate.LinkedPermissionObject))
            {
                ValidateLinkedPermission(
                    candidate.LinkedPermissionType,
                    candidate.LinkedPermissionObject,
                    provider,
                    issues);
            }

            // 5. Validate ConfigurationKey, CountryConfigurationKey, FeatureClass
            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.CountryConfigurationKey))
                issues.Add(new ValidationIssue("CountryConfigurationKey", "CountryConfigurationKey '" + candidate.CountryConfigurationKey + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.FeatureClass) && !provider.Classes.Exists(candidate.FeatureClass))
                issues.Add(new ValidationIssue("FeatureClass", "FeatureClass '" + candidate.FeatureClass + "' not found in Classes."));

            // 6. Licenses: only the values standard menu items use.
            foreach (string prop in new[] { "ViewUserLicense", "MaintainUserLicense" })
            {
                string err = _licenses.LicenseValueError(prop, _licenses.Read(candidate, prop));
                if (err != null) issues.Add(new ValidationIssue(prop, err, allowedValues: _licenses.StandardLicenses));
            }

            return issues;
        }

        /// <summary>
        /// Rules per menu item kind, from the standard survey: output items run a class or an SSRS report (Class 1,036,
        /// SSRSReport 389, Form 0 of 1,435) and SSRS output items name a design (388 of 389); no display item uses
        /// ObjectType Page (0 of 18,423); action items name an Object (4,475 of 4,522) and their class needs a static main.
        /// </summary>
        private void ValidateKindRules(TAx candidate, IMetadataProvider provider, List<ValidationIssue> issues)
        {
            if (candidate is AxMenuItemDisplay && candidate.ObjectType == MenuItemObjectType.Page)
                issues.Add(new ValidationIssue("ObjectType", "ObjectType Page is not used by display menu items (no standard item does). "
                    + "Use Form (default) for a form, or Class, Query or CueGroup."));

            if (candidate is AxMenuItemOutput && candidate.ObjectType != MenuItemObjectType.Class && candidate.ObjectType != MenuItemObjectType.SSRSReport)
                issues.Add(new ValidationIssue("ObjectType", "An output menu item runs a class (ObjectType Class, a controller with a static main(Args)) "
                    + "or a report (ObjectType SSRSReport with ReportDesign); ObjectType " + candidate.ObjectType + " is not used by output items.",
                    allowedValues: new[] { "Class", "SSRSReport" }));

            if (candidate is AxMenuItemAction && string.IsNullOrWhiteSpace(candidate.Object))
                issues.Add(new ValidationIssue("Object", "An action menu item needs Object: the class it runs (ObjectType Class, a class with a static main(Args))."));

            if (candidate is AxMenuItemAction && candidate.ObjectType == MenuItemObjectType.Class && !string.IsNullOrWhiteSpace(candidate.Object)
                && provider.Classes.Exists(candidate.Object.Trim()) && !HasMain(provider, candidate.Object.Trim()))
                issues.Add(new ValidationIssue("Object", "Class '" + candidate.Object.Trim() + "' has no static main(Args) method, so the action menu item cannot run it. "
                    + "Point Object at the controller or runnable class (with public static void main(Args _args)) or add main to the class."));

            if (candidate is AxMenuItemOutput && candidate.ObjectType == MenuItemObjectType.SSRSReport
                && !string.IsNullOrWhiteSpace(candidate.Object) && string.IsNullOrWhiteSpace(candidate.ReportDesign))
            {
                string obj = candidate.Object.Trim();
                AxReport report = provider.Reports.Read(obj);
                if (report != null)
                {
                    var designs = (report.Designs ?? Enumerable.Empty<AxReportDesign>()).Where(d => !string.IsNullOrEmpty(d?.Name)).Select(d => d.Name).ToList();
                    if (designs.Count == 1)
                    {
                        candidate.ReportDesign = designs[0];
                        _notes.Add("ReportDesign set to " + designs[0] + " (the report's only design).");
                    }
                    else
                    {
                        issues.Add(new ValidationIssue("ReportDesign", "An SSRS output menu item needs ReportDesign: the design of report '" + obj + "' it prints.",
                            allowedValues: designs));
                    }
                }
            }
        }

        private bool HasMain(IMetadataProvider provider, string className)
        {
            var chain = _classes.MetadataChain(provider, className, out bool complete);
            if (chain.Any(cls => cls.Methods != null && cls.Methods.Any(m => string.Equals(m?.Name, "main", StringComparison.OrdinalIgnoreCase))))
                return true;
            return !complete; // a kernel or unreadable base class: leave it to the compiler
        }

        protected override void OnAfterCommit(TAx committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            reportLines.AddRange(_notes);
            _notes.Clear();
            string order = _licenses.LicenseOrderWarning(_licenses.Read(committed, "ViewUserLicense"), _licenses.Read(committed, "MaintainUserLicense"));
            if (order != null) reportLines.Add("WARNING: " + order);
            if (!(committed is AxMenuItemDisplay))
            {
                var set = _licenses.SetPermissions(committed).ToList();
                if (set.Count > 0)
                    reportLines.Add("WARNING: " + string.Join(", ", set) + " on an " + (committed is AxMenuItemAction ? "action" : "output")
                        + " menu item: standard action and output items leave the *Permissions properties at Auto; control access with the privilege grant instead.");
            }
        }

        protected override IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            TAx candidate,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate)
        {
            if (candidate == null || provider?.Classes == null || candidate.ObjectType != MenuItemObjectType.Class || string.IsNullOrWhiteSpace(candidate.Object))
                return null;

            string clsName = candidate.Object.Trim();
            AxClass cls = provider.Classes.Read(clsName);
            if (cls?.Methods == null || cls.Methods.Count == 0)
                return null;

            // Uncompiled custom classes read from source XML do not have XppMetadata header fields (IsStatic, Parameters)
            // populated until xppc runs; hydrate them from XppSignature on an overlaid copy so AxMenuItemOutputValidator validates main(Args) accurately!
            bool anyHydrated = false;
            var copy = ObjectCloner.MakeCopy(cls);
            foreach (var m in copy.Methods)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Source) || m.Parameters.Count > 0 || m.IsStatic)
                    continue;
                var sig = XppSignature.Parse(m.Source);
                if (sig == null) continue;
                m.IsStatic = sig.IsStatic;
                m.IsFinal = sig.IsFinal;
                m.IsAbstract = sig.IsAbstract;
                if (Enum.TryParse<CompilerVisibility>(sig.Access, ignoreCase: true, out var vis))
                    m.Visibility = vis;
                for (int i = 0; i < sig.ParameterTypes.Count; i++)
                {
                    string pType = sig.ParameterTypes[i];
                    string pName = i < sig.ParameterNames.Count && !string.IsNullOrWhiteSpace(sig.ParameterNames[i])
                        ? sig.ParameterNames[i]
                        : "p" + i;
                    CompilerBaseType baseType = CompilerBaseType.Class;
                    if (string.Equals(pType, "str", StringComparison.OrdinalIgnoreCase)) baseType = CompilerBaseType.String;
                    else if (string.Equals(pType, "int", StringComparison.OrdinalIgnoreCase)) baseType = CompilerBaseType.Int32;
                    else if (string.Equals(pType, "int64", StringComparison.OrdinalIgnoreCase)) baseType = CompilerBaseType.Int64;
                    else if (string.Equals(pType, "real", StringComparison.OrdinalIgnoreCase)) baseType = CompilerBaseType.Real;
                    else if (string.Equals(pType, "boolean", StringComparison.OrdinalIgnoreCase)) baseType = CompilerBaseType.Enum;
                    else if (provider.Tables?.Exists(pType) == true) baseType = CompilerBaseType.Record;
                    else if (provider.Enums?.Exists(pType) == true) baseType = CompilerBaseType.Enum;
                    else if (provider.Edts?.Exists(pType) == true) baseType = CompilerBaseType.ExtendedDataType;

                    m.Parameters.Add(new AxMethodParameter
                    {
                        Name = pName,
                        Type = baseType,
                        TypeName = pType
                    });
                }
                anyHydrated = true;
            }

            if (!anyHydrated)
                return null;

            var clsModel = provider.Classes.GetModelInfo(clsName)?.FirstOrDefault();
            return new[] { new OverlayEntry("AxClass", clsName, copy, clsModel) };
        }

        internal static void ValidateMenuItemTargetObject(
            MenuItemObjectType objectType,
            string targetObject,
            string reportDesign,
            string objectPath,
            string reportDesignPath,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(targetObject) || provider == null)
                return;

            string obj = targetObject.Trim();
            switch (objectType)
            {
                case MenuItemObjectType.Form:
                    if (!provider.Forms.Exists(obj))
                        issues.Add(new ValidationIssue(objectPath, "AxForm '" + obj + "' not found for ObjectType=Form."));
                    break;

                case MenuItemObjectType.Class:
                    if (!DataModelReferenceLookup.ClassExists(provider, obj))
                        issues.Add(new ValidationIssue(objectPath, "AxClass '" + obj + "' not found for ObjectType=Class."));
                    break;

                case MenuItemObjectType.Query:
                    if (!provider.Queries.Exists(obj))
                        issues.Add(new ValidationIssue(objectPath, "AxQuery '" + obj + "' not found for ObjectType=Query."));
                    break;

#pragma warning disable CS0612 // Legacy InfoPart / FormPart MenuItemObjectType enum members remain valid in metadata XML.
                case MenuItemObjectType.InfoPart:
                    if (!provider.InfoParts.Exists(obj))
                        issues.Add(new ValidationIssue(objectPath, "AxInfoPart '" + obj + "' not found for ObjectType=InfoPart."));
                    break;

                case MenuItemObjectType.FormPart:
                    if (!provider.FormParts.Exists(obj))
                        issues.Add(new ValidationIssue(objectPath, "AxFormPart '" + obj + "' not found for ObjectType=FormPart."));
                    break;
#pragma warning restore CS0612

                case MenuItemObjectType.CueGroup:
                    if (!provider.PartCueGroups.Exists(obj))
                        issues.Add(new ValidationIssue(objectPath, "AxPartCueGroup '" + obj + "' not found for ObjectType=CueGroup."));
                    break;

                case MenuItemObjectType.SSRSReport:
                {
                    // Support both Object="MyReport" + ReportDesign="Design" AND legacy "MyReport.Design" notation.
                    string reportName = obj;
                    string inlineDesign = null;
                    int dot = obj.IndexOf('.');
                    if (dot > 0 && dot < obj.Length - 1 && !provider.Reports.Exists(obj))
                    {
                        reportName = obj.Substring(0, dot);
                        inlineDesign = obj.Substring(dot + 1);
                    }

                    AxReport report = provider.Reports.Read(reportName);
                    if (report == null)
                    {
                        issues.Add(new ValidationIssue(objectPath, "AxReport '" + reportName + "' not found for ObjectType=SSRSReport."));
                        break;
                    }

                    string designToCheck = !string.IsNullOrWhiteSpace(reportDesign) ? reportDesign.Trim() : inlineDesign;
                    if (!string.IsNullOrWhiteSpace(designToCheck))
                    {
                        var designNames = (report.Designs ?? Enumerable.Empty<AxReportDesign>())
                            .Where(d => d != null && !string.IsNullOrEmpty(d.Name))
                            .Select(d => d.Name)
                            .ToList();

                        if (!designNames.Contains(designToCheck, StringComparer.OrdinalIgnoreCase))
                        {
                            issues.Add(new ValidationIssue(
                                reportDesignPath,
                                "ReportDesign '" + designToCheck + "' does not exist on AxReport '" + reportName + "'.",
                                allowedValues: designNames));
                        }
                    }
                    break;
                }

                case MenuItemObjectType.Page:
                    // URL / web page route — any non-empty target string is valid.
                    break;
            }
        }

        internal static void ValidateEnumParameterPair(
            string enumTypeName,
            string enumValueName,
            string enumTypePath,
            string enumValuePath,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(enumTypeName) || provider == null)
                return;

            AxEnum axEnum = DataModelReferenceLookup.ReadEnum(provider, enumTypeName);
            if (axEnum == null)
            {
                issues.Add(new ValidationIssue(enumTypePath, "AxEnum '" + enumTypeName + "' not found in Enums."));
                return;
            }

            if (string.IsNullOrWhiteSpace(enumValueName))
                return;

            var validValues = new HashSet<string>(
                (axEnum.EnumValues ?? Enumerable.Empty<AxEnumValue>()).Where(v => v != null && !string.IsNullOrEmpty(v.Name)).Select(v => v.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.EnumExtensions.GetPrimaryKeys(), axEnum.Name))
            {
                var ext = provider.EnumExtensions.Read(extKey);
                if (ext?.EnumValues == null) continue;
                foreach (var v in ext.EnumValues)
                    if (v != null && !string.IsNullOrEmpty(v.Name)) validValues.Add(v.Name);
            }

            if (!validValues.Contains(enumValueName.Trim()))
            {
                issues.Add(new ValidationIssue(
                    enumValuePath,
                    "EnumParameter '" + enumValueName + "' is not a member of enum '" + axEnum.Name + "' or its extensions.",
                    allowedValues: validValues.OrderBy(v => v, StringComparer.Ordinal).ToList()));
            }
        }

        private static void ValidateLinkedPermission(
            LinkedPermissionType_ITxt permType,
            string permObject,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            string target = permObject.Trim();
            switch (permType)
            {
                case LinkedPermissionType_ITxt.Form:
                    if (!provider.Forms.Exists(target))
                        issues.Add(new ValidationIssue("LinkedPermissionObject", "Form '" + target + "' not found for LinkedPermissionObject."));
                    break;

                case LinkedPermissionType_ITxt.InfoPart:
                    if (!provider.InfoParts.Exists(target))
                        issues.Add(new ValidationIssue("LinkedPermissionObject", "InfoPart '" + target + "' not found for LinkedPermissionObject."));
                    break;

                case LinkedPermissionType_ITxt.Report:
                case LinkedPermissionType_ITxt.SSRSReport:
                    if (!provider.Reports.Exists(target))
                        issues.Add(new ValidationIssue("LinkedPermissionObject", "Report '" + target + "' not found for LinkedPermissionObject."));
                    break;

                case LinkedPermissionType_ITxt.CodePermission:
                    if (!provider.SecurityDirectAccessPermissions.Exists(target)
                        && !provider.SecurityPrivileges.Exists(target)
                        && !provider.Classes.Exists(target))
                    {
                        issues.Add(new ValidationIssue("LinkedPermissionObject", "CodePermission '" + target + "' not found."));
                    }
                    break;

                default:
                    if (!provider.Forms.Exists(target)
                        && !provider.Reports.Exists(target)
                        && !provider.InfoParts.Exists(target)
                        && !provider.Classes.Exists(target)
                        && !provider.SecurityDirectAccessPermissions.Exists(target))
                    {
                        issues.Add(new ValidationIssue("LinkedPermissionObject", "LinkedPermissionObject '" + target + "' not found."));
                    }
                    break;
            }
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemDisplay"/> (<c>IMetadataProvider.MenuItemDisplays</c>).</summary>
    public sealed class AxMenuItemDisplayHandler : AxMenuItemHandler<AxMenuItemDisplay>
    {
        public AxMenuItemDisplayHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            IClassHierarchy classes,
            IElementTemplate<AxMenuItemDisplay> template = null)
            : base("AxMenuItemDisplay", providerAccessor, schemaValidator, graphMapper, validatorRunner, licenses, classes, template)
        {
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemAction"/> (<c>IMetadataProvider.MenuItemActions</c>).</summary>
    public sealed class AxMenuItemActionHandler : AxMenuItemHandler<AxMenuItemAction>
    {
        public AxMenuItemActionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            IClassHierarchy classes,
            IElementTemplate<AxMenuItemAction> template = null)
            : base("AxMenuItemAction", providerAccessor, schemaValidator, graphMapper, validatorRunner, licenses, classes, template)
        {
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemOutput"/> (<c>IMetadataProvider.MenuItemOutputs</c>).</summary>
    public sealed class AxMenuItemOutputHandler : AxMenuItemHandler<AxMenuItemOutput>
    {
        public AxMenuItemOutputHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            IClassHierarchy classes,
            IElementTemplate<AxMenuItemOutput> template = null)
            : base("AxMenuItemOutput", providerAccessor, schemaValidator, graphMapper, validatorRunner, licenses, classes, template)
        {
        }
    }
}
