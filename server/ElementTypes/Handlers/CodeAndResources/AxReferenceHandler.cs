using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// First-class handler for <see cref="AxReference"/> (.NET assembly references).
    /// Validates <c>AssemblyName</c>, finds the assembly where the compiler loads it from (PackagesLocalDirectory\bin,
    /// package bin folders, the GAC) and takes <c>Version</c>, <c>PublicKeyToken</c> and <c>AssemblyDisplayName</c> from it.
    /// </summary>
    public sealed class AxReferenceHandler : ElementHandler<AxReference>
    {
        private static readonly Regex PublicKeyTokenPattern =
            new Regex(@"^(?:null|[0-9a-fA-F]{16})$", RegexOptions.Compiled);

        private static readonly Regex SafeAssemblySimpleName =
            new Regex(@"^[A-Za-z_][A-Za-z0-9_.\-]*$", RegexOptions.Compiled);

        private readonly Func<IReadOnlyList<string>> _assemblySearchDirsAccessor;

        public AxReferenceHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            Func<IReadOnlyList<string>> assemblySearchDirsAccessor = null)
            : base(
                "AxReference",
                providerAccessor,
                new DelegateElementTemplate<AxReference>(VsTemplateDefaults.CreateReference),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _assemblySearchDirsAccessor = assemblySearchDirsAccessor;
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
            if (issues.Count > 0)
                return issues;

            // The compiler loads the assembly by its full identity: read it from the assembly itself (standard references carry
            // the real Version 421/427 and PublicKeyToken 361/427) instead of making one up.
            string dllPath = FindAssembly(asmName);
            if (dllPath == null)
            {
                issues.Add(new ValidationIssue(
                    "AssemblyName",
                    "Assembly '" + asmName + ".dll' was not found in PackagesLocalDirectory\\bin, a package's bin folder or the global assembly cache, "
                    + "so the build could not load it. Copy the DLL into the bin folder of your model's package (<custom metadata folder>\\<package>\\bin) "
                    + "or reference a C# project, then create the reference."));
                return issues;
            }

            AssemblyName identity;
            try { identity = AssemblyName.GetAssemblyName(dllPath); }
            catch (Exception ex) when (ex is BadImageFormatException || ex is IOException || ex is ArgumentException)
            {
                issues.Add(new ValidationIssue("AssemblyName", "'" + dllPath + "' is not a .NET assembly: " + ex.Message));
                return issues;
            }

            string fileVersion = identity.Version?.ToString() ?? "0.0.0.0";
            byte[] tokenBytes = identity.GetPublicKeyToken();
            string fileToken = tokenBytes == null || tokenBytes.Length == 0 ? null : string.Concat(tokenBytes.Select(b => b.ToString("x2")));
            bool displayMatches = !string.IsNullOrWhiteSpace(candidate.AssemblyDisplayName)
                && candidate.AssemblyDisplayName.Split(',')[0].Trim().Equals(asmName, StringComparison.OrdinalIgnoreCase);

            if (!displayMatches)
            {
                if (!string.IsNullOrWhiteSpace(candidate.Version) && !string.Equals(candidate.Version.Trim(), fileVersion, StringComparison.Ordinal))
                {
                    issues.Add(new ValidationIssue("Version",
                        "Version " + candidate.Version.Trim() + " doesn't match the assembly found at '" + dllPath + "' (Version " + fileVersion + "). Leave Version out to use the assembly's own."));
                    return issues;
                }
                candidate.Version = fileVersion;
                candidate.PublicKeyToken = fileToken;
                candidate.AssemblyDisplayName = identity.FullName;
            }

            return issues;
        }

        /// <summary>Where the compiler finds the assembly: PackagesLocalDirectory\bin, package bin folders, then the GAC.</summary>
        private string FindAssembly(string asmName)
        {
            string dllFile = asmName + ".dll";
            var dirs = _assemblySearchDirsAccessor?.Invoke() ?? Array.Empty<string>();
            foreach (string dir in dirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)))
            {
                string direct = Path.Combine(dir, dllFile);
                if (File.Exists(direct)) return direct;
                // A metadata root (custom folder, or PackagesLocalDirectory for its bin folder): each package's bin.
                string root = string.Equals(Path.GetFileName(dir.TrimEnd('\\', '/')), "bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir.TrimEnd('\\', '/')) : dir;
                if (root == null || !Directory.Exists(root)) continue;
                foreach (string package in SafeDirectories(root))
                {
                    string candidate = Path.Combine(package, "bin", dllFile);
                    if (File.Exists(candidate)) return candidate;
                }
            }

            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var gacRoots = new[]
            {
                Path.Combine(windows, "Microsoft.NET", "assembly", "GAC_MSIL"),
                Path.Combine(windows, "Microsoft.NET", "assembly", "GAC_64"),
                Path.Combine(windows, "Microsoft.NET", "assembly", "GAC_32"),
                Path.Combine(windows, "assembly", "GAC_MSIL"),
            };
            return gacRoots
                .Select(r => Path.Combine(r, asmName))
                .Where(Directory.Exists)
                .SelectMany(SafeDirectories)
                .Select(v => Path.Combine(v, dllFile))
                .Where(File.Exists)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static IEnumerable<string> SafeDirectories(string dir)
        {
            try { return Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
    }
}
