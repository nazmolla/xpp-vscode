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
    /// Extension validation rules for <see cref="AxWorkflowApprovalExtension"/> extending <see cref="AxWorkflowApproval"/>.
    /// Validates <c>&lt;BaseApproval&gt;.&lt;Suffix&gt;</c> naming, base <see cref="AxWorkflowApproval"/> existence,
    /// <c>WorkflowApprovalOutcomeModifications</c> (<c>ActionMenuItem</c> &amp; <c>EventHandler</c> references),
    /// and <see cref="ExtensionModificationCatalog"/> property modifications.
    /// </summary>
    public sealed class WorkflowApprovalExtensionRuleSet : IExtensionRuleSet<AxWorkflowApprovalExtension, AxWorkflowApproval>
    {
        public WorkflowApprovalExtensionRuleSet(ExtensionModificationCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxWorkflowApprovalExtension");
        }

        public string ExtensionObjectType => "AxWorkflowApprovalExtension";
        public string BaseObjectType => "AxWorkflowApproval";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxWorkflowApprovalExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            var match = SecurityGrantHelpers.ExtensionNamePattern.Match(candidate?.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxWorkflowApprovalExtension name '" + candidate?.Name + "' must follow '<BaseWorkflowApproval>.<Suffix>' format."));
                return issues;
            }

            string baseName = match.Groups["base"].Value;
            AxWorkflowApproval baseApproval = provider?.WorkflowApprovals?.Read(baseName);
            if (baseApproval == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxWorkflowApproval '" + baseName + "' was not found in WorkflowApprovals."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseApproval, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxWorkflowApprovalExtension candidate,
            AxWorkflowApproval baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxWorkflowApproval does not exist."));
                return issues;
            }

            if (candidate.WorkflowApprovalOutcomeModifications != null)
            {
                for (int i = 0; i < candidate.WorkflowApprovalOutcomeModifications.Count; i++)
                {
                    var outMod = candidate.WorkflowApprovalOutcomeModifications[i];
                    string path = "WorkflowApprovalOutcomeModifications[" + i + "]";
                    if (outMod == null || !WorkflowApprovalPatcher.IsApprovalOutcomeSlot(outMod.Name, out _))
                    {
                        issues.Add(new ValidationIssue(
                            path + ".Name",
                            "WorkflowApprovalOutcomeModification Name '" + outMod?.Name + "' must be Approve, Deny, Reject, or RequestChange.",
                            allowedValues: new[] { "Approve", "Deny", "Reject", "RequestChange" }));
                        continue;
                    }

                    if (outMod.PropertyModifications != null && provider != null)
                    {
                        foreach (var pm in outMod.PropertyModifications)
                        {
                            if (pm == null || string.IsNullOrWhiteSpace(pm.Name)) continue;
                            if (string.Equals(pm.Name, "ActionMenuItem", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pm.Value))
                                WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, pm.Value, path + ".PropertyModifications.ActionMenuItem", issues);
                            else if (string.Equals(pm.Name, "EventHandler", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pm.Value))
                                WorkflowReferenceHelpers.ValidateOptionalClass(provider, pm.Value, path + ".PropertyModifications.EventHandler", issues);
                        }
                    }
                }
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
    /// First-class handler for <see cref="AxWorkflowApprovalExtension"/>.
    /// </summary>
    public sealed class AxWorkflowApprovalExtensionHandler : ElementHandler<AxWorkflowApprovalExtension>
    {
        public AxWorkflowApprovalExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxWorkflowApprovalExtension",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowApprovalExtension>(VsTemplateDefaults.CreateWorkflowApprovalExtension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: null,
                extensionRules: new WorkflowApprovalExtensionRuleSet(modificationCatalog ?? new ExtensionModificationCatalog()))
        {
        }
    }
}
