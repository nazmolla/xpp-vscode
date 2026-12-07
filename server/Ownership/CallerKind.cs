using System;

namespace XppVsCode.Server.Ownership
{
    /// <summary>Origin of a metadata write request, injected at server composition time and never spoofable via request payloads.</summary>
    public enum CallerKind
    {
        ExtensionUi,
        Agent,
    }

    /// <summary>Relationship between the element being modified/extended and the active target custom model.</summary>
    public enum OwnershipCase
    {
        NotFound,
        SameModel,
        SamePackageOtherCustomModel,
        ReferencedCustomPackage,
        UnreferencedCustomPackage,
        StandardOrSealed,
    }

    /// <summary>Explicit cross-custom-model ownership decision supplied by the caller for Cases B–D.</summary>
    public enum OwnershipChoice
    {
        None,
        EditOwner,
        Extend,
    }

    /// <summary>Caller-supplied ownership choice, architectural rationale, or UI-only same-model confirmation.</summary>
    public sealed class OwnershipDecisionInput
    {
        public OwnershipChoice Choice { get; set; }
        public string Reason { get; set; }

        /// <summary>Honored strictly when CallerKind == ExtensionUi; unconditionally ignored when CallerKind == Agent.</summary>
        public bool ConfirmSameModelUiOverride { get; set; }

        public static OwnershipDecisionInput Parse(string choice, string reason = null, bool confirmSameModelUiOverride = false)
        {
            var parsed = OwnershipChoice.None;
            if (!string.IsNullOrWhiteSpace(choice))
            {
                string trimmed = choice.Trim();
                if (string.Equals(trimmed, "editOwner", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "edit_owner", StringComparison.OrdinalIgnoreCase))
                {
                    parsed = OwnershipChoice.EditOwner;
                }
                else if (string.Equals(trimmed, "extend", StringComparison.OrdinalIgnoreCase))
                {
                    parsed = OwnershipChoice.Extend;
                }
            }

            return new OwnershipDecisionInput
            {
                Choice = parsed,
                Reason = reason?.Trim(),
                ConfirmSameModelUiOverride = confirmSameModelUiOverride,
            };
        }
    }
}
