using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    /// <summary>
    /// First-class handler for <see cref="AxReportLayoutTemplate"/>.
    /// Instantiates Visual Studio's rich default layout template (<c>HeaderTemplate</c>, <c>FooterTemplate</c>,
    /// <c>ParameterRowStyle</c>, section borders) via <see cref="VsTemplateDefaults.CreateReportLayoutTemplate"/>
    /// and validates RDL fonts, colors, border styles, and sizes.
    /// </summary>
    public sealed class AxReportLayoutTemplateHandler : ElementHandler<AxReportLayoutTemplate>
    {
        public AxReportLayoutTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportLayoutTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportLayoutTemplate>(VsTemplateDefaults.CreateReportLayoutTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxReportLayoutTemplate candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            ReportStyleValidationHelpers.ValidateStyleObjectGraph(candidate, "$", issues);
            return issues;
        }
    }
}
