using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    public sealed class ResourceContentPayload
    {
        public string Content { get; set; }
        public string SourceFilePath { get; set; }
        public bool HasPayload => Content != null || !string.IsNullOrWhiteSpace(SourceFilePath);
    }

    /// <summary>
    /// Incremental patcher registering optional <c>content</c> and <c>sourceFilePath</c> keys for <see cref="AxResource"/>
    /// so companion resource files can be validated pre-save and written atomically alongside metadata.
    /// </summary>
    public sealed class ResourceContentPatcher : IncrementalPatcherBase<AxResource, ResourceContentPayload>
    {
        private static readonly string[] Keys = { "content", "sourceFilePath" };
        private readonly Func<string> _customMetadataFolderAccessor;
        private readonly Func<IReadOnlyList<string>> _allowedSourceRootsAccessor;

        public ResourceContentPatcher() : this(null, null)
        {
        }

        public ResourceContentPatcher(
            Func<string> customMetadataFolderAccessor,
            Func<IReadOnlyList<string>> allowedSourceRootsAccessor = null)
            : base(Keys, Keys)
        {
            _customMetadataFolderAccessor = customMetadataFolderAccessor;
            _allowedSourceRootsAccessor = allowedSourceRootsAccessor;
        }

        public override PatchPlan<ResourceContentPayload> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxResource current,
            bool isCreate)
        {
            var payload = new ResourceContentPayload();
            var errors = new List<ValidationIssue>();

            if (rawRequest != null)
            {
                foreach (var kv in rawRequest)
                {
                    if (string.Equals(kv.Key, "content", StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    {
                        if (!(kv.Value is string c))
                            errors.Add(new ValidationIssue("content", "'content' must be a string (UTF-8 text or base64 for binary resources).", "string"));
                        else
                            payload.Content = c;
                    }
                    else if (string.Equals(kv.Key, "sourceFilePath", StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    {
                        if (!(kv.Value is string p) || string.IsNullOrWhiteSpace(p))
                            errors.Add(new ValidationIssue("sourceFilePath", "'sourceFilePath' must be a non-empty file path.", "string"));
                        else
                            payload.SourceFilePath = p.Trim();
                    }
                }
            }

            if (payload.Content != null && !string.IsNullOrWhiteSpace(payload.SourceFilePath))
            {
                errors.Add(new ValidationIssue(
                    "content",
                    "Pass either 'content' or 'sourceFilePath' on AxResource, not both."));
            }

            if (!string.IsNullOrWhiteSpace(payload.SourceFilePath))
            {
                if (ContainsTraversalSegment(payload.SourceFilePath))
                {
                    errors.Add(new ValidationIssue(
                        "sourceFilePath",
                        "sourceFilePath cannot contain '..' path traversal segments."));
                }
                else if (_customMetadataFolderAccessor != null)
                {
                    if (!AxResourceHandler.TryResolveSafeSourceFilePath(
                        payload.SourceFilePath,
                        _customMetadataFolderAccessor.Invoke(),
                        _allowedSourceRootsAccessor?.Invoke(),
                        out _,
                        out string srcErr))
                    {
                        errors.Add(new ValidationIssue("sourceFilePath", srcErr));
                    }
                }
            }

            return new PatchPlan<ResourceContentPayload>(payload, errors);
        }

        public override IReadOnlyList<string> Apply(AxResource target, ResourceContentPayload patch)
        {
            if (patch == null || !patch.HasPayload)
                return Array.Empty<string>();

            // If FileName was not set yet and sourceFilePath was provided, default FileName from sourceFilePath's leaf name.
            if (string.IsNullOrWhiteSpace(target.FileName) && !string.IsNullOrWhiteSpace(patch.SourceFilePath))
                target.FileName = Path.GetFileName(patch.SourceFilePath);

            return Array.Empty<string>();
        }

        internal static bool ContainsTraversalSegment(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return false;
            string[] parts = rawPath.Split(new[] { '/', '\\' }, StringSplitOptions.None);
            return parts.Any(p => p == "..");
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxResource"/> (<c>Scripts</c>, <c>Styles</c>, <c>Images</c>,
    /// <c>XmlDoc</c>, <c>Html</c>, <c>Data</c>, <c>Text</c>, <c>PCFControl</c>, etc.).
    /// Strictly enforces safe companion path construction matching <c>ProjectPackageService.ResourceContentPath</c>
    /// (<c>&lt;CustomMetadataFolder&gt;\&lt;Package&gt;\&lt;Model&gt;\AxResource\ResourceContent\&lt;SubFolder&gt;\&lt;FileName&gt;</c>),
    /// rejecting any <c>..</c>, separators, invalid filename characters, or symlink/reparse traversal.
    /// </summary>
    public sealed class AxResourceHandler : ElementHandler<AxResource>
    {
        private const int MaxReadPreviewChars = 32768;

        private static readonly HashSet<ResourceType> BinaryResourceTypes = new HashSet<ResourceType>
        {
            ResourceType.Images,
            ResourceType.Audio,
            ResourceType.Video,
            ResourceType.Certificate,
            ResourceType.PowerBIReport,
            ResourceType.PCFControl
        };

        private sealed class StagedResourceWrite
        {
            public ElementWriteInput Input { get; set; }
            public AxResource Existing { get; set; }
            public string ResolvedContentPath { get; set; }
            public string SupersededContentPath { get; set; }
            public byte[] StagedBytes { get; set; }
        }

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly Func<string> _customMetadataFolderAccessor;
        private readonly Func<IReadOnlyList<string>> _allowedSourceRootsAccessor;
        private readonly AsyncLocal<StagedResourceWrite> _staged = new AsyncLocal<StagedResourceWrite>();

        public AxResourceHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            Func<string> customMetadataFolderAccessor = null,
            Func<IReadOnlyList<string>> allowedSourceRootsAccessor = null)
            : base(
                "AxResource",
                providerAccessor,
                new DelegateElementTemplate<AxResource>(VsTemplateDefaults.CreateResource),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ResourceContentPatcher(
                    customMetadataFolderAccessor ?? (() => DynamicsConfigurationReader.ReadActiveConfiguration()?.CustomMetadataFolder),
                    allowedSourceRootsAccessor))
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _customMetadataFolderAccessor = customMetadataFolderAccessor
                ?? (() => DynamicsConfigurationReader.ReadActiveConfiguration()?.CustomMetadataFolder);
            _allowedSourceRootsAccessor = allowedSourceRootsAccessor;
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var stage = new StagedResourceWrite { Input = input };
            _staged.Value = stage;
            try
            {
                var result = base.Create(input);
                if (result.Success && stage.ResolvedContentPath != null && stage.StagedBytes != null)
                {
                    WriteCompanionFileAtomically(stage.ResolvedContentPath, stage.StagedBytes);
                    result.FilePath = stage.ResolvedContentPath;
                    result.Message += "\nWrote resource content to '" + stage.ResolvedContentPath + "' (" + stage.StagedBytes.Length + " byte(s)).";
                }
                return result;
            }
            finally
            {
                _staged.Value = null;
            }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var existing = _providerAccessor()?.Resources?.Read(input.ObjectName);
            var stage = new StagedResourceWrite { Input = input, Existing = existing };
            _staged.Value = stage;
            try
            {
                var result = base.Update(input);
                if (result.Success)
                {
                    if (stage.ResolvedContentPath != null && stage.StagedBytes != null)
                    {
                        WriteCompanionFileAtomically(stage.ResolvedContentPath, stage.StagedBytes);
                        result.FilePath = stage.ResolvedContentPath;
                        result.Message += "\nWrote resource content to '" + stage.ResolvedContentPath + "' (" + stage.StagedBytes.Length + " byte(s)).";
                    }
                    if (!string.IsNullOrEmpty(stage.SupersededContentPath)
                        && !string.Equals(stage.SupersededContentPath, stage.ResolvedContentPath, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(stage.SupersededContentPath))
                    {
                        try { File.Delete(stage.SupersededContentPath); }
                        catch { }
                    }
                }
                return result;
            }
            finally
            {
                _staged.Value = null;
            }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxResource candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            var stage = _staged.Value;
            var input = stage?.Input;

            if (!Enum.IsDefined(typeof(ResourceType), candidate.TypeOfResource))
            {
                issues.Add(new ValidationIssue(
                    "TypeOfResource",
                    "Invalid TypeOfResource '" + candidate.TypeOfResource + "'.",
                    allowedValues: Enum.GetNames(typeof(ResourceType))));
                return issues;
            }

            if (string.IsNullOrWhiteSpace(candidate.FileName))
            {
                issues.Add(new ValidationIssue(
                    "FileName",
                    "AxResource '" + candidate.Name + "' requires a non-empty FileName (e.g. '" + candidate.Name + DefaultExtensionFor(candidate.TypeOfResource) + "')."));
                return issues;
            }

            if (!IsSafeSimpleFileName(candidate.FileName, out string fileNameError))
            {
                issues.Add(new ValidationIssue("FileName", fileNameError));
                return issues;
            }

            if (candidate.TypeOfResource == ResourceType.PCFControl
                && !candidate.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ValidationIssue("FileName", "PCFControl resources require a '.zip' FileName."));
                return issues;
            }

            ModelInfo targetModel = input?.TargetModel;
            string subFolder = candidate.TypeOfResource.ToString();
            var existing = stage?.Existing;
            bool fileOrTypeChanged = !isCreate && existing != null
                && (!string.Equals(existing.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase)
                    || existing.TypeOfResource != candidate.TypeOfResource);
            bool explicitRelativeUri = WasPropertyExplicitlyRequested(input, "RelativeUriInModelStore");

            if (targetModel != null
                && !string.IsNullOrWhiteSpace(targetModel.Module)
                && !string.IsNullOrWhiteSpace(targetModel.Name))
            {
                string expectedRelative = Path.Combine(
                    targetModel.Module,
                    targetModel.Name,
                    "AxResource",
                    "ResourceContent",
                    subFolder,
                    candidate.FileName);

                if (string.IsNullOrWhiteSpace(candidate.RelativeUriInModelStore)
                    || (fileOrTypeChanged && !explicitRelativeUri))
                {
                    candidate.RelativeUriInModelStore = expectedRelative;
                }
                else if (!ValidateRelativeUriStructure(
                    candidate.RelativeUriInModelStore,
                    targetModel.Name,
                    candidate.FileName,
                    out string relErr,
                    expectedSubFolder: subFolder))
                {
                    issues.Add(new ValidationIssue("RelativeUriInModelStore", relErr));
                    return issues;
                }
            }
            else if (!string.IsNullOrWhiteSpace(candidate.RelativeUriInModelStore))
            {
                if (ResourceContentPatcher.ContainsTraversalSegment(candidate.RelativeUriInModelStore))
                {
                    issues.Add(new ValidationIssue(
                        "RelativeUriInModelStore",
                        "RelativeUriInModelStore cannot contain '..' path traversal segments."));
                    return issues;
                }
                if (fileOrTypeChanged && !explicitRelativeUri && !string.IsNullOrWhiteSpace(existing?.RelativeUriInModelStore))
                {
                    string[] oldParts = existing.RelativeUriInModelStore.Split(new[] { '/', '\\' }, StringSplitOptions.None);
                    int marker = Array.FindIndex(oldParts, p => string.Equals(p, "AxResource", StringComparison.OrdinalIgnoreCase));
                    if (marker >= 1 && marker + 1 < oldParts.Length && string.Equals(oldParts[marker + 1], "ResourceContent", StringComparison.OrdinalIgnoreCase))
                    {
                        candidate.RelativeUriInModelStore = Path.Combine(
                            string.Join(Path.DirectorySeparatorChar.ToString(), oldParts.Take(marker)),
                            "AxResource",
                            "ResourceContent",
                            subFolder,
                            candidate.FileName);
                    }
                }
            }

            // Stage companion resource content bytes if content or sourceFilePath was supplied,
            // default empty file on Create for non-binary resources, or migrate existing companion file on rename/type change.
            string rawContent = ReadOptionalString(input?.ParsedRequest, "content");
            string sourceFilePath = ReadOptionalString(input?.ParsedRequest, "sourceFilePath");
            if (rawContent == null && input?.Declaration != null)
                rawContent = input.Declaration;
            if (rawContent == null && string.IsNullOrWhiteSpace(sourceFilePath) && isCreate && !BinaryResourceTypes.Contains(candidate.TypeOfResource))
                rawContent = string.Empty;

            string customFolder = _customMetadataFolderAccessor?.Invoke();
            string oldSafeCompanionPath = null;
            if (fileOrTypeChanged
                && !string.IsNullOrWhiteSpace(customFolder)
                && Directory.Exists(customFolder)
                && !string.IsNullOrWhiteSpace(existing?.RelativeUriInModelStore)
                && !ResourceContentPatcher.ContainsTraversalSegment(existing.RelativeUriInModelStore))
            {
                if (TryResolveSafeExistingPathUnderRoot(customFolder, existing.RelativeUriInModelStore, out string resolvedOld)
                    && File.Exists(resolvedOld))
                {
                    oldSafeCompanionPath = resolvedOld;
                    if (stage != null)
                        stage.SupersededContentPath = resolvedOld;
                }
            }

            if (rawContent != null || !string.IsNullOrWhiteSpace(sourceFilePath) || oldSafeCompanionPath != null)
            {
                if (string.IsNullOrWhiteSpace(customFolder) || !Directory.Exists(customFolder))
                {
                    issues.Add(new ValidationIssue(
                        "content",
                        "Custom metadata folder is not configured or does not exist; cannot write companion resource file."));
                    return issues;
                }

                if (targetModel == null || string.IsNullOrWhiteSpace(targetModel.Module) || string.IsNullOrWhiteSpace(targetModel.Name))
                {
                    issues.Add(new ValidationIssue(
                        "modelName",
                        "Target model metadata (Module and Name) is required to write companion resource content."));
                    return issues;
                }

                if (!TryResolveSafeResourceContentDestination(
                    customFolder,
                    targetModel.Module,
                    targetModel.Name,
                    subFolder,
                    candidate.FileName,
                    out string destFullPath,
                    out string pathError))
                {
                    issues.Add(new ValidationIssue("FileName", pathError));
                    return issues;
                }

                byte[] bytes;
                if (!string.IsNullOrWhiteSpace(sourceFilePath))
                {
                    if (!TryResolveSafeSourceFilePath(
                        sourceFilePath,
                        customFolder,
                        _allowedSourceRootsAccessor?.Invoke(),
                        out string fullSrc,
                        out string srcErr))
                    {
                        issues.Add(new ValidationIssue("sourceFilePath", srcErr));
                        return issues;
                    }
                    try
                    {
                        bytes = File.ReadAllBytes(fullSrc);
                    }
                    catch (Exception ex)
                    {
                        issues.Add(new ValidationIssue("sourceFilePath", "Failed to read sourceFilePath: " + ex.Message));
                        return issues;
                    }
                }
                else if (rawContent != null)
                {
                    if (BinaryResourceTypes.Contains(candidate.TypeOfResource))
                    {
                        try
                        {
                            bytes = Convert.FromBase64String(rawContent.Trim());
                        }
                        catch (FormatException)
                        {
                            issues.Add(new ValidationIssue(
                                "content",
                                "Binary resource type '" + candidate.TypeOfResource + "' requires valid base64-encoded 'content' (or pass 'sourceFilePath')."));
                            return issues;
                        }
                    }
                    else
                    {
                        bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(rawContent);
                    }
                }
                else
                {
                    bytes = File.ReadAllBytes(oldSafeCompanionPath);
                }

                if (stage != null)
                {
                    stage.ResolvedContentPath = destFullPath;
                    stage.StagedBytes = bytes;
                }
            }

            return issues;
        }

        protected override IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            AxResource candidate,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate)
        {
            var stage = _staged.Value;
            if (stage?.StagedBytes != null)
                return new[] { new OverlayEntry("AxResource", candidate.Name, candidate, input?.TargetModel, stage.StagedBytes) };
            return null;
        }

        protected override void EnrichReadResult(AxResource element, IMetadataProvider provider, ReadObjectResult result)
        {
            string customFolder = _customMetadataFolderAccessor?.Invoke();
            if (string.IsNullOrWhiteSpace(customFolder) || string.IsNullOrWhiteSpace(element.RelativeUriInModelStore))
                return;

            if (ResourceContentPatcher.ContainsTraversalSegment(element.RelativeUriInModelStore))
                return;

            try
            {
                if (!TryResolveSafeExistingPathUnderRoot(customFolder, element.RelativeUriInModelStore, out string candidatePath)
                    || !File.Exists(candidatePath))
                {
                    return;
                }

                result.FilePath = candidatePath;
                if (!BinaryResourceTypes.Contains(element.TypeOfResource))
                {
                    string text = File.ReadAllText(candidatePath, Encoding.UTF8);
                    result.Declaration = text.Length > MaxReadPreviewChars
                        ? text.Substring(0, MaxReadPreviewChars) + "\n/* ... truncated (" + text.Length + " total chars) ... */"
                        : text;
                }
            }
            catch
            {
                // Companion resource preview is best-effort on Read.
            }
        }

        internal static bool IsSafeSimpleFileName(string fileName, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                error = "FileName cannot be empty.";
                return false;
            }
            if (fileName == "." || fileName == ".."
                || fileName.IndexOf('/') >= 0
                || fileName.IndexOf('\\') >= 0
                || fileName.IndexOf(':') >= 0
                || fileName.IndexOf("..", StringComparison.Ordinal) >= 0 && !HasValidExtensionWithSingleDots(fileName)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                error = "FileName '" + fileName + "' must be a simple file name without path separators, '..', or invalid characters.";
                return false;
            }
            if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            {
                error = "FileName '" + fileName + "' cannot contain directory components.";
                return false;
            }
            return true;
        }

        private static bool HasValidExtensionWithSingleDots(string fileName) =>
            fileName.IndexOf("..", StringComparison.Ordinal) < 0;

        internal static bool ValidateRelativeUriStructure(
            string relativeUri,
            string expectedModelName,
            string expectedFileName,
            out string error,
            string expectedSubFolder = null)
        {
            error = null;
            string[] parts = (relativeUri ?? string.Empty).Split(new[] { '/', '\\' }, StringSplitOptions.None);
            int marker = Array.FindIndex(parts, p => string.Equals(p, "AxResource", StringComparison.OrdinalIgnoreCase));
            if (marker < 1
                || marker + 2 >= parts.Length
                || (!string.IsNullOrEmpty(expectedModelName) && !string.Equals(parts[marker - 1], expectedModelName, StringComparison.OrdinalIgnoreCase))
                || !string.Equals(parts[marker + 1], "ResourceContent", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(expectedSubFolder) && !string.Equals(parts[marker + 2], expectedSubFolder, StringComparison.OrdinalIgnoreCase))
                || !string.Equals(parts[parts.Length - 1], expectedFileName, StringComparison.OrdinalIgnoreCase)
                || parts.Any(p => string.IsNullOrEmpty(p) || p == "." || p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            {
                error = "RelativeUriInModelStore must follow '<Package>\\<Model>\\AxResource\\ResourceContent\\<SubFolder>\\<FileName>' without '..' or invalid segments.";
                return false;
            }
            return true;
        }

        internal static bool TryResolveSafeSourceFilePath(
            string rawSourcePath,
            string customMetadataFolder,
            IReadOnlyList<string> extraAllowedRoots,
            out string fullSourcePath,
            out string error)
        {
            fullSourcePath = null;
            error = null;

            if (string.IsNullOrWhiteSpace(rawSourcePath))
            {
                error = "'sourceFilePath' must be a non-empty file path.";
                return false;
            }
            if (ResourceContentPatcher.ContainsTraversalSegment(rawSourcePath))
            {
                error = "sourceFilePath cannot contain '..' path traversal segments.";
                return false;
            }
            if (rawSourcePath.TrimStart().StartsWith(@"\\", StringComparison.Ordinal))
            {
                error = "sourceFilePath cannot be a UNC or device path.";
                return false;
            }

            string candidate;
            try { candidate = Path.GetFullPath(rawSourcePath); }
            catch (Exception ex)
            {
                error = "Invalid sourceFilePath: " + ex.Message;
                return false;
            }

            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(customMetadataFolder))
            {
                try { roots.Add(Path.GetFullPath(customMetadataFolder).TrimEnd(Path.DirectorySeparatorChar)); }
                catch { }
            }
            if (extraAllowedRoots != null)
            {
                foreach (string r in extraAllowedRoots)
                {
                    if (string.IsNullOrWhiteSpace(r)) continue;
                    try { roots.Add(Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar)); }
                    catch { }
                }
            }

            if (roots.Count == 0)
            {
                error = "No allowed root directory is configured for sourceFilePath.";
                return false;
            }

            string matchedRoot = null;
            foreach (string root in roots)
            {
                string prefix = root + Path.DirectorySeparatorChar;
                if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRoot = root;
                    break;
                }
            }

            if (matchedRoot == null)
            {
                error = "sourceFilePath must reside inside the custom metadata folder or an allowed workspace root.";
                return false;
            }

            if (!VerifyNoReparsePointsUnderRoot(matchedRoot, candidate, out string badSegment))
            {
                error = "sourceFilePath cannot traverse a symbolic link or reparse point ('" + badSegment + "').";
                return false;
            }

            if (!File.Exists(candidate))
            {
                error = "Source file '" + rawSourcePath + "' does not exist.";
                return false;
            }

            fullSourcePath = candidate;
            return true;
        }

        private static bool TryResolveSafeExistingPathUnderRoot(
            string rootFolder,
            string relativeUri,
            out string resolvedFullPath)
        {
            resolvedFullPath = null;
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(relativeUri))
                return false;
            if (ResourceContentPatcher.ContainsTraversalSegment(relativeUri))
                return false;

            string rootDir = Path.GetFullPath(rootFolder).TrimEnd(Path.DirectorySeparatorChar);
            string rootPrefix = rootDir + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(rootDir, relativeUri));
            if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!VerifyNoReparsePointsUnderRoot(rootDir, candidate, out _))
                return false;

            resolvedFullPath = candidate;
            return true;
        }

        private static bool VerifyNoReparsePointsUnderRoot(string rootDir, string candidateFullPath, out string reparseSegment)
        {
            reparseSegment = null;
            string prefix = rootDir + Path.DirectorySeparatorChar;
            if (!candidateFullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string cursor = rootDir;
            string relativeFromRoot = candidateFullPath.Substring(prefix.Length);
            foreach (string part in relativeFromRoot.Split(Path.DirectorySeparatorChar))
            {
                if (string.IsNullOrEmpty(part)) continue;
                cursor = Path.Combine(cursor, part);
                if ((File.Exists(cursor) || Directory.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                {
                    reparseSegment = part;
                    return false;
                }
            }
            return true;
        }

        private static bool WasPropertyExplicitlyRequested(ElementWriteInput input, string propName)
        {
            if (input == null) return false;
            if (input.Properties != null
                && input.Properties.Keys.Any(k => string.Equals(k, propName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson)
                && input.TypedMetadataJson.IndexOf("\"" + propName + "\"", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        internal static bool TryResolveSafeResourceContentDestination(
            string customMetadataFolder,
            string packageName,
            string modelName,
            string subFolder,
            string fileName,
            out string fullDestinationPath,
            out string error)
        {
            fullDestinationPath = null;
            error = null;

            foreach (string segment in new[] { packageName, modelName, subFolder, fileName })
            {
                if (!IsSafeSimpleFileName(segment, out error))
                    return false;
            }

            string rootFull = Path.GetFullPath(customMetadataFolder).TrimEnd(Path.DirectorySeparatorChar);
            string rootPrefix = rootFull + Path.DirectorySeparatorChar;
            string modelFolder = Path.GetFullPath(Path.Combine(rootFull, packageName, modelName));
            if (!modelFolder.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "Resolved model folder escapes the custom metadata root.";
                return false;
            }

            string candidate = Path.GetFullPath(Path.Combine(modelFolder, "AxResource", "ResourceContent", subFolder, fileName));
            if (!candidate.StartsWith(modelFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Resolved resource content path escapes the model's AxResource\\ResourceContent directory.";
                return false;
            }

            // Reject traversal through symbolic links or NTFS junctions (matching ProjectPackageService.ResourceContentPath).
            string cursor = rootFull;
            string relativeFromRoot = candidate.Substring(rootPrefix.Length);
            foreach (string part in relativeFromRoot.Split(Path.DirectorySeparatorChar))
            {
                cursor = Path.Combine(cursor, part);
                if ((File.Exists(cursor) || Directory.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "Resource content path cannot traverse a symbolic link or junction ('" + part + "').";
                    return false;
                }
            }

            fullDestinationPath = candidate;
            return true;
        }

        private static void WriteCompanionFileAtomically(string destinationPath, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllBytes(destinationPath, bytes);
        }

        private static string DefaultExtensionFor(ResourceType resourceType)
        {
            switch (resourceType)
            {
                case ResourceType.Scripts: return ".js";
                case ResourceType.Styles:
                case ResourceType.PublishCSS:
                case ResourceType.OnlineHelpCSS:
                case ResourceType.ToolbarCSS: return ".css";
                case ResourceType.Html: return ".htm";
                case ResourceType.XmlDoc: return ".xml";
                case ResourceType.Images: return ".png";
                case ResourceType.PCFControl: return ".zip";
                default: return ".txt";
            }
        }

        private static string ReadOptionalString(IReadOnlyDictionary<string, object> dict, string key)
        {
            if (dict == null) return null;
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is string s)
                    return s;
            }
            return null;
        }
    }
}
