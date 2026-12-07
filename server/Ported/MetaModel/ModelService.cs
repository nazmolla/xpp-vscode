using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Service;
using XppVsCode.Server.Host;
using XppVsCode.Server.Ownership;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    // Model management (Dynamics 365 > Model Management): create a model, read and update its parameters.
    internal sealed class ModelService : IModelService
    {
        private readonly IMetadataCore _core;
        private readonly IModelProfileService _profileService;

        public ModelService(IMetadataCore core, IModelProfileService profileService = null)
        {
            _core = core;
            _profileService = profileService;
        }

        private IMetaModelService MetaService => _core.MetaService;
        private bool IsCustomModel(string modelName) => _core.IsCustomModel(modelName);

        private static readonly string[] LayerNames = { "SYS", "SYP", "GLS", "GLP", "FPK", "FPP", "SLN", "SLP", "ISV", "ISP", "VAR", "VAP", "CUS", "CUP", "USR", "USP" };

        public ModelInfoResult GetModelInfo(string modelName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MetaService == null)
                return new ModelInfoResult { Message = "MetaModel service not available." };

            try
            {
                var modelInfo = MetaService.GetModel(modelName);

                if (modelInfo == null)
                    return new ModelInfoResult { Message = "Model '" + modelName + "' not found." };

                bool isCustom = IsCustomModel(modelInfo.Name);
                var result = new ModelInfoResult
                {
                    Success = true,
                    Name = modelInfo.Name,
                    DisplayName = modelInfo.DisplayName,
                    Publisher = modelInfo.Publisher,
                    Version = modelInfo.VersionMajor + "." + modelInfo.VersionMinor + "." + modelInfo.VersionBuild + "." + modelInfo.VersionRevision,
                    ModelId = DescriptorModelId(modelInfo) ?? modelInfo.Id,
                    Layer = modelInfo.Layer >= 0 && modelInfo.Layer < LayerNames.Length
                        ? LayerNames[modelInfo.Layer] + " (" + modelInfo.Layer + ")"
                        : modelInfo.Layer.ToString(),
                    Package = modelInfo.Module,
                    Description = modelInfo.Description,
                    Customization = modelInfo.Customization.ToString(),
                    IsCustom = isCustom,
                    Dependencies = modelInfo.ModuleReferences?.ToList() ?? new List<string>(),
                    InternalsVisibleTo = modelInfo.InternalsVisibleTo?.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>(),
                };

                if (isCustom && _profileService != null)
                {
                    var profile = _profileService.GetProfile(modelInfo.Name);
                    if (profile != null)
                    {
                        result.DependentCustomPackages = profile.DependentCustomPackages?.ToList() ?? new List<string>();
                        result.ProfileSummary = _profileService.FormatTextSummary(profile);
                        var jsonSummary = _profileService.FormatJsonSummary(profile);
                        if (jsonSummary != null)
                            result.ProfileJson = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(jsonSummary);
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                return new ModelInfoResult { Message = "Model info failed: " + Cause(ex) };
            }
        }

        public List<ModelSummary> ListModels()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var models = new List<ModelSummary>();
            if (MetaService == null) return models;

            try
            {
                foreach (var info in MetaService.GetModels())
                {
                    models.Add(new ModelSummary
                    {
                        Name = info.Name,
                        DisplayName = info.DisplayName,
                        IsCustom = IsCustomModel(info.Name)
                    });
                }
            }
            catch (Exception ex) { LogIgnored("Listing models", ex); }

            return models;
        }

        public string GetModelJson(string name)
        {
            var json = new JavaScriptSerializer();
            var model = string.IsNullOrWhiteSpace(name) ? null : MetaService.GetModel(name.Trim());
            if (model == null)
                return json.Serialize(Failure("Model '" + name + "' not found."));
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["name"] = model.Name,
                ["displayName"] = model.DisplayName,
                ["description"] = model.Description,
                ["publisher"] = model.Publisher,
                ["package"] = model.Module,
                ["layer"] = model.Layer >= 0 && model.Layer < LayerNames.Length ? LayerNames[model.Layer] : model.Layer.ToString(),
                ["version"] = model.VersionMajor + "." + model.VersionMinor + "." + model.VersionBuild + "." + model.VersionRevision,
                ["references"] = model.ModuleReferences?.ToList() ?? new List<string>(),
                ["internalsVisibleTo"] = model.InternalsVisibleTo?.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>(),
                ["isCustom"] = IsCustomModel(model.Name),
            });
        }

        /// <summary>Creates a model in its own new package (the recommended setup) in the custom metadata folder.</summary>
        public string CreateModelJson(string name, string displayName, string publisher, string layer, string description, string[] references, string[] internalsVisibleTo = null)
        {
            var json = new JavaScriptSerializer();
            if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_]*$"))
                return json.Serialize(Failure("'" + name + "' is not a valid model name."));
            if (MetaService.GetModel(name) != null)
                return json.Serialize(Failure("A model named '" + name + "' already exists."));
            int layerIndex = Array.FindIndex(LayerNames, l => l.Equals(layer ?? "USR", StringComparison.OrdinalIgnoreCase));
            if (layerIndex < 0)
                return json.Serialize(Failure("Unknown layer '" + layer + "'. Use one of " + string.Join(", ", LayerNames) + "."));

            var allModels = MetaService.GetModels().ToList();
            var known = new HashSet<string>(allModels.Select(m => m.Module), StringComparer.OrdinalIgnoreCase);
            var missing = (references ?? new string[0]).Where(r => !known.Contains(r)).ToList();
            if (missing.Count > 0)
                return json.Serialize(Failure("Unknown package(s): " + string.Join(", ", missing) + "."));

            if (!TryNormalizeInternalsVisibleTo(internalsVisibleTo, allModels, name, out var normalizedFriends, out string friendError))
                return json.Serialize(Failure(friendError));

            var info = new ModelInfo
            {
                Name = name,
                Module = name,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? name : displayName,
                Publisher = publisher ?? "",
                Description = description ?? "",
                Layer = layerIndex,
                VersionMajor = 1,
                Customization = Microsoft.Dynamics.AX.Metadata.Core.MetaModel.ModelCustomizationLevel.Allow,
                ModuleReferences = new List<string>(references ?? new string[0]),
                ModelReferences = new List<string>(),
                InternalsVisibleTo = normalizedFriends,
            };
            foreach (var list in new[] { "AppliedUpdates" })
            {
                var prop = typeof(ModelInfo).GetProperty(list);
                if (prop != null && prop.GetValue(info) == null && prop.CanWrite)
                    prop.SetValue(info, Activator.CreateInstance(typeof(List<>).MakeGenericType(prop.PropertyType.GetGenericArguments())));
            }
            MetaService.CreateModel(info);
            _core.ResetHost();
            _core.InvalidateCaches();
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["message"] = "Created model " + name + " in package " + name + "." });
        }

        /// <summary>Updates a custom model's display name, description, publisher, package references and friend packages.</summary>
        public string UpdateModelJson(string name, string displayName, string publisher, string description, string[] references, string[] internalsVisibleTo = null)
        {
            var json = new JavaScriptSerializer();
            var model = string.IsNullOrWhiteSpace(name) ? null : MetaService.GetModel(name.Trim());
            if (model == null)
                return json.Serialize(Failure("Model '" + name + "' not found."));
            if (!IsCustomModel(model.Name))
                return json.Serialize(Failure("Only your own models can be changed."));

            var allModels = (references != null || internalsVisibleTo != null)
                ? MetaService.GetModels().ToList()
                : null;

            if (references != null)
            {
                var known = new HashSet<string>(allModels.Select(m => m.Module), StringComparer.OrdinalIgnoreCase);
                var missing = references.Where(r => !known.Contains(r)).ToList();
                if (missing.Count > 0)
                    return json.Serialize(Failure("Unknown package(s): " + string.Join(", ", missing) + "."));
            }

            List<string> normalizedFriends = null;
            if (internalsVisibleTo != null && !TryNormalizeInternalsVisibleTo(internalsVisibleTo, allModels, model.Module, out normalizedFriends, out string friendError))
                return json.Serialize(Failure(friendError));

            if (displayName != null) model.DisplayName = displayName;
            if (publisher != null) model.Publisher = publisher;
            if (description != null) model.Description = description;
            if (references != null) model.ModuleReferences = new List<string>(references);
            if (internalsVisibleTo != null) model.InternalsVisibleTo = normalizedFriends;

            MetaService.UpdateModel(model);
            _core.ResetHost();
            _core.InvalidateCaches();
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["message"] = "Updated model " + model.Name + "." });
        }

        private static bool TryNormalizeInternalsVisibleTo(string[] internalsVisibleTo, List<ModelInfo> allModels, string selfPackage,
            out List<string> normalized, out string error)
        {
            normalized = new List<string>();
            error = null;
            if (internalsVisibleTo == null) return true;

            var packagesByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var modelsByKey = new Dictionary<string, ModelInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in allModels)
            {
                if (!string.IsNullOrWhiteSpace(m.Module) && !packagesByKey.ContainsKey(m.Module))
                    packagesByKey[m.Module] = m.Module;
                if (!string.IsNullOrWhiteSpace(m.Name) && !modelsByKey.ContainsKey(m.Name))
                    modelsByKey[m.Name] = m;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in internalsVisibleTo)
            {
                string entry = raw?.Trim();
                if (string.IsNullOrEmpty(entry)) continue;

                if (!string.IsNullOrEmpty(selfPackage) && string.Equals(entry, selfPackage, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Package '" + selfPackage + "' cannot list itself in internalsVisibleTo.";
                    return false;
                }

                if (packagesByKey.TryGetValue(entry, out string canonicalPackage))
                {
                    if (seen.Add(canonicalPackage))
                        normalized.Add(canonicalPackage);
                    continue;
                }

                if (modelsByKey.TryGetValue(entry, out var modelWithDifferentPkg) && !string.IsNullOrWhiteSpace(modelWithDifferentPkg.Module))
                {
                    error = "'" + entry + "' is a model name whose package is '" + modelWithDifferentPkg.Module
                        + "'. InternalsVisibleTo entries must be package names — use '" + modelWithDifferentPkg.Module
                        + "' instead (the X++ compiler silently ignores model names).";
                    return false;
                }

                error = "Unknown package '" + entry + "' in internalsVisibleTo. Every entry must match an existing package.";
                return false;
            }

            normalized.Sort(StringComparer.Ordinal);
            return true;
        }

        /// <summary>All packages, for the reference picker.</summary>
        public string ListPackagesJson()
        {
            var json = new JavaScriptSerializer();
            var packages = MetaService.GetModels()
                .GroupBy(m => m.Module, StringComparer.OrdinalIgnoreCase)
                .Select(g => new Dictionary<string, object>
                {
                    ["name"] = g.Key,
                    ["models"] = g.Select(m => m.DisplayName ?? m.Name).ToList(),
                    ["isCustom"] = g.Any(m => IsCustomModel(m.Name)),
                })
                .OrderBy(p => (string)p["name"], StringComparer.OrdinalIgnoreCase)
                .ToList();
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["packages"] = packages });
        }
    }
}
