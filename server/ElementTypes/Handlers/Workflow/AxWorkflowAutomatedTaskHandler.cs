using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    /// <summary>
    /// First-class handler for <see cref="AxWorkflowAutomatedTask"/>.
    /// Validates <c>Document</c> (<c>Classes</c>), <c>ExecutionEventHandler</c> (<c>Classes</c>),
    /// <c>CanceledEventHandler</c> (<c>Classes</c>), <c>ConfigurationKey</c>, and runs <c>AxWorkflowAutomatedTaskValidator</c>.
    /// </summary>
    public sealed class AxWorkflowAutomatedTaskHandler : ElementHandler<AxWorkflowAutomatedTask>
    {
        private readonly IWorkflowClassRules _classRules;

        public AxWorkflowAutomatedTaskHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules)
            : base(
                "AxWorkflowAutomatedTask",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowAutomatedTask>(VsTemplateDefaults.CreateWorkflowAutomatedTask),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowAutomatedTask candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            // Document and ExecutionEventHandler are set in 29/29 standard automated tasks: the task runs nothing without them.
            if (string.IsNullOrWhiteSpace(candidate.Document))
                issues.Add(new ValidationIssue("Document", "An automated task needs Document: the WorkflowDocument class of the workflow type it runs in."));
            if (string.IsNullOrWhiteSpace(candidate.ExecutionEventHandler))
                issues.Add(new ValidationIssue("ExecutionEventHandler",
                    "An automated task needs ExecutionEventHandler: the class implementing WorkflowElementExecutionEventHandler whose execute() does the work."));

            _classRules.ValidateDocumentClass(provider, candidate.Document, "Document", issues);
            _classRules.ValidateClassImplements(provider, candidate.ExecutionEventHandler, "WorkflowElementExecutionEventHandler", "ExecutionEventHandler", issues);
            _classRules.ValidateClassImplements(provider, candidate.CanceledEventHandler, "WorkflowElementCanceledEventHandler", "CanceledEventHandler", issues);
            WorkflowReferenceHelpers.ValidateOptionalConfigKey(provider, candidate.ConfigurationKey, "ConfigurationKey", issues);

            return issues;
        }
    }
}
