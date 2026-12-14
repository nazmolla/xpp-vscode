using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>Chain of Command classes of an element ([ExtensionOf(tableStr(X))] and the like), read through the metadata API.</summary>
    public interface IChainOfCommandClasses
    {
        /// <summary>
        /// Classes whose [ExtensionOf(...)] targets <paramref name="elementName"/> with one of <paramref name="intrinsics"/>
        /// (e.g. tableStr, dataEntityViewStr, viewStr).
        /// </summary>
        IEnumerable<AxClass> ExtensionClassesOf(IMetadataProvider provider, string elementName, params string[] intrinsics);
    }

    public sealed class ChainOfCommandClasses : IChainOfCommandClasses
    {
        private const string ExtensionSuffix = "_Extension";

        // Chain of Command classes must end with _Extension; by convention their name contains the extended element's name,
        // which keeps this to a few class reads instead of every extension class.
        public IEnumerable<AxClass> ExtensionClassesOf(IMetadataProvider provider, string elementName, params string[] intrinsics)
        {
            if (provider == null || string.IsNullOrWhiteSpace(elementName) || intrinsics == null || intrinsics.Length == 0) yield break;
            IEnumerable<string> names;
            try { names = provider.Classes?.GetPrimaryKeys(); } catch { names = null; }
            if (names == null) yield break;
            foreach (string className in names)
            {
                if (className == null
                    || !className.EndsWith(ExtensionSuffix, StringComparison.OrdinalIgnoreCase)
                    || className.IndexOf(elementName, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                AxClass cls;
                try { cls = provider.Classes.Read(className); } catch { cls = null; }
                var target = cls == null ? null : XppTarget.ParseExtensionOf(cls.Declaration);
                if (target != null
                    && intrinsics.Any(k => string.Equals(target.Kind, k, StringComparison.OrdinalIgnoreCase))
                    && string.Equals(target.Element, elementName, StringComparison.OrdinalIgnoreCase))
                    yield return cls;
            }
        }
    }
}
