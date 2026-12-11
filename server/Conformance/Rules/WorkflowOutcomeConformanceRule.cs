using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.ElementTypes.Handlers.Workflow;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// Enabled outcomes of workflow approvals and tasks without an action menu item, judged by the outcome rules the workflow
    /// handlers use. Older versions kept the template's Deny, Reject and RequestChange outcomes enabled without menu items.
    /// </summary>
    public sealed class WorkflowOutcomeConformanceRule : IConformanceRule
    {
        public const string OutcomeMenuItem = "workflow-outcome-menu-item";

        private const string Standard = "0 of 116 standard approvals and 0 of 97 task outcomes have an enabled outcome without an action menu item; 89 of 116 approvals disable Deny";

        private readonly IWorkflowOutcomeRules _outcomes;

        public WorkflowOutcomeConformanceRule(IWorkflowOutcomeRules outcomes)
        {
            _outcomes = outcomes ?? throw new ArgumentNullException(nameof(outcomes));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { OutcomeMenuItem };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (subject.Element is AxWorkflowApproval approval)
            {
                CheckOutcome(approval.Approve, "Approve", findings);
                CheckOutcome(approval.Deny, "Deny", findings);
                CheckOutcome(approval.Reject, "Reject", findings);
                CheckOutcome(approval.RequestChange, "RequestChange", findings);
            }
            else if (subject.Element is AxWorkflowTask task && task.WorkflowOutcomes != null)
            {
                for (int i = 0; i < task.WorkflowOutcomes.Count; i++)
                    CheckOutcome(task.WorkflowOutcomes[i], "WorkflowOutcomes[" + i + "]", findings);
            }
        }

        private void CheckOutcome(AxWorkflowOutcome outcome, string path, ICollection<ConformanceFinding> findings)
        {
            var issues = new List<ValidationIssue>();
            _outcomes.ValidateEnabledOutcomeHasMenuItem(outcome, path, issues);
            foreach (var issue in issues)
            {
                // The approve/complete outcome is the one users must be able to choose: it needs its menu item, not disabling.
                bool completes = outcome.Type == WorkflowElementOutcomeType.Complete
                    || string.Equals(outcome.Name, "Approve", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(outcome.Name, "Complete", StringComparison.OrdinalIgnoreCase);
                string name = string.IsNullOrWhiteSpace(outcome.Name) ? path : outcome.Name;
                findings.Add(completes
                    ? new ConformanceFinding(OutcomeMenuItem, ConformanceSeverity.Error, issue.Path, issue.Message, Standard,
                        "Manual: create an action menu item (Object WorkflowWorkItemActionManager) and set it as the outcome's ActionMenuItem.")
                    : new ConformanceFinding(OutcomeMenuItem, ConformanceSeverity.Error, issue.Path, issue.Message, Standard,
                        "Safe: disable the " + name + " outcome (Enabled = No), as most standard approvals do; add a menu item instead when users need it.",
                        () => { outcome.Enabled = NoYes.No; return path + ".Enabled = No"; }));
            }
        }
    }
}
