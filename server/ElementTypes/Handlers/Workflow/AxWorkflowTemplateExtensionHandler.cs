using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    /// <summary>
    /// Concrete incremental patcher for <see cref="AxWorkflowTemplateExtension"/>.
    /// </summary>
    public sealed class WorkflowTemplateExtensionPatcher : WorkflowTemplatePatcherBase<AxWorkflowTemplateExtension>
    {
        public WorkflowTemplateExtensionPatcher(Func<IMetadataProvider> providerAccessor)
            : base(providerAccessor, ext => ext.SupportedElements, ext => ext.LineItemWorkflows)
        {
        }
    }

    /// <summary>
    /// Extension validation rules for <see cref="AxWorkflowTemplateExtension"/> extending <see cref="AxWorkflowTemplate"/>.
    /// Validates <c>&lt;BaseTemplate&gt;.&lt;Suffix&gt;</c> naming, base <see cref="AxWorkflowTemplate"/> existence,
    /// added <c>SupportedElements</c> &amp; <c>LineItemWorkflows</c>, and <see cref="ExtensionModificationCatalog"/> modifications.
    /// </summary>
    public sealed class WorkflowTemplateExtensionRuleSet : IExtensionRuleSet<AxWorkflowTemplateExtension, AxWorkflowTemplate>
    {
        public WorkflowTemplateExtensionRuleSet(ExtensionModificationCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxWorkflowTemplateExtension");
        }

        public string ExtensionObjectType => "AxWorkflowTemplateExtension";
        public string BaseObjectType => "AxWorkflowTemplate";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxWorkflowTemplateExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            var match = SecurityGrantHelpers.ExtensionNamePattern.Match(candidate?.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxWorkflowTemplateExtension name '" + candidate?.Name + "' must follow '<BaseWorkflowTemplate>.<Suffix>' format."));
                return issues;
            }

            string baseName = match.Groups["base"].Value;
            AxWorkflowTemplate baseTemplate = provider?.WorkflowTemplates?.Read(baseName);
            if (baseTemplate == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxWorkflowTemplate '" + baseName + "' was not found in WorkflowTemplates."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseTemplate, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxWorkflowTemplateExtension candidate,
            AxWorkflowTemplate baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxWorkflowTemplate does not exist."));
                return issues;
            }

            var baseElements = new HashSet<string>(
                (baseElement.SupportedElements ?? Enumerable.Empty<AxWorkflowElementReference>())
                    .Select(e => e?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            if (candidate.SupportedElements != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidate.SupportedElements.Count; i++)
                {
                    var elem = candidate.SupportedElements[i];
                    string path = "SupportedElements[" + i + "]";
                    if (elem != null && !string.IsNullOrWhiteSpace(elem.Name))
                    {
                        if (!seen.Add(elem.Name))
                            issues.Add(new ValidationIssue(path + ".Name", "Duplicate SupportedElement '" + elem.Name + "' in extension."));
                        if (baseElements.Contains(elem.Name))
                            issues.Add(new ValidationIssue(path + ".Name", "SupportedElement '" + elem.Name + "' already exists on base AxWorkflowTemplate '" + baseElement.Name + "'."));
                    }
                    if (provider != null)
                        WorkflowReferenceHelpers.ValidateWorkflowElementReference(provider, elem, path, issues);
                }
            }

            if (candidate.LineItemWorkflows != null && provider != null)
            {
                for (int i = 0; i < candidate.LineItemWorkflows.Count; i++)
                    WorkflowReferenceHelpers.ValidateLineItemWorkflow(provider, candidate.LineItemWorkflows[i], "LineItemWorkflows[" + i + "]", issues);
            }

            SecurityGrantHelpers.ValidatePropertyModifications(
                candidate.PropertyModifications,
                AllowedPropertyModifications,
                ExtensionObjectType,
                issues);

            if (candidate.PropertyModifications != null && provider != null)
            {
                foreach (var mod in candidate.PropertyModifications)
                {
                    if (mod != null
                        && !string.IsNullOrWhiteSpace(mod.Name)
                        && mod.Name.EndsWith("EventHandler", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(mod.Value))
                    {
                        WorkflowReferenceHelpers.ValidateOptionalClass(provider, mod.Value, "PropertyModifications." + mod.Name, issues);
                    }
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxWorkflowTemplateExtension"/>.
    /// </summary>
    public sealed class AxWorkflowTemplateExtensionHandler : ElementHandler<AxWorkflowTemplateExtension>
    {
        public AxWorkflowTemplateExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxWorkflowTemplateExtension",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowTemplateExtension>(VsTemplateDefaults.CreateWorkflowTemplateExtension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowTemplateExtensionPatcher(providerAccessor),
                new WorkflowTemplateExtensionRuleSet(modificationCatalog ?? new ExtensionModificationCatalog()))
        {
        }
    }
}
