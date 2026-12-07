using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    /// <summary>
    /// First-class handler for <see cref="AxReportExternalDataSource"/>.
    /// Validates <c>Provider</c> (<see cref="ExternalDataSourceType"/>) and <c>ConnectionString</c>
    /// (requiring non-empty connection string and rejecting embedded plaintext passwords).
    /// </summary>
    public sealed class AxReportExternalDataSourceHandler : ElementHandler<AxReportExternalDataSource>
    {
        private static readonly Regex PlaintextPasswordRegex =
            new Regex(@"(?:^|;)\s*(?:Password|Pwd)\s*=\s*[^;\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public AxReportExternalDataSourceHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportExternalDataSource",
                providerAccessor,
                new DelegateElementTemplate<AxReportExternalDataSource>(VsTemplateDefaults.CreateReportExternalDataSource),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxReportExternalDataSource candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!Enum.IsDefined(typeof(ExternalDataSourceType), candidate.Provider))
            {
                issues.Add(new ValidationIssue(
                    "Provider",
                    "Invalid ExternalDataSourceType '" + candidate.Provider + "'.",
                    allowedValues: Enum.GetNames(typeof(ExternalDataSourceType))));
            }

            if (string.IsNullOrWhiteSpace(candidate.ConnectionString))
            {
                issues.Add(new ValidationIssue(
                    "ConnectionString",
                    "AxReportExternalDataSource '" + candidate.Name + "' requires a non-empty ConnectionString."));
            }
            else if (PlaintextPasswordRegex.IsMatch(candidate.ConnectionString))
            {
                issues.Add(new ValidationIssue(
                    "ConnectionString",
                    "ConnectionString must not embed plaintext 'Password=' or 'Pwd=' credentials in metadata."));
            }

            return issues;
        }
    }
}
