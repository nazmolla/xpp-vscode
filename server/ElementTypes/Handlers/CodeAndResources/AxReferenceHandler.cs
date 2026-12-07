using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// First-class handler for <see cref="AxReference"/> (.NET assembly references).
    /// Validates non-empty <c>AssemblyName</c>, valid <c>Version</c> / <c>PublicKeyToken</c> syntax,
    /// and optional assembly existence in configured binary search folders when requested.
    /// </summary>
    public sealed class AxReferenceHandler : ElementHandler<AxReference>
    {
        private static readonly Regex PublicKeyTokenPattern =
            new Regex(@"^(?:null|[0-9a-fA-F]{16})$", RegexOptions.Compiled);

        private static readonly Regex SafeAssemblySimpleName =
            new Regex(@"^[A-Za-z_][A-Za-z0-9_.\-]*$", RegexOptions.Compiled);

        private readonly Func<IReadOnlyList<string>> _assemblySearchDirsAccessor;
        private readonly bool _requireAssemblyOnDisk;

        public AxReferenceHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            Func<IReadOnlyList<string>> assemblySearchDirsAccessor = null,
            bool requireAssemblyOnDisk = false)
            : base(
                "AxReference",
                providerAccessor,
                new DelegateElementTemplate<AxReference>(VsTemplateDefaults.CreateReference),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _assemblySearchDirsAccessor = assemblySearchDirsAccessor;
            _requireAssemblyOnDisk = requireAssemblyOnDisk;
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxReference candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (string.IsNullOrWhiteSpace(candidate.AssemblyName))
            {
                issues.Add(new ValidationIssue(
                    "AssemblyName",
                    "AxReference '" + candidate.Name + "' requires a non-empty AssemblyName (e.g. 'Newtonsoft.Json')."));
                return issues;
            }

            string asmName = candidate.AssemblyName.Trim();
            if (!SafeAssemblySimpleName.IsMatch(asmName)
                || asmName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || asmName.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                issues.Add(new ValidationIssue(
                    "AssemblyName",
                    "AssemblyName '" + asmName + "' must be a simple .NET assembly name without '.dll' extension or path characters."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.Version) && !Version.TryParse(candidate.Version.Trim(), out _))
            {
                issues.Add(new ValidationIssue(
                    "Version",
                    "Version '" + candidate.Version + "' is not a valid .NET assembly version (expected Major.Minor[.Build[.Revision]])."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.PublicKeyToken)
                && !PublicKeyTokenPattern.IsMatch(candidate.PublicKeyToken.Trim()))
            {
                issues.Add(new ValidationIssue(
                    "PublicKeyToken",
                    "PublicKeyToken '" + candidate.PublicKeyToken + "' must be 16 hexadecimal characters or 'null'."));
            }

            if (string.IsNullOrWhiteSpace(candidate.AssemblyDisplayName))
            {
                string ver = string.IsNullOrWhiteSpace(candidate.Version) ? "1.0.0.0" : candidate.Version.Trim();
                string pkt = string.IsNullOrWhiteSpace(candidate.PublicKeyToken) ? "null" : candidate.PublicKeyToken.Trim();
                candidate.AssemblyDisplayName = asmName + ", Version=" + ver + ", Culture=neutral, PublicKeyToken=" + pkt;
            }

            if (_requireAssemblyOnDisk && _assemblySearchDirsAccessor != null)
            {
                var dirs = _assemblySearchDirsAccessor() ?? Array.Empty<string>();
                string dllFile = asmName + ".dll";
                bool found = dirs
                    .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                    .Any(d => File.Exists(Path.Combine(d, dllFile)));

                if (!found)
                {
                    issues.Add(new ValidationIssue(
                        "AssemblyName",
                        "Assembly '" + dllFile + "' was not found in any configured assembly search directory."));
                }
            }

            return issues;
        }
    }
}
