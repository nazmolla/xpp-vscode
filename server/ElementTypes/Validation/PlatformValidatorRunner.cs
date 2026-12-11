using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using Microsoft.Dynamics.AX.Metadata.Validation;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Discovers and executes all concrete <c>Validator&lt;T&gt;</c> classes in
    /// <c>Microsoft.Dynamics.AX.Metadata.Validation.dll</c> against an in-memory candidate wrapped by
    /// <see cref="InMemoryOverlayMetadataProvider"/> before any disk write occurs.
    ///
    /// Performance &amp; safety guarantees:
    /// - Validator types per CLR element type are discovered once and cached.
    /// - <c>AxFormExtensionValidator.tableExtendedByList</c> is built once per runner instance under a lock
    ///   (never on a background thread before <c>MetadataHost.EnsureLoaded</c>) and reused across form-extension runs.
    /// - When updating an existing element (<c>existingOrNull != null</c>), runs applicable validators on
    ///   <c>existingOrNull</c> first so pre-existing legacy/standard diagnostics never block unrelated edits.
    /// </summary>
    public sealed class PlatformValidatorRunner : IPlatformValidatorRunner
    {
        private sealed class ValidatorDescriptor
        {
            public ValidatorDescriptor(Type validatorType, Type targetElementType, ConstructorInfo ctor)
            {
                ValidatorType = validatorType;
                TargetElementType = targetElementType;
                Constructor = ctor;
                InitializeMethod = validatorType.GetMethod("Initialize", new[] { typeof(IMetadataProvider) });
                ValidateMethod = validatorType.GetMethod(
                    "Validate",
                    new[]
                    {
                        targetElementType,
                        typeof(Uri),
                        typeof(IMetadataProvider),
                        typeof(IDiagnosticSink),
                        typeof(MetaReadHeader),
                        typeof(ModelCustomizationLevel)
                    });
            }

            public Type ValidatorType { get; }
            public Type TargetElementType { get; }
            public ConstructorInfo Constructor { get; }
            public MethodInfo InitializeMethod { get; }
            public MethodInfo ValidateMethod { get; }
        }

        private readonly IElementTypeRegistry _registry;
        private readonly IPlatformDiagnosticPolicy _diagnosticPolicy;
        private readonly IReadOnlyList<ValidatorDescriptor> _allValidators;
        private readonly ConcurrentDictionary<Type, IReadOnlyList<ValidatorDescriptor>> _validatorsByElementType =
            new ConcurrentDictionary<Type, IReadOnlyList<ValidatorDescriptor>>();

        private readonly object _formExtCacheLock = new object();
        private volatile object _cachedTableExtendedByList;

        public PlatformValidatorRunner(IPlatformDiagnosticPolicy diagnosticPolicy, IElementTypeRegistry registry = null)
        {
            _diagnosticPolicy = diagnosticPolicy ?? throw new ArgumentNullException(nameof(diagnosticPolicy));
            _registry = registry ?? new ElementTypeRegistry();
            _allValidators = DiscoverValidators();
        }

        public string DescribeDiagnostic(DiagnosticItem diagnostic, bool blocking) => _diagnosticPolicy.Describe(diagnostic, blocking);

        public void InvalidateCache()
        {
            lock (_formExtCacheLock)
            {
                _cachedTableExtendedByList = null;
            }
        }

        /// <summary>All concrete non-generic <c>Validator&lt;T&gt;</c> types discovered in <c>Microsoft.Dynamics.AX.Metadata.Validation.dll</c>.</summary>
        public IReadOnlyList<Type> DiscoveredValidatorTypes =>
            _allValidators.Select(v => v.ValidatorType).ToArray();

        public PlatformValidationResult ValidateCandidate<TAx>(
            IMetadataProvider provider,
            string objectType,
            string objectName,
            TAx candidate,
            TAx existingOrNull = null,
            ModelInfo targetModel = null,
            IEnumerable<OverlayEntry> additionalOverlays = null)
            where TAx : class
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (string.IsNullOrWhiteSpace(objectType)) throw new ArgumentNullException(nameof(objectType));
            if (string.IsNullOrWhiteSpace(objectName)) throw new ArgumentNullException(nameof(objectName));
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));

            Type runtimeType = candidate.GetType();
            var applicable = GetApplicableValidators(runtimeType);
            if (applicable.Count == 0)
                return PlatformValidationResult.Empty;

            ModelCustomizationLevel customization = targetModel?.Customization ?? ModelCustomizationLevel.Allow;

            // 1. Collect baseline diagnostics on the existing stored object (if updating) against the real provider.
            var baselineErrors = new List<DiagnosticItem>();
            var baselineErrorKeys = new HashSet<string>(StringComparer.Ordinal);
            var baselineWarningKeys = new HashSet<string>(StringComparer.Ordinal);

            if (existingOrNull != null)
            {
                var baselineDiagnostics = ExecuteValidators(
                    applicable, existingOrNull, objectType, objectName, provider, customization);
                foreach (var entry in baselineDiagnostics)
                {
                    var diag = entry.Value;
                    if (_diagnosticPolicy.IsBlocking(entry.Key, diag, existingOrNull, provider))
                    {
                        baselineErrors.Add(diag);
                        baselineErrorKeys.Add(DiagnosticSignature(diag));
                    }
                    else if (PlatformValidationResult.IsWarningSeverity(diag) || PlatformValidationResult.IsErrorSeverity(diag))
                    {
                        baselineWarningKeys.Add(DiagnosticSignature(diag));
                    }
                }
            }

            // 2. Build InMemoryOverlayMetadataProvider containing the unsaved candidate (+ any companion overlays).
            var overlays = new List<OverlayEntry>
            {
                new OverlayEntry(objectType, objectName, candidate, targetModel)
            };
            if (additionalOverlays != null)
            {
                foreach (var extra in additionalOverlays)
                    if (extra != null) overlays.Add(extra);
            }

            IMetadataProvider overlayProvider = new InMemoryOverlayMetadataProvider(provider, overlays, _registry).AsProvider();

            // 3. Run applicable validators against the overlaid in-memory provider!
            var candidateDiagnostics = ExecuteValidators(
                applicable, candidate, objectType, objectName, overlayProvider, customization);

            var newErrors = new List<DiagnosticItem>();
            var newWarnings = new List<DiagnosticItem>();

            // Blocking = errors plus the warnings PlatformDiagnosticPolicy classifies as "the element is broken".
            foreach (var entry in candidateDiagnostics)
            {
                var diag = entry.Value;
                if (_diagnosticPolicy.IsBlocking(entry.Key, diag, candidate, overlayProvider))
                {
                    if (!baselineErrorKeys.Contains(DiagnosticSignature(diag)))
                        newErrors.Add(diag);
                }
                else if (PlatformValidationResult.IsWarningSeverity(diag) || PlatformValidationResult.IsErrorSeverity(diag))
                {
                    if (!baselineWarningKeys.Contains(DiagnosticSignature(diag)))
                        newWarnings.Add(diag);
                }
            }

            return new PlatformValidationResult(candidateDiagnostics.Select(e => e.Value), baselineErrors, newErrors, newWarnings);
        }

        /// <summary>The validators on an element as it is stored, against the real provider (no overlay): every blocking diagnostic is new.</summary>
        public PlatformValidationResult ValidateStored<TAx>(IMetadataProvider provider, string objectType, string objectName, TAx element)
            where TAx : class
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (element == null) throw new ArgumentNullException(nameof(element));
            var applicable = GetApplicableValidators(element.GetType());
            if (applicable.Count == 0)
                return PlatformValidationResult.Empty;
            var diagnostics = ExecuteValidators(applicable, element, objectType, objectName, provider, ModelCustomizationLevel.Allow);
            var errors = new List<DiagnosticItem>();
            var warnings = new List<DiagnosticItem>();
            foreach (var entry in diagnostics)
            {
                if (_diagnosticPolicy.IsBlocking(entry.Key, entry.Value, element, provider))
                    errors.Add(entry.Value);
                else if (PlatformValidationResult.IsWarningSeverity(entry.Value) || PlatformValidationResult.IsErrorSeverity(entry.Value))
                    warnings.Add(entry.Value);
            }
            return new PlatformValidationResult(diagnostics.Select(e => e.Value), new DiagnosticItem[0], errors, warnings);
        }

        private IReadOnlyList<ValidatorDescriptor> GetApplicableValidators(Type runtimeElementType) =>
            _validatorsByElementType.GetOrAdd(runtimeElementType, elemType =>
                _allValidators
                    .Where(v => v.TargetElementType.IsAssignableFrom(elemType) && v.ValidateMethod != null)
                    .ToArray());

        /// <summary>Runs the validators, each with its own sink, and returns every diagnostic with the validator that reported it.</summary>
        private List<KeyValuePair<string, DiagnosticItem>> ExecuteValidators<TAx>(
            IReadOnlyList<ValidatorDescriptor> descriptors,
            TAx element,
            string objectType,
            string objectName,
            IMetadataProvider provider,
            ModelCustomizationLevel customization)
            where TAx : class
        {
            var found = new List<KeyValuePair<string, DiagnosticItem>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var uri = new Uri("dynamics://Metadata/" + Uri.EscapeDataString(objectType) + "/" + Uri.EscapeDataString(objectName));

            foreach (var desc in descriptors)
            {
                // AxImportableQueryValidator targets internal ModelQuery DSL queries and throws ArgumentNullException("ModelQuery") on AxQuerySimple/AxQueryComposite (which AxQueryValidator validates).
                if (string.Equals(desc.ValidatorType.Name, "AxImportableQueryValidator", StringComparison.Ordinal)
                    && (element is AxQuerySimple || element is AxQueryComposite))
                {
                    continue;
                }

                var sink = new DiagnosticsHandler();
                try
                {
                    object validator = desc.Constructor.Invoke(null);
                    desc.InitializeMethod?.Invoke(validator, new object[] { provider });

                    if (validator is AxFormExtensionValidator formExtValidator)
                    {
                        InjectCachedTableExtendedByList(formExtValidator, provider);
                    }

                    object copy = CloneForValidation(element);
                    desc.ValidateMethod.Invoke(
                        validator,
                        new object[] { copy, uri, provider, sink, null, customization });
                }
                catch
                {
                    // Individual validator internal exceptions (e.g. missing optional external files on synthetic elements)
                    // must not crash the server; diagnostics emitted prior to throwing are still preserved in sink.
                }
                foreach (var d in sink.Diagnostics())
                    if (d != null && !d.Ignored && seen.Add(((int)d.Severity) + "|" + DiagnosticSignature(d)))
                        found.Add(new KeyValuePair<string, DiagnosticItem>(desc.ValidatorType.Name, d));
            }

            return found;
        }

        private void InjectCachedTableExtendedByList(AxFormExtensionValidator targetValidator, IMetadataProvider realOrOverlayProvider)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo listField = typeof(AxFormExtensionValidator).GetField("tableExtendedByList", flags);
            if (listField == null) return;

            object cached = _cachedTableExtendedByList;
            if (cached == null)
            {
                lock (_formExtCacheLock)
                {
                    if (_cachedTableExtendedByList == null)
                    {
                        try
                        {
                            var seed = new AxFormExtensionValidator();
                            seed.Initialize(realOrOverlayProvider);
                            typeof(AxFormExtensionValidator)
                                .GetMethod("GetTableExtendedByList", flags)
                                ?.Invoke(seed, null);
                            _cachedTableExtendedByList = listField.GetValue(seed);
                        }
                        catch
                        {
                            // Validator falls back to computing its own list if private member layout changes.
                        }
                    }
                    cached = _cachedTableExtendedByList;
                }
            }

            if (cached != null)
            {
                try { listField.SetValue(targetValidator, cached); }
                catch { }
            }
        }

        private static readonly MethodInfo GenericMakeCopyMethod = typeof(ObjectCloner)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "MakeCopy" && m.IsGenericMethodDefinition);

        private static object CloneForValidation<TAx>(TAx element) where TAx : class
        {
            if (element == null) return null;
            try
            {
                if (GenericMakeCopyMethod != null && element is INamedObject)
                    return GenericMakeCopyMethod.MakeGenericMethod(element.GetType()).Invoke(null, new object[] { element });
            }
            catch
            {
            }
            return element;
        }

        private static string DiagnosticSignature(DiagnosticItem item) =>
            (item.Moniker ?? "") + "|" + (item.Path ?? "") + "|" + (item.Message ?? "");

        private static IReadOnlyList<ValidatorDescriptor> DiscoverValidators()
        {
            var list = new List<ValidatorDescriptor>();
            Assembly valAsm = typeof(Validator<>).Assembly;
            Type openValidator = typeof(Validator<>);

            Type[] allTypes;
            try { allTypes = valAsm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(t => t != null).ToArray(); }

            foreach (Type t in allTypes.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (!t.IsClass || t.IsAbstract || t.IsGenericTypeDefinition)
                    continue;

                // AxEnumExtensionValidatorPass2 validates cross-model merged enums during full-module pass2 rather than single-enum edits.
                if (string.Equals(t.Name, "AxEnumExtensionValidatorPass2", StringComparison.Ordinal))
                    continue;

                Type targetType = ResolveValidatorTargetType(t, openValidator);
                if (targetType == null)
                    continue;

                ConstructorInfo ctor = t.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);
                if (ctor == null)
                    continue;

                list.Add(new ValidatorDescriptor(t, targetType, ctor));
            }

            return list;
        }

        private static Type ResolveValidatorTargetType(Type candidateValidatorType, Type openValidatorType)
        {
            for (Type cur = candidateValidatorType.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                if (cur.IsGenericType && cur.GetGenericTypeDefinition() == openValidatorType)
                    return cur.GetGenericArguments()[0];
            }
            return null;
        }
    }
}
