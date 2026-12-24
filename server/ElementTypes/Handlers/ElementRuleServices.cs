using System;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;
using XppVsCode.Server.ElementTypes.Handlers.Workflow;

namespace XppVsCode.Server.ElementTypes.Handlers
{
    /// <summary>
    /// The rule services the element handlers share, constructed once by the composition root (<see cref="AllElementHandlers"/>)
    /// and handed to the handler factories, which pass each handler only the rules it uses through its constructor.
    /// </summary>
    public sealed class ElementRuleServices
    {
        public ElementRuleServices(
            IClassHierarchy classHierarchy,
            ISecurityGrantPolicy grantPolicy,
            IReadOutputWriter readOutput,
            IDataModelReadShapes readShapes,
            IDataEntityPublicNames dataEntityPublicNames,
            IDataEntityStagingTableBuilder stagingTableBuilder,
            IEntityFieldMappingRules entityFieldMapping,
            IMenuItemLicenseRules menuItemLicenses,
            IWorkflowClassRules workflowClasses,
            IWorkflowDocumentRules workflowDocuments,
            IWorkflowOutcomeRules workflowOutcomes,
            IQueryJoinRules queryJoins,
            IFormFieldRules formFields,
            ITableMethodMembers tableMethods,
            IComputedFieldRules computedFields,
            IIndexFieldRules indexFields,
            IFormPatternApplier formPatternApplier = null)
        {
            ClassHierarchy = classHierarchy ?? throw new ArgumentNullException(nameof(classHierarchy));
            GrantPolicy = grantPolicy ?? throw new ArgumentNullException(nameof(grantPolicy));
            ReadOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
            ReadShapes = readShapes ?? throw new ArgumentNullException(nameof(readShapes));
            DataEntityPublicNames = dataEntityPublicNames ?? throw new ArgumentNullException(nameof(dataEntityPublicNames));
            StagingTableBuilder = stagingTableBuilder ?? throw new ArgumentNullException(nameof(stagingTableBuilder));
            EntityFieldMapping = entityFieldMapping ?? throw new ArgumentNullException(nameof(entityFieldMapping));
            MenuItemLicenses = menuItemLicenses ?? throw new ArgumentNullException(nameof(menuItemLicenses));
            WorkflowClasses = workflowClasses ?? throw new ArgumentNullException(nameof(workflowClasses));
            WorkflowDocuments = workflowDocuments ?? throw new ArgumentNullException(nameof(workflowDocuments));
            WorkflowOutcomes = workflowOutcomes ?? throw new ArgumentNullException(nameof(workflowOutcomes));
            QueryJoins = queryJoins ?? throw new ArgumentNullException(nameof(queryJoins));
            FormFields = formFields ?? throw new ArgumentNullException(nameof(formFields));
            TableMethods = tableMethods ?? throw new ArgumentNullException(nameof(tableMethods));
            ComputedFields = computedFields ?? throw new ArgumentNullException(nameof(computedFields));
            IndexFields = indexFields ?? throw new ArgumentNullException(nameof(indexFields));
            FormPatternApplier = formPatternApplier;
        }

        public IClassHierarchy ClassHierarchy { get; }
        public ISecurityGrantPolicy GrantPolicy { get; }

        /// <summary>The form pattern engine; null when the host has none (unit tests).</summary>
        public IFormPatternApplier FormPatternApplier { get; }

        public IReadOutputWriter ReadOutput { get; }
        public IDataModelReadShapes ReadShapes { get; }
        public IDataEntityPublicNames DataEntityPublicNames { get; }
        public IDataEntityStagingTableBuilder StagingTableBuilder { get; }
        public IEntityFieldMappingRules EntityFieldMapping { get; }
        public IMenuItemLicenseRules MenuItemLicenses { get; }
        public IWorkflowClassRules WorkflowClasses { get; }
        public IWorkflowDocumentRules WorkflowDocuments { get; }
        public IWorkflowOutcomeRules WorkflowOutcomes { get; }
        public IQueryJoinRules QueryJoins { get; }
        public IFormFieldRules FormFields { get; }
        public ITableMethodMembers TableMethods { get; }
        public IComputedFieldRules ComputedFields { get; }
        public IIndexFieldRules IndexFields { get; }
    }
}
