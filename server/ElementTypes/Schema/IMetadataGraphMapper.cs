using System;
using System.Collections.Generic;

namespace XppVsCode.Server.ElementTypes
{
    public enum GraphExtractionFormat
    {
        /// <summary>Full lossless graph including all non-null properties and <c>"$type"</c> discriminators when runtime type != declared type.</summary>
        Full,

        /// <summary>Compact graph omitting properties equal to a fresh default instance (preserving <c>Name</c> and <c>"$type"</c>).</summary>
        NonDefaultOnly
    }

    /// <summary>
    /// Instance-based, strict bidirectional <c>Ax*</c> &lt;-&gt; JSON dictionary mapper replacing the static
    /// <c>ApplyTypedMetadataGraph</c> / <c>ExtractMetadataGraph</c> methods without depth cutoffs or silent value drops.
    /// </summary>
    public interface IMetadataGraphMapper
    {
        void ApplyGraph(object target, IReadOnlyDictionary<string, object> node);

        void ApplyScalarProperties(
            object target,
            IReadOnlyDictionary<string, string> properties,
            IReadOnlyDictionary<string, Type> aliasTargets = null,
            bool isExtension = false);

        Dictionary<string, object> ExtractGraph(object source, GraphExtractionFormat format = GraphExtractionFormat.Full);

        string SerializeGraph(object source, GraphExtractionFormat format = GraphExtractionFormat.Full);
    }
}
