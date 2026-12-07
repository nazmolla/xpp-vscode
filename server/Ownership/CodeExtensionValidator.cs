using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.Ownership
{
    /// <summary>
    /// Pre-save validator for AxClass Chain of Command ([ExtensionOf]) and event handlers
    /// ([PreHandlerFor], [PostHandlerFor], [SubscribesTo], [*EventHandler]).
    /// </summary>
    internal sealed class CodeExtensionValidator : ICodeExtensionValidator
    {
        private static readonly HashSet<string> KernelTableMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "insert", "update", "delete", "validateWrite", "validateDelete", "validateField", "validateFieldValue",
            "modifiedField", "modifiedFieldValue", "initValue", "postLoad", "aosValidateInsert", "aosValidateUpdate",
            "aosValidateDelete", "aosValidateRead", "defaultField", "defaultRow", "renamePrimaryKey", "toolTipRecord",
            "toolTipField", "caption", "clear", "merge", "reread", "write", "doInsert", "doUpdate", "doDelete",
        };

        private static readonly HashSet<string> KernelEntityMethods = new HashSet<string>(KernelTableMethods, StringComparer.OrdinalIgnoreCase)
        {
            "persistEntity", "initializeEntityDataSource", "mapEntityToDataSource", "mapDataSourceToEntity",
            "findEntityDataSource", "insertEntityDataSource", "updateEntityDataSource", "deleteEntityDataSource",
            "postGetStagingData", "preTargetProcessSetBased", "postTargetProcess", "copyCustomStagingToTarget",
        };

        private static readonly HashSet<string> KernelEntityDataSourceMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "initValue", "validateWrite", "validateDelete", "mapEntityToDataSource", "mapDataSourceToEntity",
            "findEntityDataSource", "insertEntityDataSource", "updateEntityDataSource", "deleteEntityDataSource",
            "initializeEntityDataSource", "persistEntity",
        };

        private static readonly HashSet<string> KernelFormMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "init", "run", "close", "canClose", "closeOk", "closeCancel", "activate", "task",
            "firstField", "lastField", "resize", "selectControl", "loadUserSetting", "saveUserSetting",
        };

        private static readonly HashSet<string> KernelFormDataSourceMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "init", "executeQuery", "active", "write", "validateWrite", "validateDelete", "create", "delete",
            "linkActive", "research", "refresh", "reread", "initValue", "selectionChanged", "markChanged",
            "leaveRecord", "cacheAddMethod", "first", "last", "next", "prev", "filter", "findRecord", "removeFilter",
            "displayOption", "parentTitleFields", "titleFields",
        };

        private static readonly HashSet<string> KernelFormDataFieldMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "modified", "validate", "lookup", "lookupReference", "resolveReference", "jumpRef", "toolTip", "context",
        };

        private static readonly HashSet<string> KernelFormControlMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clicked", "modified", "validate", "lookup", "lookupReference", "resolveReference", "jumpRef",
            "enter", "leave", "gotFocus", "lostFocus", "selectionChange", "pageActivated", "allowPageDeactivate",
            "tabChanged", "expanding", "expanded", "context", "toolTip", "showContextMenu", "registerOverrideMethod",
        };

        private static readonly HashSet<string> KernelQueryMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "init", "run",
        };

        // Platform 10.0.2790.108 baseline values (augmented at runtime with GetEnum + AxEnumExtensions when loaded).
        private static readonly Dictionary<string, HashSet<string>> PlatformEventEnumMembers =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["DataEventType"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Inserting", "Inserted", "Updating", "Updated", "Deleting", "Deleted",
                    "ValidatingWrite", "ValidatedWrite", "ValidatingDelete", "ValidatedDelete",
                    "InitializingRecord", "InitializedRecord", "ValidatingField", "ValidatedField",
                    "ModifyingField", "ModifiedField", "ValidatingFieldValue", "ValidatedFieldValue",
                    "ModifyingFieldValue", "ModifiedFieldValue", "PersistingEntity", "PersistedEntity",
                    "InitializingEntityDataSource", "InitializedEntityDataSource",
                    "MappingEntityToDataSource", "MappedEntityToDataSource",
                    "MappingDataSourceToEntity", "MappedDataSourceToEntity",
                    "FindingEntityDataSource", "FoundEntityDataSource",
                    "InsertingEntityDataSource", "InsertedEntityDataSource",
                    "UpdatingEntityDataSource", "UpdatedEntityDataSource",
                    "DeletingEntityDataSource", "DeletedEntityDataSource",
                    "PostingLoad", "PostedLoad", "DefaultingField", "DefaultedField",
                    "DefaultingRow", "DefaultedRow", "GettingDefaultingDependencies", "GotDefaultingDependencies",
                    "FinalReadValidation", "FinalDeleteValidation", "FinalUpdateValidation", "FinalInsertValidation",
                    "InsertedLite", "UpdatedLite", "DeletedLite",
                },
                ["FormEventType"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Initialized", "Initializing", "Closing", "PostRun", "Activated",
                },
                ["FormDataSourceEventType"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Activated", "Deleting", "Deleted", "ValidatingWrite", "ValidatedWrite",
                    "Writing", "Written", "Creating", "Created", "QueryExecuted", "PostLinkActive",
                    "Initialized", "ValidatingDelete", "ValidatedDelete", "Reread",
                    "SelectionChanged", "MarkChanged", "LeavingRecord", "LeftRecord",
                    "QueryExecuting", "Refreshed", "InitValue", "DisplayOptionInitialize",
                },
                ["FormDataFieldEventType"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Modified", "Validating", "Validated", "JumpRef",
                },
                ["FormControlEventType"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Clicked", "Modified", "Validating", "Validated", "Leaving", "LostFocus",
                    "Enter", "GotFocus", "SelectionChanging", "SelectionChanged",
                    "PageActivated", "AllowPageDeactivate", "Expanding", "Expanded",
                    "DialogClosed", "TabChanged", "Lookup", "JumpRef", "Clicking",
                },
            };

        private readonly IMetadataCore _core;
        private readonly IOwnershipPolicy _ownershipPolicy;

        public CodeExtensionValidator(IMetadataCore core, IOwnershipPolicy ownershipPolicy)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _ownershipPolicy = ownershipPolicy ?? throw new ArgumentNullException(nameof(ownershipPolicy));
        }

        public CodeExtensionValidationResult Validate(
            AxClass candidate,
            string targetModelName = null,
            OwnershipDecisionInput decision = null)
        {
            if (candidate == null)
                throw new ArgumentNullException(nameof(candidate));

            return Validate(candidate.Name, candidate.Declaration, candidate.Methods, targetModelName, decision);
        }

        public CodeExtensionValidationResult Validate(
            string className,
            string declaration,
            IEnumerable<AxMethod> methods,
            string targetModelName = null,
            OwnershipDecisionInput decision = null)
        {
            var result = new CodeExtensionValidationResult();
            string safeClassName = className?.Trim() ?? "";
            var methodList = (methods ?? Enumerable.Empty<AxMethod>()).Where(m => m != null).ToList();

            bool hasExtensionOf = XppTarget.TryParseExtensionOf(declaration, out var extTarget, out string extParseError);
            if (!hasExtensionOf && !string.IsNullOrEmpty(extParseError))
            {
                result.IsCodeExtensionClass = true;
                AddError(result, "InvalidExtensionOfAttribute", safeClassName, null, extParseError);
            }

            if (hasExtensionOf)
            {
                result.IsCodeExtensionClass = true;
                ValidateExtensionOfClass(result, safeClassName, declaration, methodList, extTarget, targetModelName, decision);
            }

            foreach (var method in methodList)
            {
                var sig = XppSignature.Parse(method.Source);
                var handlers = XppTarget.ParseEventHandlersWithDiagnostics(sig, out var malformedErrors);
                foreach (string bad in malformedErrors)
                {
                    result.IsCodeExtensionClass = true;
                    AddError(result, "MalformedEventHandlerAttribute", safeClassName, method.Name, bad);
                }
                foreach (var handler in handlers)
                {
                    result.IsCodeExtensionClass = true;
                    ValidateEventHandler(result, safeClassName, method, sig, handler, targetModelName, decision);
                }
            }

            return result;
        }

        private void ValidateExtensionOfClass(
            CodeExtensionValidationResult result,
            string className,
            string declaration,
            List<AxMethod> methods,
            XppTarget target,
            string targetModelName,
            OwnershipDecisionInput decision)
        {
            var clsHeader = XppSignature.ParseClassDeclaration(declaration);
            if (clsHeader != null)
            {
                if (clsHeader.IsInterface)
                    AddError(result, "ExtensionClassCannotBeInterface", className, null, "Class '" + className + "' with [ExtensionOf] cannot be an interface.");
                if (clsHeader.IsAbstract)
                    AddError(result, "ExtensionClassCannotBeAbstract", className, null, "Class '" + className + "' with [ExtensionOf] cannot be abstract.");
                if (!clsHeader.IsFinal)
                    AddError(result, "ExtensionClassMustBeFinal", className, null, "Extension class '" + className + "' with [ExtensionOf] must be declared 'final'.");
            }
            else if (!string.IsNullOrWhiteSpace(declaration)
                && !System.Text.RegularExpressions.Regex.IsMatch(XppSignature.StripComments(declaration), @"\bfinal\s+class\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                AddError(result, "ExtensionClassMustBeFinal", className, null, "Extension class '" + className + "' with [ExtensionOf] must be declared 'final'.");
            }

            if (!string.IsNullOrEmpty(className) && !className.EndsWith("_Extension", StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "ExtensionClassSuffix", className, null,
                    "Extension class '" + className + "' with [ExtensionOf] must end with '_Extension'.");
            }

            if (!TryResolveTargetContext(target, out var ctx, out string missingMessage))
            {
                AddError(result, "CocTargetMissing", className, null, missingMessage);
                return;
            }

            string resolvedObjectType = ctx.ResolvedObjectType ?? target.ObjectType;
            var eval = _ownershipPolicy.EvaluateExtensionAttempt(
                resolvedObjectType,
                target.Element,
                "Chain of Command ([ExtensionOf(" + DescribeIntrinsic(target) + ")])",
                targetModelName,
                decision);
            ApplyOwnershipOutcome(result, className, null, eval, target, subTargetHint: SubTargetDirectEditHint(target));
            if (!eval.Allowed)
                return;

            CheckPackageVisibility(result, className, null, targetModelName, eval, ctx.OwnerPackages);

            foreach (var method in methods)
            {
                ValidateCandidateCocMethod(result, className, method, target, ctx);
            }
        }

        private void ValidateCandidateCocMethod(
            CodeExtensionValidationResult result,
            string className,
            AxMethod method,
            XppTarget target,
            ResolvedTargetContext ctx)
        {
            string methodName = method.Name ?? "";
            var wrapperSig = XppSignature.Parse(method.Source);
            bool callsNext = XppTarget.IsWrapper(method.Source, methodName);

            if (string.Equals(methodName, "new", StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "CocConstructorNotSupported", className, methodName,
                    "Constructors ('new') cannot be wrapped or declared on an [ExtensionOf] class.");
                return;
            }

            var targetMethod = ctx.Methods.FirstOrDefault(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase));
            bool isKernelMethod = ctx.KernelMethods.Contains(methodName);
            bool isWrapperAttempt = callsNext || targetMethod != null || isKernelMethod;
            if (!isWrapperAttempt)
                return; // New extension helper method added to target type.

            if (wrapperSig != null && wrapperSig.IsStatic && string.Equals(target.ObjectType, "AxForm", StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "CocStaticFormMethodNotSupported", className, methodName,
                    "Static method '" + methodName + "' on form target '" + DescribeTarget(target) + "' cannot be wrapped with Chain of Command.");
                return;
            }

            if (targetMethod == null && !isKernelMethod)
            {
                if (!ctx.HasUnresolvedKernelBaseClass)
                {
                    AddError(result, "CocMethodMissing", className, methodName,
                        DescribeTarget(target) + " has no method '" + methodName + "' to wrap.");
                }
                return;
            }

            if (targetMethod != null)
            {
                var targetSig = XppSignature.Parse(targetMethod.Source);
                if (targetSig != null)
                {
                    if (string.Equals(targetSig.Access, "private", StringComparison.OrdinalIgnoreCase))
                    {
                        AddError(result, "ChainOfCommandInPrivateMethodIsNotSupported", className, methodName,
                            "Chain of command is not supported on method '" + DescribeTarget(target) + "." + methodName + "' because it is private.");
                        return;
                    }

                    if (string.Equals(targetSig.Access, "internal", StringComparison.OrdinalIgnoreCase)
                        || targetSig.HasAttribute("InternalUseOnly"))
                    {
                        AddError(result, "ChainOfCommandInInternalMethodIsNotSupported", className, methodName,
                            "Chain of command is not supported on method '" + DescribeTarget(target) + "." + methodName
                            + "' because it is internal or marked as InternalUseOnly.");
                        return;
                    }

                    if (targetSig.GetBooleanAttribute("Hookable") == false)
                    {
                        AddError(result, "CocHookableFalse", className, methodName,
                            "Method '" + DescribeTarget(target) + "." + methodName + "' is marked [Hookable(false)] and cannot be wrapped.");
                        return;
                    }

                    if (targetSig.GetBooleanAttribute("Wrappable") == false)
                    {
                        AddError(result, "CocWrappableFalse", className, methodName,
                            "Method '" + DescribeTarget(target) + "." + methodName + "' is marked [Wrappable(false)] and cannot be wrapped.");
                        return;
                    }

                    if ((targetMethod.IsFinal || targetSig.IsFinal) && targetSig.GetBooleanAttribute("Wrappable") != true)
                    {
                        AddError(result, "CocFinalMethodNotWrappable", className, methodName,
                            "Method '" + DescribeTarget(target) + "." + methodName + "' is final without [Wrappable(true)] and cannot be wrapped.");
                        return;
                    }

                    if (wrapperSig != null && !isKernelMethod)
                    {
                        string diff = XppSignature.Difference(wrapperSig, targetSig);
                        if (diff != null)
                        {
                            AddError(result, "CocSignatureMismatch", className, methodName,
                                "Wrapper signature for '" + DescribeTarget(target) + "." + methodName + "' does not match target: " + diff + ".");
                        }
                    }

                    if (!callsNext && targetSig.GetBooleanAttribute("Replaceable") != true)
                    {
                        AddError(result, "CocMissingNextCall", className, methodName,
                            "Wrapper method '" + methodName + "' overrides '" + DescribeTarget(target) + "." + methodName
                            + "' without calling 'next " + methodName + "(...)'. Omitting 'next' is only valid when the target method is marked [Replaceable].");
                    }
                }
            }
            else if (isKernelMethod && !callsNext)
            {
                AddError(result, "CocMissingNextCall", className, methodName,
                    "Wrapper method '" + methodName + "' on kernel method '" + DescribeTarget(target) + "." + methodName
                    + "' must call 'next " + methodName + "(...)'.");
            }
        }

        private void ValidateEventHandler(
            CodeExtensionValidationResult result,
            string className,
            AxMethod method,
            XppSignature handlerSig,
            XppTarget handler,
            string targetModelName,
            OwnershipDecisionInput decision)
        {
            string methodName = method.Name ?? handlerSig?.Name ?? "";
            if (handlerSig == null
                || !handlerSig.IsStatic
                || !string.Equals(handlerSig.Access, "public", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(handlerSig.ReturnType, "void", StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "InvalidEventHandlerModifiers", className, methodName,
                    "Event handler method '" + methodName + "' with [" + handler.Attribute + "] must be declared 'public static void'.");
            }

            // Build lookup target (for Pre/Post/SubscribesTo, handler.Member is the method/delegate, while handler.SubMember holds any sub-element).
            var lookupTarget = BuildElementLookupTarget(handler);
            if (!TryResolveTargetContext(lookupTarget, out var ctx, out string missingMessage))
            {
                AddError(result, "HandlerTargetMissing", className, methodName, missingMessage);
                return;
            }

            string resolvedObjectType = ctx.ResolvedObjectType ?? handler.ObjectType;

            if (string.Equals(handler.Attribute, "SubscribesTo", StringComparison.OrdinalIgnoreCase))
            {
                var subEval = _ownershipPolicy.EvaluateExtensionAttempt(
                    resolvedObjectType,
                    handler.Element,
                    "[SubscribesTo]",
                    targetModelName,
                    decision);
                if (subEval?.Classification?.Case == OwnershipCase.SameModel)
                {
                    // [SubscribesTo] on same-model delegates is allowed unconditionally.
                    CheckPackageVisibility(result, className, methodName, targetModelName, eval: null, ctx.OwnerPackages);
                    ValidateDelegateSubscription(result, className, methodName, handlerSig, handler, ctx);
                    return;
                }

                ApplyOwnershipOutcome(result, className, methodName, subEval, handler, subTargetHint: null);
                if (subEval != null && !subEval.Allowed)
                    return;

                CheckPackageVisibility(result, className, methodName, targetModelName, subEval, ctx.OwnerPackages);
                ValidateDelegateSubscription(result, className, methodName, handlerSig, handler, ctx);
                return;
            }

            var eval = _ownershipPolicy.EvaluateExtensionAttempt(
                resolvedObjectType,
                handler.Element,
                "[" + handler.Attribute + "]",
                targetModelName,
                decision);
            ApplyOwnershipOutcome(result, className, methodName, eval, handler, subTargetHint: HandlerSameModelOverrideHint(handler, resolvedObjectType));
            if (!eval.Allowed)
                return;

            CheckPackageVisibility(result, className, methodName, targetModelName, eval, ctx.OwnerPackages);

            if (string.Equals(handler.Attribute, "PreHandlerFor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(handler.Attribute, "PostHandlerFor", StringComparison.OrdinalIgnoreCase))
            {
                ValidatePrePostHandler(result, className, methodName, handlerSig, handler, ctx);
                return;
            }

            ValidateFrameworkEventHandler(result, className, methodName, handlerSig, handler);
        }

        private void ValidateDelegateSubscription(
            CodeExtensionValidationResult result,
            string className,
            string methodName,
            XppSignature handlerSig,
            XppTarget handler,
            ResolvedTargetContext ctx)
        {
            var found = ctx.Methods.FirstOrDefault(m => string.Equals(m.Name, handler.Member, StringComparison.OrdinalIgnoreCase));
            var delSig = found != null ? XppSignature.Parse(found.Source) : null;
            if (found == null || (!found.IsDelegate && delSig?.IsDelegate != true))
            {
                AddError(result, "DelegateNotFound", className, methodName,
                    DescribeTarget(BuildElementLookupTarget(handler)) + " has no delegate '" + handler.Member + "'.");
                return;
            }

            if (delSig == null) return;

            if (!string.IsNullOrEmpty(handler.MemberIntrinsic))
            {
                bool usedStaticIntrinsic = handler.MemberIntrinsic.StartsWith("static", StringComparison.OrdinalIgnoreCase);
                if (usedStaticIntrinsic && !delSig.IsStatic)
                {
                    AddError(result, "DelegateStaticMismatch", className, methodName,
                        "Delegate '" + handler.Element + "." + handler.Member + "' is an instance delegate; use delegateStr(" + handler.Element + ", " + handler.Member + ").");
                }
                else if (!usedStaticIntrinsic && delSig.IsStatic && string.Equals(handler.MemberIntrinsic, "delegateStr", StringComparison.OrdinalIgnoreCase))
                {
                    AddError(result, "DelegateStaticMismatch", className, methodName,
                        "Delegate '" + handler.Element + "." + handler.Member + "' is static; use staticDelegateStr(" + handler.Element + ", " + handler.Member + ").");
                }
            }

            if (handlerSig == null) return;

            if (handlerSig.ParameterTypes.Count != delSig.ParameterTypes.Count)
            {
                AddError(result, "DelegateSignatureMismatch", className, methodName,
                    "Subscriber '" + methodName + "' has " + handlerSig.ParameterTypes.Count + " parameter(s), but delegate '"
                    + handler.Element + "." + handler.Member + "' expects " + delSig.ParameterTypes.Count
                    + " (" + string.Join(", ", delSig.ParameterTypes) + ").");
                return;
            }

            for (int i = 0; i < delSig.ParameterTypes.Count; i++)
            {
                if (!string.Equals(handlerSig.ParameterTypes[i], delSig.ParameterTypes[i], StringComparison.OrdinalIgnoreCase))
                {
                    AddError(result, "DelegateSignatureMismatch", className, methodName,
                        "Subscriber '" + methodName + "' parameter " + (i + 1) + " has type '" + handlerSig.ParameterTypes[i]
                        + "', but delegate '" + handler.Element + "." + handler.Member + "' expects '" + delSig.ParameterTypes[i] + "'.");
                }
            }
        }

        private void ValidatePrePostHandler(
            CodeExtensionValidationResult result,
            string className,
            string methodName,
            XppSignature handlerSig,
            XppTarget handler,
            ResolvedTargetContext ctx)
        {
            if (handlerSig != null
                && (handlerSig.ParameterTypes.Count != 1
                    || !string.Equals(handlerSig.ParameterTypes[0], "XppPrePostArgs", StringComparison.OrdinalIgnoreCase)))
            {
                AddError(result, "InvalidPrePostHandlerParameters", className, methodName,
                    "[" + handler.Attribute + "] method '" + methodName + "' must take exactly one parameter of type 'XppPrePostArgs'.");
            }

            var targetObj = BuildElementLookupTarget(handler);
            var found = ctx.Methods.FirstOrDefault(m => string.Equals(m.Name, handler.Member, StringComparison.OrdinalIgnoreCase));
            if (found == null)
            {
                if (!ctx.KernelMethods.Contains(handler.Member) && !ctx.HasUnresolvedKernelBaseClass)
                {
                    AddError(result, "HandlerMethodMissing", className, methodName,
                        DescribeTarget(targetObj) + " has no method '" + handler.Member + "'.");
                }
                return;
            }

            var targetSig = XppSignature.Parse(found.Source);
            if (targetSig == null) return;

            if (targetSig.GetBooleanAttribute("Hookable") == false)
            {
                AddError(result, "MethodNotHookable", className, methodName,
                    "Method '" + DescribeTarget(targetObj) + "." + handler.Member + "' is marked [Hookable(false)] and cannot be subscribed to with [" + handler.Attribute + "].");
                return;
            }

            if (targetSig.HasAttribute("InternalUseOnly"))
            {
                AddError(result, "MethodNotHookable", className, methodName,
                    "Method '" + DescribeTarget(targetObj) + "." + handler.Member + "' is marked [InternalUseOnly] and cannot be subscribed to with [" + handler.Attribute + "].");
                return;
            }

            bool isPublic = string.Equals(targetSig.Access, "public", StringComparison.OrdinalIgnoreCase);
            bool isExplicitlyHookableProtected = string.Equals(targetSig.Access, "protected", StringComparison.OrdinalIgnoreCase)
                && targetSig.GetBooleanAttribute("Hookable") == true;

            if (!isPublic && !isExplicitlyHookableProtected)
            {
                AddError(result, "MethodNotHookable", className, methodName,
                    "Method '" + DescribeTarget(targetObj) + "." + handler.Member + "' has '" + targetSig.Access
                    + "' visibility without [Hookable(true)]; [" + handler.Attribute + "] is only supported on public methods or protected methods marked [Hookable(true)].");
            }
        }

        private void ValidateFrameworkEventHandler(
            CodeExtensionValidationResult result,
            string className,
            string methodName,
            XppSignature handlerSig,
            XppTarget handler)
        {
            string expectedEnum = ExpectedEnumForAttribute(handler.Attribute);
            if (!string.Equals(handler.EventEnumType, expectedEnum, StringComparison.OrdinalIgnoreCase))
            {
                AddError(result, "InvalidEventEnumType", className, methodName,
                    "[" + handler.Attribute + "] expects enum '" + expectedEnum + "', got '" + handler.EventEnumType + "'.");
            }
            else if (!IsValidEventEnumMember(expectedEnum, handler.EventTypeName))
            {
                AddError(result, "InvalidEventTypeMember", className, methodName,
                    "'" + handler.EventTypeName + "' is not a valid member of enum '" + expectedEnum + "'.");
            }

            if (handlerSig != null && handlerSig.ParameterTypes.Count != 2)
            {
                AddError(result, "InvalidFrameworkEventHandlerParameters", className, methodName,
                    "[" + handler.Attribute + "] method '" + methodName + "' must accept 2 parameters (sender, eventArgs), got "
                    + handlerSig.ParameterTypes.Count + ".");
            }
        }

        private bool IsValidEventEnumMember(string enumName, string memberName)
        {
            if (string.IsNullOrWhiteSpace(enumName) || string.IsNullOrWhiteSpace(memberName))
                return false;

            if (PlatformEventEnumMembers.TryGetValue(enumName, out var known) && known.Contains(memberName))
                return true;

            try
            {
                var axEnum = _core.MetaService?.GetEnum(enumName);
                if (axEnum?.EnumValues != null && axEnum.EnumValues.Any(v => string.Equals(v.Name, memberName, StringComparison.OrdinalIgnoreCase)))
                    return true;

                var extKeys = _core.MetadataProvider?.EnumExtensions?.GetPrimaryKeys();
                if (extKeys != null)
                {
                    foreach (string extName in MetaModelBridge.GetExtensionNames(extKeys, enumName))
                    {
                        var ext = _core.MetadataProvider.EnumExtensions.Read(extName);
                        if (ext?.EnumValues != null && ext.EnumValues.Any(v => string.Equals(v.Name, memberName, StringComparison.OrdinalIgnoreCase)))
                            return true;
                    }
                }
            }
            catch { }

            return false;
        }

        private void CheckPackageVisibility(
            CodeExtensionValidationResult result,
            string className,
            string methodName,
            string targetModelName,
            OwnershipEvaluation eval,
            HashSet<string> ownerPackages)
        {
            if (ownerPackages == null || ownerPackages.Count == 0 || _core.MetaService == null)
                return;

            ModelInfo targetModel = !string.IsNullOrWhiteSpace(targetModelName)
                ? _core.MetaService.GetModel(targetModelName.Trim())
                : (_core.ActiveProject?.ModelName is string pm && !string.IsNullOrWhiteSpace(pm) ? _core.MetaService.GetModel(pm) : null);

            if (targetModel == null || string.IsNullOrWhiteSpace(targetModel.Module))
                return;

            var referenced = new HashSet<string>(targetModel.ModuleReferences ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase)
            {
                targetModel.Module,
            };

            foreach (string pkg in ownerPackages)
            {
                if (string.IsNullOrWhiteSpace(pkg) || referenced.Contains(pkg))
                    continue;

                if (!result.RequiredPackageReferences.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                    result.RequiredPackageReferences.Add(pkg);

                // When Case D Extend was explicitly authorized, surface as Warning + RequiredPackageReferences so caller can wire it;
                // otherwise (e.g. StandardOrSealed package not referenced, or unapproved package) report Error.
                bool pendingApprovedCaseD = eval != null
                    && eval.Allowed
                    && eval.NeedsPackageReference
                    && string.Equals(pkg, eval.Classification?.OwnerPackageName, StringComparison.OrdinalIgnoreCase);

                result.Findings.Add(new CodeExtensionFinding
                {
                    Severity = pendingApprovedCaseD ? CodeExtensionSeverity.Warning : CodeExtensionSeverity.Error,
                    Rule = "MissingPackageReference",
                    ClassName = className,
                    MethodName = methodName,
                    Message = "Model '" + targetModel.Name + "' (package '" + targetModel.Module + "') does not reference package '"
                        + pkg + "'. Add '" + pkg + "' to the model's package references (ModuleReferences).",
                });
            }
        }

        private void ApplyOwnershipOutcome(
            CodeExtensionValidationResult result,
            string className,
            string methodName,
            OwnershipEvaluation eval,
            XppTarget target,
            string subTargetHint)
        {
            if (eval == null) return;
            if (result.OwnershipEvaluation == null
                || !eval.Allowed
                || (result.OwnershipEvaluation.Allowed && eval.NeedsPackageReference && !result.OwnershipEvaluation.NeedsPackageReference)
                || (result.OwnershipEvaluation.Allowed && IsCrossCustomModelCase(eval.Classification?.Case) && !IsCrossCustomModelCase(result.OwnershipEvaluation.Classification?.Case)))
            {
                result.OwnershipEvaluation = eval;
            }

            if (!string.IsNullOrEmpty(eval.FriendPackageNote)
                && !result.Findings.Any(f => string.Equals(f.Rule, "FriendPackageNote", StringComparison.Ordinal)))
            {
                result.Findings.Add(new CodeExtensionFinding
                {
                    Severity = CodeExtensionSeverity.Info,
                    Rule = "FriendPackageNote",
                    ClassName = className,
                    MethodName = methodName,
                    Message = eval.FriendPackageNote,
                });
            }

            if (eval.Allowed) return;

            if (eval.RequiresUiWarning)
                result.RequiresUiWarning = true;
            if (eval.RequiresOwnershipChoice)
                result.RequiresOwnershipChoice = true;

            string msg = eval.Message ?? "Ownership policy rejected this extension.";
            if (eval.Classification?.Case == OwnershipCase.SameModel && !string.IsNullOrEmpty(subTargetHint))
                msg += " " + subTargetHint;

            AddError(result, "OwnershipPolicyViolation", className, methodName, msg);
        }

        private static bool IsCrossCustomModelCase(OwnershipCase? c) =>
            c == OwnershipCase.SamePackageOtherCustomModel
            || c == OwnershipCase.ReferencedCustomPackage
            || c == OwnershipCase.UnreferencedCustomPackage;

        private sealed class ResolvedTargetContext
        {
            public string ResolvedObjectType { get; set; }
            public List<AxMethod> Methods { get; } = new List<AxMethod>();
            public HashSet<string> KernelMethods { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> OwnerPackages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool HasUnresolvedKernelBaseClass { get; set; }
        }

        private bool TryResolveTargetContext(XppTarget target, out ResolvedTargetContext ctx, out string missingMessage)
        {
            ctx = new ResolvedTargetContext();
            missingMessage = null;
            if (target == null || _core.MetaService == null)
            {
                missingMessage = "Metadata service is not available.";
                return false;
            }

            ctx.ResolvedObjectType = target.ObjectType;

            switch ((target.Kind ?? "").ToLowerInvariant())
            {
                case "classstr":
                {
                    var cls = _core.MetaService.GetClass(target.Element);
                    if (cls == null)
                    {
                        missingMessage = "Class '" + target.Element + "' does not exist.";
                        return false;
                    }
                    if (cls.IsInterface)
                    {
                        missingMessage = "'" + target.Element + "' is an interface and cannot be wrapped or subscribed to as a class.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxClass", target.Element, ctx.OwnerPackages);
                    var current = cls;
                    for (int depth = 0; current != null && depth < 30; depth++)
                    {
                        if (current.Methods != null)
                        {
                            foreach (var m in current.Methods)
                            {
                                if (!ctx.Methods.Any(existing => string.Equals(existing.Name, m.Name, StringComparison.OrdinalIgnoreCase)))
                                    ctx.Methods.Add(m);
                            }
                        }
                        string baseName = current.Extends;
                        if (string.IsNullOrWhiteSpace(baseName)) break;
                        current = _core.MetaService.GetClass(baseName);
                        if (current == null)
                        {
                            ctx.HasUnresolvedKernelBaseClass = true;
                            break;
                        }
                    }
                    return true;
                }

                case "tablestr":
                {
                    var table = _core.MetaService.GetTable(target.Element);
                    if (table != null)
                    {
                        ctx.ResolvedObjectType = "AxTable";
                        RecordElementOwnerPackage("AxTable", target.Element, ctx.OwnerPackages);
                        if (table.Methods != null) ctx.Methods.AddRange(table.Methods);
                        ctx.KernelMethods.UnionWith(KernelTableMethods);
                        return true;
                    }

                    var entity = _core.MetaService.GetDataEntityView(target.Element);
                    if (entity != null)
                    {
                        ctx.ResolvedObjectType = "AxDataEntityView";
                        RecordElementOwnerPackage("AxDataEntityView", target.Element, ctx.OwnerPackages);
                        if (entity.Methods != null) ctx.Methods.AddRange(entity.Methods);
                        ctx.KernelMethods.UnionWith(KernelEntityMethods);
                        return true;
                    }

                    var view = _core.MetaService.GetView(target.Element);
                    if (view != null)
                    {
                        ctx.ResolvedObjectType = "AxView";
                        RecordElementOwnerPackage("AxView", target.Element, ctx.OwnerPackages);
                        if (view.Methods != null) ctx.Methods.AddRange(view.Methods);
                        ctx.KernelMethods.UnionWith(KernelTableMethods);
                        return true;
                    }

                    var map = _core.MetadataProvider?.Maps?.Read(target.Element) ?? _core.MetaService.GetMap(target.Element);
                    if (map != null)
                    {
                        ctx.ResolvedObjectType = "AxMap";
                        RecordElementOwnerPackage("AxMap", target.Element, ctx.OwnerPackages);
                        if (map.Methods != null) ctx.Methods.AddRange(map.Methods);
                        ctx.KernelMethods.UnionWith(KernelTableMethods);
                        return true;
                    }

                    missingMessage = "Table '" + target.Element + "' does not exist.";
                    return false;
                }

                case "viewstr":
                {
                    var view = _core.MetaService.GetView(target.Element);
                    if (view == null)
                    {
                        missingMessage = "View '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxView", target.Element, ctx.OwnerPackages);
                    if (view.Methods != null) ctx.Methods.AddRange(view.Methods);
                    ctx.KernelMethods.UnionWith(KernelTableMethods);
                    return true;
                }

                case "mapstr":
                {
                    var map = _core.MetaService.GetMap(target.Element) ?? _core.MetadataProvider?.Maps?.Read(target.Element);
                    if (map == null)
                    {
                        missingMessage = "Map '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxMap", target.Element, ctx.OwnerPackages);
                    if (map.Methods != null) ctx.Methods.AddRange(map.Methods);
                    ctx.KernelMethods.UnionWith(KernelTableMethods);
                    return true;
                }

                case "querystr":
                {
                    var query = _core.MetaService.GetQuery(target.Element);
                    if (query == null)
                    {
                        missingMessage = "Query '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxQuery", target.Element, ctx.OwnerPackages);
                    if (query.Methods != null) ctx.Methods.AddRange(query.Methods);
                    ctx.KernelMethods.UnionWith(KernelQueryMethods);
                    return true;
                }

                case "dataentityviewstr":
                {
                    var entity = _core.MetaService.GetDataEntityView(target.Element);
                    if (entity == null)
                    {
                        missingMessage = "Data entity '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxDataEntityView", target.Element, ctx.OwnerPackages);
                    if (entity.Methods != null) ctx.Methods.AddRange(entity.Methods);
                    ctx.KernelMethods.UnionWith(KernelEntityMethods);
                    return true;
                }

                case "dataentitydatasourcestr":
                {
                    var entity = _core.MetaService.GetDataEntityView(target.Element);
                    if (entity == null)
                    {
                        missingMessage = "Data entity '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxDataEntityView", target.Element, ctx.OwnerPackages);
                    if (!TryFindEntityDataSource(entity, target.Element, target.SubElement, out string extOwnerName))
                    {
                        missingMessage = "Data entity '" + target.Element + "' has no data source '" + target.SubElement + "'.";
                        return false;
                    }
                    if (!string.IsNullOrEmpty(extOwnerName))
                        RecordElementOwnerPackage("AxDataEntityViewExtension", extOwnerName, ctx.OwnerPackages);
                    ctx.KernelMethods.UnionWith(KernelEntityDataSourceMethods);
                    return true;
                }

                case "formstr":
                {
                    var form = _core.MetaService.GetForm(target.Element);
                    if (form == null)
                    {
                        missingMessage = "Form '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxForm", target.Element, ctx.OwnerPackages);
                    if (form.Methods != null) ctx.Methods.AddRange(form.Methods);
                    ctx.KernelMethods.UnionWith(KernelFormMethods);
                    return true;
                }

                case "formdatasourcestr":
                {
                    var form = _core.MetaService.GetForm(target.Element);
                    if (form == null)
                    {
                        missingMessage = "Form '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxForm", target.Element, ctx.OwnerPackages);
                    if (!TryFindFormDataSource(form, target.Element, target.SubElement, out var ds, out string extName))
                    {
                        missingMessage = "Form '" + target.Element + "' has no data source '" + target.SubElement + "'.";
                        return false;
                    }
                    if (!string.IsNullOrEmpty(extName))
                        RecordElementOwnerPackage("AxFormExtension", extName, ctx.OwnerPackages);
                    if (ds is AxFormDataSourceRoot rootDs && rootDs.Methods != null)
                        ctx.Methods.AddRange(rootDs.Methods);
                    ctx.KernelMethods.UnionWith(KernelFormDataSourceMethods);
                    return true;
                }

                case "formdatafieldstr":
                {
                    var form = _core.MetaService.GetForm(target.Element);
                    if (form == null)
                    {
                        missingMessage = "Form '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxForm", target.Element, ctx.OwnerPackages);
                    if (!TryFindFormDataSource(form, target.Element, target.SubElement, out var ds, out string extName))
                    {
                        missingMessage = "Form '" + target.Element + "' has no data source '" + target.SubElement + "'.";
                        return false;
                    }
                    if (!string.IsNullOrEmpty(extName))
                        RecordElementOwnerPackage("AxFormExtension", extName, ctx.OwnerPackages);

                    var dsField = ds?.Fields?.FirstOrDefault(f =>
                        string.Equals(f.DataField, target.Field, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.Name, target.Field, StringComparison.OrdinalIgnoreCase));

                    bool existsOnTable = false;
                    if (dsField == null && !string.IsNullOrWhiteSpace(ds?.Table))
                    {
                        var tableFields = _core.EffectiveTableFields(ds.Table);
                        if (tableFields != null)
                        {
                            existsOnTable = tableFields.ContainsKey(target.Field);
                        }
                        else
                        {
                            var tbl = _core.MetaService.GetTable(ds.Table);
                            existsOnTable = tbl?.Fields != null && tbl.Fields.Any(f => string.Equals(f.Name, target.Field, StringComparison.OrdinalIgnoreCase));
                        }
                    }

                    if (dsField == null && !existsOnTable)
                    {
                        missingMessage = "Data source '" + target.SubElement + "' on form '" + target.Element + "' has no field '" + target.Field + "'.";
                        return false;
                    }

                    if (dsField?.Methods != null)
                        ctx.Methods.AddRange(dsField.Methods);
                    ctx.KernelMethods.UnionWith(KernelFormDataFieldMethods);
                    return true;
                }

                case "formcontrolstr":
                {
                    var form = _core.MetaService.GetForm(target.Element);
                    if (form == null)
                    {
                        missingMessage = "Form '" + target.Element + "' does not exist.";
                        return false;
                    }
                    RecordElementOwnerPackage("AxForm", target.Element, ctx.OwnerPackages);
                    if (!TryFindFormControl(form, target.Element, target.SubElement, out var control, out string extName))
                    {
                        missingMessage = "Form '" + target.Element + "' has no control '" + target.SubElement + "'.";
                        return false;
                    }
                    if (!string.IsNullOrEmpty(extName))
                        RecordElementOwnerPackage("AxFormExtension", extName, ctx.OwnerPackages);
                    if (control?.Methods != null)
                        ctx.Methods.AddRange(control.Methods);
                    ctx.KernelMethods.UnionWith(KernelFormControlMethods);
                    return true;
                }

                default:
                    missingMessage = "Unsupported target intrinsic '" + target.Kind + "'.";
                    return false;
            }
        }

        private bool TryFindFormDataSource(AxForm form, string formName, string dsName, out AxFormDataSource found, out string addedByExtension)
        {
            found = SearchFormDataSources(form.DataSources, dsName);
            addedByExtension = null;
            if (found != null) return true;

            var extKeys = _core.MetadataProvider?.FormExtensions?.GetPrimaryKeys();
            if (extKeys == null) return false;

            foreach (string extName in MetaModelBridge.GetExtensionNames(extKeys, formName))
            {
                AxFormExtension ext = null;
                try { ext = _core.MetadataProvider.FormExtensions.Read(extName) ?? _core.MetaService?.GetFormExtension(extName); } catch { }
                if (ext == null) continue;
                found = SearchFormDataSources(ext.DataSources, dsName);
                if (found != null)
                {
                    addedByExtension = extName;
                    return true;
                }
            }
            return false;
        }

        private static AxFormDataSource SearchFormDataSources(IEnumerable<AxFormDataSourceRoot> roots, string dsName)
        {
            if (roots == null || string.IsNullOrEmpty(dsName)) return null;
            foreach (var ds in roots)
            {
                var hit = SearchSingleFormDataSource(ds, dsName);
                if (hit != null) return hit;
            }
            return null;
        }

        private static AxFormDataSource SearchSingleFormDataSource(AxFormDataSource ds, string dsName)
        {
            if (ds == null) return null;
            if (string.Equals(ds.Name, dsName, StringComparison.OrdinalIgnoreCase))
                return ds;

            if (ds.ReferencedDataSources != null)
            {
                foreach (var r in ds.ReferencedDataSources)
                {
                    var hit = SearchSingleFormDataSource(r, dsName);
                    if (hit != null) return hit;
                }
            }

            if (ds is AxFormDataSourceRoot root && root.DerivedDataSources != null)
            {
                foreach (var d in root.DerivedDataSources)
                {
                    var hit = SearchSingleFormDataSource(d, dsName);
                    if (hit != null) return hit;
                }
            }
            else if (ds is AxFormDataSourceDerived derived && derived.DerivedDataSources != null)
            {
                foreach (var d in derived.DerivedDataSources)
                {
                    var hit = SearchSingleFormDataSource(d, dsName);
                    if (hit != null) return hit;
                }
            }

            return null;
        }

        private bool TryFindFormControl(AxForm form, string formName, string controlName, out AxFormControl found, out string addedByExtension)
        {
            found = SearchControls(form.Design?.Controls, controlName);
            addedByExtension = null;
            if (found != null) return true;

            var extKeys = _core.MetadataProvider?.FormExtensions?.GetPrimaryKeys();
            if (extKeys == null) return false;

            foreach (string extName in MetaModelBridge.GetExtensionNames(extKeys, formName))
            {
                AxFormExtension ext = null;
                try { ext = _core.MetadataProvider.FormExtensions.Read(extName) ?? _core.MetaService?.GetFormExtension(extName); } catch { }
                if (ext?.Controls == null) continue;
                foreach (var extCtl in ext.Controls)
                {
                    if (extCtl?.FormControl == null) continue;
                    if (string.Equals(extCtl.FormControl.Name, controlName, StringComparison.OrdinalIgnoreCase))
                    {
                        found = extCtl.FormControl;
                        addedByExtension = extName;
                        return true;
                    }
                    found = SearchControls(FormExtensionMerger.ChildrenOf(extCtl.FormControl), controlName);
                    if (found != null)
                    {
                        addedByExtension = extName;
                        return true;
                    }
                }
            }

            return false;
        }

        private static AxFormControl SearchControls(IEnumerable<AxFormControl> controls, string controlName)
        {
            if (controls == null || string.IsNullOrEmpty(controlName)) return null;
            foreach (var c in controls)
            {
                if (c == null) continue;
                if (string.Equals(c.Name, controlName, StringComparison.OrdinalIgnoreCase))
                    return c;
                var childHit = SearchControls(FormExtensionMerger.ChildrenOf(c), controlName);
                if (childHit != null) return childHit;
            }
            return null;
        }

        private bool TryFindEntityDataSource(AxDataEntityView entity, string entityName, string dsName, out string addedByExtension)
        {
            addedByExtension = null;
            if (SearchQueryDataSources(entity.ViewMetadata?.DataSources, dsName))
                return true;

            var extKeys = _core.MetadataProvider?.DataEntityViewExtensions?.GetPrimaryKeys();
            if (extKeys == null) return false;

            foreach (string extName in MetaModelBridge.GetExtensionNames(extKeys, entityName))
            {
                AxDataEntityViewExtension ext = null;
                try { ext = _core.MetadataProvider.DataEntityViewExtensions.Read(extName); } catch { }
                if (ext?.DataSources == null) continue;
                foreach (var extDs in ext.DataSources)
                {
                    if (extDs?.DataSource != null && SearchSingleQueryDataSource(extDs.DataSource, dsName))
                    {
                        addedByExtension = extName;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool SearchQueryDataSources(IEnumerable<AxQuerySimpleDataSource> list, string dsName) =>
            list != null && list.Any(ds => SearchSingleQueryDataSource(ds, dsName));

        private static bool SearchSingleQueryDataSource(AxQuerySimpleDataSource ds, string dsName)
        {
            if (ds == null) return false;
            if (string.Equals(ds.Name, dsName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (ds.DataSources != null && ds.DataSources.Any(c => SearchSingleQueryDataSource(c, dsName)))
                return true;
            if (ds.DerivedDataSources != null && ds.DerivedDataSources.Any(c => SearchSingleQueryDataSource(c, dsName)))
                return true;
            return false;
        }

        private void RecordElementOwnerPackage(string objectType, string objectName, HashSet<string> packages)
        {
            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName) || _core.MetaService == null)
                return;
            string modelName = _core.ObjectModelName(objectType, objectName);
            if (string.IsNullOrEmpty(modelName)) return;
            var model = _core.MetaService.GetModel(modelName);
            if (!string.IsNullOrWhiteSpace(model?.Module))
                packages.Add(model.Module);
        }

        private static XppTarget BuildElementLookupTarget(XppTarget handler)
        {
            if (string.Equals(handler.Attribute, "PreHandlerFor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(handler.Attribute, "PostHandlerFor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(handler.Attribute, "SubscribesTo", StringComparison.OrdinalIgnoreCase))
            {
                return new XppTarget
                {
                    Kind = handler.Kind,
                    Element = handler.Element,
                    Member = handler.SubMember,
                };
            }

            return handler;
        }

        private static string ExpectedEnumForAttribute(string attribute)
        {
            switch (attribute)
            {
                case "DataEventHandler": return "DataEventType";
                case "FormEventHandler": return "FormEventType";
                case "FormDataSourceEventHandler": return "FormDataSourceEventType";
                case "FormDataFieldEventHandler": return "FormDataFieldEventType";
                case "FormControlEventHandler": return "FormControlEventType";
                default: return null;
            }
        }

        private static string DescribeIntrinsic(XppTarget t)
        {
            if (!string.IsNullOrEmpty(t.SubMember))
                return t.Kind + "(" + t.Element + ", " + t.Member + ", " + t.SubMember + ")";
            if (!string.IsNullOrEmpty(t.Member))
                return t.Kind + "(" + t.Element + ", " + t.Member + ")";
            return t.Kind + "(" + t.Element + ")";
        }

        private static string DescribeTarget(XppTarget t)
        {
            if (!string.IsNullOrEmpty(t.Field))
                return t.Element + "." + t.SubElement + "." + t.Field;
            if (!string.IsNullOrEmpty(t.SubElement))
                return t.Element + "." + t.SubElement;
            return (t.ObjectType != null ? t.ObjectType.Substring(2) + " " : "") + t.Element;
        }

        private static string SubTargetDirectEditHint(XppTarget target)
        {
            switch ((target.Kind ?? "").ToLowerInvariant())
            {
                case "formcontrolstr":
                    return "Add or update the control method directly on form '" + target.Element + "' using nodeMethods at path 'Controls/" + target.SubElement + "'.";
                case "formdatasourcestr":
                    return "Add or update the data source method directly on form '" + target.Element + "' using nodeMethods at path 'DataSources/" + target.SubElement + "'.";
                case "formdatafieldstr":
                    return "Add or update the field method directly on form '" + target.Element + "' using nodeMethods at path 'DataSources/" + target.SubElement + "/Fields/" + target.Field + "'.";
                default:
                    return null;
            }
        }

        private static string HandlerSameModelOverrideHint(XppTarget handler, string resolvedObjectType = null)
        {
            string effectiveType = resolvedObjectType ?? handler.ObjectType;
            switch (handler.Attribute)
            {
                case "PreHandlerFor":
                case "PostHandlerFor":
                    return "Instead of [" + handler.Attribute + "], update method '" + handler.Member + "' directly on " + effectiveType + " '" + handler.Element + "' via xpp_update_object (methods).";
                case "DataEventHandler":
                    return "Instead of [DataEventHandler] for '" + handler.EventTypeName + "', override the corresponding method (e.g. insert, update, delete, validateWrite, validateField, modifiedField, initValue) directly on " + (effectiveType ?? "AxTable") + " '" + handler.Element + "' via xpp_update_object (methods).";
                case "FormEventHandler":
                    return "Instead of [FormEventHandler] for '" + handler.EventTypeName + "', override the corresponding form method (e.g. init, run, close, activate) directly on AxForm '" + handler.Element + "' via xpp_update_object (methods).";
                case "FormDataSourceEventHandler":
                    return "Instead of [FormDataSourceEventHandler], add or update the data source method directly on AxForm '" + handler.Element + "' via xpp_update_object using nodeMethods at path 'DataSources/" + handler.SubElement + "'.";
                case "FormDataFieldEventHandler":
                    return "Instead of [FormDataFieldEventHandler], add or update the field method (e.g. modified, validate, jumpRef) directly on AxForm '" + handler.Element + "' via xpp_update_object using nodeMethods at path 'DataSources/" + handler.SubElement + "/Fields/" + handler.Field + "'.";
                case "FormControlEventHandler":
                    return "Instead of [FormControlEventHandler], add or update the control method (e.g. clicked, modified, validate, lookup, jumpRef) directly on AxForm '" + handler.Element + "' via xpp_update_object using nodeMethods at path 'Controls/" + handler.SubElement + "'.";
                default:
                    return null;
            }
        }

        private static void AddError(CodeExtensionValidationResult result, string rule, string className, string methodName, string message)
        {
            result.Findings.Add(new CodeExtensionFinding
            {
                Severity = CodeExtensionSeverity.Error,
                Rule = rule,
                ClassName = className,
                MethodName = methodName,
                Message = message,
            });
        }
    }
}
