using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>The packages generated classes use, and which of them a model doesn't reference (directly or through its references).</summary>
    internal interface IPackageReferenceCheck
    {
        PackageReferenceReport Check(string modelName, IEnumerable<AxClass> classes);
    }

    internal sealed class PackageReferenceReport
    {
        public List<string> Required { get; } = new List<string>();
        public List<string> Missing { get; } = new List<string>();
    }

    internal sealed class PackageReferenceCheck : IPackageReferenceCheck
    {
        private const int MaxNames = 1000;
        private static readonly Regex StaticCall = new Regex(@"\b([A-Za-z_][A-Za-z0-9_]*)\s*::", RegexOptions.Compiled);
        private static readonly Regex NewCall = new Regex(@"\bnew\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled);
        private static readonly Regex Declaration = new Regex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s+[A-Za-z_][A-Za-z0-9_]*\s*(=|;)", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "return", "var", "str", "int", "int64", "real", "boolean", "date", "utcdatetime", "container", "anytype", "guid", "void",
            "super", "this", "public", "private", "protected", "internal", "static", "final", "using", "throw", "else", "case",
        };

        private readonly IMetadataCore _core;

        public PackageReferenceCheck(IMetadataCore core)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
        }

        /// <summary>The type names the classes use: base class, member types, attributes, and the types the code calls or declares.</summary>
        internal static List<string> TypeNames(IEnumerable<AxClass> classes)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string name)
            {
                if (!string.IsNullOrWhiteSpace(name) && names.Count < MaxNames && !Keywords.Contains(name.Trim()))
                    names.Add(name.Trim());
            }
            void FromSource(string source)
            {
                if (string.IsNullOrEmpty(source)) return;
                foreach (Match m in StaticCall.Matches(source)) Add(m.Groups[1].Value);
                foreach (Match m in NewCall.Matches(source)) Add(m.Groups[1].Value);
                foreach (Match m in Declaration.Matches(source)) Add(m.Groups[1].Value);
            }
            foreach (var cls in classes ?? Enumerable.Empty<AxClass>())
            {
                Add(cls.Extends);
                foreach (var attribute in cls.Attributes ?? new List<AxAttribute>()) Add(attribute.Name);
                foreach (AxClassMemberVariable member in cls.Members ?? Enumerable.Empty<AxClassMemberVariable>()) Add(member.TypeName);
                foreach (AxMethod method in cls.Methods ?? Enumerable.Empty<AxMethod>())
                {
                    foreach (var attribute in method.Attributes ?? new List<AxAttribute>()) Add(attribute.Name);
                    FromSource(method.Source);
                }
            }
            names.RemoveWhere(n => classes.Any(c => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)));
            return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The packages a package can use: itself and everything it references, transitively.</summary>
        internal static HashSet<string> Reachable(string package, IDictionary<string, IEnumerable<string>> referencesByPackage)
        {
            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            if (!string.IsNullOrEmpty(package)) pending.Push(package);
            while (pending.Count > 0)
            {
                string next = pending.Pop();
                if (!reachable.Add(next)) continue;
                if (referencesByPackage.TryGetValue(next, out var references))
                    foreach (string reference in references ?? Enumerable.Empty<string>())
                        if (!string.IsNullOrEmpty(reference)) pending.Push(reference);
            }
            return reachable;
        }

        public PackageReferenceReport Check(string modelName, IEnumerable<AxClass> classes)
        {
            var report = new PackageReferenceReport();
            var list = (classes ?? Enumerable.Empty<AxClass>()).ToList();
            var model = string.IsNullOrEmpty(modelName) ? null : _core.MetaService.GetModel(modelName);
            if (model == null || list.Count == 0) return report;

            var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in TypeNames(list))
            {
                string package = PackageOf(name);
                if (!string.IsNullOrEmpty(package)) packages.Add(package);
            }
            packages.Remove(model.Module);

            var referencesByPackage = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in _core.MetaService.GetModels().Where(m => !string.IsNullOrEmpty(m.Module)).GroupBy(m => m.Module, StringComparer.OrdinalIgnoreCase))
                referencesByPackage[group.Key] = group.SelectMany(m => m.ModuleReferences ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var reachable = Reachable(model.Module, referencesByPackage);

            report.Required.AddRange(packages.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            report.Missing.AddRange(report.Required.Where(p => !reachable.Contains(p)));
            return report;
        }

        private string PackageOf(string typeName)
        {
            var provider = _core.MetadataProvider;
            try
            {
                if (provider.Classes.Exists(typeName)) return provider.Classes.GetModelInfo(typeName)?.FirstOrDefault()?.Module;
                if (provider.Tables.Exists(typeName)) return provider.Tables.GetModelInfo(typeName)?.FirstOrDefault()?.Module;
                if (provider.Enums.Exists(typeName)) return provider.Enums.GetModelInfo(typeName)?.FirstOrDefault()?.Module;
                if (provider.Edts.Exists(typeName)) return provider.Edts.GetModelInfo(typeName)?.FirstOrDefault()?.Module;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                Log.Write("Package of " + typeName + ": " + ex.Message);
            }
            return null;
        }
    }
}
