using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    public sealed class WorkflowApprovalOutcomeDelta
    {
        public string SlotName { get; set; }
        public NoYes? Enabled { get; set; }
        public string ActionMenuItem { get; set; }
        public string EventHandler { get; set; }
        public string StateMachine { get; set; }
        public string StateMachineTargetState { get; set; }
        public WorkflowElementOutcomeType? Type { get; set; }
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxWorkflowApproval"/> supporting <c>outcomes</c> and <c>updateOutcomes</c>
    /// on the 4 standard approval outcome slots (<c>Approve</c>, <c>Deny</c>, <c>Reject</c>, <c>RequestChange</c>).
    /// </summary>
    public sealed class WorkflowApprovalPatcher : IncrementalPatcherBase<AxWorkflowApproval, List<WorkflowApprovalOutcomeDelta>>
    {
        private static readonly string[] Keys = { "outcomes", "updateOutcomes" };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public WorkflowApprovalPatcher(Func<IMetadataProvider> providerAccessor)
            : base(Keys, Keys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<List<WorkflowApprovalOutcomeDelta>> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxWorkflowApproval current,
            bool isCreate)
        {
            var deltas = new List<WorkflowApprovalOutcomeDelta>();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<List<WorkflowApprovalOutcomeDelta>>(deltas);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<List<WorkflowApprovalOutcomeDelta>>(deltas, errors);
            }

            foreach (string key in Keys)
            {
                if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, key, out object raw) || raw == null)
                    continue;
                if (!SchemaValidator.TryToObjectList(raw, out var items))
                {
                    errors.Add(new ValidationIssue(key, "'" + key + "' must be an array of outcome objects.", "array"));
                    continue;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    string path = key + "[" + i + "]";
                    var dict = SchemaValidator.ToDictionary(items[i]);
                    if (dict == null)
                    {
                        errors.Add(new ValidationIssue(path, "Outcome entry must be a JSON object.", "object"));
                        continue;
                    }

                    string name = SecurityGrantHelpers.ReadDictString(dict, "name", "outcome");
                    if (!IsApprovalOutcomeSlot(name, out string canonicalSlot))
                    {
                        errors.Add(new ValidationIssue(
                            path + ".name",
                            "AxWorkflowApproval outcome must be one of Approve, Deny, Reject, or RequestChange.",
                            allowedValues: new[] { "Approve", "Deny", "Reject", "RequestChange" }));
                        continue;
                    }

                    var delta = new WorkflowApprovalOutcomeDelta
                    {
                        SlotName = canonicalSlot,
                        ActionMenuItem = SecurityGrantHelpers.ReadDictString(dict, "actionMenuItem"),
                        EventHandler = SecurityGrantHelpers.ReadDictString(dict, "eventHandler"),
                        StateMachine = SecurityGrantHelpers.ReadDictString(dict, "stateMachine"),
                        StateMachineTargetState = SecurityGrantHelpers.ReadDictString(dict, "stateMachineTargetState"),
                    };

                    string enabledStr = SecurityGrantHelpers.ReadDictString(dict, "enabled");
                    if (!string.IsNullOrWhiteSpace(enabledStr))
                    {
                        if (!Enum.TryParse(enabledStr, ignoreCase: true, out NoYes enVal) || !Enum.IsDefined(typeof(NoYes), enVal))
                        {
                            errors.Add(new ValidationIssue(path + ".enabled", "Invalid NoYes value '" + enabledStr + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                            continue;
                        }
                        delta.Enabled = enVal;
                    }

                    string typeStr = SecurityGrantHelpers.ReadDictString(dict, "type");
                    if (!string.IsNullOrWhiteSpace(typeStr))
                    {
                        if (!Enum.TryParse(typeStr, ignoreCase: true, out WorkflowElementOutcomeType tVal)
                            || !Enum.IsDefined(typeof(WorkflowElementOutcomeType), tVal))
                        {
                            errors.Add(new ValidationIssue(path + ".type", "Invalid WorkflowElementOutcomeType '" + typeStr + "'.", allowedValues: Enum.GetNames(typeof(WorkflowElementOutcomeType))));
                            continue;
                        }
                        delta.Type = tVal;
                    }

                    WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, delta.ActionMenuItem, path + ".actionMenuItem", errors);
                    WorkflowReferenceHelpers.ValidateOptionalClass(provider, delta.EventHandler, path + ".eventHandler", errors);

                    deltas.Add(delta);
                }
            }

            return new PatchPlan<List<WorkflowApprovalOutcomeDelta>>(deltas, errors);
        }

        public override IReadOnlyList<string> Apply(AxWorkflowApproval target, List<WorkflowApprovalOutcomeDelta> patch)
        {
            if (patch == null || patch.Count == 0)
                return Array.Empty<string>();

            foreach (var d in patch)
            {
                AxWorkflowOutcome slot = GetOrCreateSlot(target, d.SlotName);
                if (d.Enabled.HasValue) slot.Enabled = d.Enabled.Value;
                if (d.Type.HasValue) slot.Type = d.Type.Value;
                if (d.ActionMenuItem != null) slot.ActionMenuItem = d.ActionMenuItem;
                if (d.EventHandler != null) slot.EventHandler = d.EventHandler;
                if (d.StateMachine != null) slot.StateMachine = d.StateMachine;
                if (d.StateMachineTargetState != null) slot.StateMachineTargetState = d.StateMachineTargetState;
            }

            return new[] { "Updated " + patch.Count + " workflow approval outcome(s)." };
        }

        internal static bool IsApprovalOutcomeSlot(string name, out string canonicalSlot)
        {
            canonicalSlot = null;
            if (string.IsNullOrWhiteSpace(name)) return false;
            foreach (string s in new[] { "Approve", "Deny", "Reject", "RequestChange" })
            {
                if (string.Equals(s, name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    canonicalSlot = s;
                    return true;
                }
            }
            return false;
        }

        private static AxWorkflowOutcome GetOrCreateSlot(AxWorkflowApproval target, string slot)
        {
            switch (slot)
            {
                case "Approve":
                    return target.Approve ?? (target.Approve = new AxWorkflowOutcome { Name = "Approve", Type = WorkflowElementOutcomeType.Complete });
                case "Deny":
                    return target.Deny ?? (target.Deny = new AxWorkflowOutcome { Name = "Deny", Type = WorkflowElementOutcomeType.Deny });
                case "Reject":
                    return target.Reject ?? (target.Reject = new AxWorkflowOutcome { Name = "Reject", Type = WorkflowElementOutcomeType.Return });
                default:
                    return target.RequestChange ?? (target.RequestChange = new AxWorkflowOutcome { Name = "RequestChange", Type = WorkflowElementOutcomeType.RequestChange });
            }
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxWorkflowApproval"/> (replaces <c>CreateViaProvider</c>).
    /// Instantiates the 4 Visual Studio standard outcomes (<c>Approve</c>, <c>Deny</c>, <c>Reject</c>, <c>RequestChange</c>)
    /// via <see cref="VsTemplateDefaults.CreateWorkflowApproval"/>, validates <c>Document</c>, <c>DocumentMenuItem</c>,
    /// outcome <c>ActionMenuItem</c>s &amp; event handlers, and runs <c>AxWorkflowApprovalValidator</c>.
    /// </summary>
    public sealed class AxWorkflowApprovalHandler : ElementHandler<AxWorkflowApproval>
    {
        private readonly IWorkflowClassRules _classRules;
        private readonly IWorkflowDocumentRules _documentRules;
        private readonly IWorkflowOutcomeRules _outcomeRules;

        public AxWorkflowApprovalHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules,
            IWorkflowDocumentRules documentRules,
            IWorkflowOutcomeRules outcomeRules)
            : base(
                "AxWorkflowApproval",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowApproval>(VsTemplateDefaults.CreateWorkflowApproval),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowApprovalPatcher(providerAccessor))
        {
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
            _documentRules = documentRules ?? throw new ArgumentNullException(nameof(documentRules));
            _outcomeRules = outcomeRules ?? throw new ArgumentNullException(nameof(outcomeRules));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowApproval candidate,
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

            ValidateSlot(provider, candidate.Approve, "Approve", WorkflowElementOutcomeType.Complete, issues);
            ValidateSlot(provider, candidate.Deny, "Deny", WorkflowElementOutcomeType.Deny, issues);
            ValidateSlot(provider, candidate.Reject, "Reject", WorkflowElementOutcomeType.Return, issues);
            ValidateSlot(provider, candidate.RequestChange, "RequestChange", WorkflowElementOutcomeType.RequestChange, issues);

            // Microsoft's validator only warns (WorkflowApprovalApproveOutcomeRequired), but an approval that can't be approved is broken.
            if (candidate.Approve == null || candidate.Approve.Enabled != NoYes.Yes)
                issues.Add(new ValidationIssue("Approve.Enabled",
                    "The Approve outcome must be enabled (116/116 standard approvals): pass outcomes: [{ name: 'Approve', enabled: 'Yes', actionMenuItem: '<action menu item>' }]."));

            return issues;
        }

        /// <summary>
        /// Each slot has one outcome type (116/116 standard approvals), an enabled slot needs its action menu item, and its
        /// event handler implements the interface of that outcome (checked by ValidateOutcome).
        /// </summary>
        private void ValidateSlot(IMetadataProvider provider, AxWorkflowOutcome outcome, string slot, WorkflowElementOutcomeType expected, List<ValidationIssue> issues)
        {
            _outcomeRules.ValidateOutcome(provider, outcome, slot, issues);
            if (outcome == null) return;
            if (outcome.Type != expected)
                issues.Add(new ValidationIssue(slot + ".Type",
                    "The " + slot + " outcome has Type " + expected + " (as in every standard approval); '" + outcome.Type + "' would make it behave like another outcome. Leave type out or pass '" + expected + "'.",
                    allowedValues: new[] { expected.ToString() }));
            _outcomeRules.ValidateEnabledOutcomeHasMenuItem(outcome, slot, issues);
        }
    }
}
