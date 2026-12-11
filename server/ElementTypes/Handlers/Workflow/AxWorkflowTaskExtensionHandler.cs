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
    /// Extension validation rules for <see cref="AxWorkflowTaskExtension"/> extending <see cref="AxWorkflowTask"/>.
    /// Validates <c>&lt;BaseTask&gt;.&lt;Suffix&gt;</c> naming, base <see cref="AxWorkflowTask"/> existence,
    /// added <c>WorkflowOutcomes</c> and <c>WorkflowOutcomeModifications</c>, and <see cref="ExtensionModificationCatalog"/> modifications.
    /// </summary>
    public sealed class WorkflowTaskExtensionRuleSet : IExtensionRuleSet<AxWorkflowTaskExtension, AxWorkflowTask>
    {
        private readonly IWorkflowOutcomeRules _outcomeRules;

        public WorkflowTaskExtensionRuleSet(ExtensionModificationCatalog catalog, IWorkflowOutcomeRules outcomeRules)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            _outcomeRules = outcomeRules ?? throw new ArgumentNullException(nameof(outcomeRules));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxWorkflowTaskExtension");
        }

        public string ExtensionObjectType => "AxWorkflowTaskExtension";
        public string BaseObjectType => "AxWorkflowTask";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxWorkflowTaskExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            var match = SecurityGrantHelpers.ExtensionNamePattern.Match(candidate?.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxWorkflowTaskExtension name '" + candidate?.Name + "' must follow '<BaseWorkflowTask>.<Suffix>' format."));
                return issues;
            }

            string baseName = match.Groups["base"].Value;
            AxWorkflowTask baseTask = provider?.WorkflowTasks?.Read(baseName);
            if (baseTask == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxWorkflowTask '" + baseName + "' was not found in WorkflowTasks."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseTask, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            AxWorkflowTaskExtension candidate,
            AxWorkflowTask baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxWorkflowTask does not exist."));
                return issues;
            }

            var baseOutcomes = new HashSet<string>(
                (baseElement.WorkflowOutcomes ?? Enumerable.Empty<AxWorkflowOutcome>())
                    .Select(o => o?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            if (candidate.WorkflowOutcomes != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidate.WorkflowOutcomes.Count; i++)
                {
                    var o = candidate.WorkflowOutcomes[i];
                    string path = "WorkflowOutcomes[" + i + "]";
                    if (o != null && !string.IsNullOrWhiteSpace(o.Name))
                    {
                        if (!seen.Add(o.Name))
                            issues.Add(new ValidationIssue(path + ".Name", "Duplicate outcome '" + o.Name + "' in AxWorkflowTaskExtension."));
                        if (baseOutcomes.Contains(o.Name))
                            issues.Add(new ValidationIssue(path + ".Name", "Outcome '" + o.Name + "' already exists on base AxWorkflowTask '" + baseElement.Name + "'."));
                    }
                    if (provider != null)
                        _outcomeRules.ValidateOutcome(provider, o, path, issues);
                }
            }

            if (candidate.WorkflowOutcomeModifications != null)
            {
                for (int i = 0; i < candidate.WorkflowOutcomeModifications.Count; i++)
                {
                    var mod = candidate.WorkflowOutcomeModifications[i];
                    string path = "WorkflowOutcomeModifications[" + i + "]";
                    if (mod == null || string.IsNullOrWhiteSpace(mod.Name))
                    {
                        issues.Add(new ValidationIssue(path + ".Name", "WorkflowOutcomeModification requires outcome Name."));
                        continue;
                    }
                    if (!baseOutcomes.Contains(mod.Name))
                    {
                        issues.Add(new ValidationIssue(
                            path + ".Name",
                            "Outcome '" + mod.Name + "' was not found on base AxWorkflowTask '" + baseElement.Name + "'."));
                        continue;
                    }
                    if (mod.PropertyModifications != null && provider != null)
                    {
                        foreach (var pm in mod.PropertyModifications)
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
    /// First-class handler for <see cref="AxWorkflowTaskExtension"/>.
    /// </summary>
    public sealed class AxWorkflowTaskExtensionHandler : ElementHandler<AxWorkflowTaskExtension>
    {
        public AxWorkflowTaskExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowOutcomeRules outcomeRules,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxWorkflowTaskExtension",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowTaskExtension>(VsTemplateDefaults.CreateWorkflowTaskExtension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowTaskPatcher<AxWorkflowTaskExtension>(providerAccessor, ext => ext.WorkflowOutcomes, outcomeRules),
                new WorkflowTaskExtensionRuleSet(modificationCatalog ?? new ExtensionModificationCatalog(), outcomeRules))
        {
        }
    }
}
