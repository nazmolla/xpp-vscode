using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Validation;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Non-generic extension rule contract exposing allowed base-property modifications and base type identity
    /// to <see cref="IMetadataSchemaProvider"/> and <see cref="ISchemaValidator"/>.
    /// </summary>
    public interface IExtensionRuleSet
    {
        string ExtensionObjectType { get; }
        string BaseObjectType { get; }
        IReadOnlyCollection<string> AllowedPropertyModifications { get; }
    }

    /// <summary>
    /// Typed extension rule contract for validating an extension candidate against its base element and provider.
    /// </summary>
    public interface IExtensionRuleSet<in TExt> : IExtensionRuleSet where TExt : class
    {
        IReadOnlyList<ValidationIssue> ValidateExtension(TExt candidate, IMetadataProvider provider);
    }

    /// <summary>
    /// Strongly-typed extension rule contract parameterized by both extension type <typeparamref name="TExt"/>
    /// and base element type <typeparamref name="TBase"/> (ISP/DIP).
    /// </summary>
    public interface IExtensionRuleSet<in TExt, in TBase> : IExtensionRuleSet<TExt>
        where TExt : class
        where TBase : class
    {
        IReadOnlyList<ValidationIssue> ValidateExtension(TExt candidate, TBase baseElement, IMetadataProvider provider);
    }

    /// <summary>
    /// Immutable reflection catalog of property-modification allow-lists read directly from Microsoft's
    /// <c>Microsoft.Dynamics.AX.Metadata.Validation</c> extension validators (zero mutable request state).
    /// </summary>
    public sealed class ExtensionModificationCatalog
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyCollection<string>> _rootPropertyModifications;
        private readonly IReadOnlyCollection<string> _formControlModifications;
        private readonly IReadOnlyCollection<string> _formDataSourceModifications;
        private readonly IReadOnlyCollection<string> _tableFieldModifications;
        private readonly IReadOnlyCollection<string> _viewFieldModifications;
        private readonly IReadOnlyCollection<string> _dataEntityFieldModifications;

        public ExtensionModificationCatalog()
        {
            var validationAsm = typeof(Validator<>).Assembly;

            _formControlModifications = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxFormExtensionValidator", "supportedModificationTypes",
                new[] { "Text", "Label", "HelpText", "Caption", "Visible", "Enabled", "EnableFormRef", "CountryRegionCodes",
                        "Pattern", "PatternVersion", "NeedsRecord", "SaveRecord", "AllowEdit", "NeededPermission", "Style", "DataGroup" });

            _formDataSourceModifications = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxFormExtensionValidator", "dataSourceSupportedModificationTypes",
                new[] { "StartPosition" });

            _tableFieldModifications = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxTableExtensionValidator", "supportedPropertyModification",
                new[] { "CountryRegionCodes", "ExtendedDataType", "GroupPrompt", "HelpText", "Label", "AssetClassification", "Visible", "CountryRegionContextField" });

            _viewFieldModifications = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxViewExtensionValidator", "supportedPropertyModification",
                new[] { "HelpText", "Label" });

            _dataEntityFieldModifications = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxDataEntityViewExtensionValidator", "supportedPropertyModification",
                new[] { "AllowEdit", "AllowEditOnCreate", "Mandatory", "HelpText", "GroupPrompt", "Label", "EnableDataverseSearch" });

            var workflowApprovalMods = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxWorkflowApprovalExtensionValidator", "supportedPropertyModification",
                new[] { "StartedEventHandler", "CanceledEventHandler" });

            var workflowTemplateMods = ReadValidatorStringSet(
                validationAsm, "Microsoft.Dynamics.AX.Metadata.Validation.AxWorkflowTemplateExtensionValidator", "supportedPropertyModification",
                new[] { "CompletedEventHandler", "CanceledEventHandler", "StartedEventHandler" });

            // Root-level PropertyModifications allowed per extension type (verified against Metadata.Validation IL).
            var rootMods = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["AxTableExtension"] = WrapSet(new[]
                {
                    "Label", "SingularLabel", "HelpText", "DeveloperDocumentation", "TitleField1", "TitleField2",
                    "CacheLookup", "TableGroup", "ClusteredIndex", "PrimaryIndex", "ReplacementKey", "SaveDataPerCompany",
                    "SaveDataPerPartition", "CreatedBy", "CreatedDateTime", "CreatedTransactionId", "ModifiedBy",
                    "ModifiedDateTime", "ModifiedTransactionId", "CountryRegionCodes", "CreateRecIdIndex",
                    "FormRef", "ListPageRef", "PreviewPartRef", "ReportRef", "AnalysisVisibility", "AllowRowVersionChangeTracking"
                }),
                ["AxEdtExtension"] = WrapSet(new[]
                {
                    "Label", "HelpText", "CollectionLabel", "FormHelp", "DisplayLength", "Alignment", "DisplayHeight",
                    "NoOfDecimals", "ShowZero", "SignDisplay", "StringSize", "DatabaseStringSize", "CountryRegionCodes",
                    "ButtonImage", "TimeFormat", "TimeHours", "TimeMinute", "TimeSeconds", "TimeSeparator",
                    "DateDay", "DateFormat", "DateMonth", "DateSeparator", "DateYear"
                }),
                ["AxEnumExtension"] = WrapSet(new[] { "Label", "Help", "CountryRegionCodes", "DisplayLength", "Style" }),
                ["AxFormExtension"] = WrapSet(new[] { "Caption", "Pattern", "PatternVersion", "Style", "TitleDataSource", "DataSource" }),
                ["AxViewExtension"] = WrapSet(new[] { "Label", "SingularLabel", "DeveloperDocumentation", "TitleField1", "TitleField2", "FormRef" }),
                ["AxDataEntityViewExtension"] = WrapSet(new[] { "Label", "DeveloperDocumentation", "FormRef", "PrimaryCompanyContext" }),
                ["AxMenuExtension"] = WrapSet(new[] { "Label", "SetCompany" }),
                ["AxMenuItemDisplayExtension"] = WrapSet(new[] { "Label", "HelpText", "Object", "ReportDesign", "CountryRegionCodes", "SubscriberAccessLevel", "MaintainUserLicense", "ViewUserLicense", "MultiSelect", "EnumTypeParameter", "EnumParameter", "NormalImage" }),
                ["AxMenuItemActionExtension"] = WrapSet(new[] { "Label", "HelpText", "Object", "ReportDesign", "CountryRegionCodes", "SubscriberAccessLevel", "MaintainUserLicense", "ViewUserLicense", "MultiSelect", "EnumTypeParameter", "EnumParameter", "NormalImage" }),
                ["AxMenuItemOutputExtension"] = WrapSet(new[] { "Label", "HelpText", "Object", "ReportDesign", "CountryRegionCodes", "SubscriberAccessLevel", "MaintainUserLicense", "ViewUserLicense", "MultiSelect", "EnumTypeParameter", "EnumParameter", "NormalImage" }),
                ["AxQuerySimpleExtension"] = WrapSet(new[] { "Title", "Description", "Form" }),
                ["AxSecurityDutyExtension"] = WrapSet(new[] { "Label", "Description" }),
                ["AxSecurityRoleExtension"] = WrapSet(new[] { "Label", "Description" }),
                ["AxSkillExtension"] = WrapSet(new[] { "Description" }),
                ["AxWorkflowApprovalExtension"] = workflowApprovalMods,
                ["AxWorkflowTemplateExtension"] = workflowTemplateMods,
                ["AxWorkflowTaskExtension"] = WrapSet(new[] { "StartedEventHandler", "CanceledEventHandler", "WorkItemsCreatedEventHandler" }),
                ["AxMapExtension"] = WrapSet(Array.Empty<string>()),
            };

            _rootPropertyModifications = rootMods;
        }

        public IReadOnlyCollection<string> FormControlModifications => _formControlModifications;
        public IReadOnlyCollection<string> FormDataSourceModifications => _formDataSourceModifications;
        public IReadOnlyCollection<string> TableFieldModifications => _tableFieldModifications;
        public IReadOnlyCollection<string> ViewFieldModifications => _viewFieldModifications;
        public IReadOnlyCollection<string> DataEntityFieldModifications => _dataEntityFieldModifications;

        public IReadOnlyCollection<string> GetAllowedRootModifications(string extensionObjectType)
        {
            if (!string.IsNullOrWhiteSpace(extensionObjectType)
                && _rootPropertyModifications.TryGetValue(extensionObjectType, out var allowed))
            {
                return allowed;
            }
            return Array.Empty<string>();
        }

        private static IReadOnlyCollection<string> ReadValidatorStringSet(
            Assembly validationAssembly,
            string validatorFullName,
            string fieldName,
            IEnumerable<string> fallback)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Type validatorType = validationAssembly?.GetType(validatorFullName, throwOnError: false);
                FieldInfo field = validatorType?.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field?.GetValue(null) is IEnumerable<string> values)
                {
                    foreach (string v in values)
                        if (!string.IsNullOrWhiteSpace(v)) set.Add(v);
                }
            }
            catch
            {
                // Fall back to verified platform 10.0.2790.108 allow-list if private field changes name.
            }

            if (set.Count == 0 && fallback != null)
            {
                foreach (string v in fallback)
                    if (!string.IsNullOrWhiteSpace(v)) set.Add(v);
            }

            return WrapSet(set);
        }

        private static IReadOnlyCollection<string> WrapSet(IEnumerable<string> items) =>
            new ReadOnlyCollection<string>(items.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList());
    }
}
