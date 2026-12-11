using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Single structured pre-save schema or value validation failure (immutable, zero static state).
    /// </summary>
    public sealed class ValidationIssue
    {
        private static readonly IReadOnlyList<string> EmptyValues = new string[0];

        public ValidationIssue(
            string path,
            string message,
            string expectedType = null,
            IReadOnlyList<string> allowedValues = null)
        {
            Path = string.IsNullOrWhiteSpace(path) ? "$" : path;
            Message = message ?? throw new ArgumentNullException(nameof(message));
            ExpectedType = expectedType;
            AllowedValues = allowedValues ?? EmptyValues;
        }

        public string Path { get; }
        public string Message { get; }
        public string ExpectedType { get; }
        public IReadOnlyList<string> AllowedValues { get; }

        public string Format()
        {
            string details = "";
            if (!string.IsNullOrEmpty(ExpectedType))
                details += " (expected: " + ExpectedType + ")";
            if (AllowedValues != null && AllowedValues.Count > 0)
                details += " [allowed: " + string.Join(", ", AllowedValues.Take(50))
                    + (AllowedValues.Count > 50 ? ", ..." : "") + "]";
            return Path + ": " + Message + details;
        }

        public override string ToString() => Format();
    }

    /// <summary>
    /// Immutable validation result containing all structured <see cref="ValidationIssue"/> items found on a write request.
    /// </summary>
    public sealed class SchemaValidationResult
    {
        public static readonly SchemaValidationResult Valid = new SchemaValidationResult(new ValidationIssue[0]);

        public SchemaValidationResult(IEnumerable<ValidationIssue> issues)
        {
            var list = issues == null ? new List<ValidationIssue>() : issues.Where(i => i != null).ToList();
            Issues = new ReadOnlyCollection<ValidationIssue>(list);
        }

        public IReadOnlyList<ValidationIssue> Issues { get; }

        public bool IsValid => Issues.Count == 0;

        public string FormatSummary(int maxIssues = 20)
        {
            if (IsValid) return string.Empty;
            string joined = string.Join("; ", Issues.Take(maxIssues).Select(i => i.Format()));
            if (Issues.Count > maxIssues)
                joined += " (+" + (Issues.Count - maxIssues) + " more issue(s))";
            return joined;
        }
    }

    /// <summary>
    /// Strict pre-save JSON contract, property-bag, and <c>typedMetadata</c> graph validator with zero depth truncation
    /// and zero static mutable state.
    /// </summary>
    public interface ISchemaValidator
    {
        SchemaValidationResult ValidateRequest(string objectType, string rawJson, bool isCreate);

        SchemaValidationResult ValidateRequestDictionary(
            string objectType,
            IReadOnlyDictionary<string, object> request,
            bool isCreate);

        SchemaValidationResult ValidatePropertiesBag(
            string objectType,
            IReadOnlyDictionary<string, string> properties);

        SchemaValidationResult ValidateTypedMetadata(
            string objectTypeOrClrName,
            string typedMetadataJson);

        SchemaValidationResult ValidateTypedMetadataNode(
            Type rootType,
            IReadOnlyDictionary<string, object> node);

        /// <summary>True: request keys no handler read refuse the request; false: they are reported as a warning.</summary>
        bool IgnoredKeysAreErrors { get; }

        /// <summary>
        /// After a handler applied <paramref name="request"/>: the report of nested request keys it never read (see
        /// <see cref="IRequestKeyUsage"/>), or null when it read them all.
        /// </summary>
        string IgnoredKeysReport(IReadOnlyDictionary<string, object> request, bool isCreate);
    }
}
