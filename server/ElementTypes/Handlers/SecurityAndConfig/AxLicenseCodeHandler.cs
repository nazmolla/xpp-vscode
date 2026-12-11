using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>
    /// First-class handler for <see cref="AxLicenseCode"/>.
    /// Validates prerequisite license codes (<c>Prerequisite1</c>..<c>Prerequisite5</c>), enum fields,
    /// and runs <c>AxLicenseCodeValidator</c> via <see cref="IPlatformValidatorRunner"/>.
    /// </summary>
    public sealed class AxLicenseCodeHandler : ElementHandler<AxLicenseCode>
    {
        public AxLicenseCodeHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxLicenseCode",
                providerAccessor,
                new DelegateElementTemplate<AxLicenseCode>(VsTemplateDefaults.CreateLicenseCode),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxLicenseCode candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!Enum.IsDefined(typeof(LicenseCodeGroup), candidate.Group))
                issues.Add(new ValidationIssue("Group", "Invalid LicenseCodeGroup '" + candidate.Group + "'."));
            if (!Enum.IsDefined(typeof(SysLicensePackageType), candidate.Package))
                issues.Add(new ValidationIssue("Package", "Invalid SysLicensePackageType '" + candidate.Package + "'."));
            if (!Enum.IsDefined(typeof(LicenseCodeType), candidate.Type))
                issues.Add(new ValidationIssue("Type", "Invalid LicenseCodeType '" + candidate.Type + "'."));

            var prereqs = new[]
            {
                Tuple.Create("Prerequisite1", candidate.Prerequisite1),
                Tuple.Create("Prerequisite2", candidate.Prerequisite2),
                Tuple.Create("Prerequisite3", candidate.Prerequisite3),
                Tuple.Create("Prerequisite4", candidate.Prerequisite4),
                Tuple.Create("Prerequisite5", candidate.Prerequisite5),
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in prereqs)
            {
                string propName = item.Item1;
                string prereqName = item.Item2?.Trim();
                if (string.IsNullOrEmpty(prereqName))
                    continue;

                if (string.Equals(prereqName, candidate.Name, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(propName, "AxLicenseCode '" + candidate.Name + "' cannot list itself as a prerequisite."));
                    continue;
                }
                if (!seen.Add(prereqName))
                {
                    issues.Add(new ValidationIssue(propName, "Duplicate prerequisite license code '" + prereqName + "'."));
                    continue;
                }
                if (!provider.LicenseCodes.Exists(prereqName))
                {
                    issues.Add(new ValidationIssue(propName, "Prerequisite LicenseCode '" + prereqName + "' was not found in LicenseCodes."));
                }
            }

            return issues;
        }

        protected override void OnAfterCommit(AxLicenseCode committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            string certificate = committed.GetType().GetProperty("Certificate")?.GetValue(committed) as string;
            if (string.IsNullOrWhiteSpace(certificate))
                reportLines.Add("WARNING: License code " + committed.Name + " has no Certificate. An ISV license code is validated with the public "
                    + "certificate of your license: add the certificate (.cer) as an AxResource and set Certificate to it (Microsoft Learn: "
                    + "\"ISV licensing\"; Microsoft's own license codes use PublicKey instead).");
        }
    }
}
