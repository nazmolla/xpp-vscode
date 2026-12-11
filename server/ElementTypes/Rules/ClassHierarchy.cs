using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>Yes, no, or unknown (a class in the hierarchy can't be read, e.g. a kernel class).</summary>
    public enum HierarchyAnswer { Yes, No, Unknown }

    /// <summary>Base classes and interfaces of X++ classes, read through the metadata API.</summary>
    public interface IClassHierarchy
    {
        /// <summary>
        /// The class and its base classes by the metadata <c>Extends</c> property, starting with <paramref name="className"/>.
        /// <paramref name="complete"/> is false when the chain ends at a class that can't be read.
        /// </summary>
        IReadOnlyList<AxClass> MetadataChain(IMetadataProvider provider, string className, out bool complete);

        /// <summary>
        /// Base class and interfaces as metadata knows them: the provider's Extends/Implements, else the declaration
        /// (new classes are not compiled yet, so only their declaration names them).
        /// </summary>
        void ReadHeritage(AxClass cls, out string extends, out List<string> implements);

        /// <summary>Whether the class is or extends <paramref name="baseName"/> (declaration-aware).</summary>
        HierarchyAnswer Extends(IMetadataProvider provider, string className, string baseName);

        /// <summary>Whether the class or a base class implements <paramref name="interfaceName"/>, directly or through interface inheritance (declaration-aware).</summary>
        HierarchyAnswer Implements(IMetadataProvider provider, string className, string interfaceName);
    }

    /// <summary>
    /// Microsoft's platform validator only sees compiled classes, so it reports new classes as not extending/implementing
    /// anything; this reads the metadata instead.
    /// </summary>
    public sealed class ClassHierarchy : IClassHierarchy
    {
        public IReadOnlyList<AxClass> MetadataChain(IMetadataProvider provider, string className, out bool complete)
        {
            var chain = new List<AxClass>();
            complete = true;
            if (provider?.Classes == null) { complete = false; return chain; }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (string name = className; !string.IsNullOrWhiteSpace(name) && seen.Add(name);)
            {
                AxClass cls;
                try { cls = provider.Classes.Read(name); } catch { cls = null; }
                if (cls == null) { complete = false; break; }
                chain.Add(cls);
                name = cls.Extends;
            }
            return chain;
        }

        public void ReadHeritage(AxClass cls, out string extends, out List<string> implements)
        {
            var parsed = XppSignature.ParseClassDeclaration(cls.Declaration);
            extends = !string.IsNullOrWhiteSpace(cls.Extends) ? cls.Extends.Trim() : parsed?.Extends;
            implements = new List<string>();
            if (cls.Implements != null) implements.AddRange(cls.Implements.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()));
            if (parsed?.Implements != null) implements.AddRange(parsed.Implements);
        }

        public HierarchyAnswer Extends(IMetadataProvider provider, string className, string baseName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = className?.Trim();
            while (!string.IsNullOrEmpty(current) && visited.Add(current))
            {
                if (string.Equals(current, baseName, StringComparison.OrdinalIgnoreCase)) return HierarchyAnswer.Yes;
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) return HierarchyAnswer.Unknown;
                ReadHeritage(cls, out current, out _);
            }
            return HierarchyAnswer.No;
        }

        public HierarchyAnswer Implements(IMetadataProvider provider, string className, string interfaceName)
        {
            bool unresolved = false;
            var visitedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedInterfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = className?.Trim();
            while (!string.IsNullOrEmpty(current) && visitedClasses.Add(current))
            {
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) { unresolved = true; break; }
                ReadHeritage(cls, out string extends, out List<string> implements);
                var queue = new Queue<string>(implements);
                while (queue.Count > 0)
                {
                    string iface = queue.Dequeue();
                    if (string.Equals(iface, interfaceName, StringComparison.OrdinalIgnoreCase)) return HierarchyAnswer.Yes;
                    if (!visitedInterfaces.Add(iface)) continue;
                    AxClass ifaceCls = provider.Classes.Read(iface);
                    if (ifaceCls == null) { unresolved = true; continue; }
                    ReadHeritage(ifaceCls, out string ifaceExtends, out List<string> ifaceImplements);
                    if (!string.IsNullOrEmpty(ifaceExtends)) queue.Enqueue(ifaceExtends);
                    foreach (string i in ifaceImplements) queue.Enqueue(i);
                }
                current = extends;
            }
            return unresolved ? HierarchyAnswer.Unknown : HierarchyAnswer.No;
        }
    }
}
