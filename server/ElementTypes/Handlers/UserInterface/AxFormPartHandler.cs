using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxFormPart"/> (<c>IMetadataProvider.FormParts</c>).
    /// Validates <c>Form</c> existence in <c>provider.Forms</c> and any table/data-source bindings.
    /// </summary>
    public sealed class AxFormPartHandler : ElementHandler<AxFormPart>
    {
        public AxFormPartHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IElementTemplate<AxFormPart> template = null)
            : base(
                "AxFormPart",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxFormPart>("AxFormPart"),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxFormPart candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (isCreate && string.IsNullOrWhiteSpace(candidate.Caption))
                issues.Add(new ValidationIssue("Caption", "AxFormPart '" + candidate.Name + "' requires 'Caption' (a label id such as @MyLabels:Statistics): every standard form part has one; it is the FactBox title."));

            if (string.IsNullOrWhiteSpace(candidate.Form))
            {
                issues.Add(new ValidationIssue("Form", "AxFormPart '" + candidate.Name + "' requires 'Form' naming an existing AxForm."));
                return issues;
            }

            AxForm targetForm = provider.Forms.Read(candidate.Form);
            if (targetForm == null)
            {
                issues.Add(new ValidationIssue("Form", "Form '" + candidate.Form + "' not found in IMetadataProvider.Forms."));
                return issues;
            }

            // Validate optional Table or DataSource property if present on extended/future metadata versions.
            string boundTable = candidate.GetType().GetProperty("Table")?.GetValue(candidate) as string;
            if (!string.IsNullOrWhiteSpace(boundTable) && !DataModelReferenceLookup.TableLikeExists(provider, boundTable))
            {
                issues.Add(new ValidationIssue("Table", "Table '" + boundTable + "' not found."));
            }

            string boundDs = candidate.GetType().GetProperty("DataSource")?.GetValue(candidate) as string;
            if (!string.IsNullOrWhiteSpace(boundDs))
            {
                var dsNames = new HashSet<string>(
                    FormIncrementalPatcher.CollectAllDataSources(targetForm).Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)),
                    StringComparer.OrdinalIgnoreCase);
                if (!dsNames.Contains(boundDs))
                    issues.Add(new ValidationIssue("DataSource", "DataSource '" + boundDs + "' not found on form '" + candidate.Form + "'."));
            }

            return issues;
        }
    }
}
