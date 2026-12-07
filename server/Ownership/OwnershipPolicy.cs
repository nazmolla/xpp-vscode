using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XppVsCode.Server.Ownership
{
    /// <summary>
    /// Evaluates direct-edit and extension/CoC/handler attempts for Case A (same model),
    /// Cases B–D (cross-custom-model), and Case E (standard or sealed ISV).
    /// </summary>
    public sealed class OwnershipPolicy : IOwnershipPolicy
    {
        private readonly IOwnershipClassifier _classifier;
        private readonly IModelProfileService _profileService;

        public OwnershipPolicy(CallerKind callerKind, IOwnershipClassifier classifier, IModelProfileService profileService)
        {
            CallerKind = callerKind;
            _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
            _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        }

        public CallerKind CallerKind { get; }

        public OwnershipEvaluation EvaluateDirectEditAttempt(
            string objectType,
            string objectName,
            string activeTargetModelName,
            OwnershipDecisionInput decision = null)
        {
            var classification = _classifier.Classify(objectType, objectName, activeTargetModelName);
            var eval = new OwnershipEvaluation
            {
                Caller = CallerKind,
                Classification = classification,
                FriendPackageNote = BuildFriendNote(classification),
            };

            switch (classification.Case)
            {
                case OwnershipCase.NotFound:
                    eval.Allowed = true;
                    return eval;

                case OwnershipCase.StandardOrSealed:
                    eval.Allowed = false;
                    eval.Message = classification.ObjectType + " '" + classification.ObjectName + "' belongs to "
                        + (classification.OwnerModelName ?? "a standard model")
                        + ", which you can't change. Create an extension in your model instead.";
                    return eval;

                case OwnershipCase.SameModel:
                    eval.Allowed = true;
                    eval.EffectiveChoice = OwnershipChoice.EditOwner;
                    eval.EffectiveTargetModelName = classification.OwnerModelName;
                    eval.EffectiveTargetPackageName = classification.OwnerPackageName;
                    return eval;

                case OwnershipCase.SamePackageOtherCustomModel:
                case OwnershipCase.ReferencedCustomPackage:
                case OwnershipCase.UnreferencedCustomPackage:
                    return EvaluateCrossCustomDirectEdit(eval, classification, decision);

                default:
                    eval.Allowed = false;
                    eval.Message = "Unable to determine ownership for " + objectType + " '" + objectName + "'.";
                    return eval;
            }
        }

        public OwnershipEvaluation EvaluateExtensionAttempt(
            string baseObjectType,
            string baseObjectName,
            string extensionKindLabel,
            string targetModelName,
            OwnershipDecisionInput decision = null)
        {
            var classification = _classifier.Classify(baseObjectType, baseObjectName, targetModelName);
            string kindLabel = string.IsNullOrWhiteSpace(extensionKindLabel) ? "extension" : extensionKindLabel.Trim();
            var eval = new OwnershipEvaluation
            {
                Caller = CallerKind,
                Classification = classification,
                FriendPackageNote = BuildFriendNote(classification),
            };

            switch (classification.Case)
            {
                case OwnershipCase.NotFound:
                    eval.Allowed = false;
                    eval.Message = (classification.ObjectType ?? baseObjectType) + " '" + (classification.ObjectName ?? baseObjectName) + "' was not found.";
                    return eval;

                case OwnershipCase.SameModel:
                    return EvaluateSameModelExtension(eval, classification, kindLabel, decision);

                case OwnershipCase.SamePackageOtherCustomModel:
                case OwnershipCase.ReferencedCustomPackage:
                case OwnershipCase.UnreferencedCustomPackage:
                    return EvaluateCrossCustomExtension(eval, classification, kindLabel, decision);

                case OwnershipCase.StandardOrSealed:
                    if (!IsKindSupportedOnTarget(classification, kindLabel, out string unsupportedReason))
                    {
                        eval.Allowed = false;
                        eval.Message = unsupportedReason;
                        return eval;
                    }
                    eval.Allowed = true;
                    eval.EffectiveChoice = OwnershipChoice.Extend;
                    eval.EffectiveTargetModelName = classification.TargetModelName;
                    eval.EffectiveTargetPackageName = classification.TargetPackageName;
                    if (classification.TargetModel != null
                        && classification.OwnerModel != null
                        && !string.Equals(classification.TargetPackageName, classification.OwnerPackageName, StringComparison.OrdinalIgnoreCase))
                    {
                        eval.NeedsPackageReference = !(classification.TargetModel.ModuleReferences ?? Array.Empty<string>())
                            .Any(r => string.Equals(r, classification.OwnerPackageName, StringComparison.OrdinalIgnoreCase));
                    }
                    return eval;

                default:
                    eval.Allowed = false;
                    eval.Message = "Unable to evaluate extension ownership for " + baseObjectType + " '" + baseObjectName + "'.";
                    return eval;
            }
        }

        private OwnershipEvaluation EvaluateSameModelExtension(
            OwnershipEvaluation eval,
            OwnershipClassification c,
            string kindLabel,
            OwnershipDecisionInput decision)
        {
            // Agent: unconditionally refused — ConfirmSameModelUiOverride is ignored completely.
            if (CallerKind == CallerKind.Agent)
            {
                eval.Allowed = false;
                eval.RequiresUiWarning = false;
                eval.Message = "Refused: " + c.ObjectType + " '" + c.ObjectName + "' already belongs to your target model '"
                    + c.OwnerModelName + "' (package '" + c.OwnerPackageName + "'). Do not create a same-model " + kindLabel
                    + " on an element owned by the same model. "
                    + BuildDirectEditRecipe(c.ObjectType, c.ObjectName);
                return eval;
            }

            // ExtensionUi: allowed only when explicit UI modal confirmation was supplied.
            if (decision != null && decision.ConfirmSameModelUiOverride)
            {
                if (!IsKindSupportedOnTarget(c, kindLabel, out string unsupported))
                {
                    eval.Allowed = false;
                    eval.Message = unsupported;
                    return eval;
                }
                eval.Allowed = true;
                eval.EffectiveChoice = OwnershipChoice.Extend;
                eval.EffectiveTargetModelName = c.TargetModelName ?? c.OwnerModelName;
                eval.EffectiveTargetPackageName = c.TargetPackageName ?? c.OwnerPackageName;
                return eval;
            }

            eval.Allowed = false;
            eval.RequiresUiWarning = true;
            eval.Options = new[]
            {
                new OwnershipOption
                {
                    Id = "openBase",
                    Label = "Open " + c.ObjectName,
                    TargetModelName = c.OwnerModelName,
                    TargetPackageName = c.OwnerPackageName,
                    Enabled = true,
                    IsDefault = true,
                },
                new OwnershipOption
                {
                    Id = "createExtensionAnyway",
                    Label = "Create extension anyway",
                    TargetModelName = c.TargetModelName ?? c.OwnerModelName,
                    TargetPackageName = c.TargetPackageName ?? c.OwnerPackageName,
                    Enabled = c.CanExtend,
                    IsDefault = false,
                    DisabledReason = c.CanExtend ? null : c.CannotExtendReason,
                },
            };
            eval.Message = c.ObjectType + " '" + c.ObjectName + "' already belongs to model '" + c.OwnerModelName
                + "'. Prefer editing '" + c.ObjectName + "' directly instead of creating a same-model " + kindLabel + ".";
            return eval;
        }

        private OwnershipEvaluation EvaluateCrossCustomDirectEdit(
            OwnershipEvaluation eval,
            OwnershipClassification c,
            OwnershipDecisionInput decision)
        {
            if (decision != null && decision.Choice == OwnershipChoice.Extend)
            {
                eval.Allowed = false;
                var sb = new StringBuilder();
                sb.Append("Direct edit on ").Append(c.ObjectType).Append(" '").Append(c.ObjectName)
                  .Append("' (owned by model '").Append(c.OwnerModelName).Append("') cannot use ownershipChoice='extend'. ");
                if (c.CanExtend)
                {
                    sb.Append("Create an extension in model '").Append(c.TargetModelName)
                      .Append("' with ownershipChoice='extend', or pass ownershipChoice='editOwner' with ownershipReason to modify '")
                      .Append(c.OwnerModelName).Append("' directly.");
                }
                else
                {
                    sb.Append(c.CannotExtendReason ?? "This element cannot be extended here.")
                      .Append(" Pass ownershipChoice='editOwner' with ownershipReason to modify '").Append(c.OwnerModelName).Append("' directly.");
                }
                AppendFriendNote(sb, eval.FriendPackageNote);
                eval.Message = sb.ToString();
                return eval;
            }

            bool hasValidEditChoice = decision != null
                && decision.Choice == OwnershipChoice.EditOwner
                && (CallerKind == CallerKind.ExtensionUi || !string.IsNullOrWhiteSpace(decision.Reason));

            if (hasValidEditChoice)
            {
                if (!c.CanEditOwner)
                {
                    eval.Allowed = false;
                    eval.Message = "Model '" + c.OwnerModelName + "' is locked and cannot be edited directly.";
                    return eval;
                }
                eval.Allowed = true;
                eval.EffectiveChoice = OwnershipChoice.EditOwner;
                eval.EffectiveTargetModelName = c.OwnerModelName;
                eval.EffectiveTargetPackageName = c.OwnerPackageName;

                var note = new StringBuilder();
                note.Append("Editing ").Append(c.ObjectType).Append(" '").Append(c.ObjectName)
                    .Append("' in owner model '").Append(c.OwnerModelName).Append("' (package '").Append(c.OwnerPackageName).Append("')");
                if (!string.IsNullOrWhiteSpace(decision.Reason))
                    note.Append(": ").Append(decision.Reason.Trim());
                else
                    note.Append('.');
                AppendFriendNote(note, eval.FriendPackageNote);
                eval.Message = note.ToString();
                return eval;
            }

            eval.Allowed = false;
            eval.RequiresOwnershipChoice = true;
            eval.Options = BuildCrossModelOptions(c, kindLabel: null);
            eval.Message = BuildCrossModelPromptMessage(
                c,
                attemptedAction: "Direct edit of " + c.ObjectType + " '" + c.ObjectName + "'",
                kindLabel: null,
                missingReasonOnly: decision?.Choice == OwnershipChoice.EditOwner && CallerKind == CallerKind.Agent,
                friendNote: eval.FriendPackageNote);
            return eval;
        }

        private OwnershipEvaluation EvaluateCrossCustomExtension(
            OwnershipEvaluation eval,
            OwnershipClassification c,
            string kindLabel,
            OwnershipDecisionInput decision)
        {
            bool kindSupported = IsKindSupportedOnTarget(c, kindLabel, out string kindUnsupportedReason);
            bool canExtendHere = kindSupported && c.CanExtend;
            string cannotExtendWhy = !kindSupported ? kindUnsupportedReason : c.CannotExtendReason;

            if (decision != null && decision.Choice == OwnershipChoice.EditOwner)
            {
                eval.Allowed = false;
                var sb = new StringBuilder();
                sb.Append("ownershipChoice='editOwner' selected for ").Append(c.ObjectType).Append(" '").Append(c.ObjectName)
                  .Append("': do not create ").Append(kindLabel).Append(" in '").Append(c.TargetModelName)
                  .Append("'. Instead, modify '").Append(c.ObjectName).Append("' directly in owner model '")
                  .Append(c.OwnerModelName).Append("' with ownershipChoice='editOwner' and ownershipReason. ")
                  .Append(BuildDirectEditRecipe(c.ObjectType, c.ObjectName));
                AppendFriendNote(sb, eval.FriendPackageNote);
                eval.Message = sb.ToString();
                return eval;
            }

            if (decision != null && decision.Choice == OwnershipChoice.Extend)
            {
                if (c.Case == OwnershipCase.UnreferencedCustomPackage && c.WouldCreateReferenceCycle)
                {
                    eval.Allowed = false;
                    var cycleSb = new StringBuilder();
                    cycleSb.Append("Cannot extend ").Append(c.ObjectType).Append(" '").Append(c.ObjectName)
                           .Append("' from model '").Append(c.TargetModelName).Append("' (package '").Append(c.TargetPackageName)
                           .Append("'): owner package '").Append(c.OwnerPackageName)
                           .Append("' already depends on '").Append(c.TargetPackageName)
                           .Append("' (dependency chain: ").Append(string.Join(" -> ", c.ReferenceCyclePath))
                           .Append("), so adding '").Append(c.TargetPackageName).Append(" -> ").Append(c.OwnerPackageName)
                           .Append("' would create a package reference cycle. Edit owner model '").Append(c.OwnerModelName)
                           .Append("' (ownershipChoice='editOwner') or refactor shared contracts into a base package.");
                    AppendFriendNote(cycleSb, eval.FriendPackageNote);
                    eval.Message = cycleSb.ToString();
                    return eval;
                }

                if (!canExtendHere)
                {
                    eval.Allowed = false;
                    var blockedSb = new StringBuilder();
                    blockedSb.Append("Cannot create ").Append(kindLabel).Append(" on ").Append(c.ObjectType)
                             .Append(" '").Append(c.ObjectName).Append("' in model '").Append(c.TargetModelName).Append("': ")
                             .Append(cannotExtendWhy ?? "extension is not supported.");
                    AppendFriendNote(blockedSb, eval.FriendPackageNote);
                    eval.Message = blockedSb.ToString();
                    return eval;
                }

                if (CallerKind == CallerKind.Agent && string.IsNullOrWhiteSpace(decision.Reason))
                {
                    eval.Allowed = false;
                    eval.RequiresOwnershipChoice = true;
                    eval.Options = BuildCrossModelOptions(c, kindLabel);
                    eval.Message = BuildCrossModelPromptMessage(
                        c,
                        attemptedAction: "Creating " + kindLabel + " on " + c.ObjectType + " '" + c.ObjectName + "'",
                        kindLabel: kindLabel,
                        missingReasonOnly: true,
                        friendNote: eval.FriendPackageNote);
                    return eval;
                }

                eval.Allowed = true;
                eval.EffectiveChoice = OwnershipChoice.Extend;
                eval.EffectiveTargetModelName = c.TargetModelName;
                eval.EffectiveTargetPackageName = c.TargetPackageName;
                eval.NeedsPackageReference = c.Case == OwnershipCase.UnreferencedCustomPackage;

                var okSb = new StringBuilder();
                okSb.Append("Extending ").Append(c.ObjectType).Append(" '").Append(c.ObjectName)
                    .Append("' (owner model '").Append(c.OwnerModelName).Append("') in model '")
                    .Append(c.TargetModelName).Append("' (package '").Append(c.TargetPackageName).Append("')");
                if (!string.IsNullOrWhiteSpace(decision.Reason))
                    okSb.Append(": ").Append(decision.Reason.Trim());
                else
                    okSb.Append('.');
                if (eval.NeedsPackageReference)
                {
                    okSb.Append(" Package '").Append(c.TargetPackageName)
                        .Append("' requires a package reference to '").Append(c.OwnerPackageName).Append("'.");
                }
                AppendFriendNote(okSb, eval.FriendPackageNote);
                eval.Message = okSb.ToString();
                return eval;
            }

            eval.Allowed = false;
            eval.RequiresOwnershipChoice = true;
            eval.Options = BuildCrossModelOptions(c, kindLabel);
            eval.Message = BuildCrossModelPromptMessage(
                c,
                attemptedAction: "Creating " + kindLabel + " on " + c.ObjectType + " '" + c.ObjectName + "'",
                kindLabel: kindLabel,
                missingReasonOnly: false,
                friendNote: eval.FriendPackageNote);
            return eval;
        }

        private IReadOnlyList<OwnershipOption> BuildCrossModelOptions(OwnershipClassification c, string kindLabel)
        {
            bool kindOk = string.IsNullOrEmpty(kindLabel)
                ? (c.SupportsMetadataExtension || c.SupportsCodeExtension)
                : IsKindSupportedOnTarget(c, kindLabel, out _);
            bool extendEnabled = kindOk && c.CanExtend;
            string extendDisabledWhy = !extendEnabled
                ? (c.CannotExtendReason ?? (c.ObjectType + " cannot be extended here."))
                : null;

            return new[]
            {
                new OwnershipOption
                {
                    Id = "editOwner",
                    Label = "Edit '" + c.ObjectName + "' in owner model '" + c.OwnerModelName + "'",
                    TargetModelName = c.OwnerModelName,
                    TargetPackageName = c.OwnerPackageName,
                    Enabled = c.CanEditOwner,
                    IsDefault = !extendEnabled,
                    DisabledReason = c.CanEditOwner ? null : "Model '" + c.OwnerModelName + "' is locked.",
                },
                new OwnershipOption
                {
                    Id = "extend",
                    Label = "Extend '" + c.ObjectName + "' in target model '" + c.TargetModelName + "'"
                        + (c.Case == OwnershipCase.UnreferencedCustomPackage && !c.WouldCreateReferenceCycle
                            ? " (adds package reference '" + c.TargetPackageName + " -> " + c.OwnerPackageName + "')"
                            : ""),
                    TargetModelName = c.TargetModelName,
                    TargetPackageName = c.TargetPackageName,
                    Enabled = extendEnabled,
                    IsDefault = extendEnabled,
                    DisabledReason = extendDisabledWhy,
                },
            };
        }

        private string BuildCrossModelPromptMessage(
            OwnershipClassification c,
            string attemptedAction,
            string kindLabel,
            bool missingReasonOnly,
            string friendNote)
        {
            var sb = new StringBuilder();
            if (missingReasonOnly)
            {
                sb.Append("Ownership reason required: pass a non-empty ownershipReason explaining why ")
                  .Append(attemptedAction).Append(" belongs in the chosen model. ");
            }
            else
            {
                sb.Append("Cross-custom-model ownership decision required for ").Append(attemptedAction).Append(": ")
                  .Append(c.ObjectType).Append(" '").Append(c.ObjectName).Append("' is owned by custom model '")
                  .Append(c.OwnerModelName).Append("' (package '").Append(c.OwnerPackageName)
                  .Append("'), while the active target model is '").Append(c.TargetModelName)
                  .Append("' (package '").Append(c.TargetPackageName).Append("', case=").Append(c.Case).Append(").");
            }

            sb.AppendLine();
            sb.AppendLine("Owner model:  " + _profileService.FormatTextSummary(c.OwnerProfile));
            sb.AppendLine("Target model: " + _profileService.FormatTextSummary(c.TargetProfile));

            sb.AppendLine("Options:");
            sb.Append("  1. editOwner — Modify '").Append(c.ObjectName).Append("' directly in model '").Append(c.OwnerModelName).Append('\'');
            if (!c.CanEditOwner) sb.Append(" [BLOCKED: model is locked]");
            sb.AppendLine(".");

            bool kindOk = string.IsNullOrEmpty(kindLabel)
                ? (c.SupportsMetadataExtension || c.SupportsCodeExtension)
                : IsKindSupportedOnTarget(c, kindLabel, out _);
            bool extendOk = kindOk && c.CanExtend;
            sb.Append("  2. extend — Create/update extension in model '").Append(c.TargetModelName).Append('\'');
            if (!extendOk)
            {
                sb.Append(" [BLOCKED: ").Append(c.CannotExtendReason ?? "extension not supported").Append(']');
            }
            else if (c.Case == OwnershipCase.SamePackageOtherCustomModel)
            {
                sb.Append(" (same package '").Append(c.OwnerPackageName).Append("' — metadata extensions and CoC compile across models in this package)");
            }
            else if (c.Case == OwnershipCase.UnreferencedCustomPackage)
            {
                sb.Append(" (requires adding package reference '").Append(c.TargetPackageName).Append(" -> ").Append(c.OwnerPackageName).Append("')");
            }
            sb.AppendLine(".");

            if (!string.IsNullOrEmpty(friendNote))
                sb.AppendLine(friendNote);

            if (CallerKind == CallerKind.Agent)
            {
                sb.Append("Decide from the model descriptions and contents if the fit is clear (pass ownershipChoice='editOwner'|'extend' and ownershipReason explaining why), or ask the user if unclear.");
            }
            else
            {
                sb.Append("Choose whether to edit '").Append(c.ObjectName).Append("' in '").Append(c.OwnerModelName)
                  .Append("' or extend it in '").Append(c.TargetModelName).Append("'.");
            }

            return sb.ToString().TrimEnd();
        }

        private static bool IsKindSupportedOnTarget(OwnershipClassification c, string kindLabel, out string reason)
        {
            reason = null;
            bool isMetadataExtensionKind = !string.IsNullOrEmpty(kindLabel)
                && kindLabel.StartsWith("Ax", StringComparison.OrdinalIgnoreCase)
                && kindLabel.EndsWith("Extension", StringComparison.OrdinalIgnoreCase);

            if (isMetadataExtensionKind)
            {
                if (!c.SupportsMetadataExtension)
                {
                    reason = c.CannotExtendReason ?? (c.ObjectType + " '" + c.ObjectName + "' does not support metadata extension '" + kindLabel + "'.");
                    return false;
                }
                return true;
            }

            bool isCodeExtensionKind = !string.IsNullOrEmpty(kindLabel)
                && (kindLabel.IndexOf("Chain of Command", StringComparison.OrdinalIgnoreCase) >= 0
                    || kindLabel.IndexOf("ExtensionOf", StringComparison.OrdinalIgnoreCase) >= 0
                    || kindLabel.IndexOf("Handler", StringComparison.OrdinalIgnoreCase) >= 0
                    || kindLabel.IndexOf("SubscribesTo", StringComparison.OrdinalIgnoreCase) >= 0);

            if (isCodeExtensionKind)
            {
                if (!c.SupportsCodeExtension)
                {
                    reason = c.CannotExtendReason ?? (c.ObjectType + " '" + c.ObjectName + "' does not support code extensions.");
                    return false;
                }
                return true;
            }

            if (!c.SupportsMetadataExtension && !c.SupportsCodeExtension)
            {
                reason = c.CannotExtendReason ?? (c.ObjectType + " '" + c.ObjectName + "' cannot be extended.");
                return false;
            }
            return true;
        }

        internal static string BuildDirectEditRecipe(string objectType, string objectName)
        {
            switch (objectType)
            {
                case "AxForm":
                    return "Edit form '" + objectName + "' directly via xpp_update_object (objectType='AxForm', objectName='" + objectName
                        + "') using controls, updateControls, removeControls, dataSources, updateDataSources, removeDataSources, parts, nodeMethods (for DataSources/<Ds>, DataSources/<Ds>/Fields/<Field>, or Controls/<Control>), removeNodeMethods, or methods.";
                case "AxTable":
                    return "Edit table '" + objectName + "' directly via xpp_update_object (objectType='AxTable', objectName='" + objectName
                        + "') using fields, updateFields, indexes, fieldGroups, relations, properties, or methods.";
                case "AxClass":
                    return "Edit class '" + objectName + "' directly via xpp_update_object (objectType='AxClass', objectName='" + objectName
                        + "') using declaration and methods.";
                case "AxDataEntityView":
                    return "Edit data entity '" + objectName + "' directly via xpp_update_object (objectType='AxDataEntityView', objectName='" + objectName
                        + "') using entityFields, dataSources, properties, or methods.";
                case "AxEnum":
                    return "Edit enum '" + objectName + "' directly via xpp_update_object (objectType='AxEnum', objectName='" + objectName
                        + "') using enumValues or properties.";
                case "AxEdt":
                    return "Edit EDT '" + objectName + "' directly via xpp_update_object (objectType='AxEdt', objectName='" + objectName
                        + "') using properties or typedMetadata.";
                default:
                    return "Edit " + objectType + " '" + objectName + "' directly via xpp_update_object (objectType='" + objectType
                        + "', objectName='" + objectName + "') using properties, methods, or typedMetadata.";
            }
        }

        private static string BuildFriendNote(OwnershipClassification c)
        {
            if (c == null || !c.IsFriend
                || string.IsNullOrWhiteSpace(c.TargetPackageName)
                || string.IsNullOrWhiteSpace(c.OwnerPackageName))
            {
                return null;
            }

            return "Friend package: '" + c.TargetPackageName + "' is listed in '" + c.OwnerPackageName
                + "' InternalsVisibleTo — you may call its internal classes and methods, but Chain of Command on internal methods is still prohibited by the X++ compiler.";
        }

        private static void AppendFriendNote(StringBuilder sb, string friendNote)
        {
            if (!string.IsNullOrEmpty(friendNote))
                sb.Append(' ').Append(friendNote);
        }
    }
}
