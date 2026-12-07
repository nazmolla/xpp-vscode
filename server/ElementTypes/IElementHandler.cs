using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Immutable write request passed to <see cref="IElementHandler.Create"/> and <see cref="IElementHandler.Update"/>.
    /// Carries both parsed top-level tool fields and the raw JSON dictionary so <see cref="ISchemaValidator"/>
    /// and <see cref="IIncrementalPatcher{TAx}"/> validate every key without coupling to a monolithic DTO.
    /// </summary>
    public sealed class ElementWriteInput
    {
        private static readonly IReadOnlyDictionary<string, string> EmptyProperties =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly IReadOnlyDictionary<string, object> EmptyRaw =
            new Dictionary<string, object>(StringComparer.Ordinal);
        private static readonly IReadOnlyList<string> EmptyStrings = new string[0];

        public ElementWriteInput(
            string objectType,
            string objectName,
            string rawJson = null,
            IReadOnlyDictionary<string, object> parsedRequest = null,
            ModelSaveInfo saveInfo = null,
            ModelInfo targetModel = null,
            string typedMetadataJson = null,
            IReadOnlyDictionary<string, string> properties = null,
            string declaration = null,
            IReadOnlyList<string> methods = null,
            IReadOnlyList<string> removeMethodNames = null,
            bool formatCode = true)
        {
            ObjectType = objectType ?? throw new ArgumentNullException(nameof(objectType));
            ObjectName = objectName ?? throw new ArgumentNullException(nameof(objectName));
            RawJson = rawJson;
            ParsedRequest = parsedRequest ?? EmptyRaw;
            SaveInfo = saveInfo;
            TargetModel = targetModel;
            TypedMetadataJson = typedMetadataJson;
            Properties = properties ?? EmptyProperties;
            Declaration = declaration;
            Methods = methods ?? EmptyStrings;
            RemoveMethodNames = removeMethodNames ?? EmptyStrings;
            FormatCode = formatCode;
        }

        public string ObjectType { get; }
        public string ObjectName { get; }
        public string RawJson { get; }
        public IReadOnlyDictionary<string, object> ParsedRequest { get; }
        public ModelSaveInfo SaveInfo { get; }
        public ModelInfo TargetModel { get; }
        public string TypedMetadataJson { get; }
        public IReadOnlyDictionary<string, string> Properties { get; }
        public string Declaration { get; }
        public IReadOnlyList<string> Methods { get; }
        public IReadOnlyList<string> RemoveMethodNames { get; }
        public bool FormatCode { get; }
    }

    /// <summary>
    /// Per-element-type handler contract (SRP/OCP/DIP) replacing the static <c>MetaModelBridge.ElementTypes</c> lambda map.
    /// </summary>
    public interface IElementHandler
    {
        /// <summary>Canonical object type name (e.g. <c>"AxTable"</c>, <c>"AxQuery"</c>, <c>"AxEdt"</c>, <c>"AxFormExtension"</c>).</summary>
        string ObjectType { get; }

        /// <summary>Root CLR metadata type (e.g. <c>typeof(AxTable)</c>, <c>typeof(AxQuery)</c>, <c>typeof(AxEdt)</c>).</summary>
        Type ClrType { get; }

        /// <summary>Base element type name when this handler manages an extension (e.g. <c>"AxTable"</c> for <c>"AxTableExtension"</c>); otherwise <c>null</c>.</summary>
        string BaseObjectType { get; }

        /// <summary>Top-level request keys allowed on <c>create_object</c> for this element type.</summary>
        IReadOnlyCollection<string> SupportedCreateKeys { get; }

        /// <summary>Top-level request keys allowed on <c>update_object</c> for this element type.</summary>
        IReadOnlyCollection<string> SupportedUpdateKeys { get; }

        /// <summary>Registered scalar property aliases (e.g. <c>AxForm</c> <c>Caption</c>/<c>Label</c> -&gt; <c>Design.Caption</c>).</summary>
        IReadOnlyDictionary<string, Type> PropertyAliasTargets { get; }

        /// <summary>Allowed base-object property modifications when <see cref="BaseObjectType"/> is non-null.</summary>
        IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        MetaModelResult Create(ElementWriteInput input);

        MetaModelResult Update(ElementWriteInput input);

        ReadObjectResult Read(string objectName);
    }
}
