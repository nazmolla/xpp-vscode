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
        public AxWorkflowAutomatedTaskHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxWorkflowAutomatedTask",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowAutomatedTask>(VsTemplateDefaults.CreateWorkflowAutomatedTask),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowAutomatedTask candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            WorkflowReferenceHelpers.ValidateOptionalClass(provider, candidate.Document, "Document", issues);
            WorkflowReferenceHelpers.ValidateOptionalClass(provider, candidate.ExecutionEventHandler, "ExecutionEventHandler", issues);
            WorkflowReferenceHelpers.ValidateOptionalClass(provider, candidate.CanceledEventHandler, "CanceledEventHandler", issues);
            WorkflowReferenceHelpers.ValidateOptionalConfigKey(provider, candidate.ConfigurationKey, "ConfigurationKey", issues);

            return issues;
        }
    }
}
