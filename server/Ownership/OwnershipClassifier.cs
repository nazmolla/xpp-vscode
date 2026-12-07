using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.Ownership
{
    /// <summary>
    /// Classifies element ownership across Cases A–E, friend-package visibility, package cycle checks,
    /// and compiler-verified Case B same-package extensibility.
    /// </summary>
    internal sealed class OwnershipClassifier : IOwnershipClassifier
    {
        // All 18 authorable metadata extension types (+ AxLabelFile via <LabelId>_Extension).
        private static readonly Dictionary<string, string> MetadataExtensionByBaseType =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AxTable"] = "AxTableExtension",
                ["AxView"] = "AxViewExtension",
                ["AxMap"] = "AxMapExtension",
                ["AxDataEntityView"] = "AxDataEntityViewExtension",
                ["AxQuery"] = "AxQuerySimpleExtension",
                ["AxQuerySimple"] = "AxQuerySimpleExtension",
                ["AxEdt"] = "AxEdtExtension",
                ["AxEnum"] = "AxEnumExtension",
                ["AxSkill"] = "AxSkillExtension",
                ["AxForm"] = "AxFormExtension",
                ["AxMenu"] = "AxMenuExtension",
                ["AxMenuItemDisplay"] = "AxMenuItemDisplayExtension",
                ["AxMenuItemAction"] = "AxMenuItemActionExtension",
                ["AxMenuItemOutput"] = "AxMenuItemOutputExtension",
                ["AxSecurityDuty"] = "AxSecurityDutyExtension",
                ["AxSecurityRole"] = "AxSecurityRoleExtension",
                ["AxWorkflowTemplate"] = "AxWorkflowTemplateExtension",
                ["AxWorkflowApproval"] = "AxWorkflowApprovalExtension",
                ["AxWorkflowTask"] = "AxWorkflowTaskExtension",
                ["AxLabelFile"] = "AxLabelFile",
            };

        private static readonly HashSet<string> CodeExtensibleBaseTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "AxClass",
                "AxTable",
                "AxForm",
                "AxView",
                "AxDataEntityView",
                "AxMap",
                "AxQuery",
                "AxQuerySimple",
            };

        private readonly IMetadataCore _core;
        private readonly IModelProfileService _profileService;

        public OwnershipClassifier(IMetadataCore core, IModelProfileService profileService)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        }

        public OwnershipClassification Classify(string objectType, string objectName, string targetModelName = null)
        {
            var result = new OwnershipClassification
            {
                ObjectType = objectType?.Trim(),
                ObjectName = objectName?.Trim(),
                Case = OwnershipCase.NotFound,
            };

            if (string.IsNullOrWhiteSpace(result.ObjectType) || string.IsNullOrWhiteSpace(result.ObjectName) || _core.MetaService == null)
                return result;

            result.TargetModel = ResolveTargetModel(targetModelName, out string requestedTargetModelName);
            if (result.TargetModel != null && _core.IsCustomModel(result.TargetModel.Name))
                result.TargetProfile = _profileService.GetProfile(result.TargetModel.Name);

            string lookupName = result.ObjectName;
            string ownerModelName = _core.ObjectModelName(result.ObjectType, lookupName);
            if (string.IsNullOrWhiteSpace(ownerModelName)
                && string.Equals(result.ObjectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase))
            {
                string resolvedLabel = MetaModelBridge.ResolveBareLabelFileName(lookupName, _core.MetaService.GetLabelFileNames());
                if (!string.Equals(resolvedLabel, lookupName, StringComparison.OrdinalIgnoreCase))
                {
                    lookupName = resolvedLabel;
                    ownerModelName = _core.ObjectModelName(result.ObjectType, lookupName);
                }
                if (string.IsNullOrWhiteSpace(ownerModelName))
                {
                    ownerModelName = _core.ObjectModelName(result.ObjectType, result.ObjectName + "_en-US");
                    if (!string.IsNullOrWhiteSpace(ownerModelName))
                        lookupName = result.ObjectName + "_en-US";
                }
            }
            if (string.IsNullOrWhiteSpace(ownerModelName))
                return result;

            var ownerModel = _core.MetaService.GetModel(ownerModelName);
            result.OwnerModel = ownerModel;
            if (ownerModel == null)
                return result;

            bool isOwnerCustom = _core.IsCustomModel(ownerModel.Name);
            result.CanEditOwner = isOwnerCustom && !ownerModel.Locked;
            if (isOwnerCustom)
                result.OwnerProfile = _profileService.GetProfile(ownerModel.Name);

            PopulateTypeExtensibility(result);

            if (!isOwnerCustom || ownerModel.Locked)
            {
                result.Case = OwnershipCase.StandardOrSealed;
                if (result.TargetModel == null && !string.IsNullOrWhiteSpace(requestedTargetModelName))
                {
                    result.CanExtend = false;
                    result.CannotExtendReason = "Target model '" + requestedTargetModelName + "' does not exist.";
                    return result;
                }
                result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                    && string.IsNullOrEmpty(result.CannotExtendReason);
                return result;
            }

            var targetModel = result.TargetModel;
            if (targetModel != null && !string.IsNullOrWhiteSpace(targetModel.Module))
            {
                result.IsFriend = (ownerModel.InternalsVisibleTo ?? Array.Empty<string>())
                    .Any(pkg => string.Equals(pkg, targetModel.Module, StringComparison.OrdinalIgnoreCase));
            }

            if (targetModel == null)
            {
                if (string.IsNullOrWhiteSpace(targetModelName) && string.IsNullOrWhiteSpace(requestedTargetModelName))
                {
                    result.Case = OwnershipCase.SameModel;
                    result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                        && string.IsNullOrEmpty(result.CannotExtendReason);
                    return result;
                }

                result.Case = OwnershipCase.UnreferencedCustomPackage;
                result.CanExtend = false;
                result.CannotExtendReason = "Target model '" + (requestedTargetModelName ?? targetModelName?.Trim()) + "' does not exist.";
                return result;
            }

            if (string.Equals(ownerModel.Name, targetModel.Name, StringComparison.OrdinalIgnoreCase))
            {
                result.Case = OwnershipCase.SameModel;
                result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                    && string.IsNullOrEmpty(result.CannotExtendReason);
                return result;
            }

            if (string.Equals(ownerModel.Module, targetModel.Module, StringComparison.OrdinalIgnoreCase))
            {
                result.Case = OwnershipCase.SamePackageOtherCustomModel;

                // Compiler-verified Case B truth (xppc 7.0.8199.70):
                // Same-package cross-model metadata extensions (e.g. AxTableExtension) and Chain of Command ([ExtensionOf])
                // compile cleanly (ExitCode=0, 0 diagnostics) when models in the shared package allow customization.
                // However, if any model in the package has Customization == DoNotAllow, xppc fails with Fatal: ModuleHardSealed.
                var samePkgModels = (_core.MetaService.GetModels() ?? Enumerable.Empty<ModelInfo>())
                    .Where(m => m != null && string.Equals(m.Module, ownerModel.Module, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var sealedModel = samePkgModels.FirstOrDefault(m => m.Customization == ModelCustomizationLevel.DoNotAllow);
                if (sealedModel != null)
                {
                    result.SamePackageSealed = true;
                    result.CanExtend = false;
                    result.CannotExtendReason = "Package '" + ownerModel.Module + "' contains model '" + sealedModel.Name
                        + "' with Customization=DoNotAllow (xppc ModuleHardSealed forbids multi-model compilation in a sealed package).";
                }
                else
                {
                    result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                        && string.IsNullOrEmpty(result.CannotExtendReason);
                }
                return result;
            }

            bool referencesOwnerPackage = (targetModel.ModuleReferences ?? Array.Empty<string>())
                .Any(r => string.Equals(r, ownerModel.Module, StringComparison.OrdinalIgnoreCase));

            if (referencesOwnerPackage)
            {
                result.Case = OwnershipCase.ReferencedCustomPackage;
                result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                    && string.IsNullOrEmpty(result.CannotExtendReason);
                return result;
            }

            result.Case = OwnershipCase.UnreferencedCustomPackage;
            if (TryFindPackageDependencyPath(ownerModel.Module, targetModel.Module, out var cyclePath))
            {
                result.WouldCreateReferenceCycle = true;
                result.ReferenceCyclePath = cyclePath;
                result.CanExtend = false;
                result.CannotExtendReason = "Adding a package reference from '" + targetModel.Module + "' to '" + ownerModel.Module
                    + "' would create a circular package dependency (" + string.Join(" -> ", cyclePath) + " -> " + ownerModel.Module + ").";
            }
            else
            {
                result.CanExtend = (result.SupportsMetadataExtension || result.SupportsCodeExtension)
                    && string.IsNullOrEmpty(result.CannotExtendReason);
            }

            return result;
        }

        private void PopulateTypeExtensibility(OwnershipClassification result)
        {
            if (MetadataExtensionByBaseType.TryGetValue(result.ObjectType, out string extType))
            {
                result.SupportsMetadataExtension = true;
                result.MetadataExtensionType = extType;
            }

            result.SupportsCodeExtension = CodeExtensibleBaseTypes.Contains(result.ObjectType);

            if (string.Equals(result.ObjectType, "AxEnum", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var axEnum = _core.MetaService?.GetEnum(result.ObjectName);
                    if (axEnum != null)
                    {
                        string extensible = axEnum.GetType().GetProperty("IsExtensible")?.GetValue(axEnum)?.ToString();
                        if (extensible != null
                            && !string.Equals(extensible, "Yes", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(extensible, "True", StringComparison.OrdinalIgnoreCase))
                        {
                            result.SupportsMetadataExtension = false;
                            result.MetadataExtensionType = null;
                            result.CannotExtendReason = "Enum '" + result.ObjectName + "' has IsExtensible = No and cannot be extended.";
                        }
                    }
                }
                catch { }
            }
            else if (string.Equals(result.ObjectType, "AxClass", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var cls = _core.MetaService?.GetClass(result.ObjectName);
                    if (cls != null && cls.IsInterface)
                    {
                        result.SupportsCodeExtension = false;
                        result.CannotExtendReason = "Interface '" + result.ObjectName + "' cannot be extended with Chain of Command or event handlers.";
                    }
                }
                catch { }
            }

            if (!result.SupportsMetadataExtension && !result.SupportsCodeExtension && string.IsNullOrEmpty(result.CannotExtendReason))
                result.CannotExtendReason = result.ObjectType + " does not support metadata or code extensions.";
        }

        private ModelInfo ResolveTargetModel(string targetModelName, out string requestedModelName)
        {
            if (!string.IsNullOrWhiteSpace(targetModelName))
            {
                requestedModelName = targetModelName.Trim();
                return _core.MetaService?.GetModel(requestedModelName);
            }

            var activeProject = _core.ActiveProject;
            if (activeProject == null || string.IsNullOrWhiteSpace(activeProject.ModelName))
            {
                requestedModelName = null;
                return null;
            }

            requestedModelName = activeProject.ModelName.Trim();
            return _core.MetaService?.GetModel(requestedModelName);
        }

        private bool TryFindPackageDependencyPath(string fromPackage, string toPackage, out IReadOnlyList<string> path)
        {
            path = Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(fromPackage) || string.IsNullOrWhiteSpace(toPackage))
                return false;

            var graph = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var canonicalNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var model in _core.MetaService.GetModels() ?? Enumerable.Empty<ModelInfo>())
            {
                if (model == null || string.IsNullOrWhiteSpace(model.Module)) continue;
                canonicalNames[model.Module] = model.Module;
                if (!graph.TryGetValue(model.Module, out var refs))
                    graph[model.Module] = refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string r in model.ModuleReferences ?? Array.Empty<string>())
                {
                    if (!string.IsNullOrWhiteSpace(r))
                        refs.Add(r);
                }
            }

            string Canon(string pkg) => canonicalNames.TryGetValue(pkg, out string c) ? c : pkg;

            var queue = new Queue<string>();
            var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fromPackage };
            queue.Enqueue(fromPackage);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (!graph.TryGetValue(current, out var neighbors))
                    continue;

                foreach (string next in neighbors)
                {
                    if (!visited.Add(next)) continue;
                    parent[next] = current;
                    if (string.Equals(next, toPackage, StringComparison.OrdinalIgnoreCase))
                    {
                        var chain = new List<string>();
                        for (string step = next; step != null; step = parent.TryGetValue(step, out string p) ? p : null)
                            chain.Add(Canon(step));
                        chain.Reverse();
                        path = chain;
                        return true;
                    }
                    queue.Enqueue(next);
                }
            }

            return false;
        }
    }
}
