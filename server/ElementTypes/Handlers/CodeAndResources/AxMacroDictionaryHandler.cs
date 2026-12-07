using System;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// Incremental patcher allowing callers to set <see cref="AxMacroDictionary.Source"/> via top-level <c>source</c>
    /// in addition to <c>declaration</c>, <c>properties.Source</c>, or <c>typedMetadata.Source</c>.
    /// </summary>
    public sealed class MacroDictionaryPatcher : IncrementalPatcherBase<AxMacroDictionary, string>
    {
        private static readonly string[] Keys = { "source" };

        public MacroDictionaryPatcher() : base(Keys, Keys)
        {
        }

        public override PatchPlan<string> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxMacroDictionary current,
            bool isCreate)
        {
            if (rawRequest == null)
                return new PatchPlan<string>(null);

            foreach (var kv in rawRequest)
            {
                if (!string.Equals(kv.Key, "source", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Value == null)
                    return new PatchPlan<string>(string.Empty);
                if (!(kv.Value is string s))
                    return new PatchPlan<string>(null, new[] { new ValidationIssue("source", "'source' must be a string.", "string") });
                return new PatchPlan<string>(s);
            }

            return new PatchPlan<string>(null);
        }

        public override IReadOnlyList<string> Apply(AxMacroDictionary target, string patch)
        {
            if (patch == null) return Array.Empty<string>();
            target.Source = patch;
            return new[] { "Applied macro dictionary source (" + patch.Length + " char(s))." };
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxMacroDictionary"/> (<c>#macrolib</c> macro libraries).
    /// Maps <c>declaration</c>, <c>source</c>, <c>properties["Source"]</c>, or <c>typedMetadata.Source</c>
    /// cleanly to <see cref="AxMacroDictionary.Source"/> and bounds large macro bodies on <c>Read</c>.
    /// </summary>
    public sealed class AxMacroDictionaryHandler : ElementHandler<AxMacroDictionary>
    {
        private const int MaxReadSourceChars = 65536;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly AsyncLocal<ElementWriteInput> _activeInput = new AsyncLocal<ElementWriteInput>();

        public AxMacroDictionaryHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxMacroDictionary",
                providerAccessor,
                new DelegateElementTemplate<AxMacroDictionary>(VsTemplateDefaults.CreateMacroDictionary),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new MacroDictionaryPatcher())
        {
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            _activeInput.Value = input;
            try
            {
                return base.Create(input);
            }
            finally
            {
                _activeInput.Value = null;
            }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            _activeInput.Value = input;
            try
            {
                return base.Update(input);
            }
            finally
            {
                _activeInput.Value = null;
            }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxMacroDictionary candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var active = _activeInput.Value;
            if (active != null && active.Declaration != null)
            {
                // ElementHandler<T> maps input.Declaration to a "Declaration" property if present;
                // AxMacroDictionary stores its X++ macro body in Source.
                candidate.Source = AxClassHandler.PrepareSource(active.Declaration, active.FormatCode);
            }
            else if (active != null && active.FormatCode && !string.IsNullOrEmpty(candidate.Source))
            {
                candidate.Source = AxClassHandler.PrepareSource(candidate.Source, formatCode: true);
            }

            return Array.Empty<ValidationIssue>();
        }

        protected override void EnrichReadResult(AxMacroDictionary element, IMetadataProvider provider, ReadObjectResult result)
        {
            string source = element.Source ?? string.Empty;
            int lineCount = source.Length == 0 ? 0 : source.Replace("\r\n", "\n").Split('\n').Length;

            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            // Keep Properties concise while exposing the macro body in Declaration (bounded).
            result.Properties.Remove("Source");
            result.Properties["LineCount"] = lineCount.ToString();
            result.Properties["CharacterCount"] = source.Length.ToString();

            if (source.Length > MaxReadSourceChars)
            {
                string bounded = source.Substring(0, MaxReadSourceChars)
                    + "\n/* ... truncated (" + source.Length + " total chars) ... */";
                result.Declaration = bounded;

                var graph = _graphMapper.ExtractGraph(element);
                if (graph != null)
                {
                    graph["Source"] = bounded;
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                    result.TypedMetadataJson = serializer.Serialize(graph);
                }
            }
            else
            {
                result.Declaration = source;
            }
        }
    }
}
