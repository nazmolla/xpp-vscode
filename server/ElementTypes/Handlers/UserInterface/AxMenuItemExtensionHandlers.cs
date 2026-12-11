using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// Generic SOLID extension rule set for <see cref="AxMenuItemDisplayExtension"/>,
    /// <see cref="AxMenuItemActionExtension"/>, and <see cref="AxMenuItemOutputExtension"/>.
    /// Enforces <see cref="ExtensionModificationCatalog"/> allow-lists and validates modified
    /// <c>Object</c>, <c>ReportDesign</c>, and <c>EnumTypeParameter</c>/<c>EnumParameter</c> references.
    /// </summary>
    public sealed class MenuItemExtensionRuleSet<TExt, TBase> : IExtensionRuleSet<TExt, TBase>
        where TExt : AxMenuItemExtension
        where TBase : AxMenuItem
    {
        private readonly Func<IMetadataProvider, string, TBase> _baseReader;
        private readonly ExtensionModificationCatalog _catalog;
        private readonly IMenuItemLicenseRules _licenses;

        public MenuItemExtensionRuleSet(
            string extensionObjectType,
            string baseObjectType,
            Func<IMetadataProvider, string, TBase> baseReader,
            IMenuItemLicenseRules licenses,
            ExtensionModificationCatalog catalog = null)
        {
            _licenses = licenses ?? throw new ArgumentNullException(nameof(licenses));
            ExtensionObjectType = extensionObjectType ?? throw new ArgumentNullException(nameof(extensionObjectType));
            BaseObjectType = baseObjectType ?? throw new ArgumentNullException(nameof(baseObjectType));
            _baseReader = baseReader ?? throw new ArgumentNullException(nameof(baseReader));
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType { get; }
        public string BaseObjectType { get; }
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications(ExtensionObjectType);

        public IReadOnlyList<ValidationIssue> ValidateExtension(TExt candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", ExtensionObjectType + " candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", ExtensionObjectType + " name must be '<BaseMenuItem>.<Suffix>'."));
                return issues;
            }

            TBase baseItem = provider == null ? null : _baseReader(provider, baseName);
            if (baseItem == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base " + BaseObjectType + " '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseItem, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(TExt candidate, TBase baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            var modMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name)) continue;
                if (!allowed.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by " + ExtensionObjectType + ".",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    continue;
                }
                modMap[mod.Name.Trim()] = mod.Value;
            }

            foreach (string prop in new[] { "ViewUserLicense", "MaintainUserLicense" })
            {
                string err = modMap.TryGetValue(prop, out string lic) ? _licenses.LicenseValueError(prop, lic) : null;
                if (err != null)
                    issues.Add(new ValidationIssue("PropertyModifications[" + prop + "]", err, allowedValues: _licenses.StandardLicenses));
            }

            // Validate effective Object & ReportDesign if modified
            bool modifiedObject = modMap.TryGetValue("Object", out string newObject);
            bool modifiedDesign = modMap.TryGetValue("ReportDesign", out string newReportDesign);
            if (modifiedObject || modifiedDesign)
            {
                string effectiveObj = modifiedObject ? newObject : baseElement.Object;
                string effectiveDesign = modifiedDesign ? newReportDesign : baseElement.ReportDesign;
                AxMenuItemHandler<TBase>.ValidateMenuItemTargetObject(
                    baseElement.ObjectType,
                    effectiveObj,
                    effectiveDesign,
                    modifiedObject ? "PropertyModifications[Object]" : "Object",
                    modifiedDesign ? "PropertyModifications[ReportDesign]" : "ReportDesign",
                    provider,
                    issues);
            }

            // Validate effective EnumTypeParameter & EnumParameter if modified
            bool modifiedEnumType = modMap.TryGetValue("EnumTypeParameter", out string newEnumType);
            bool modifiedEnumVal = modMap.TryGetValue("EnumParameter", out string newEnumVal);
            if (modifiedEnumType || modifiedEnumVal)
            {
                string effectiveEnumType = modifiedEnumType ? newEnumType : baseElement.EnumTypeParameter;
                string effectiveEnumVal = modifiedEnumVal ? newEnumVal : baseElement.EnumParameter;
                if (!string.IsNullOrWhiteSpace(effectiveEnumType))
                {
                    AxMenuItemHandler<TBase>.ValidateEnumParameterPair(
                        effectiveEnumType,
                        effectiveEnumVal,
                        "PropertyModifications[EnumTypeParameter]",
                        "PropertyModifications[EnumParameter]",
                        provider,
                        issues);
                }
                else if (!string.IsNullOrWhiteSpace(effectiveEnumVal))
                {
                    issues.Add(new ValidationIssue("PropertyModifications[EnumParameter]", "EnumParameter requires EnumTypeParameter to be set on the menu item or extension."));
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// Shared generic SOLID handler base for menu item extension types providing full <c>Create</c>, <c>Update</c>, and <c>Read</c>.
    /// </summary>
    public abstract class AxMenuItemExtensionHandler<TExt, TBase> : ElementHandler<TExt>
        where TExt : AxMenuItemExtension
        where TBase : AxMenuItem
    {
        protected AxMenuItemExtensionHandler(
            string extensionObjectType,
            string baseObjectType,
            Func<IMetadataProvider> providerAccessor,
            Func<IMetadataProvider, string, TBase> baseReader,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            ExtensionModificationCatalog extensionCatalog = null,
            MenuItemExtensionRuleSet<TExt, TBase> ruleSet = null,
            IElementTemplate<TExt> template = null)
            : base(
                extensionObjectType,
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<TExt>(extensionObjectType),
                schemaValidator,
                graphMapper,
                validatorRunner,
                extensionRules: ruleSet ?? new MenuItemExtensionRuleSet<TExt, TBase>(extensionObjectType, baseObjectType, baseReader, licenses, extensionCatalog))
        {
        }

        protected override void EnrichReadResult(TExt element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
        }

        protected override void OnAfterCommit(TExt committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            var mods = (committed.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                .Where(m => m != null && !string.IsNullOrWhiteSpace(m.Name)).ToDictionary(m => m.Name, m => m.Value, StringComparer.OrdinalIgnoreCase);
            if (mods.ContainsKey("ViewUserLicense") || mods.ContainsKey("MaintainUserLicense"))
                reportLines.Add("WARNING: changing the license of a menu item changes the license every role that grants it needs "
                    + "(no standard menu item extension does this). Prefer a new menu item with its own license.");
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemDisplayExtension"/> (<c>IMetadataProvider.MenuItemDisplayExtensions</c>).</summary>
    public sealed class AxMenuItemDisplayExtensionHandler : AxMenuItemExtensionHandler<AxMenuItemDisplayExtension, AxMenuItemDisplay>
    {
        public AxMenuItemDisplayExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            ExtensionModificationCatalog extensionCatalog = null,
            MenuItemExtensionRuleSet<AxMenuItemDisplayExtension, AxMenuItemDisplay> ruleSet = null,
            IElementTemplate<AxMenuItemDisplayExtension> template = null)
            : base(
                "AxMenuItemDisplayExtension",
                "AxMenuItemDisplay",
                providerAccessor,
                (p, name) => p.MenuItemDisplays.Read(name),
                schemaValidator,
                graphMapper,
                validatorRunner,
                licenses,
                extensionCatalog,
                ruleSet,
                template)
        {
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemActionExtension"/> (<c>IMetadataProvider.MenuItemActionExtensions</c>).</summary>
    public sealed class AxMenuItemActionExtensionHandler : AxMenuItemExtensionHandler<AxMenuItemActionExtension, AxMenuItemAction>
    {
        public AxMenuItemActionExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            ExtensionModificationCatalog extensionCatalog = null,
            MenuItemExtensionRuleSet<AxMenuItemActionExtension, AxMenuItemAction> ruleSet = null,
            IElementTemplate<AxMenuItemActionExtension> template = null)
            : base(
                "AxMenuItemActionExtension",
                "AxMenuItemAction",
                providerAccessor,
                (p, name) => p.MenuItemActions.Read(name),
                schemaValidator,
                graphMapper,
                validatorRunner,
                licenses,
                extensionCatalog,
                ruleSet,
                template)
        {
        }
    }

    /// <summary>First-class SOLID handler for <see cref="AxMenuItemOutputExtension"/> (<c>IMetadataProvider.MenuItemOutputExtensions</c>).</summary>
    public sealed class AxMenuItemOutputExtensionHandler : AxMenuItemExtensionHandler<AxMenuItemOutputExtension, AxMenuItemOutput>
    {
        public AxMenuItemOutputExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IMenuItemLicenseRules licenses,
            ExtensionModificationCatalog extensionCatalog = null,
            MenuItemExtensionRuleSet<AxMenuItemOutputExtension, AxMenuItemOutput> ruleSet = null,
            IElementTemplate<AxMenuItemOutputExtension> template = null)
            : base(
                "AxMenuItemOutputExtension",
                "AxMenuItemOutput",
                providerAccessor,
                (p, name) => p.MenuItemOutputs.Read(name),
                schemaValidator,
                graphMapper,
                validatorRunner,
                licenses,
                extensionCatalog,
                ruleSet,
                template)
        {
        }
    }
}
