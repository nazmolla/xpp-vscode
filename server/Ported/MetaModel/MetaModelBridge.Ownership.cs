using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.Host;
using XppVsCode.Server.Ownership;

namespace XppVsCode.Server.MetaModel
{
    public sealed partial class MetaModelBridge
    {
        internal IModelProfileService ModelProfiles { get; set; }
        internal IOwnershipClassifier OwnershipClassifier { get; set; }
        internal IOwnershipPolicy OwnershipPolicy { get; set; }
        internal ICodeExtensionValidator CodeExtensionValidator { get; set; }
        internal IMetadataSchemaProvider SchemaProvider { get; set; }
        internal IElementTypeRegistry ElementRegistry { get; set; }
        internal IMetadataGraphMapper GraphMapper { get; set; }
        internal IPlatformValidatorRunner ValidatorRunner { get; set; }

        private readonly List<Tuple<string, string>> _pendingCompanions = new List<Tuple<string, string>>();

        internal void RecordCompanionCreated(string objectType, string objectName)
        {
            if (!string.IsNullOrWhiteSpace(objectType) && !string.IsNullOrWhiteSpace(objectName))
                _pendingCompanions.Add(Tuple.Create(objectType, objectName));
        }

        internal void ConfigurePhase2Services(
            IModelProfileService modelProfiles,
            IOwnershipClassifier ownershipClassifier,
            IOwnershipPolicy ownershipPolicy,
            ICodeExtensionValidator codeExtensionValidator,
            IMetadataSchemaProvider schemaProvider,
            IElementTypeRegistry elementRegistry = null,
            IMetadataGraphMapper graphMapper = null,
            IPlatformValidatorRunner validatorRunner = null)
        {
            ModelProfiles = modelProfiles;
            OwnershipClassifier = ownershipClassifier;
            OwnershipPolicy = ownershipPolicy;
            CodeExtensionValidator = codeExtensionValidator;
            SchemaProvider = schemaProvider;
            ElementRegistry = elementRegistry;
            GraphMapper = graphMapper;
            ValidatorRunner = validatorRunner;
        }

        private string EnsurePackageReferenceAdded(string targetModelName, string requiredPackage)
        {
            if (string.IsNullOrWhiteSpace(targetModelName) || string.IsNullOrWhiteSpace(requiredPackage) || MetaService == null)
                return null;

            var model = MetaService.GetModel(targetModelName.Trim());
            if (model == null || string.Equals(model.Module, requiredPackage.Trim(), StringComparison.OrdinalIgnoreCase))
                return null;

            var refs = model.ModuleReferences?.ToList() ?? new List<string>();
            if (refs.Any(r => string.Equals(r, requiredPackage.Trim(), StringComparison.OrdinalIgnoreCase)))
                return null;

            refs.Add(requiredPackage.Trim());
            model.ModuleReferences = refs;
            MetaService.UpdateModel(model);
            _host.Reset();
            InvalidateCaches();
            return "Added package reference '" + requiredPackage.Trim() + "' to model '" + model.Name + "'.";
        }

        private bool BaseElementExists(string baseType, string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseType) || string.IsNullOrWhiteSpace(baseName))
                return false;
            if (string.Equals(baseType, "AxEdt", StringComparison.OrdinalIgnoreCase))
                return MetaService?.GetExtendedDataType(baseName) != null;
            if (string.Equals(baseType, "AxQuery", StringComparison.OrdinalIgnoreCase)
                || string.Equals(baseType, "AxQuerySimple", StringComparison.OrdinalIgnoreCase))
                return MetaService?.GetQuery(baseName) != null;
            return ObjectExists(baseType, baseName);
        }

        private string EvaluateNewExtensionOwnership(CreateObjectRequest req, string baseType, string baseName, string targetModel)
        {
            if (req.ExtensionOwnershipValidated || OwnershipPolicy == null)
                return null;

            var decision = OwnershipDecisionInput.Parse(req.OwnershipChoice, req.OwnershipReason, req.ConfirmSameModelExtension);
            var eval = OwnershipPolicy.EvaluateExtensionAttempt(baseType, baseName, req.ObjectType, targetModel, decision);
            if (!eval.Allowed)
            {
                string msg = eval.Message ?? "Ownership policy refused creating this extension.";
                return msg.IndexOf("Nothing was saved", StringComparison.OrdinalIgnoreCase) >= 0
                    ? msg
                    : msg + " Nothing was saved.";
            }

            string effectiveModel = eval.EffectiveTargetModelName ?? targetModel;
            if (eval.NeedsPackageReference && eval.EffectiveChoice == OwnershipChoice.Extend)
            {
                string refNote = EnsurePackageReferenceAdded(effectiveModel, eval.Classification?.OwnerPackageName);
                if (!string.IsNullOrEmpty(refNote))
                    req.OwnershipReportNotes.Add(refNote);
            }

            if (eval.Classification != null
                && (eval.Classification.Case == OwnershipCase.SamePackageOtherCustomModel
                    || eval.Classification.Case == OwnershipCase.ReferencedCustomPackage
                    || eval.Classification.Case == OwnershipCase.UnreferencedCustomPackage))
            {
                req.OwnershipReportNotes.Add("Target model: " + effectiveModel
                    + (!string.IsNullOrWhiteSpace(req.OwnershipReason) ? " (" + req.OwnershipReason.Trim() + ")." : "."));
            }

            if (!string.IsNullOrEmpty(eval.FriendPackageNote))
                req.OwnershipReportNotes.Add(eval.FriendPackageNote);

            req.ExtensionOwnershipValidated = true;
            return null;
        }

        private static readonly System.Text.RegularExpressions.Regex LabelExtensionIdPattern =
            new System.Text.RegularExpressions.Regex(
                @"^(?<base>[A-Za-z][A-Za-z0-9]*)_Extension(?<suffix>[0-9]*|_[A-Za-z0-9]+)?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        internal static string ResolveBareLabelFileName(string rawName, IEnumerable<string> allLabelFileNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return rawName;
            string trimmed = rawName.Trim();
            if (allLabelFileNames == null)
                return trimmed;

            var names = allLabelFileNames as ICollection<string> ?? allLabelFileNames.ToList();
            string exact = names.FirstOrDefault(n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(exact))
                return exact;

            var matches = names
                .Where(n => !string.IsNullOrEmpty(n)
                    && n.StartsWith(trimmed + "_", StringComparison.OrdinalIgnoreCase)
                    && LabelStore.IsLanguage(n.Substring(trimmed.Length + 1)))
                .ToList();

            string enUs = matches.FirstOrDefault(n => string.Equals(n, trimmed + "_en-US", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(enUs))
                return enUs;

            return matches.Count > 0
                ? matches.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).First()
                : trimmed;
        }

        internal string CanonicalizeObjectName(string objectType, string objectName)
        {
            if (!string.Equals(objectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(objectName))
            {
                return objectName;
            }

            string trimmed = objectName.Trim();
            if (ObjectExists("AxLabelFile", trimmed))
                return trimmed;

            return ResolveBareLabelFileName(trimmed, MetaService?.GetLabelFileNames() ?? NamesForType("AxLabelFile"));
        }

        private string ValidateExtensionOwnershipPreCreate(CreateObjectRequest req)
        {
            if (req == null || OwnershipPolicy == null || string.IsNullOrWhiteSpace(req.ObjectType) || string.IsNullOrWhiteSpace(req.ObjectName))
                return null;

            if (string.Equals(req.ObjectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase))
            {
                string rawId = req.ObjectName.Trim();
                int lastUnderscore = rawId.LastIndexOf('_');
                if (lastUnderscore > 0 && LabelStore.IsLanguage(rawId.Substring(lastUnderscore + 1)))
                    rawId = rawId.Substring(0, lastUnderscore);

                var extMatch = LabelExtensionIdPattern.Match(rawId);
                if (extMatch.Success)
                {
                    string baseLabelId = extMatch.Groups["base"].Value;
                    var allLabelNames = MetaService?.GetLabelFileNames() ?? Array.Empty<string>();
                    var baseCandidates = allLabelNames
                        .Where(n => !string.IsNullOrEmpty(n)
                            && n.StartsWith(baseLabelId + "_", StringComparison.OrdinalIgnoreCase)
                            && LabelStore.IsLanguage(n.Substring(baseLabelId.Length + 1)))
                        .ToList();
                    string baseLabelObj = baseCandidates.FirstOrDefault(n => string.Equals(n, baseLabelId + "_en-US", StringComparison.OrdinalIgnoreCase))
                        ?? baseCandidates.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    if (!string.IsNullOrEmpty(baseLabelObj))
                    {
                        string targetModel = ResolveTargetModelName(req.ModelName);
                        if (IsCustomModel(targetModel))
                            return EvaluateNewExtensionOwnership(req, "AxLabelFile", baseLabelObj, targetModel);
                    }
                }
                return null;
            }

            string baseType = BaseTypeOfExtension(req.ObjectType);
            if (baseType == null)
                return null;

            int dot = req.ObjectName.IndexOf('.');
            if (dot <= 0 || dot == req.ObjectName.Length - 1)
            {
                return ElementType(req.ObjectType) != null
                    ? null
                    : req.ObjectType + " name must be '<Base" + baseType.Substring(2) + ">.<Suffix>' (e.g. CustTable.MyModelExtension).";
            }

            string baseName = req.ObjectName.Substring(0, dot);
            if (!BaseElementExists(baseType, baseName))
            {
                return ElementType(req.ObjectType) != null
                    ? null
                    : baseType + " '" + baseName + "' not found. The part before '.' must be the name of the object being extended.";
            }

            if (ObjectExists(req.ObjectType, req.ObjectName))
                return null;

            string resolvedTargetModel = ResolveTargetModelName(req.ModelName);
            if (!IsCustomModel(resolvedTargetModel))
            {
                return ElementType(req.ObjectType) != null
                    ? null
                    : "Extensions must be created in a custom model; '" + (resolvedTargetModel ?? "<unresolved>") + "' is not one. Pass modelName of your own model.";
            }

            return EvaluateNewExtensionOwnership(req, baseType, baseName, resolvedTargetModel);
        }

        private string ValidateAxClassCodeExtensionPreCreate(CreateObjectRequest req)
        {
            if (req == null || CodeExtensionValidator == null || !string.Equals(req.ObjectType, "AxClass", StringComparison.OrdinalIgnoreCase))
                return null;

            var candidate = new AxClass
            {
                Name = req.ObjectName,
                Declaration = "class " + req.ObjectName + "\n{\n}",
            };

            if (!string.IsNullOrEmpty(req.Declaration))
                candidate.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            UpdateMethods(candidate.Methods, req.Methods, null, req.FormatCode);

            if (!string.IsNullOrWhiteSpace(req.TypedMetadataJson))
            {
                try { ApplyTypedMetadata(candidate, req.ToUpdateRequest()); }
                catch { return null; }
            }

            string targetModel = ResolveTargetModelName(req.ModelName);
            var decision = OwnershipDecisionInput.Parse(req.OwnershipChoice, req.OwnershipReason, req.ConfirmSameModelExtension);
            var check = CodeExtensionValidator.Validate(candidate, targetModel, decision);
            if (!check.IsCodeExtensionClass)
                return null;

            if (!check.IsValid)
            {
                string summary = check.FormatErrorSummary();
                if (string.IsNullOrWhiteSpace(summary))
                    summary = check.OwnershipEvaluation?.Message ?? "Code extension validation failed.";
                return summary.IndexOf("Nothing was saved", StringComparison.OrdinalIgnoreCase) >= 0
                    ? summary
                    : summary + " Nothing was saved.";
            }

            var eval = check.OwnershipEvaluation;
            string effectiveModel = eval?.EffectiveTargetModelName ?? targetModel;
            if (eval != null && eval.Allowed && eval.NeedsPackageReference)
            {
                var packagesToAdd = check.RequiredPackageReferences.Count > 0
                    ? check.RequiredPackageReferences
                    : (!string.IsNullOrEmpty(eval.Classification?.OwnerPackageName)
                        ? new List<string> { eval.Classification.OwnerPackageName }
                        : new List<string>());
                foreach (string pkg in packagesToAdd)
                {
                    string refNote = EnsurePackageReferenceAdded(effectiveModel, pkg);
                    if (!string.IsNullOrEmpty(refNote))
                        req.OwnershipReportNotes.Add(refNote);
                }
            }

            if (eval?.Classification != null
                && (eval.Classification.Case == OwnershipCase.SamePackageOtherCustomModel
                    || eval.Classification.Case == OwnershipCase.ReferencedCustomPackage
                    || eval.Classification.Case == OwnershipCase.UnreferencedCustomPackage))
            {
                req.OwnershipReportNotes.Add("Target model: " + effectiveModel
                    + (!string.IsNullOrWhiteSpace(req.OwnershipReason) ? " (" + req.OwnershipReason.Trim() + ")." : "."));
            }

            if (!string.IsNullOrEmpty(eval?.FriendPackageNote))
                req.OwnershipReportNotes.Add(eval.FriendPackageNote);

            return null;
        }

        private string ValidateAxClassCodeExtensionPreUpdate(AxClass existingClass, AxClass candidate, UpdateObjectRequest req, string classOwnerModel, List<string> notes)
        {
            if (CodeExtensionValidator == null || candidate == null)
                return null;

            var decision = OwnershipDecisionInput.Parse(req.OwnershipChoice, req.OwnershipReason, req.ConfirmSameModelExtension);

            // If this class was already a cross-custom-model [ExtensionOf] class on the exact same target,
            // allow method updates without re-prompting for ownershipChoice while still enforcing same-model and wrappability rules.
            if (decision.Choice == OwnershipChoice.None && existingClass != null)
            {
                var priorTarget = XppTarget.ParseExtensionOf(existingClass.Declaration ?? "");
                var nextTarget = XppTarget.ParseExtensionOf(candidate.Declaration ?? "");
                if (priorTarget != null && nextTarget != null
                    && string.Equals(priorTarget.ObjectType, nextTarget.ObjectType, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(priorTarget.Element, nextTarget.Element, StringComparison.OrdinalIgnoreCase))
                {
                    string targetOwner = GetObjectModelName(nextTarget.ObjectType, nextTarget.Element);
                    if (string.IsNullOrEmpty(targetOwner)
                        && string.Equals(nextTarget.Kind, "tableStr", StringComparison.OrdinalIgnoreCase))
                    {
                        targetOwner = GetObjectModelName("AxDataEntityView", nextTarget.Element)
                            ?? GetObjectModelName("AxView", nextTarget.Element)
                            ?? GetObjectModelName("AxMap", nextTarget.Element);
                    }
                    if (!string.IsNullOrEmpty(targetOwner)
                        && !string.Equals(targetOwner, classOwnerModel, StringComparison.OrdinalIgnoreCase)
                        && IsCustomModel(targetOwner))
                    {
                        decision.Choice = OwnershipChoice.Extend;
                        if (string.IsNullOrWhiteSpace(decision.Reason))
                            decision.Reason = "Existing cross-model extension class";
                    }
                }
            }

            var check = CodeExtensionValidator.Validate(candidate, classOwnerModel, decision);
            if (!check.IsCodeExtensionClass)
                return null;

            if (!check.IsValid)
            {
                string summary = check.FormatErrorSummary();
                if (string.IsNullOrWhiteSpace(summary))
                    summary = check.OwnershipEvaluation?.Message ?? "Code extension validation failed.";
                return summary.IndexOf("Nothing was saved", StringComparison.OrdinalIgnoreCase) >= 0
                    ? summary
                    : summary + " Nothing was saved.";
            }

            var eval = check.OwnershipEvaluation;
            if (eval != null && eval.Allowed && eval.NeedsPackageReference)
            {
                var packagesToAdd = check.RequiredPackageReferences.Count > 0
                    ? check.RequiredPackageReferences
                    : (!string.IsNullOrEmpty(eval.Classification?.OwnerPackageName)
                        ? new List<string> { eval.Classification.OwnerPackageName }
                        : new List<string>());
                foreach (string pkg in packagesToAdd)
                {
                    string refNote = EnsurePackageReferenceAdded(classOwnerModel, pkg);
                    if (!string.IsNullOrEmpty(refNote))
                        notes?.Add(refNote);
                }
            }

            if (!string.IsNullOrEmpty(eval?.FriendPackageNote))
                notes?.Add(eval.FriendPackageNote);

            return null;
        }

        private List<XppProject> FindWorkspaceProjectsForModel(string objectModel)
        {
            var matches = new List<XppProject>();
            if (string.IsNullOrWhiteSpace(objectModel) || _workspaceFolders == null || _workspaceFolders.Length == 0)
                return matches;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in _workspaceFolders.Where(w => !string.IsNullOrWhiteSpace(w) && Directory.Exists(w)))
            {
                string rootFull;
                try { rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
                catch { continue; }
                if (IsReparsePoint(rootFull)) continue;
                string rootPrefix = rootFull + Path.DirectorySeparatorChar;

                foreach (string file in FindProjectFiles(rootFull, 4, rootPrefix))
                {
                    string full;
                    try { full = Path.GetFullPath(file); }
                    catch { continue; }
                    if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (HasReparsePointAlongPath(rootFull, full)) continue;
                    if (!seen.Add(full)) continue;

                    try
                    {
                        var proj = new XppProject(full, MetaService);
                        string projModel = proj.GetProjectsModelInfo()?.Name ?? proj.ModelName;
                        if (string.Equals(projModel, objectModel, StringComparison.OrdinalIgnoreCase))
                            matches.Add(proj);
                    }
                    catch { }
                }
            }

            return matches
                .OrderBy(p => p.Caption, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private bool TryRouteObjectToProject(string objectType, string objectName, string objectModel, bool isCreate, out string message)
        {
            var activeProject = GetActiveProjectNode();
            if (activeProject != null)
            {
                string activeModel = activeProject.GetProjectsModelInfo()?.Name ?? activeProject.ModelName;
                if (string.IsNullOrEmpty(objectModel)
                    || string.Equals(activeModel, objectModel, StringComparison.OrdinalIgnoreCase))
                {
                    bool added = activeProject.AddItem(objectType, objectName);
                    InvalidateCaches();
                    message = isCreate
                        ? (added ? "Added to project " + activeProject.Caption + "." : "Already in project " + activeProject.Caption + ".")
                        : (added
                            ? "Added " + objectType + " '" + objectName + "' to project " + activeProject.Caption + "."
                            : objectType + " '" + objectName + "' is already in project " + activeProject.Caption + ".");
                    return true;
                }
            }

            var matches = FindWorkspaceProjectsForModel(objectModel);
            if (matches.Count == 1)
            {
                var targetProject = matches[0];
                bool added = targetProject.AddItem(objectType, objectName);
                InvalidateCaches();
                message = isCreate
                    ? (added
                        ? "Added to project " + targetProject.Caption + " (model '" + objectModel + "')."
                        : "Already in project " + targetProject.Caption + " (model '" + objectModel + "').")
                    : (added
                        ? "Added " + objectType + " '" + objectName + "' to project " + targetProject.Caption + " (model '" + objectModel + "')."
                        : objectType + " '" + objectName + "' is already in project " + targetProject.Caption + " (model '" + objectModel + "').");
                return true;
            }

            if (matches.Count > 1)
            {
                string names = string.Join(", ", matches.Select(p => p.Caption + " (" + p.FullName + ")"));
                message = isCreate
                    ? "Element was saved in model '" + objectModel + "', and multiple .rnrproj files in the workspace target '" + objectModel + "': "
                      + names + ". Ask which project to select with xpp_select_project, then call xpp_add_to_project."
                    : "Multiple .rnrproj files in the workspace target model '" + objectModel + "': "
                      + names + ". Ask which project to select with xpp_select_project first.";
                return false;
            }

            string activeNote = activeProject != null
                ? " (active project " + activeProject.Caption + " targets model '" + (activeProject.GetProjectsModelInfo()?.Name ?? activeProject.ModelName) + "')"
                : "";
            message = isCreate
                ? "Saved in model '" + objectModel + "'. No .rnrproj in the workspace targets model '" + objectModel + "'" + activeNote + "."
                : objectType + " '" + objectName + "' belongs to model '" + objectModel + "', and no .rnrproj in the workspace targets '" + objectModel + "'" + activeNote + ".";
            return false;
        }

        private static string SerializeSchemaDocumentForClient(TypeSchemaDocument doc)
        {
            var rootJson = doc.ToJsonObject();
            StripNonInputProperties(rootJson, doc.Root);
            if (rootJson.TryGetValue("$defs", out object defsObj) && defsObj is Dictionary<string, object> defsDict)
            {
                foreach (var kv in doc.Defs)
                {
                    if (defsDict.TryGetValue(kv.Key, out object defEntry) && defEntry is Dictionary<string, object> defJson)
                        StripNonInputProperties(defJson, kv.Value);
                }
            }

            var serializer = new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue,
                RecursionLimit = 256,
            };
            return serializer.Serialize(rootJson);
        }

        private static void StripNonInputProperties(Dictionary<string, object> typeJson, TypeDefinitionSchema schema)
        {
            if (typeJson == null || schema == null) return;
            if (!typeJson.TryGetValue("properties", out object propsObj) || !(propsObj is Dictionary<string, object> propsDict))
                return;

            foreach (var kv in schema.Properties)
            {
                if (!kv.Value.AcceptsJsonInput)
                    propsDict.Remove(kv.Key);
            }
        }
    }
}
