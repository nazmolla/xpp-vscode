using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// Extension rule set for <see cref="AxEdtExtension"/> enforcing Microsoft Learn &amp; <c>AxEdtExtensionValidator</c> rules:
    /// - <c>&lt;BaseEdt&gt;.&lt;Suffix&gt;</c> naming &amp; base EDT existence
    /// - <see cref="ExtensionModificationCatalog"/> allowed root property modifications
    /// - <c>StringSize</c> modification is ONLY allowed when base is <see cref="AxEdtString"/> with NO <c>Extends</c> parent,
    ///   and <c>newStringSize &gt;= base.StringSize</c>
    /// - <c>NoOfDecimals</c> modification is ONLY allowed when base is <see cref="AxEdtReal"/> with NO <c>Extends</c> parent
    /// </summary>
    public sealed class EdtExtensionRuleSet : IExtensionRuleSet<AxEdtExtension, AxEdt>
    {
        private readonly ExtensionModificationCatalog _catalog;

        public EdtExtensionRuleSet(ExtensionModificationCatalog catalog = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxEdtExtension";
        public string BaseObjectType => "AxEdt";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxEdtExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxEdtExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxEdtExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxEdtExtension name must be '<BaseEdt>.<Suffix>' (e.g. 'Name.MyExtension')."));
                return issues;
            }

            AxEdt baseEdt = provider?.Edts?.Read(baseName);
            if (baseEdt == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxEdt '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseEdt, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxEdtExtension candidate, AxEdt baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null)
                return issues;

            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);

            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name))
                    continue;

                string propName = mod.Name.Trim();
                string mPath = "PropertyModifications[" + propName + "]";

                if (!allowed.Contains(propName))
                {
                    issues.Add(new ValidationIssue(
                        mPath,
                        "Property '" + propName + "' cannot be modified by AxEdtExtension.",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    continue;
                }

                if (string.Equals(propName, "StringSize", StringComparison.OrdinalIgnoreCase))
                {
                    if (!(baseElement is AxEdtString baseStr))
                    {
                        issues.Add(new ValidationIssue(
                            mPath,
                            "StringSize can only be modified when the base EDT is an AxEdtString ('" + baseElement.Name + "' is " + baseElement.GetType().Name + ")."));
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(baseStr.Extends))
                    {
                        issues.Add(new ValidationIssue(
                            mPath,
                            "StringSize cannot be modified on '" + baseStr.Name + "' because it extends '" + baseStr.Extends
                            + "'. Modify StringSize on the root parent EDT '" + ResolveRootEdtName(baseStr, provider) + "' instead."));
                        continue;
                    }

                    if (!int.TryParse(mod.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int newSize))
                    {
                        issues.Add(new ValidationIssue(mPath, "StringSize must be a valid 32-bit integer (got '" + mod.Value + "').", "integer"));
                        continue;
                    }

                    if (newSize < baseStr.StringSize)
                    {
                        issues.Add(new ValidationIssue(
                            mPath,
                            "StringSize (" + newSize + ") cannot be smaller than base EDT '" + baseStr.Name + "' StringSize (" + baseStr.StringSize
                            + "); shrinking an EDT would truncate database columns."));
                    }
                }
                else if (string.Equals(propName, "NoOfDecimals", StringComparison.OrdinalIgnoreCase))
                {
                    if (!(baseElement is AxEdtReal baseReal))
                    {
                        issues.Add(new ValidationIssue(
                            mPath,
                            "NoOfDecimals can only be modified when the base EDT is an AxEdtReal ('" + baseElement.Name + "' is " + baseElement.GetType().Name + ")."));
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(baseReal.Extends))
                    {
                        issues.Add(new ValidationIssue(
                            mPath,
                            "NoOfDecimals cannot be modified on '" + baseReal.Name + "' because it extends '" + baseReal.Extends + "'."));
                    }
                }
                else if (string.Equals(propName, "FormHelp", StringComparison.OrdinalIgnoreCase)
                         && !string.IsNullOrWhiteSpace(mod.Value)
                         && provider?.Forms != null
                         && !provider.Forms.Exists(mod.Value.Trim()))
                {
                    issues.Add(new ValidationIssue(mPath, "Form '" + mod.Value + "' not found for FormHelp."));
                }
            }

            return issues;
        }

        private static string ResolveRootEdtName(AxEdt start, IMetadataProvider provider)
        {
            if (provider?.Edts == null) return start.Extends ?? start.Name;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start.Name };
            string root = start.Extends;
            string cur = root;
            while (!string.IsNullOrWhiteSpace(cur) && visited.Add(cur))
            {
                root = cur;
                var next = provider.Edts.Read(cur);
                cur = next?.Extends;
            }
            return root ?? start.Name;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxEdtExtension"/> (<c>IMetadataProvider.EdtExtensions</c>).
    /// </summary>
    public sealed class AxEdtExtensionHandler : ElementHandler<AxEdtExtension>
    {
        public AxEdtExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog extensionCatalog = null,
            EdtExtensionRuleSet ruleSet = null,
            IElementTemplate<AxEdtExtension> template = null)
            : base(
                "AxEdtExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxEdtExtension>("AxEdtExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                extensionRules: ruleSet ?? new EdtExtensionRuleSet(extensionCatalog))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxEdtExtension candidate, IMetadataProvider provider, bool isCreate) =>
            Array.Empty<ValidationIssue>();

        protected override void EnrichReadResult(AxEdtExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
        }
    }
}
