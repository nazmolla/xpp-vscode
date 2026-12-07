using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Analytics
{
    /// <summary>
    /// First-class handler for <see cref="AxAggregateCalculatedMeasureTemplate"/>.
    /// Validates MDX/calculated measure template <c>Expression</c> and balanced <c>[%...%]</c> parameter placeholders.
    /// </summary>
    public sealed class AxAggregateCalculatedMeasureTemplateHandler : ElementHandler<AxAggregateCalculatedMeasureTemplate>
    {
        public AxAggregateCalculatedMeasureTemplateHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxAggregateCalculatedMeasureTemplate",
                providerAccessor,
                new DelegateElementTemplate<AxAggregateCalculatedMeasureTemplate>(VsTemplateDefaults.CreateAggregateCalculatedMeasureTemplate),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxAggregateCalculatedMeasureTemplate candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            ValidateTemplateExpression(candidate.Expression, "Expression", required: true, issues);
            return issues;
        }

        internal static void ValidateTemplateExpression(
            string expression,
            string propertyName,
            bool required,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(expression))
            {
                if (required)
                {
                    issues.Add(new ValidationIssue(
                        propertyName,
                        propertyName + " is required on calculated measure templates (e.g. '[%Measure0%] - [%Measure1%]')."));
                }
                return;
            }

            // Ensure [% ... %] template placeholders are balanced and non-empty.
            int idx = 0;
            while (idx < expression.Length)
            {
                int open = expression.IndexOf("[%", idx, StringComparison.Ordinal);
                if (open < 0)
                {
                    if (expression.IndexOf("%]", idx, StringComparison.Ordinal) >= 0)
                        issues.Add(new ValidationIssue(propertyName, "Unmatched '%]' closing token in " + propertyName + "."));
                    break;
                }

                int close = expression.IndexOf("%]", open + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    issues.Add(new ValidationIssue(propertyName, "Unclosed '[%' placeholder in " + propertyName + "."));
                    break;
                }

                string token = expression.Substring(open + 2, close - (open + 2)).Trim();
                if (string.IsNullOrEmpty(token))
                    issues.Add(new ValidationIssue(propertyName, "Empty '[%%]' placeholder in " + propertyName + "."));

                idx = close + 2;
            }
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxAggregateCalculatedMeasureTemplateOtherPeriod"/>.
    /// Validates both <c>Expression</c> and <c>OtherExpression</c> template structures.
    /// </summary>
    public sealed class AxAggregateCalculatedMeasureTemplateOtherPeriodHandler : ElementHandler<AxAggregateCalculatedMeasureTemplateOtherPeriod>
    {
        public AxAggregateCalculatedMeasureTemplateOtherPeriodHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxAggregateCalculatedMeasureTemplateOtherPeriod",
                providerAccessor,
                new DelegateElementTemplate<AxAggregateCalculatedMeasureTemplateOtherPeriod>(VsTemplateDefaults.CreateAggregateCalculatedMeasureTemplateOtherPeriod),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxAggregateCalculatedMeasureTemplateOtherPeriod candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            AxAggregateCalculatedMeasureTemplateHandler.ValidateTemplateExpression(candidate.Expression, "Expression", required: true, issues);
            AxAggregateCalculatedMeasureTemplateHandler.ValidateTemplateExpression(candidate.OtherExpression, "OtherExpression", required: false, issues);
            return issues;
        }
    }
}
