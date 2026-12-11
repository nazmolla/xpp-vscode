using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    public sealed class WorkflowTaskPatch
    {
        public List<AxWorkflowOutcome> Outcomes { get; } = new List<AxWorkflowOutcome>();
        public List<string> RemoveOutcomes { get; } = new List<string>();
    }

    /// <summary>
    /// Shared incremental patcher for <see cref="AxWorkflowTask"/> and <see cref="AxWorkflowTaskExtension"/>
    /// supporting <c>outcomes</c> and <c>removeOutcomes</c>.
    /// </summary>
    public class WorkflowTaskPatcher<TAx> : IncrementalPatcherBase<TAx, WorkflowTaskPatch> where TAx : class
    {
        private static readonly string[] CreateKeys = { "outcomes" };
        private static readonly string[] UpdateKeys = { "outcomes", "removeOutcomes" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly Func<TAx, KeyedObjectCollection<AxWorkflowOutcome>> _outcomesSelector;
        private readonly IWorkflowOutcomeRules _outcomeRules;

        public WorkflowTaskPatcher(
            Func<IMetadataProvider> providerAccessor,
            Func<TAx, KeyedObjectCollection<AxWorkflowOutcome>> outcomesSelector,
            IWorkflowOutcomeRules outcomeRules)
            : base(CreateKeys, UpdateKeys)
        {
            _outcomeRules = outcomeRules ?? throw new ArgumentNullException(nameof(outcomeRules));
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _outcomesSelector = outcomesSelector ?? throw new ArgumentNullException(nameof(outcomesSelector));
        }

        public override PatchPlan<WorkflowTaskPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx current,
            bool isCreate)
        {
            var patch = new WorkflowTaskPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<WorkflowTaskPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<WorkflowTaskPatch>(patch, errors);
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "outcomes", out object outRaw) && outRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(outRaw, out var outList))
                {
                    errors.Add(new ValidationIssue("outcomes", "'outcomes' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < outList.Count; i++)
                    {
                        string path = "outcomes[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(outList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Outcome entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Workflow outcome requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate workflow outcome '" + name + "' in request."));
                            continue;
                        }

                        WorkflowElementOutcomeType outType = WorkflowElementOutcomeType.Complete;
                        string typeStr = SecurityGrantHelpers.ReadDictString(dict, "type");
                        if (!string.IsNullOrWhiteSpace(typeStr)
                            && (!Enum.TryParse(typeStr, ignoreCase: true, out outType) || !Enum.IsDefined(typeof(WorkflowElementOutcomeType), outType)))
                        {
                            errors.Add(new ValidationIssue(path + ".type", "Invalid WorkflowElementOutcomeType '" + typeStr + "'.", allowedValues: Enum.GetNames(typeof(WorkflowElementOutcomeType))));
                            continue;
                        }

                        NoYes enabled = NoYes.Yes;
                        string enStr = SecurityGrantHelpers.ReadDictString(dict, "enabled");
                        if (!string.IsNullOrWhiteSpace(enStr)
                            && (!Enum.TryParse(enStr, ignoreCase: true, out enabled) || !Enum.IsDefined(typeof(NoYes), enabled)))
                        {
                            errors.Add(new ValidationIssue(path + ".enabled", "Invalid NoYes value '" + enStr + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                            continue;
                        }

                        var outcome = new AxWorkflowOutcome
                        {
                            Name = name,
                            Type = outType,
                            Enabled = enabled,
                            ActionMenuItem = SecurityGrantHelpers.ReadDictString(dict, "actionMenuItem"),
                            EventHandler = SecurityGrantHelpers.ReadDictString(dict, "eventHandler"),
                            StateMachine = SecurityGrantHelpers.ReadDictString(dict, "stateMachine"),
                            StateMachineTargetState = SecurityGrantHelpers.ReadDictString(dict, "stateMachineTargetState"),
                        };

                        _outcomeRules.ValidateOutcome(provider, outcome, path, errors);
                        patch.Outcomes.Add(outcome);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeOutcomes", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                    errors.Add(new ValidationIssue("removeOutcomes", "'removeOutcomes' must be an array of strings.", "array"));
                else
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveOutcomes.Add(s);
                    }
            }

            return new PatchPlan<WorkflowTaskPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(TAx target, WorkflowTaskPatch patch)
        {
            var lines = new List<string>();
            var col = _outcomesSelector(target);
            if (col == null) return lines;

            foreach (string rm in patch.RemoveOutcomes)
                SecurityGrantHelpers.RemoveNamed(col, rm);
            if (patch.RemoveOutcomes.Count > 0)
                lines.Add("Removed " + patch.RemoveOutcomes.Count + " workflow outcome(s).");

            foreach (var o in patch.Outcomes)
            {
                var ex = col.FirstOrDefault(x => string.Equals(x.Name, o.Name, StringComparison.OrdinalIgnoreCase));
                if (ex != null) col.Remove(ex);
                col.Add(o);
            }
            if (patch.Outcomes.Count > 0)
                lines.Add("Applied " + patch.Outcomes.Count + " workflow outcome(s).");

            return lines;
        }
    }

    /// <summary>
    /// Concrete incremental patcher for <see cref="AxWorkflowTask"/>.
    /// </summary>
    public sealed class WorkflowTaskPatcher : WorkflowTaskPatcher<AxWorkflowTask>
    {
        public WorkflowTaskPatcher(Func<IMetadataProvider> providerAccessor, IWorkflowOutcomeRules outcomeRules)
            : base(providerAccessor, t => t.WorkflowOutcomes, outcomeRules)
        {
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxWorkflowTask"/>.
    /// Validates <c>Document</c>, <c>DocumentMenuItem</c>, outcome <c>ActionMenuItem</c>s &amp; event handlers,
    /// and runs <c>AxWorkflowTaskValidator</c>.
    /// </summary>
    public sealed class AxWorkflowTaskHandler : ElementHandler<AxWorkflowTask>
    {
        private readonly IWorkflowClassRules _classRules;
        private readonly IWorkflowDocumentRules _documentRules;
        private readonly IWorkflowOutcomeRules _outcomeRules;

        public AxWorkflowTaskHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules,
            IWorkflowDocumentRules documentRules,
            IWorkflowOutcomeRules outcomeRules)
            : base(
                "AxWorkflowTask",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowTask>(VsTemplateDefaults.CreateWorkflowTask),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowTaskPatcher(providerAccessor, outcomeRules))
        {
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
            _documentRules = documentRules ?? throw new ArgumentNullException(nameof(documentRules));
            _outcomeRules = outcomeRules ?? throw new ArgumentNullException(nameof(outcomeRules));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowTask candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            _classRules.ValidateDocumentClass(provider, candidate.Document, "Document", issues);
            WorkflowReferenceHelpers.ValidateOptionalDisplayMenuItem(provider, candidate.DocumentMenuItem, "DocumentMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, candidate.DelegateMenuItem, "DelegateMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, candidate.ResubmitMenuItem, "ResubmitMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalConfigKey(provider, candidate.ConfigurationKey, "ConfigurationKey", issues);
            _documentRules.ValidatePreviewFieldGroup(provider, candidate.Document, candidate.DocumentPreviewFieldGroup, "DocumentPreviewFieldGroup", issues);

            _classRules.ValidateClassImplements(provider, candidate.StartedEventHandler, "WorkflowElementStartedEventHandler", "StartedEventHandler", issues);
            _classRules.ValidateClassImplements(provider, candidate.CanceledEventHandler, "WorkflowElementCanceledEventHandler", "CanceledEventHandler", issues);
            _classRules.ValidateClassImplements(provider, candidate.WorkItemsCreatedEventHandler, "WorkflowWorkItemsCreatedEventHandler", "WorkItemsCreatedEventHandler", issues);

            if (candidate.WorkflowOutcomes != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidate.WorkflowOutcomes.Count; i++)
                {
                    var o = candidate.WorkflowOutcomes[i];
                    string p = "WorkflowOutcomes[" + i + "]";
                    if (o != null && !string.IsNullOrWhiteSpace(o.Name) && !seen.Add(o.Name))
                        issues.Add(new ValidationIssue(p + ".Name", "Duplicate outcome '" + o.Name + "' on AxWorkflowTask."));
                    _outcomeRules.ValidateOutcome(provider, o, p, issues);
                    _outcomeRules.ValidateEnabledOutcomeHasMenuItem(o, p, issues);
                }
            }

            return issues;
        }
    }
}
