using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Ownership
{
    public enum CodeExtensionSeverity
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>Single pre-save diagnostic emitted while validating an AxClass for Chain of Command or event handlers.</summary>
    public sealed class CodeExtensionFinding
    {
        public CodeExtensionSeverity Severity { get; set; }
        public string Rule { get; set; }
        public string ClassName { get; set; }
        public string MethodName { get; set; }
        public string Message { get; set; }
    }

    /// <summary>Aggregate validation result for an AxClass candidate containing [ExtensionOf] and/or event handlers.</summary>
    public sealed class CodeExtensionValidationResult
    {
        public bool IsCodeExtensionClass { get; set; }
        public bool RequiresUiWarning { get; set; }
        public bool RequiresOwnershipChoice { get; set; }
        public OwnershipEvaluation OwnershipEvaluation { get; set; }
        public List<CodeExtensionFinding> Findings { get; } = new List<CodeExtensionFinding>();
        public List<string> RequiredPackageReferences { get; } = new List<string>();

        public bool IsValid =>
            !RequiresUiWarning
            && !RequiresOwnershipChoice
            && Findings.All(f => f.Severity != CodeExtensionSeverity.Error);

        public IEnumerable<CodeExtensionFinding> Errors =>
            Findings.Where(f => f.Severity == CodeExtensionSeverity.Error);

        public string FormatErrorSummary() =>
            string.Join("\n", Findings.Where(f => f.Severity == CodeExtensionSeverity.Error).Select(f => f.Message));
    }

    /// <summary>Validates Chain of Command ([ExtensionOf]) and event-handler methods on AxClass candidates before save.</summary>
    public interface ICodeExtensionValidator
    {
        CodeExtensionValidationResult Validate(
            AxClass candidate,
            string targetModelName = null,
            OwnershipDecisionInput decision = null);

        CodeExtensionValidationResult Validate(
            string className,
            string declaration,
            IEnumerable<AxMethod> methods,
            string targetModelName = null,
            OwnershipDecisionInput decision = null);
    }
}
