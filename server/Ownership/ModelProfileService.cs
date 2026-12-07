using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.Ownership
{
    /// <summary>Builds and caches bounded architectural profiles per custom model.</summary>
    internal sealed class ModelProfileService : IModelProfileService
    {
        private const int MaxSampleCount = 5;
        private const int MaxScannedClassesPerModel = 400;
        private const int MaxAreaCount = 6;
        private const int MaxDescriptionLength = 240;

        private static readonly string[] LayerNames =
        {
            "SYS", "SYP", "GLS", "GLP", "FPK", "FPP", "SLN", "SLP",
            "ISV", "ISP", "VAR", "VAP", "CUS", "CUP", "USR", "USP",
        };

        private static readonly Regex PrefixToken = new Regex(
            @"^([A-Z]{2,5}|[A-Z][a-z]{1,6})(?=[A-Z_])",
            RegexOptions.Compiled);

        private static readonly Regex PluginSignal = new Regex(
            @"\b(?:SysPlugin|ExportMetadata|ExportInterface|SysExtensionIAttribute|SysExtensionSerializer|SysAttribute)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IMetadataCore _core;
        private readonly Func<string> _customFolderProvider;
        private readonly ConcurrentDictionary<string, ModelProfile> _cache =
            new ConcurrentDictionary<string, ModelProfile>(StringComparer.OrdinalIgnoreCase);

        public ModelProfileService(IMetadataCore core, Func<string> customFolderProvider = null)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _customFolderProvider = customFolderProvider ?? (() => MetaModelBridge.CustomFolder);
        }

        public void Invalidate() => _cache.Clear();

        public void Invalidate(string modelName)
        {
            if (!string.IsNullOrWhiteSpace(modelName))
                _cache.TryRemove(modelName.Trim(), out _);
        }

        public ModelProfile GetProfile(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName) || _core.MetaService == null)
                return null;

            string trimmed = modelName.Trim();
            if (!_core.IsCustomModel(trimmed))
                return null;

            return _cache.GetOrAdd(trimmed, BuildProfile);
        }

        public IReadOnlyList<ModelProfile> GetAllCustomProfiles()
        {
            if (_core.MetaService == null)
                return Array.Empty<ModelProfile>();

            var result = new List<ModelProfile>();
            foreach (var m in _core.MetaService.GetModels() ?? Enumerable.Empty<ModelInfo>())
            {
                if (m != null && !string.IsNullOrWhiteSpace(m.Name) && _core.IsCustomModel(m.Name))
                {
                    var profile = GetProfile(m.Name);
                    if (profile != null)
                        result.Add(profile);
                }
            }
            return result.OrderBy(p => p.ModelName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public string FormatTextSummary(ModelProfile profile)
        {
            if (profile == null) return "(model profile unavailable)";

            var sb = new StringBuilder();
            sb.Append(profile.ModelName);
            if (!string.IsNullOrWhiteSpace(profile.DisplayName)
                && !string.Equals(profile.DisplayName, profile.ModelName, StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(" (\"").Append(profile.DisplayName).Append("\")");
            }
            sb.Append(" [package=").Append(profile.PackageName)
              .Append(", layer=").Append(profile.Layer)
              .Append(", customization=").Append(profile.Customization).Append(']');

            if (!string.IsNullOrWhiteSpace(profile.Description))
            {
                string desc = profile.Description.Replace("\r", " ").Replace("\n", " ").Trim();
                if (desc.Length > MaxDescriptionLength)
                    desc = desc.Substring(0, MaxDescriptionLength) + "...";
                sb.Append(" — Description: \"").Append(desc).Append('"');
            }
            else
            {
                sb.Append(" — Description: (none)");
            }

            var r = profile.RoleSummary ?? new ModelRoleSummary();
            var signals = new List<string>();
            if (r.IsExtensionsOnly)
                signals.Add("extensions-only model");
            else
                signals.Add("owned=" + r.OwnedElementCount + " (tables=" + r.OwnedTableCount + ", forms=" + r.OwnedFormCount + ", classes=" + r.OwnedClassCount + ")");

            if (r.MetadataExtensionCount + r.CodeExtensionClassCount + r.EventHandlerClassCount > 0)
                signals.Add("extensions=" + r.MetadataExtensionCount + " metadata, " + r.CodeExtensionClassCount + " CoC, " + r.EventHandlerClassCount + " handler classes");

            if (r.AbstractClassCount > 0)
                signals.Add("abstract=" + r.AbstractClassCount + FormatSampleSuffix(r.AbstractClassSamples));
            if (r.InterfaceCount > 0)
                signals.Add("interfaces=" + r.InterfaceCount + FormatSampleSuffix(r.InterfaceSamples));
            if (r.DelegateClassCount > 0)
                signals.Add("delegates=" + r.DelegateClassCount + FormatSampleSuffix(r.DelegateSamples));
            if (r.PluginBaseClassCount > 0)
                signals.Add("plugin/SysExtension=" + r.PluginBaseClassCount + FormatSampleSuffix(r.PluginBaseClassSamples));
            if (profile.DependentCustomPackages.Count > 0)
                signals.Add("referencedByCustomPackages=[" + string.Join(", ", profile.DependentCustomPackages.Take(MaxSampleCount)) + "]");
            if (profile.InternalsVisibleToPackages.Count > 0)
                signals.Add("internalsVisibleTo=[" + string.Join(", ", profile.InternalsVisibleToPackages.Take(MaxSampleCount)) + "]");
            if (r.DetectedPrefixes.Count > 0)
                signals.Add("prefixes=[" + string.Join(", ", r.DetectedPrefixes) + "]");
            if (r.FunctionalAreas.Count > 0)
                signals.Add("areas=[" + string.Join(", ", r.FunctionalAreas) + "]");

            if (signals.Count > 0)
                sb.Append(" | Signals: ").Append(string.Join("; ", signals));

            return sb.ToString();
        }

        public Dictionary<string, object> FormatJsonSummary(ModelProfile profile)
        {
            if (profile == null) return null;
            var r = profile.RoleSummary ?? new ModelRoleSummary();
            return new Dictionary<string, object>
            {
                ["modelName"] = profile.ModelName,
                ["displayName"] = profile.DisplayName,
                ["packageName"] = profile.PackageName,
                ["layer"] = profile.Layer,
                ["customization"] = profile.Customization,
                ["description"] = profile.Description ?? "",
                ["referencedPackages"] = profile.ReferencedPackages.Take(25).ToList(),
                ["internalsVisibleTo"] = profile.InternalsVisibleToPackages.ToList(),
                ["dependentCustomPackages"] = profile.DependentCustomPackages.ToList(),
                ["roleSummary"] = new Dictionary<string, object>
                {
                    ["totalElements"] = r.TotalElements,
                    ["ownedElements"] = r.OwnedElementCount,
                    ["metadataExtensions"] = r.MetadataExtensionCount,
                    ["isExtensionsOnly"] = r.IsExtensionsOnly,
                    ["ownedClasses"] = r.OwnedClassCount,
                    ["codeExtensionClasses"] = r.CodeExtensionClassCount,
                    ["eventHandlerClasses"] = r.EventHandlerClassCount,
                    ["abstractClasses"] = new Dictionary<string, object> { ["count"] = r.AbstractClassCount, ["samples"] = r.AbstractClassSamples },
                    ["interfaces"] = new Dictionary<string, object> { ["count"] = r.InterfaceCount, ["samples"] = r.InterfaceSamples },
                    ["delegates"] = new Dictionary<string, object> { ["count"] = r.DelegateClassCount, ["samples"] = r.DelegateSamples },
                    ["pluginBaseClasses"] = new Dictionary<string, object> { ["count"] = r.PluginBaseClassCount, ["samples"] = r.PluginBaseClassSamples },
                    ["ownedTables"] = new Dictionary<string, object> { ["count"] = r.OwnedTableCount, ["samples"] = r.OwnedTableSamples },
                    ["tableExtensions"] = r.TableExtensionCount,
                    ["ownedForms"] = new Dictionary<string, object> { ["count"] = r.OwnedFormCount, ["samples"] = r.OwnedFormSamples },
                    ["formExtensions"] = r.FormExtensionCount,
                    ["detectedPrefixes"] = r.DetectedPrefixes,
                    ["functionalAreas"] = r.FunctionalAreas,
                },
            };
        }

        private ModelProfile BuildProfile(string modelName)
        {
            var model = _core.MetaService?.GetModel(modelName);
            if (model == null) return null;

            var allModels = (_core.MetaService.GetModels() ?? Enumerable.Empty<ModelInfo>()).Where(m => m != null).ToList();
            var dependentCustomPackages = allModels
                .Where(m => !string.IsNullOrWhiteSpace(m.Name)
                    && _core.IsCustomModel(m.Name)
                    && !string.Equals(m.Module, model.Module, StringComparison.OrdinalIgnoreCase)
                    && (m.ModuleReferences ?? Array.Empty<string>()).Contains(model.Module, StringComparer.OrdinalIgnoreCase))
                .Select(m => m.Module)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var summary = BuildRoleSummary(model);

            return new ModelProfile
            {
                ModelName = model.Name,
                DisplayName = model.DisplayName ?? model.Name,
                PackageName = model.Module ?? model.Name,
                Layer = model.Layer >= 0 && model.Layer < LayerNames.Length ? LayerNames[model.Layer] : model.Layer.ToString(),
                LayerIndex = model.Layer,
                Customization = model.Customization.ToString(),
                Description = model.Description ?? "",
                ReferencedPackages = (model.ModuleReferences ?? Array.Empty<string>())
                    .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                InternalsVisibleToPackages = (model.InternalsVisibleTo ?? Array.Empty<string>())
                    .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                DependentCustomPackages = dependentCustomPackages,
                RoleSummary = summary,
            };
        }

        private ModelRoleSummary BuildRoleSummary(ModelInfo model)
        {
            var summary = new ModelRoleSummary();
            string modelFolder = ResolveModelFolder(model);
            var elementsByType = CollectModelElementNames(model, modelFolder);

            var prefixCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var areas = new List<string>();
            var areaSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var abstractSamples = new List<string>();
            var interfaceSamples = new List<string>();
            var delegateSamples = new List<string>();
            var pluginSamples = new List<string>();
            var ownedTableSamples = new List<string>();
            var ownedFormSamples = new List<string>();

            foreach (var kv in elementsByType)
            {
                string type = kv.Key;
                var names = kv.Value;
                summary.TotalElements += names.Count;

                bool isMetadataExtension = type.EndsWith("Extension", StringComparison.OrdinalIgnoreCase);
                if (isMetadataExtension)
                {
                    summary.MetadataExtensionCount += names.Count;
                    if (string.Equals(type, "AxTableExtension", StringComparison.OrdinalIgnoreCase))
                        summary.TableExtensionCount += names.Count;
                    else if (string.Equals(type, "AxFormExtension", StringComparison.OrdinalIgnoreCase))
                        summary.FormExtensionCount += names.Count;
                    continue;
                }

                if (string.Equals(type, "AxLabelFile", StringComparison.OrdinalIgnoreCase))
                {
                    int extLabels = names.Count(n => n.IndexOf("_Extension", StringComparison.OrdinalIgnoreCase) > 0);
                    summary.MetadataExtensionCount += extLabels;
                    summary.OwnedElementCount += (names.Count - extLabels);
                    continue;
                }

                if (string.Equals(type, "AxClass", StringComparison.OrdinalIgnoreCase))
                {
                    InspectClasses(names, summary, prefixCounts, abstractSamples, interfaceSamples, delegateSamples, pluginSamples);
                    continue;
                }

                summary.OwnedElementCount += names.Count;
                foreach (string name in names)
                    RecordPrefix(name, prefixCounts);

                if (string.Equals(type, "AxTable", StringComparison.OrdinalIgnoreCase))
                {
                    summary.OwnedTableCount += names.Count;
                    ownedTableSamples.AddRange(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(MaxSampleCount));
                }
                else if (string.Equals(type, "AxForm", StringComparison.OrdinalIgnoreCase))
                {
                    summary.OwnedFormCount += names.Count;
                    ownedFormSamples.AddRange(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(MaxSampleCount));
                }
                else if (string.Equals(type, "AxMenu", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "AxSecurityDuty", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "AxSecurityRole", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "AxConfigurationKey", StringComparison.OrdinalIgnoreCase))
                {
                    InspectFunctionalAreas(type, names, areas, areaSet);
                }
            }

            summary.AbstractClassSamples = abstractSamples;
            summary.InterfaceSamples = interfaceSamples;
            summary.DelegateSamples = delegateSamples;
            summary.PluginBaseClassSamples = pluginSamples;
            summary.OwnedTableSamples = ownedTableSamples.Take(MaxSampleCount).ToList();
            summary.OwnedFormSamples = ownedFormSamples.Take(MaxSampleCount).ToList();
            summary.DetectedPrefixes = prefixCounts
                .Where(kv => kv.Value >= 2 || (prefixCounts.Count == 1 && kv.Value == 1))
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(3)
                .Select(kv => kv.Key)
                .ToList();
            summary.FunctionalAreas = areas;

            return summary;
        }

        private void InspectClasses(
            List<string> classNames,
            ModelRoleSummary summary,
            Dictionary<string, int> prefixCounts,
            List<string> abstractSamples,
            List<string> interfaceSamples,
            List<string> delegateSamples,
            List<string> pluginSamples)
        {
            int inspected = 0;
            foreach (string name in classNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (inspected >= MaxScannedClassesPerModel)
                {
                    summary.OwnedClassCount += (classNames.Count - inspected);
                    summary.OwnedElementCount += (classNames.Count - inspected);
                    break;
                }
                inspected++;

                AxClass cls = null;
                try { cls = _core.MetaService?.GetClass(name); } catch { }
                if (cls == null)
                {
                    summary.OwnedClassCount++;
                    summary.OwnedElementCount++;
                    RecordPrefix(name, prefixCounts);
                    continue;
                }

                string declaration = cls.Declaration ?? "";
                if (XppTarget.ParseExtensionOf(declaration) != null)
                {
                    summary.CodeExtensionClassCount++;
                    continue;
                }

                var methods = cls.Methods?.ToList() ?? new List<AxMethod>();
                bool hasEventHandlers = false;
                string firstDelegate = null;
                foreach (var m in methods)
                {
                    if (m.IsDelegate || (m.Source != null && XppSignature.Parse(m.Source)?.IsDelegate == true))
                    {
                        if (firstDelegate == null) firstDelegate = cls.Name + "." + m.Name;
                    }
                    if (!hasEventHandlers && m.Source != null
                        && (m.Source.IndexOf("Handler", StringComparison.OrdinalIgnoreCase) >= 0
                            || m.Source.IndexOf("SubscribesTo", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        var sig = XppSignature.Parse(m.Source);
                        if (XppTarget.ParseEventHandlers(sig).Any())
                            hasEventHandlers = true;
                    }
                }

                var parsedDecl = XppSignature.ParseClassDeclaration(declaration);
                bool isInterface = cls.IsInterface || parsedDecl?.IsInterface == true;
                bool isAbstract = cls.IsAbstract || parsedDecl?.IsAbstract == true;
                bool isPureHandlerClass = hasEventHandlers && !isInterface && !isAbstract && firstDelegate == null
                    && methods.All(m => m.Source != null && XppTarget.ParseEventHandlers(XppSignature.Parse(m.Source)).Any());

                if (isPureHandlerClass)
                {
                    summary.EventHandlerClassCount++;
                    continue;
                }

                if (hasEventHandlers)
                    summary.EventHandlerClassCount++;

                summary.OwnedClassCount++;
                summary.OwnedElementCount++;
                RecordPrefix(name, prefixCounts);

                if (isInterface)
                {
                    summary.InterfaceCount++;
                    if (interfaceSamples.Count < MaxSampleCount) interfaceSamples.Add(cls.Name);
                }
                else if (isAbstract)
                {
                    summary.AbstractClassCount++;
                    if (abstractSamples.Count < MaxSampleCount) abstractSamples.Add(cls.Name);
                }

                if (firstDelegate != null)
                {
                    summary.DelegateClassCount++;
                    if (delegateSamples.Count < MaxSampleCount) delegateSamples.Add(firstDelegate);
                }

                if (PluginSignal.IsMatch(declaration))
                {
                    summary.PluginBaseClassCount++;
                    if (pluginSamples.Count < MaxSampleCount) pluginSamples.Add(cls.Name);
                }
            }
        }

        private void InspectFunctionalAreas(string objectType, List<string> names, List<string> areas, HashSet<string> areaSet)
        {
            foreach (string name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (areas.Count >= MaxAreaCount) break;
                string rawLabel = null;
                try
                {
                    switch (objectType)
                    {
                        case "AxMenu":
                            rawLabel = _core.MetadataProvider?.Menus?.Read(name)?.Label;
                            break;
                        case "AxSecurityDuty":
                            rawLabel = _core.MetadataProvider?.SecurityDuties?.Read(name)?.Label;
                            break;
                        case "AxSecurityRole":
                            rawLabel = _core.MetadataProvider?.SecurityRoles?.Read(name)?.Label;
                            break;
                        case "AxConfigurationKey":
                            rawLabel = _core.MetadataProvider?.ConfigurationKeys?.Read(name)?.Label;
                            break;
                    }
                }
                catch { }

                string resolved = !string.IsNullOrWhiteSpace(rawLabel) ? _core.ResolveLabel(rawLabel) : null;
                string area = !string.IsNullOrWhiteSpace(resolved) && !resolved.StartsWith("@", StringComparison.Ordinal)
                    ? resolved.Trim()
                    : name;
                if (!string.IsNullOrWhiteSpace(area) && areaSet.Add(area))
                    areas.Add(area);
            }
        }

        private string ResolveModelFolder(ModelInfo model)
        {
            string customRoot = null;
            try { customRoot = _customFolderProvider?.Invoke(); } catch { }
            if (string.IsNullOrWhiteSpace(customRoot) || !Directory.Exists(customRoot))
                return null;

            string direct = Path.Combine(customRoot, model.Module ?? model.Name, model.Name);
            if (Directory.Exists(direct))
                return direct;

            foreach (string pkgDir in Directory.EnumerateDirectories(customRoot))
            {
                string candidate = Path.Combine(pkgDir, model.Name);
                if (Directory.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private Dictionary<string, List<string>> CollectModelElementNames(ModelInfo model, string modelFolder)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(modelFolder) && Directory.Exists(modelFolder))
            {
                foreach (string dir in Directory.EnumerateDirectories(modelFolder, "Ax*"))
                {
                    string typeName = Path.GetFileName(dir);
                    var files = Directory.EnumerateFiles(dir, "*.xml")
                        .Select(Path.GetFileNameWithoutExtension)
                        .Where(n => !string.IsNullOrEmpty(n))
                        .ToList();
                    if (files.Count > 0)
                        result[typeName] = files;
                }
                return result;
            }

            // In-memory / unit-test fallback when custom folder is not backed by disk.
            TryCollectFromServiceList(result, "AxClass", () => _core.MetaService?.GetClassNames(), model.Name);
            TryCollectFromServiceList(result, "AxTable", () => _core.MetaService?.GetTableNames(), model.Name);
            TryCollectFromServiceList(result, "AxForm", () => _core.MetaService?.GetFormNames(), model.Name);
            TryCollectFromServiceList(result, "AxTableExtension", () => _core.MetaService?.GetTableExtensionNames(), model.Name);
            return result;
        }

        private void TryCollectFromServiceList(Dictionary<string, List<string>> result, string objectType, Func<IList<string>> listGetter, string modelName)
        {
            try
            {
                var names = listGetter?.Invoke();
                if (names == null || names.Count == 0 || names.Count > 2000) return;
                var owned = names.Where(n => string.Equals(_core.ObjectModelName(objectType, n), modelName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (owned.Count > 0)
                    result[objectType] = owned;
            }
            catch { }
        }

        private static void RecordPrefix(string elementName, Dictionary<string, int> counts)
        {
            if (string.IsNullOrEmpty(elementName)) return;
            var m = PrefixToken.Match(elementName);
            if (!m.Success) return;
            string p = m.Groups[1].Value;
            if (string.Equals(p, "Sys", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p, "Tmp", StringComparison.OrdinalIgnoreCase))
                return;
            counts[p] = counts.TryGetValue(p, out int n) ? n + 1 : 1;
        }

        private static string FormatSampleSuffix(IReadOnlyList<string> samples) =>
            samples != null && samples.Count > 0 ? " [" + string.Join(", ", samples) + "]" : "";
    }
}
