using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes;

namespace XppVsCode.Server.Conformance
{
    /// <summary>Error: the element is broken or invalid by the rules the tools apply today. Warning: it differs from standard.</summary>
    public enum ConformanceSeverity { Error, Warning }

    /// <summary>One way an element differs from how Microsoft builds the same element type, with its fix.</summary>
    public sealed class ConformanceFinding
    {
        /// <param name="apply">Fixes the finding on the element being checked and says what changed; null when the fix is manual.</param>
        public ConformanceFinding(string rule, ConformanceSeverity severity, string path, string message, string standard, string fix, Func<string> apply = null)
        {
            Rule = rule ?? throw new ArgumentNullException(nameof(rule));
            Severity = severity;
            Path = string.IsNullOrWhiteSpace(path) ? "$" : path;
            Message = message ?? throw new ArgumentNullException(nameof(message));
            Standard = standard;
            Fix = fix;
            Apply = apply;
        }

        public string ObjectType { get; internal set; }
        public string ObjectName { get; internal set; }
        public string Rule { get; }
        public ConformanceSeverity Severity { get; }
        /// <summary>Where in the element, as the save rules name it ("EntryPoints.X.Grant", "Deny.ActionMenuItem").</summary>
        public string Path { get; }
        public string Message { get; }
        /// <summary>What standard objects do (the statistic the rule rests on).</summary>
        public string Standard { get; }
        /// <summary>What to do: the automatic change, or the manual steps.</summary>
        public string Fix { get; }
        /// <summary>Changes the element being checked and says what changed; null when the fix is manual.</summary>
        public Func<string> Apply { get; }
        /// <summary>The fix changes only metadata that stores no data, to the standard value: it can be applied automatically.</summary>
        public bool SafeFix => Apply != null;
    }

    /// <summary>The element a rule checks: a copy of the stored element (fixes change the copy, the checker saves it).</summary>
    public sealed class ConformanceSubject
    {
        public ConformanceSubject(string objectType, string objectName, string model, object element, IMetadataProvider provider, IElementHandler handler, bool includePlatform)
        {
            ObjectType = objectType;
            ObjectName = objectName;
            Model = model;
            Element = element;
            Provider = provider;
            Handler = handler;
            IncludePlatform = includePlatform;
        }

        public string ObjectType { get; }
        public string ObjectName { get; }
        public string Model { get; }
        public object Element { get; }
        public IMetadataProvider Provider { get; }
        public IElementHandler Handler { get; }
        /// <summary>Run Microsoft's platform validators too (slow on form and data entity extensions).</summary>
        public bool IncludePlatform { get; }
    }

    /// <summary>
    /// One conformance rule. Rules reuse the rule services the element handlers apply on save (grant policy, license rules,
    /// workflow rules, data entity rules, the handlers' own save rules), so a stored element is judged as a new one would be.
    /// </summary>
    public interface IConformanceRule
    {
        /// <summary>The rule ids this rule reports.</summary>
        IReadOnlyCollection<string> Ids { get; }

        void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings);
    }

    /// <summary>Checks every element of a model against the rules, and applies the safe fixes.</summary>
    public interface IModelConformanceChecker
    {
        /// <summary>
        /// body: modelName, objectTypes[], severity (error|warning), rule, offset, maxFindings, maxObjectsPerType, objectNames[],
        /// platform (also run Microsoft's metadata validators), maxSeconds, debug (seconds per rule and type).
        /// A summary (counts by severity, rule and type) and a page of findings.
        /// </summary>
        string CheckJson(string body);

        /// <summary>body: modelName, objectTypes[], select ("safe") or fixes [{ objectType, objectName, rule? }]. Applies safe fixes only.</summary>
        string FixJson(string body);
    }
}
