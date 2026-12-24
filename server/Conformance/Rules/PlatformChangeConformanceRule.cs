using System;
using System.Collections.Generic;
using System.Linq;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.Tools;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// Methods hit by a platform change that a code pattern finds (Resources/PlatformChanges.json), e.g. client/server
    /// modifiers, which stop compiling in 10.0.50. Fixed automatically when the change has a 'remove' group.
    /// </summary>
    public sealed class PlatformChangeConformanceRule : IConformanceRule
    {
        public const string PlatformChange = "platform-change";

        private readonly IPlatformChangeCatalog _changes;

        public PlatformChangeConformanceRule(IPlatformChangeCatalog changes)
        {
            _changes = changes ?? throw new ArgumentNullException(nameof(changes));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { PlatformChange };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            var codeChanges = _changes.Changes.Where(c => c.Pattern != null && string.Equals(c.DetectorKind, "code", StringComparison.OrdinalIgnoreCase)).ToList();
            if (codeChanges.Count == 0 || subject.Element == null) return;
            foreach (var method in SourceStore.MethodsOf(subject.Element))
            {
                var property = method.Value.GetType().GetProperty("Source");
                if (!(property?.GetValue(method.Value) is string source) || source.Length == 0) continue;
                foreach (var change in codeChanges)
                {
                    bool hit;
                    try { hit = change.Pattern.IsMatch(source); } catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { continue; }
                    if (!hit) continue;
                    var target = method.Value;
                    string path = string.Join("/", method.Key);
                    findings.Add(new ConformanceFinding(PlatformChange,
                        change.IsError ? ConformanceSeverity.Error : ConformanceSeverity.Warning, path,
                        change.Id + ": " + change.Message,
                        "Microsoft's platform update notes, " + change.Version + " (" + change.Source + ")",
                        (change.HasAutomaticFix ? "Safe: " : "Manual: ") + change.Fix,
                        change.HasAutomaticFix
                            ? () =>
                            {
                                property.SetValue(target, change.ApplyFix(property.GetValue(target) as string));
                                return path + ": " + change.Id + " fixed";
                            }
                            : (Func<string>)null));
                }
            }
        }
    }
}
