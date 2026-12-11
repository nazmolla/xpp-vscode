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
    public sealed class WorkflowTemplatePatch
    {
        public List<AxWorkflowElementReference> SupportedElements { get; } = new List<AxWorkflowElementReference>();
        public List<string> RemoveSupportedElements { get; } = new List<string>();
        public List<AxWorkflowLineItemWorkflow> LineItemWorkflows { get; } = new List<AxWorkflowLineItemWorkflow>();
        public List<string> RemoveLineItemWorkflows { get; } = new List<string>();
    }

    /// <summary>
    /// Shared incremental patcher logic for <see cref="AxWorkflowTemplate"/> and <see cref="AxWorkflowTemplateExtension"/>
    /// supporting <c>supportedElements</c>, <c>removeSupportedElements</c>, <c>lineItemWorkflows</c>, and <c>removeLineItemWorkflows</c>.
    /// </summary>
    public class WorkflowTemplatePatcherBase<TAx> : IncrementalPatcherBase<TAx, WorkflowTemplatePatch> where TAx : class
    {
        private static readonly string[] CreateKeys = { "supportedElements", "lineItemWorkflows" };
        private static readonly string[] UpdateKeys = { "supportedElements", "removeSupportedElements", "lineItemWorkflows", "removeLineItemWorkflows" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly Func<TAx, KeyedObjectCollection<AxWorkflowElementReference>> _elementsSelector;
        private readonly Func<TAx, KeyedObjectCollection<AxWorkflowLineItemWorkflow>> _lineItemsSelector;

        public WorkflowTemplatePatcherBase(
            Func<IMetadataProvider> providerAccessor,
            Func<TAx, KeyedObjectCollection<AxWorkflowElementReference>> elementsSelector,
            Func<TAx, KeyedObjectCollection<AxWorkflowLineItemWorkflow>> lineItemsSelector)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _elementsSelector = elementsSelector ?? throw new ArgumentNullException(nameof(elementsSelector));
            _lineItemsSelector = lineItemsSelector ?? throw new ArgumentNullException(nameof(lineItemsSelector));
        }

        public override PatchPlan<WorkflowTemplatePatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx current,
            bool isCreate)
        {
            var patch = new WorkflowTemplatePatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<WorkflowTemplatePatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<WorkflowTemplatePatch>(patch, errors);
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "supportedElements", out object seRaw) && seRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(seRaw, out var seList))
                {
                    errors.Add(new ValidationIssue("supportedElements", "'supportedElements' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < seList.Count; i++)
                    {
                        string path = "supportedElements[" + i + "]";
                        if (!WorkflowReferenceHelpers.TryBindSupportedElement(provider, seList[i], path, errors, out var elemRef))
                            continue;
                        if (!seen.Add(elemRef.Name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate supported element '" + elemRef.Name + "' in request."));
                            continue;
                        }
                        patch.SupportedElements.Add(elemRef);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeSupportedElements", out object remSeRaw) && remSeRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remSeRaw, out var remList))
                    errors.Add(new ValidationIssue("removeSupportedElements", "'removeSupportedElements' must be an array of strings.", "array"));
                else
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveSupportedElements.Add(s);
                    }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "lineItemWorkflows", out object liwRaw) && liwRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(liwRaw, out var liwList))
                {
                    errors.Add(new ValidationIssue("lineItemWorkflows", "'lineItemWorkflows' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < liwList.Count; i++)
                    {
                        string path = "lineItemWorkflows[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(liwList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Line item workflow entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Line item workflow requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate line item workflow '" + name + "' in request."));
                            continue;
                        }

                        var liw = new AxWorkflowLineItemWorkflow
                        {
                            Name = name,
                            Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                            HelpText = SecurityGrantHelpers.ReadDictString(dict, "helpText"),
                            LineItemWorkflowRelation = SecurityGrantHelpers.ReadDictString(dict, "lineItemWorkflowRelation", "relation"),
                            CancelMenuItem = SecurityGrantHelpers.ReadDictString(dict, "cancelMenuItem"),
                            RecallMenuItem = SecurityGrantHelpers.ReadDictString(dict, "recallMenuItem"),
                            StartedEventHandler = SecurityGrantHelpers.ReadDictString(dict, "startedEventHandler"),
                            CompletedEventHandler = SecurityGrantHelpers.ReadDictString(dict, "completedEventHandler"),
                            CanceledEventHandler = SecurityGrantHelpers.ReadDictString(dict, "canceledEventHandler"),
                            QueryBuilder = SecurityGrantHelpers.ReadDictString(dict, "queryBuilder"),
                        };

                        string waitSelection = SecurityGrantHelpers.ReadDictString(dict, "enableLineItemWaitSelection");
                        if (!string.IsNullOrWhiteSpace(waitSelection))
                        {
                            if (Enum.TryParse(waitSelection, ignoreCase: true, out NoYes waitValue) && Enum.IsDefined(typeof(NoYes), waitValue))
                                liw.EnableLineItemWaitSelection = waitValue;
                            else
                                errors.Add(new ValidationIssue(path + ".enableLineItemWaitSelection", "Invalid NoYes value '" + waitSelection + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                        }

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "workflowTemplates", out object wtsRaw) && wtsRaw != null
                            && SchemaValidator.TryToObjectList(wtsRaw, out var wtsList))
                        {
                            foreach (object wtObj in wtsList)
                            {
                                string wtName = wtObj is string ws
                                    ? ws.Trim()
                                    : SecurityGrantHelpers.ReadDictString(SchemaValidator.ToDictionary(wtObj), "name", "workflowTemplate");
                                if (!string.IsNullOrWhiteSpace(wtName))
                                    liw.WorkflowTemplates.Add(new AxWorkflowTemplateReference { Name = wtName });
                            }
                        }

                        WorkflowReferenceHelpers.ValidateLineItemWorkflow(provider, liw, path, errors);
                        patch.LineItemWorkflows.Add(liw);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeLineItemWorkflows", out object remLiwRaw) && remLiwRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remLiwRaw, out var remLiwList))
                    errors.Add(new ValidationIssue("removeLineItemWorkflows", "'removeLineItemWorkflows' must be an array of strings.", "array"));
                else
                    foreach (object item in remLiwList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveLineItemWorkflows.Add(s);
                    }
            }

            return new PatchPlan<WorkflowTemplatePatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(TAx target, WorkflowTemplatePatch patch)
        {
            var lines = new List<string>();
            var elems = _elementsSelector(target);
            var liws = _lineItemsSelector(target);

            foreach (string rm in patch.RemoveSupportedElements)
            {
                var found = elems?.FirstOrDefault(e =>
                    string.Equals(e.Name, rm, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.ElementName, rm, StringComparison.OrdinalIgnoreCase));
                if (found != null) elems.Remove(found);
            }
            if (patch.RemoveSupportedElements.Count > 0)
                lines.Add("Removed " + patch.RemoveSupportedElements.Count + " supported workflow element(s).");

            if (elems != null)
            {
                foreach (var se in patch.SupportedElements)
                {
                    var ex = elems.FirstOrDefault(e => string.Equals(e.Name, se.Name, StringComparison.OrdinalIgnoreCase))
                        ?? elems.FirstOrDefault(e => e.Type == se.Type && string.Equals(e.ElementName, se.ElementName, StringComparison.OrdinalIgnoreCase));
                    if (ex != null)
                    {
                        ex.ElementName = se.ElementName;
                        ex.Type = se.Type;
                    }
                    else
                    {
                        elems.Add(se);
                    }
                }
                if (patch.SupportedElements.Count > 0)
                    lines.Add("Applied " + patch.SupportedElements.Count + " supported workflow element(s).");
            }

            foreach (string rm in patch.RemoveLineItemWorkflows)
                SecurityGrantHelpers.RemoveNamed(liws, rm);
            if (patch.RemoveLineItemWorkflows.Count > 0)
                lines.Add("Removed " + patch.RemoveLineItemWorkflows.Count + " line-item workflow(s).");

            if (liws != null)
            {
                foreach (var liw in patch.LineItemWorkflows)
                {
                    var ex = liws.FirstOrDefault(x => string.Equals(x.Name, liw.Name, StringComparison.OrdinalIgnoreCase));
                    if (ex != null) liws.Remove(ex);
                    liws.Add(liw);
                }
                if (patch.LineItemWorkflows.Count > 0)
                    lines.Add("Applied " + patch.LineItemWorkflows.Count + " line-item workflow(s).");
            }

            return lines;
        }
    }

    /// <summary>
    /// Concrete incremental patcher for <see cref="AxWorkflowTemplate"/>.
    /// </summary>
    public sealed class WorkflowTemplatePatcher : WorkflowTemplatePatcherBase<AxWorkflowTemplate>
    {
        public WorkflowTemplatePatcher(Func<IMetadataProvider> providerAccessor)
            : base(providerAccessor, t => t.SupportedElements, t => t.LineItemWorkflows)
        {
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxWorkflowTemplate"/> (replaces <c>CreateViaProvider</c>).
    /// Validates <c>Category</c>, <c>Document</c>, <c>AssociationType</c>, <c>DocumentMenuItem</c>,
    /// submit/cancel menu items, event handler classes, <c>SupportedElements</c>, and <c>LineItemWorkflows</c>,
    /// then runs <c>AxWorkflowTemplateValidator</c>.
    /// </summary>
    public sealed class AxWorkflowTemplateHandler : ElementHandler<AxWorkflowTemplate>
    {
        private readonly IWorkflowClassRules _classRules;
        private readonly IWorkflowDocumentRules _documentRules;

        public AxWorkflowTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IWorkflowClassRules classRules,
            IWorkflowDocumentRules documentRules)
            : base(
                "AxWorkflowTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowTemplate>(VsTemplateDefaults.CreateWorkflowTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new WorkflowTemplatePatcher(providerAccessor))
        {
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
            _documentRules = documentRules ?? throw new ArgumentNullException(nameof(documentRules));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowTemplate candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!Enum.IsDefined(typeof(WorkflowAssociationType), candidate.AssociationType))
                issues.Add(new ValidationIssue("AssociationType", "Invalid WorkflowAssociationType '" + candidate.AssociationType + "'."));

            if (!string.IsNullOrWhiteSpace(candidate.Category)
                && !provider.WorkflowCategories.Exists(candidate.Category.Trim()))
            {
                issues.Add(new ValidationIssue("Category", "AxWorkflowCategory '" + candidate.Category + "' was not found in WorkflowCategories."));
            }

            _classRules.ValidateDocumentClass(provider, candidate.Document, "Document", issues);
            WorkflowReferenceHelpers.ValidateOptionalDisplayMenuItem(provider, candidate.DocumentMenuItem, "DocumentMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, candidate.SubmitToWorkflowMenuItem, "SubmitToWorkflowMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, candidate.CancelMenuItem, "CancelMenuItem", issues);
            WorkflowReferenceHelpers.ValidateOptionalConfigKey(provider, candidate.ConfigurationKey, "ConfigurationKey", issues);

            _classRules.ValidateClassImplements(provider, candidate.StartedEventHandler, "WorkflowStartedEventHandler", "StartedEventHandler", issues);
            _classRules.ValidateClassImplements(provider, candidate.CompletedEventHandler, "WorkflowCompletedEventHandler", "CompletedEventHandler", issues);
            _classRules.ValidateClassImplements(provider, candidate.CanceledEventHandler, "WorkflowCanceledEventHandler", "CanceledEventHandler", issues);
            // 12/47 standard ConfigDataChangeEventHandler classes don't implement the interface: only warned after the save.
            WorkflowReferenceHelpers.ValidateOptionalClass(provider, candidate.ConfigDataChangeEventHandler, "ConfigDataChangeEventHandler", issues);

            if (candidate.SupportedElements != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidate.SupportedElements.Count; i++)
                {
                    var elem = candidate.SupportedElements[i];
                    string p = "SupportedElements[" + i + "]";
                    if (elem != null && !string.IsNullOrWhiteSpace(elem.Name) && !seen.Add(elem.Name))
                        issues.Add(new ValidationIssue(p + ".Name", "Duplicate SupportedElement '" + elem.Name + "'."));
                    WorkflowReferenceHelpers.ValidateWorkflowElementReference(provider, elem, p, issues);
                }
            }

            if (candidate.LineItemWorkflows != null)
            {
                for (int i = 0; i < candidate.LineItemWorkflows.Count; i++)
                {
                    var liw = candidate.LineItemWorkflows[i];
                    string path = "LineItemWorkflows[" + i + "]";
                    WorkflowReferenceHelpers.ValidateLineItemWorkflow(provider, liw, path, issues);
                    if (liw != null)
                        _documentRules.ValidateLineItemRelation(provider, candidate.Document, liw.LineItemWorkflowRelation, path + ".LineItemWorkflowRelation", issues);
                }
            }

            return issues;
        }

        /// <summary>
        /// What makes a type unusable without breaking the save (Microsoft's validators have no rule for it): no supported
        /// elements (3/124 standard, 2 obsolete), no submit (16/124) or cancel (24/124) menu item.
        /// </summary>
        protected override void OnAfterCommit(AxWorkflowTemplate committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (committed.SupportedElements == null || committed.SupportedElements.Count == 0)
                reportLines.Add("WARNING: SupportedElements is empty: the workflow type cannot be configured until it lists its approvals/tasks. Add them with supportedElements: ['<AxWorkflowApproval or AxWorkflowTask name>'].");
            if (string.IsNullOrWhiteSpace(committed.SubmitToWorkflowMenuItem))
                reportLines.Add("WARNING: SubmitToWorkflowMenuItem is empty: users cannot submit documents to this workflow. Set it to the action menu item of the submit class (108/124 standard types have one).");
            if (string.IsNullOrWhiteSpace(committed.CancelMenuItem))
                reportLines.Add("WARNING: CancelMenuItem is empty: a submitted workflow cannot be canceled from the document. Set it to an action menu item on WorkflowCancelManager (100/124 standard types have one).");
            if (_classRules.KnownNotToImplement(provider, committed.ConfigDataChangeEventHandler, "WorkflowConfigDataChangeEventHandler"))
                reportLines.Add("WARNING: ConfigDataChangeEventHandler '" + committed.ConfigDataChangeEventHandler + "' does not implement WorkflowConfigDataChangeEventHandler, so it is never called.");
        }
    }
}
