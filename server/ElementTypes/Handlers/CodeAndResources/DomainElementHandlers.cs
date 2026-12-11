using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.Analytics;
using XppVsCode.Server.ElementTypes.Handlers.Reports;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Handlers.Services;
using XppVsCode.Server.ElementTypes.Handlers.Workflow;
using XppVsCode.Server.Ownership;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// Pure constructor-DI composition factory creating all 47 domain <see cref="IElementHandler"/> instances
    /// across Code &amp; Resources (8), Security &amp; Configuration (10), Services (2), Workflow (12),
    /// Analytics &amp; BI (6), and SSRS Reports (9).
    /// </summary>
    public static class DomainElementHandlers
    {
        public static IReadOnlyList<IElementHandler> CreateAll(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ElementRuleServices rules,
            ExtensionModificationCatalog modificationCatalog = null,
            ICodeExtensionValidator codeExtensionValidator = null,
            Func<string> customMetadataFolderAccessor = null,
            Func<IReadOnlyList<string>> assemblySearchDirsAccessor = null,
            Action<string, string> onCompanionElementCreated = null,
            Func<IReadOnlyList<string>> allowedSourceRootsAccessor = null)
        {
            if (providerAccessor == null) throw new ArgumentNullException(nameof(providerAccessor));
            if (schemaValidator == null) throw new ArgumentNullException(nameof(schemaValidator));
            if (graphMapper == null) throw new ArgumentNullException(nameof(graphMapper));
            if (validatorRunner == null) throw new ArgumentNullException(nameof(validatorRunner));
            if (rules == null) throw new ArgumentNullException(nameof(rules));

            var catalog = modificationCatalog ?? new ExtensionModificationCatalog();

            var handlers = new IElementHandler[]
            {
                // 1. Code & Resources + Labels (8 types: 7 root + 1 extension)
                new AxClassHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, codeExtensionValidator),
                new AxMacroDictionaryHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxEventSubscriptionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxResourceHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, customMetadataFolderAccessor, allowedSourceRootsAccessor),
                new AxReferenceHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, assemblySearchDirsAccessor),
                new AxSkillHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                AxSkillExtensionHandlerFactory.TryCreate(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),
                new AxLabelFileHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, customMetadataFolderAccessor, onCompanionElementCreated),

                // 2. Security & Configuration (10 types: 8 root + 2 extensions)
                new AxSecurityPrivilegeHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.GrantPolicy),
                new AxSecurityDutyHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxSecurityDutyExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),
                new AxSecurityRoleHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxSecurityRoleExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),
                new AxSecurityPolicyHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxSecurityDirectAccessPermissionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxConfigurationKeyHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxConfigurationKeyGroupHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxLicenseCodeHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),

                // 3. Services (2 types)
                new AxServiceHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxServiceGroupHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),

                // 4. Workflow (12 types: 9 root + 3 extensions)
                new AxWorkflowCategoryHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxWorkflowTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses, rules.WorkflowDocuments),
                new AxWorkflowTemplateExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),
                new AxWorkflowApprovalHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses, rules.WorkflowDocuments, rules.WorkflowOutcomes),
                new AxWorkflowApprovalExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),
                new AxWorkflowTaskHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses, rules.WorkflowDocuments, rules.WorkflowOutcomes),
                new AxWorkflowTaskExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowOutcomes, catalog),
                new AxWorkflowAutomatedTaskHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses),
                new AxWorkflowDueDateCalculationProviderHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses),
                new AxWorkflowHierarchyAssignmentProviderHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses),
                new AxWorkflowParticipantAssignmentProviderHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses),
                new AxWorkflowQueueAssignmentProviderHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.WorkflowClasses),

                // 5. Analytics & BI (6 types)
                new AxKpiHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxAggregateMeasurementHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxAggregateDimensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxAggregateDataEntityHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxAggregateCalculatedMeasureTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxAggregateCalculatedMeasureTemplateOtherPeriodHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),

                // 6. SSRS Reports (9 types)
                new AxReportHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportEmbeddedImageHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportExternalDataSourceHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportLayoutTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportListStyleTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportMatrixStyleTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportPieDoughnutChartStyleTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportTableStyleTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxReportXYChartStyleTemplateHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
            };

            return new ReadOnlyCollection<IElementHandler>(handlers.Where(h => h != null).ToArray());
        }
    }
}
