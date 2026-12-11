using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    public sealed class WorkflowProviderPatch
    {
        public List<string> AddTemplates { get; } = new List<string>();
        public List<string> RemoveTemplates { get; } = new List<string>();
        public bool AvailableForAllGiven { get; set; }
    }

    /// <summary>
    /// Incremental patcher for the 4 <see cref="AxWorkflowProvider"/> types supporting
    /// <c>workflowTemplates</c> / <c>workflowTypes</c> and <c>removeWorkflowTemplates</c> / <c>removeWorkflowTypes</c>.
    /// </summary>
    public sealed class WorkflowProviderPatcher<TAx> : IncrementalPatcherBase<TAx, WorkflowProviderPatch>
        where TAx : AxWorkflowProvider
    {
        private static readonly string[] CreateKeys = { "workflowTemplates", "workflowTypes" };
        private static readonly string[] UpdateKeys = { "workflowTemplates", "workflowTypes", "removeWorkflowTemplates", "removeWorkflowTypes" };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public WorkflowProviderPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<WorkflowProviderPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx current,
            bool isCreate)
        {
            var patch = new WorkflowProviderPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<WorkflowProviderPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<WorkflowProviderPatch>(patch, errors);
            }

            foreach (string addKey in new[] { "workflowTemplates", "workflowTypes" })
            {
                if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, addKey, out object raw) || raw == null)
                    continue;
                if (!SchemaValidator.TryToObjectList(raw, out var items))
                {
                    errors.Add(new ValidationIssue(addKey, "'" + addKey + "' must be an array.", "array"));
                    continue;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < items.Count; i++)
                {
                    string path = addKey + "[" + i + "]";
                    string wtName = items[i] is string s
                        ? s.Trim()
                        : SecurityGrantHelpers.ReadDictString(SchemaValidator.ToDictionary(items[i]), "name", "workflowTemplate", "workflowType");
                    if (string.IsNullOrWhiteSpace(wtName))
                    {
                        errors.Add(new ValidationIssue(path, "WorkflowTemplate name cannot be empty."));
                        continue;
                    }
                    if (!seen.Add(wtName))
                    {
                        errors.Add(new ValidationIssue(path, "Duplicate WorkflowTemplate '" + wtName + "' in request."));
                        continue;
                    }
                    if (!provider.WorkflowTemplates.Exists(wtName))
                    {
                        errors.Add(new ValidationIssue(path, "AxWorkflowTemplate '" + wtName + "' was not found in WorkflowTemplates."));
                        continue;
                    }
                    patch.AddTemplates.Add(wtName);
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "properties", out object propsRaw) && SchemaValidator.ToDictionary(propsRaw) is IReadOnlyDictionary<string, object> props)
                patch.AvailableForAllGiven = SecurityGrantHelpers.TryGetRequestValue(props, "AvailableForAllWorkflowTemplates", out _);

            foreach (string remKey in new[] { "removeWorkflowTemplates", "removeWorkflowTypes" })
            {
                if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, remKey, out object remRaw) || remRaw == null)
                    continue;
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue(remKey, "'" + remKey + "' must be an array of strings.", "array"));
                    continue;
                }
                foreach (object item in remList)
                {
                    string s = item?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) patch.RemoveTemplates.Add(s);
                }
            }

            return new PatchPlan<WorkflowProviderPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(TAx target, WorkflowProviderPatch patch)
        {
            var lines = new List<string>();
            foreach (string rm in patch.RemoveTemplates)
                SecurityGrantHelpers.RemoveNamed(target.WorkflowTemplates, rm);
            if (patch.RemoveTemplates.Count > 0)
                lines.Add("Removed " + patch.RemoveTemplates.Count + " workflow template association(s).");

            foreach (string wt in patch.AddTemplates)
            {
                if (!target.WorkflowTemplates.Any(x => string.Equals(x.Name, wt, StringComparison.OrdinalIgnoreCase)))
                    target.WorkflowTemplates.Add(new AxWorkflowTemplateReference { Name = wt });
            }
            if (patch.AddTemplates.Count > 0)
            {
                lines.Add("Applied " + patch.AddTemplates.Count + " workflow template association(s).");
                // The list is only used when the provider is not available for all types (13/15 standard participant providers).
                if (!patch.AvailableForAllGiven && target.AvailableForAllWorkflowTemplates != NoYes.No)
                {
                    target.AvailableForAllWorkflowTemplates = NoYes.No;
                    lines.Add("Set AvailableForAllWorkflowTemplates to No so the provider is offered only for the listed workflow types.");
                }
            }

            return lines;
        }
    }

    /// <summary>
    /// Generic first-class handler for the 4 <see cref="AxWorkflowProvider"/> types:
    /// <see cref="AxWorkflowDueDateCalculationProvider"/>, <see cref="AxWorkflowHierarchyAssignmentProvider"/>,
    /// <see cref="AxWorkflowParticipantAssignmentProvider"/>, and <see cref="AxWorkflowQueueAssignmentProvider"/>.
    /// Validates <c>ProviderClass</c> in <c>provider.Classes</c>, workflow template associations in
    /// <c>provider.WorkflowTemplates</c>, and runs the corresponding <c>AxWorkflow*ProviderValidator</c>.
    /// </summary>
    public class AxWorkflowProviderHandler<TAx> : ElementHandler<TAx>
        where TAx : AxWorkflowProvider, INamedObject
    {
        private readonly string _providerInterface;
        private readonly IWorkflowClassRules _classRules;

        public AxWorkflowProviderHandler(
            string objectType,
            string providerInterface,
            Func<IMetadataProvider> providerAccessor,
            IElementTemplate<TAx> template,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                objectType,
                providerAccessor,
                template,
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowProviderPatcher<TAx>(providerAccessor))
        {
            _providerInterface = providerInterface;
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            TAx candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!Enum.IsDefined(typeof(WorkflowAssociationType), candidate.AssociationType))
                issues.Add(new ValidationIssue("AssociationType", "Invalid WorkflowAssociationType '" + candidate.AssociationType + "'."));

            if (!Enum.IsDefined(typeof(NoYes), candidate.AvailableForAllWorkflowTemplates))
                issues.Add(new ValidationIssue("AvailableForAllWorkflowTemplates", "Invalid NoYes value '" + candidate.AvailableForAllWorkflowTemplates + "'."));

            // ProviderClass is set in 22/22 standard providers and implements the provider interface; Microsoft's validator only warns.
            if (string.IsNullOrWhiteSpace(candidate.ProviderClass))
                issues.Add(new ValidationIssue("ProviderClass", "ProviderClass is required: the class implementing " + _providerInterface + " that the workflow runtime calls."));
            else
                _classRules.ValidateClassImplements(provider, candidate.ProviderClass, _providerInterface, "ProviderClass", issues);

            if (candidate.WorkflowTemplates != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var wt in candidate.WorkflowTemplates)
                {
                    if (wt == null || string.IsNullOrWhiteSpace(wt.Name))
                    {
                        issues.Add(new ValidationIssue("WorkflowTemplates", "Every AxWorkflowTemplateReference requires a non-empty Name."));
                        continue;
                    }
                    if (!seen.Add(wt.Name))
                        issues.Add(new ValidationIssue("WorkflowTemplates." + wt.Name, "Duplicate WorkflowTemplate reference '" + wt.Name + "'."));
                    if (!provider.WorkflowTemplates.Exists(wt.Name))
                        issues.Add(new ValidationIssue("WorkflowTemplates." + wt.Name, "AxWorkflowTemplate '" + wt.Name + "' was not found in WorkflowTemplates."));
                }
            }

            return issues;
        }
    }

    public sealed class AxWorkflowDueDateCalculationProviderHandler : AxWorkflowProviderHandler<AxWorkflowDueDateCalculationProvider>
    {
        public AxWorkflowDueDateCalculationProviderHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                "AxWorkflowDueDateCalculationProvider",
                "WorkflowDueDateProvider",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowDueDateCalculationProvider>(VsTemplateDefaults.CreateWorkflowDueDateCalculationProvider),
                schemaValidator,
                graphMapper,
                validatorRunner,
                classRules)
        {
        }
    }

    public sealed class AxWorkflowHierarchyAssignmentProviderHandler : AxWorkflowProviderHandler<AxWorkflowHierarchyAssignmentProvider>
    {
        public AxWorkflowHierarchyAssignmentProviderHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                "AxWorkflowHierarchyAssignmentProvider",
                "WorkflowHierarchyProvider",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowHierarchyAssignmentProvider>(VsTemplateDefaults.CreateWorkflowHierarchyAssignmentProvider),
                schemaValidator,
                graphMapper,
                validatorRunner,
                classRules)
        {
        }
    }

    public sealed class AxWorkflowParticipantAssignmentProviderHandler : AxWorkflowProviderHandler<AxWorkflowParticipantAssignmentProvider>
    {
        public AxWorkflowParticipantAssignmentProviderHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                "AxWorkflowParticipantAssignmentProvider",
                "WorkflowParticipantProvider",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowParticipantAssignmentProvider>(VsTemplateDefaults.CreateWorkflowParticipantAssignmentProvider),
                schemaValidator,
                graphMapper,
                validatorRunner,
                classRules)
        {
        }
    }

    public sealed class AxWorkflowQueueAssignmentProviderHandler : AxWorkflowProviderHandler<AxWorkflowQueueAssignmentProvider>
    {
        public AxWorkflowQueueAssignmentProviderHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                "AxWorkflowQueueAssignmentProvider",
                "WorkflowQueueProvider",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowQueueAssignmentProvider>(VsTemplateDefaults.CreateWorkflowQueueAssignmentProvider),
                schemaValidator,
                graphMapper,
                validatorRunner,
                classRules)
        {
        }
    }
}
