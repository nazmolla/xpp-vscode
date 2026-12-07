using System;
using System.Collections.Generic;

namespace XppVsCode.Server.Ownership
{
    /// <summary>Structured option surfaced to Extension UI modals or MCP agent prompts.</summary>
    public sealed class OwnershipOption
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string TargetModelName { get; set; }
        public string TargetPackageName { get; set; }
        public bool Enabled { get; set; } = true;
        public bool IsDefault { get; set; }
        public string DisabledReason { get; set; }
    }

    /// <summary>Outcome of evaluating a direct edit or extension/CoC/handler write against ownership rules.</summary>
    public sealed class OwnershipEvaluation
    {
        public bool Allowed { get; set; }
        public bool RequiresUiWarning { get; set; }
        public bool RequiresOwnershipChoice { get; set; }

        public CallerKind Caller { get; set; }
        public OwnershipClassification Classification { get; set; }
        public OwnershipChoice EffectiveChoice { get; set; }
        public string EffectiveTargetModelName { get; set; }
        public string EffectiveTargetPackageName { get; set; }

        /// <summary>True when Case D Extend is approved and targetModel.Module needs a ModuleReference to ownerModel.Module.</summary>
        public bool NeedsPackageReference { get; set; }

        public string Message { get; set; }
        public string FriendPackageNote { get; set; }
        public IReadOnlyList<OwnershipOption> Options { get; set; } = Array.Empty<OwnershipOption>();
    }

    /// <summary>Enforces element ownership rules across Agent (MCP) and ExtensionUi callers.</summary>
    public interface IOwnershipPolicy
    {
        CallerKind CallerKind { get; }

        OwnershipEvaluation EvaluateExtensionAttempt(
            string baseObjectType,
            string baseObjectName,
            string extensionKindLabel,
            string targetModelName,
            OwnershipDecisionInput decision = null);

        OwnershipEvaluation EvaluateDirectEditAttempt(
            string objectType,
            string objectName,
            string activeTargetModelName,
            OwnershipDecisionInput decision = null);
    }
}
