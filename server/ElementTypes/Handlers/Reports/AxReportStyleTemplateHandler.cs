using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    /// <summary>
    /// Generic first-class handler for the 5 SSRS report data-region style template types:
    /// <see cref="AxReportListStyleTemplate"/>, <see cref="AxReportMatrixStyleTemplate"/>,
    /// <see cref="AxReportPieDoughnutChartStyleTemplate"/>, <see cref="AxReportTableStyleTemplate"/>,
    /// and <see cref="AxReportXYChartStyleTemplate"/>.
    /// </summary>
    public class AxReportStyleTemplateHandler<TAx> : ElementHandler<TAx>
        where TAx : AxReportStyleTemplate, INamedObject
    {
        public AxReportStyleTemplateHandler(
            string objectType,
            Func<IMetadataProvider> providerAccessor,
            IElementTemplate<TAx> template,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                objectType,
                providerAccessor,
                template,
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            TAx candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate is AxReportChartStyleTemplate chartStyle
                && !Enum.IsDefined(typeof(ChartPalette), chartStyle.Palette))
            {
                issues.Add(new ValidationIssue(
                    "Palette",
                    "Invalid ChartPalette '" + chartStyle.Palette + "'.",
                    allowedValues: Enum.GetNames(typeof(ChartPalette))));
            }

            ReportStyleValidationHelpers.ValidateStyleObjectGraph(candidate, "$", issues);
            return issues;
        }
    }

    public sealed class AxReportListStyleTemplateHandler : AxReportStyleTemplateHandler<AxReportListStyleTemplate>
    {
        public AxReportListStyleTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportListStyleTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportListStyleTemplate>(VsTemplateDefaults.CreateReportListStyleTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }
    }

    public sealed class AxReportMatrixStyleTemplateHandler : AxReportStyleTemplateHandler<AxReportMatrixStyleTemplate>
    {
        public AxReportMatrixStyleTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportMatrixStyleTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportMatrixStyleTemplate>(VsTemplateDefaults.CreateReportMatrixStyleTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }
    }

    public sealed class AxReportPieDoughnutChartStyleTemplateHandler : AxReportStyleTemplateHandler<AxReportPieDoughnutChartStyleTemplate>
    {
        public AxReportPieDoughnutChartStyleTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportPieDoughnutChartStyleTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportPieDoughnutChartStyleTemplate>(VsTemplateDefaults.CreateReportPieDoughnutChartStyleTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }
    }

    public sealed class AxReportTableStyleTemplateHandler : AxReportStyleTemplateHandler<AxReportTableStyleTemplate>
    {
        public AxReportTableStyleTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportTableStyleTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportTableStyleTemplate>(VsTemplateDefaults.CreateReportTableStyleTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }
    }

    public sealed class AxReportXYChartStyleTemplateHandler : AxReportStyleTemplateHandler<AxReportXYChartStyleTemplate>
    {
        public AxReportXYChartStyleTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportXYChartStyleTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxReportXYChartStyleTemplate>(VsTemplateDefaults.CreateReportXYChartStyleTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }
    }
}
