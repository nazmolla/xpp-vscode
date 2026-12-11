using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.Host;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxLabelFile"/> supporting BOTH:
    /// 1. Base label files (<c>MyModelLabels</c> -&gt; saves <c>&lt;Id&gt;_&lt;lang&gt;</c> per language in <c>properties["Languages"]</c>,
    ///    default <c>en-US</c>, creating empty UTF-8 BOM <c>.label.txt</c> resource files under the custom metadata store).
    /// 2. Label File Extensions (<c>&lt;BaseLabelFileId&gt;_Extension</c> or <c>&lt;BaseLabelFileId&gt;_Extension1</c>,
    ///    validating pre-save that <c>&lt;BaseLabelFileId&gt;</c> exists in <c>provider.LabelFiles</c>).
    /// 3. Full bounded <c>Read</c> and <c>Update</c> support (accepting either <c>&lt;Id&gt;_&lt;lang&gt;</c> or bare <c>&lt;Id&gt;</c>).
    /// </summary>
    public sealed class AxLabelFileHandler : IElementHandler
    {
        private const int MaxReadLabelEntries = 200;

        private static readonly string[] CreateKeys =
        {
            "objectType", "objectName", "modelName", "typedMetadata", "properties",
            "declaration", "methods", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension"
        };

        private static readonly string[] UpdateKeys =
        {
            "objectType", "objectName", "modelName", "typedMetadata", "properties",
            "declaration", "methods", "removeMethodNames", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension"
        };

        private static readonly Regex BaseLabelIdPattern =
            new Regex(@"^[A-Za-z][A-Za-z0-9]*$", RegexOptions.Compiled);

        private static readonly Regex ExtensionLabelIdPattern =
            new Regex(@"^(?<base>[A-Za-z][A-Za-z0-9]*)_Extension(?<suffix>[0-9]*|_[A-Za-z0-9]+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LanguageSuffixPattern =
            new Regex(@"^(?<id>.+)_(?<lang>[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})+|[a-z]{2,3})$", RegexOptions.Compiled);

        private static readonly IReadOnlyDictionary<string, Type> EmptyAliases =
            new ReadOnlyDictionary<string, Type>(new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase));

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly ISchemaValidator _schemaValidator;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IPlatformValidatorRunner _validatorRunner;
        private readonly Func<string> _customMetadataFolderAccessor;
        private readonly Func<LabelStore> _labelStoreFactory;
        private readonly Action<string, string> _onCompanionElementCreated;

        public AxLabelFileHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            Func<string> customMetadataFolderAccessor = null,
            Action<string, string> onCompanionElementCreated = null)
            : this(
                providerAccessor,
                schemaValidator,
                graphMapper,
                validatorRunner,
                customMetadataFolderAccessor,
                null,
                onCompanionElementCreated)
        {
        }

        internal AxLabelFileHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            Func<string> customMetadataFolderAccessor,
            Func<LabelStore> labelStoreFactory,
            Action<string, string> onCompanionElementCreated = null)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _validatorRunner = validatorRunner ?? throw new ArgumentNullException(nameof(validatorRunner));
            _customMetadataFolderAccessor = customMetadataFolderAccessor
                ?? (() => DynamicsConfigurationReader.ReadActiveConfiguration()?.CustomMetadataFolder);
            _labelStoreFactory = labelStoreFactory ?? BuildDefaultLabelStore;
            _onCompanionElementCreated = onCompanionElementCreated;

            SupportedCreateKeys = new ReadOnlyCollection<string>(CreateKeys);
            SupportedUpdateKeys = new ReadOnlyCollection<string>(UpdateKeys);
        }

        public string ObjectType => "AxLabelFile";
        public Type ClrType => typeof(AxLabelFile);
        public string BaseObjectType => null;
        public IReadOnlyCollection<string> SupportedCreateKeys { get; }
        public IReadOnlyCollection<string> SupportedUpdateKeys { get; }
        public IReadOnlyDictionary<string, Type> PropertyAliasTargets => EmptyAliases;
        public IReadOnlyCollection<string> AllowedPropertyModifications => Array.Empty<string>();

        // Label files hold texts, not rules: the conformance check has nothing to read or fix on them.
        public IReadOnlyList<string> NamesInModel(string modelName) => Array.Empty<string>();
        public object ReadStoredCopy(string objectName) => null;
        public StoredElementCheck CheckStored(object element, bool includePlatform) => StoredElementCheck.None;
        public void SaveStored(object element, ModelSaveInfo saveInfo) =>
            throw new NotSupportedException("Label files are saved through the label store.");

        public MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            if (provider == null)
                return Fail("Metadata provider is not available.");
            if (input.SaveInfo == null)
                return Fail("ModelSaveInfo is required to create AxLabelFile '" + input.ObjectName + "'.");

            var schemaResult = ValidateSchema(input, isCreate: true);
            if (!schemaResult.IsValid)
                return Fail(schemaResult.FormatSummary() + " Nothing was saved.");

            ParseLabelFileNameAndLanguages(
                input.ObjectName,
                input.Properties,
                out string labelFileId,
                out List<string> languages,
                out string parseError);
            if (parseError != null)
                return Fail(parseError + " Nothing was saved.");

            // Validate base label file ID vs <BaseLabelFileId>_Extension(N) naming and base existence!
            var extMatch = ExtensionLabelIdPattern.Match(labelFileId);
            bool isLabelExtension = extMatch.Success;
            string baseLabelFileId = null;

            if (isLabelExtension)
            {
                baseLabelFileId = extMatch.Groups["base"].Value;
                if (!LabelFileIdExistsInProvider(provider, baseLabelFileId))
                {
                    return Fail(
                        "Base label file '" + baseLabelFileId + "' was not found in LabelFiles. "
                        + "A label file extension ('" + labelFileId + "') must extend an existing label file ID. Nothing was saved.");
                }
            }
            else if (!BaseLabelIdPattern.IsMatch(labelFileId))
            {
                return Fail(
                    "Label file ID '" + labelFileId + "' must start with a letter and contain only letters and digits "
                    + "(or use '<BaseLabelFileId>_Extension' / '<BaseLabelFileId>_Extension1' to extend an existing label file). Nothing was saved.");
            }

            if (input.TargetModel == null
                || string.IsNullOrWhiteSpace(input.TargetModel.Module)
                || string.IsNullOrWhiteSpace(input.TargetModel.Name))
            {
                return Fail("Target model metadata (Module and Name) is required to create AxLabelFile '" + labelFileId + "'. Nothing was saved.");
            }

            string customFolder = _customMetadataFolderAccessor?.Invoke();
            if (string.IsNullOrWhiteSpace(customFolder) || !Directory.Exists(customFolder))
                return Fail("Custom metadata folder is not configured or does not exist. Nothing was saved.");

            // Validate all requested languages and build candidates in memory BEFORE writing anything to disk.
            var planned = new List<Tuple<AxLabelFile, string>>();
            var alreadyExisted = new List<string>();

            foreach (string lang in languages)
            {
                if (!LabelStore.IsLanguage(lang))
                    return Fail("Invalid language code '" + lang + "'. Use a valid BCP-47 tag such as 'en-US', 'fr-FR', or 'de-AT'. Nothing was saved.");

                string fullElementName = labelFileId + "_" + lang;
                if (provider.LabelFiles.Exists(fullElementName))
                {
                    alreadyExisted.Add(fullElementName);
                    continue;
                }

                string txtFileName = labelFileId + "." + lang + ".label.txt";
                string relativeUri = Path.Combine(
                    input.TargetModel.Module,
                    input.TargetModel.Name,
                    "AxLabelFile",
                    "LabelResources",
                    lang,
                    txtFileName);

                if (!TryResolveSafeLabelPath(customFolder, relativeUri, out string fullTxtPath, out string pathErr))
                    return Fail(pathErr + " Nothing was saved.");

                AxLabelFile candidate = VsTemplateDefaults.CreateLabelFile(labelFileId, lang);
                candidate.RelativeUriInModelStore = relativeUri;

                if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson))
                {
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                    if (serializer.DeserializeObject(input.TypedMetadataJson) is Dictionary<string, object> graphNode)
                        _graphMapper.ApplyGraph(candidate, graphNode);
                }
                if (input.Properties != null && input.Properties.Count > 0)
                    _graphMapper.ApplyScalarProperties(candidate, input.Properties);

                // Preserve canonical per-language identity fields.
                candidate.Name = fullElementName;
                candidate.LabelFileId = labelFileId;
                candidate.Language = lang;
                candidate.LabelContentFileName = txtFileName;
                candidate.RelativeUriInModelStore = relativeUri;

                var validation = _validatorRunner.ValidateCandidate(
                    provider, ObjectType, fullElementName, candidate, existingOrNull: null, targetModel: input.TargetModel);
                if (!validation.IsValid)
                {
                    return Fail("Platform validation failed for '" + fullElementName + "': "
                        + string.Join("; ", validation.NewErrors.Select(d => d.Message)) + " Nothing was saved.");
                }

                planned.Add(Tuple.Create(candidate, fullTxtPath));
            }

            if (planned.Count == 0 && alreadyExisted.Count > 0)
                return Fail("AxLabelFile " + string.Join(", ", alreadyExisted) + " already exist(s). Nothing was saved.");

            // Commit empty .label.txt files (via UTF-8 BOM matching LabelStore) and AxLabelFile metadata.
            var createdNames = new List<string>();
            LabelStore store = _labelStoreFactory?.Invoke();
            foreach (var item in planned)
            {
                AxLabelFile candidate = item.Item1;
                string fullTxtPath = item.Item2;
                Directory.CreateDirectory(Path.GetDirectoryName(fullTxtPath));
                if (!File.Exists(fullTxtPath))
                    File.WriteAllText(fullTxtPath, string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                // Verify LabelStore can read the newly created file cleanly.
                if (store != null && store.IsWritable(fullTxtPath))
                    _ = store.ReadAll(fullTxtPath);

                provider.LabelFiles.Create(candidate, input.SaveInfo);
                _onCompanionElementCreated?.Invoke("AxLabelFile", candidate.Name);
                createdNames.Add(candidate.Name);
            }

            string kindDesc = isLabelExtension
                ? "AxLabelFile extension (extending '" + baseLabelFileId + "')"
                : "AxLabelFile";
            string msg = "Created " + kindDesc + ": " + string.Join(", ", createdNames) + ".";
            if (alreadyExisted.Count > 0)
                msg += " Already existed: " + string.Join(", ", alreadyExisted) + ".";

            return new MetaModelResult
            {
                Success = true,
                Message = msg,
                FilePath = planned.FirstOrDefault()?.Item2
            };
        }

        public MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            if (provider == null)
                return Fail("Metadata provider is not available.");
            if (input.SaveInfo == null)
                return Fail("ModelSaveInfo is required to update AxLabelFile '" + input.ObjectName + "'.");

            var schemaResult = ValidateSchema(input, isCreate: false);
            if (!schemaResult.IsValid)
                return Fail(schemaResult.FormatSummary() + " Nothing was saved.");

            AxLabelFile existing = ResolveExistingLabelFile(provider, input.ObjectName, out string resolvedKey);
            if (existing == null)
                return Fail("AxLabelFile '" + input.ObjectName + "' not found.");

            Dictionary<string, object> graphNode = null;
            if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson))
            {
                try
                {
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                    graphNode = serializer.DeserializeObject(input.TypedMetadataJson) as Dictionary<string, object>;
                }
                catch (Exception ex)
                {
                    return Fail("Invalid typedMetadata JSON: " + ex.Message + " Nothing was saved.");
                }
            }

            string immutableErr = CheckImmutableLabelProperties(existing, resolvedKey, input.Properties, graphNode);
            if (immutableErr != null)
                return Fail(immutableErr + " Nothing was saved.");

            AxLabelFile candidate = ObjectCloner.MakeCopy(existing);

            try
            {
                if (graphNode != null)
                    _graphMapper.ApplyGraph(candidate, graphNode);
                if (input.Properties != null && input.Properties.Count > 0)
                    _graphMapper.ApplyScalarProperties(candidate, input.Properties);

                // Force canonical identity & model-store path fields so they remain strictly immutable.
                candidate.Name = resolvedKey;
                candidate.LabelFileId = existing.LabelFileId;
                candidate.Language = existing.Language;
                candidate.LabelContentFileName = existing.LabelContentFileName;
                candidate.RelativeUriInModelStore = existing.RelativeUriInModelStore;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message + " Nothing was saved.");
            }

            var validation = _validatorRunner.ValidateCandidate(
                provider, ObjectType, resolvedKey, candidate, existingOrNull: existing, targetModel: input.TargetModel);
            if (!validation.IsValid)
            {
                return Fail("Platform validation failed: "
                    + string.Join("; ", validation.NewErrors.Select(d => d.Message)) + " Nothing was saved.");
            }

            provider.LabelFiles.Update(candidate, input.SaveInfo);
            return new MetaModelResult
            {
                Success = true,
                Message = "Updated AxLabelFile '" + resolvedKey + "'."
            };
        }

        public ReadObjectResult Read(string objectName)
        {
            var provider = _providerAccessor();
            if (provider == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "Metadata provider is not available." };

            AxLabelFile element = ResolveExistingLabelFile(provider, objectName, out string resolvedName);
            if (element == null)
            {
                return new ReadObjectResult
                {
                    Success = false,
                    ObjectType = ObjectType,
                    ObjectName = objectName,
                    Message = "AxLabelFile '" + objectName + "' not found."
                };
            }

            var graph = _graphMapper.ExtractGraph(element);
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
            string modelName = provider.LabelFiles.GetModelInfo(resolvedName)?.FirstOrDefault()?.Name;

            string labelFileId = string.IsNullOrWhiteSpace(element.LabelFileId) ? resolvedName : element.LabelFileId;
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LabelFileId"] = labelFileId,
                ["Language"] = element.Language ?? "en-US",
            };
            if (!string.IsNullOrEmpty(element.LabelContentFileName))
                props["LabelContentFileName"] = element.LabelContentFileName;
            if (!string.IsNullOrEmpty(element.RelativeUriInModelStore))
                props["RelativeUriInModelStore"] = element.RelativeUriInModelStore;

            var extMatch = ExtensionLabelIdPattern.Match(labelFileId);
            if (extMatch.Success)
            {
                props["IsLabelExtension"] = "true";
                props["BaseLabelFileId"] = extMatch.Groups["base"].Value;
            }

            string previewText = null;
            string resolvedTxtPath = null;
            LabelStore store = _labelStoreFactory?.Invoke();
            if (store != null && LabelStore.IsLabelFileId(labelFileId))
            {
                var langs = store.FindLanguages(labelFileId);
                if (langs.Count > 0)
                    props["AvailableLanguages"] = string.Join(",", langs.Keys);

                resolvedTxtPath = store.FindLabelFile(labelFileId, element.Language ?? "en-US");
                if (!string.IsNullOrEmpty(resolvedTxtPath) && File.Exists(resolvedTxtPath))
                {
                    var all = store.ReadAll(resolvedTxtPath);
                    props["LabelCount"] = all.Count.ToString();
                    var previewEntries = store.Read(resolvedTxtPath, null, null, MaxReadLabelEntries);
                    var sb = new StringBuilder();
                    foreach (var entry in previewEntries)
                    {
                        sb.Append(entry.Id).Append('=').AppendLine(entry.Text);
                        if (!string.IsNullOrWhiteSpace(entry.Comment))
                            sb.Append(" ;").AppendLine(entry.Comment);
                    }
                    if (all.Count > previewEntries.Count)
                        sb.AppendLine(" ;... (" + (all.Count - previewEntries.Count) + " more label(s); use xpp_read_label to search)");
                    previewText = sb.ToString().TrimEnd();
                }
            }

            return new ReadObjectResult
            {
                Success = true,
                ObjectType = ObjectType,
                ObjectName = resolvedName,
                ModelName = modelName,
                FilePath = resolvedTxtPath,
                Declaration = previewText,
                TypedMetadataJson = serializer.Serialize(graph),
                Properties = props
            };
        }

        internal static void ParseLabelFileNameAndLanguages(
            string rawObjectName,
            IReadOnlyDictionary<string, string> properties,
            out string labelFileId,
            out List<string> languages,
            out string error)
        {
            labelFileId = null;
            languages = new List<string>();
            error = null;

            if (string.IsNullOrWhiteSpace(rawObjectName))
            {
                error = "AxLabelFile objectName is required.";
                return;
            }

            string id = rawObjectName.Trim();
            string explicitLangs = null;
            if (properties != null)
            {
                foreach (var kv in properties)
                {
                    if (string.Equals(kv.Key, "Languages", StringComparison.OrdinalIgnoreCase))
                        explicitLangs = kv.Value;
                    else if (explicitLangs == null && string.Equals(kv.Key, "Language", StringComparison.OrdinalIgnoreCase))
                        explicitLangs = kv.Value;
                }
            }

            // Strip trailing _<lang> (e.g. MyLabels_en-US or SYS_Extension_en-US), while NEVER mistaking _Extension or _Extension1 for a language!
            var langMatch = LanguageSuffixPattern.Match(id);
            if (langMatch.Success)
            {
                string candidateLang = langMatch.Groups["lang"].Value;
                if (!candidateLang.StartsWith("Extension", StringComparison.OrdinalIgnoreCase)
                    && (candidateLang.IndexOf('-') > 0 || string.IsNullOrWhiteSpace(explicitLangs)))
                {
                    id = langMatch.Groups["id"].Value;
                    if (string.IsNullOrWhiteSpace(explicitLangs))
                        explicitLangs = candidateLang;
                }
            }

            var parsedLangs = (string.IsNullOrWhiteSpace(explicitLangs) ? "en-US" : explicitLangs)
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (parsedLangs.Count == 0)
                parsedLangs.Add("en-US");

            labelFileId = id;
            languages = parsedLangs;
        }

        internal static bool LabelFileIdExistsInProvider(IMetadataProvider provider, string baseLabelFileId)
        {
            if (provider?.LabelFiles == null || string.IsNullOrWhiteSpace(baseLabelFileId))
                return false;

            // Fast common check first: <Id>_en-US or <Id>_en-us.
            if (provider.LabelFiles.Exists(baseLabelFileId + "_en-US")
                || provider.LabelFiles.Exists(baseLabelFileId + "_en-us")
                || provider.LabelFiles.Exists(baseLabelFileId))
            {
                return true;
            }

            string prefix = baseLabelFileId + "_";
            var allKeys = provider.LabelFiles.GetPrimaryKeys();
            if (allKeys == null) return false;

            foreach (string key in allKeys)
            {
                if (string.IsNullOrEmpty(key) || !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string rest = key.Substring(prefix.Length);
                // Ensure we match <BaseId>_<lang>, not <BaseId>_Extension_<lang>.
                if (rest.StartsWith("Extension", StringComparison.OrdinalIgnoreCase))
                    continue;
                var lf = provider.LabelFiles.Read(key);
                if (lf != null && string.Equals(lf.LabelFileId, baseLabelFileId, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (LabelStore.IsLanguage(rest))
                    return true;
            }

            return false;
        }

        private static AxLabelFile ResolveExistingLabelFile(IMetadataProvider provider, string objectName, out string resolvedName)
        {
            resolvedName = objectName;
            if (provider?.LabelFiles == null || string.IsNullOrWhiteSpace(objectName))
                return null;

            string trimmed = objectName.Trim();
            var direct = provider.LabelFiles.Read(trimmed);
            if (direct != null)
            {
                resolvedName = trimmed;
                return direct;
            }

            // Fall back to <Id>_en-US or first available <Id>_<lang>.
            string enUs = trimmed + "_en-US";
            var enUsFile = provider.LabelFiles.Read(enUs);
            if (enUsFile != null)
            {
                resolvedName = enUs;
                return enUsFile;
            }

            string prefix = trimmed + "_";
            var keys = provider.LabelFiles.GetPrimaryKeys();
            if (keys != null)
            {
                foreach (string key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string suffix = key.Substring(prefix.Length);
                    if (!LabelStore.IsLanguage(suffix))
                        continue;
                    var found = provider.LabelFiles.Read(key);
                    if (found != null)
                    {
                        resolvedName = key;
                        return found;
                    }
                }
            }

            return null;
        }

        private static string CheckImmutableLabelProperties(
            AxLabelFile existing,
            string resolvedKey,
            IReadOnlyDictionary<string, string> properties,
            Dictionary<string, object> typedMetadata)
        {
            string labelId = string.IsNullOrWhiteSpace(existing.LabelFileId) ? resolvedKey : existing.LabelFileId;

            if (TryReadCaseInsensitive(properties, typedMetadata, "Languages", out string requestedLangs))
            {
                return "AxLabelFile 'Languages' cannot be modified via update on '" + resolvedKey
                    + "'. To add new language(s) for '" + labelId
                    + "', call xpp_create_object with objectType='AxLabelFile', objectName='" + labelId
                    + "', and properties={\"Languages\":\"" + (requestedLangs ?? string.Empty) + "\"}.";
            }

            if (TryReadCaseInsensitive(properties, typedMetadata, "Language", out string reqLang)
                && !string.Equals(reqLang?.Trim(), existing.Language, StringComparison.OrdinalIgnoreCase))
            {
                return "Property 'Language' on AxLabelFile '" + resolvedKey + "' is immutable ('" + existing.Language
                    + "'). To add language '" + reqLang + "' for '" + labelId
                    + "', call xpp_create_object with objectType='AxLabelFile', objectName='" + labelId
                    + "', and properties={\"Languages\":\"" + reqLang + "\"}.";
            }

            if (TryReadCaseInsensitive(properties, typedMetadata, "LabelFileId", out string reqId)
                && !string.Equals(reqId?.Trim(), existing.LabelFileId, StringComparison.OrdinalIgnoreCase))
            {
                return "Property 'LabelFileId' on AxLabelFile '" + resolvedKey + "' is immutable and cannot be changed.";
            }

            if (TryReadCaseInsensitive(properties, typedMetadata, "LabelContentFileName", out string reqFile)
                && !string.Equals(reqFile?.Trim(), existing.LabelContentFileName, StringComparison.OrdinalIgnoreCase))
            {
                return "Property 'LabelContentFileName' on AxLabelFile '" + resolvedKey + "' is immutable and cannot be changed.";
            }

            if (TryReadCaseInsensitive(properties, typedMetadata, "RelativeUriInModelStore", out string reqUri)
                && !string.Equals(reqUri?.Trim(), existing.RelativeUriInModelStore, StringComparison.OrdinalIgnoreCase))
            {
                return "Property 'RelativeUriInModelStore' on AxLabelFile '" + resolvedKey + "' is immutable and cannot be changed.";
            }

            return null;
        }

        private static bool TryReadCaseInsensitive(
            IReadOnlyDictionary<string, string> props,
            Dictionary<string, object> typedMeta,
            string key,
            out string value)
        {
            value = null;
            if (props != null)
            {
                foreach (var kv in props)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        value = kv.Value;
                        return true;
                    }
                }
            }
            if (typedMeta != null)
            {
                foreach (var kv in typedMeta)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        value = kv.Value?.ToString();
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryResolveSafeLabelPath(
            string customMetadataFolder,
            string relativeUri,
            out string fullPath,
            out string error)
        {
            fullPath = null;
            error = null;
            if (ResourceContentPatcher.ContainsTraversalSegment(relativeUri))
            {
                error = "Label file relative path cannot contain '..' segments.";
                return false;
            }
            string rootDir = Path.GetFullPath(customMetadataFolder).TrimEnd(Path.DirectorySeparatorChar);
            string rootFull = rootDir + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(rootDir, relativeUri));
            if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                error = "Resolved label file path escapes custom metadata folder.";
                return false;
            }

            string cursor = rootDir;
            string relativeFromRoot = candidate.Substring(rootFull.Length);
            foreach (string part in relativeFromRoot.Split(Path.DirectorySeparatorChar))
            {
                if (string.IsNullOrEmpty(part)) continue;
                cursor = Path.Combine(cursor, part);
                if ((File.Exists(cursor) || Directory.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "Label file path cannot traverse a symbolic link or reparse point ('" + part + "').";
                    return false;
                }
            }

            fullPath = candidate;
            return true;
        }

        private SchemaValidationResult ValidateSchema(ElementWriteInput input, bool isCreate)
        {
            if (!string.IsNullOrWhiteSpace(input.RawJson))
                return _schemaValidator.ValidateRequest(ObjectType, input.RawJson, isCreate);
            if (input.ParsedRequest != null && input.ParsedRequest.Count > 0)
                return _schemaValidator.ValidateRequestDictionary(ObjectType, input.ParsedRequest, isCreate);
            return SchemaValidationResult.Valid;
        }

        private LabelStore BuildDefaultLabelStore()
        {
            var cfg = DynamicsConfigurationReader.ReadActiveConfiguration() ?? new DynamicsMetadataConfig();
            string customFolder = _customMetadataFolderAccessor?.Invoke();
            if (!string.IsNullOrWhiteSpace(customFolder))
                cfg.CustomMetadataFolder = customFolder;
            return new LabelStore(cfg);
        }

        private static MetaModelResult Fail(string message) =>
            new MetaModelResult { Success = false, Message = message };
    }
}
