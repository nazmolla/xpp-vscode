using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Immutable result of running Microsoft's <c>Validator&lt;T&gt;</c> suite against an unsaved candidate
    /// overlaid in memory via <see cref="InMemoryOverlayMetadataProvider"/>, diffed against any pre-existing baseline.
    /// </summary>
    public sealed class PlatformValidationResult
    {
        public static readonly PlatformValidationResult Empty = new PlatformValidationResult(
            new DiagnosticItem[0], new DiagnosticItem[0], new DiagnosticItem[0], new DiagnosticItem[0]);

        public PlatformValidationResult(
            IEnumerable<DiagnosticItem> allDiagnostics,
            IEnumerable<DiagnosticItem> baselineErrors,
            IEnumerable<DiagnosticItem> newErrors,
            IEnumerable<DiagnosticItem> newWarnings)
        {
            AllDiagnostics = new ReadOnlyCollection<DiagnosticItem>((allDiagnostics ?? Enumerable.Empty<DiagnosticItem>()).ToList());
            BaselineErrors = new ReadOnlyCollection<DiagnosticItem>((baselineErrors ?? Enumerable.Empty<DiagnosticItem>()).ToList());
            NewErrors = new ReadOnlyCollection<DiagnosticItem>((newErrors ?? Enumerable.Empty<DiagnosticItem>()).ToList());
            NewWarnings = new ReadOnlyCollection<DiagnosticItem>((newWarnings ?? Enumerable.Empty<DiagnosticItem>()).ToList());
        }

        public IReadOnlyList<DiagnosticItem> AllDiagnostics { get; }
        public IReadOnlyList<DiagnosticItem> BaselineErrors { get; }
        public IReadOnlyList<DiagnosticItem> NewErrors { get; }
        public IReadOnlyList<DiagnosticItem> NewWarnings { get; }

        public bool IsValid => NewErrors.Count == 0;

        public static bool IsErrorSeverity(DiagnosticItem item) =>
            item != null && !item.Ignored && (item.Severity == Severity.Error || item.Severity == Severity.Fatal);

        public static bool IsWarningSeverity(DiagnosticItem item) =>
            item != null && !item.Ignored && item.Severity == Severity.Warning;
    }

    /// <summary>
    /// Executes applicable platform <c>Validator&lt;T&gt;</c> classes from <c>Microsoft.Dynamics.AX.Metadata.Validation.dll</c>
    /// against an in-memory candidate before disk write, subtracting pre-existing baseline errors when updating an existing element.
    /// </summary>
    public interface IPlatformValidatorRunner
    {
        PlatformValidationResult ValidateCandidate<TAx>(
            IMetadataProvider provider,
            string objectType,
            string objectName,
            TAx candidate,
            TAx existingOrNull = null,
            ModelInfo targetModel = null,
            IEnumerable<OverlayEntry> additionalOverlays = null)
            where TAx : class;

        /// <summary>The validators on a stored element against the real provider; blocking diagnostics are its NewErrors.</summary>
        PlatformValidationResult ValidateStored<TAx>(IMetadataProvider provider, string objectType, string objectName, TAx element)
            where TAx : class;

        /// <summary>A diagnostic for the agent, saying why a warning blocks when <paramref name="blocking"/> is set (see <see cref="IPlatformDiagnosticPolicy"/>).</summary>
        string DescribeDiagnostic(DiagnosticItem diagnostic, bool blocking);

        void InvalidateCache();
    }
}
