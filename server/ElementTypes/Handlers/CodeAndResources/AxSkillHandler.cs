using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    public sealed class SkillContentPatcher<TSkill> : IncrementalPatcherBase<TSkill, string>
        where TSkill : class
    {
        private static readonly string[] Keys = { "content" };
        private readonly Action<string> _onContentApplied;

        public SkillContentPatcher() : this(null) { }

        public SkillContentPatcher(Action<string> onContentApplied) : base(Keys, Keys)
        {
            _onContentApplied = onContentApplied;
        }

        public override PatchPlan<string> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, TSkill current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            string content = null;
            if (rawRequest != null)
            {
                foreach (var kv in rawRequest)
                {
                    if (string.Equals(kv.Key, "content", StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    {
                        if (kv.Value is string s) content = s;
                        else errors.Add(new ValidationIssue("content", "'content' must be a markdown string.", "string"));
                    }
                }
            }
            return new PatchPlan<string>(content, errors);
        }

        public override IReadOnlyList<string> Apply(TSkill target, string patch)
        {
            if (patch != null)
            {
                target?.GetType().GetProperty("Instructions")?.SetValue(target, patch);
                _onContentApplied?.Invoke(patch);
            }
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSkill"/>.
    /// Validates <c>FeatureClass</c> in <c>provider.Classes</c>, role references in <c>provider.SecurityRoles</c>,
    /// skill resource definitions (preventing path traversal), stages <c>SKILL.md</c> content in memory for
    /// <c>AxSkillValidator</c> frontmatter checks, and commits content via <c>provider.Skills.PutContent</c>.
    /// </summary>
    public sealed class AxSkillHandler : ElementHandler<AxSkill>
    {
        private static readonly AsyncLocal<string> ActiveExplicitContent = new AsyncLocal<string>();
        private readonly AsyncLocal<byte[]> _stagedMarkdown = new AsyncLocal<byte[]>();

        public AxSkillHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxSkill",
                providerAccessor,
                new DelegateElementTemplate<AxSkill>(VsTemplateDefaults.CreateSkill),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: new SkillContentPatcher<AxSkill>(c => ActiveExplicitContent.Value = c))
        {
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            ActiveExplicitContent.Value = null;
            _stagedMarkdown.Value = null;
            try { return base.Create(input); }
            finally
            {
                ActiveExplicitContent.Value = null;
                _stagedMarkdown.Value = null;
            }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            ActiveExplicitContent.Value = null;
            _stagedMarkdown.Value = null;
            try { return base.Update(input); }
            finally
            {
                ActiveExplicitContent.Value = null;
                _stagedMarkdown.Value = null;
            }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSkill candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            string featureClass = candidate.GetType().GetProperty("FeatureClass")?.GetValue(candidate) as string;
            if (!string.IsNullOrWhiteSpace(featureClass)
                && !provider.Classes.Exists(featureClass.Trim()))
            {
                issues.Add(new ValidationIssue(
                    "FeatureClass",
                    "FeatureClass '" + featureClass + "' was not found in Classes."));
            }

            if (candidate.GetType().GetProperty("Roles")?.GetValue(candidate) is System.Collections.IEnumerable rolesSeq)
            {
                var seenRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object roleRef in rolesSeq)
                {
                    string roleName = roleRef?.GetType().GetProperty("Name")?.GetValue(roleRef) as string;
                    if (roleRef == null || string.IsNullOrWhiteSpace(roleName))
                    {
                        issues.Add(new ValidationIssue("Roles", "Every AxSkillRoleReference must have a non-empty Name."));
                        continue;
                    }
                    if (!seenRoles.Add(roleName))
                    {
                        issues.Add(new ValidationIssue("Roles." + roleName, "Duplicate security role reference '" + roleName + "' on AxSkill."));
                    }
                    if (!provider.SecurityRoles.Exists(roleName))
                    {
                        issues.Add(new ValidationIssue(
                            "Roles." + roleName,
                            "Security role '" + roleName + "' was not found in SecurityRoles."));
                    }
                }
            }

            ValidateSkillResources(candidate.GetType().GetProperty("Resources")?.GetValue(candidate) as System.Collections.IEnumerable, "Resources", issues);

            // Prepare companion SKILL.md content when explicit 'content', inline Instructions prose, or default skill creation is used.
            string explicitContent = ActiveExplicitContent.Value;
            string rawInstructions = candidate.Instructions;
            bool looksLikeInlineText = !string.IsNullOrWhiteSpace(rawInstructions)
                && (!rawInstructions.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || rawInstructions.IndexOfAny(new[] { ' ', '\n', '\r' }) >= 0);

            if (explicitContent != null)
            {
                candidate.Instructions = "SKILL.md";
                _stagedMarkdown.Value = BuildSkillMarkdownWithFrontmatter(candidate.Name, explicitContent);
            }
            else if (string.IsNullOrWhiteSpace(rawInstructions) && isCreate)
            {
                candidate.Instructions = "SKILL.md";
                _stagedMarkdown.Value = BuildSkillMarkdownWithFrontmatter(candidate.Name, "Skill instructions for " + candidate.Name + ".");
            }
            else if (looksLikeInlineText)
            {
                candidate.Instructions = "SKILL.md";
                _stagedMarkdown.Value = BuildSkillMarkdownWithFrontmatter(candidate.Name, rawInstructions);
            }

            return issues;
        }

        protected override IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            AxSkill candidate,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate)
        {
            byte[] md = _stagedMarkdown.Value;
            if (md != null)
                return new[] { new OverlayEntry("AxSkill", candidate.Name, candidate, input?.TargetModel, md) };
            return null;
        }

        protected override void OnAfterCommit(
            AxSkill committed,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate,
            List<string> reportLines)
        {
            byte[] md = _stagedMarkdown.Value;
            if (md == null || provider?.Skills == null || input?.TargetModel == null)
                return;

            string keyPath = provider.Skills.GetKey(committed, input.TargetModel);
            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                string dir = Path.GetDirectoryName(keyPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }

            using (var ms = new MemoryStream(md, writable: false))
                provider.Skills.PutContent(committed, input.TargetModel, ms);
            if (input.SaveInfo != null)
                provider.Skills.Update(committed, input.SaveInfo);
        }

        internal static byte[] BuildSkillMarkdownWithFrontmatter(string skillName, string bodyOrFrontmatter)
        {
            string trimmed = (bodyOrFrontmatter ?? string.Empty).Trim();
            if (trimmed.StartsWith("---\n", StringComparison.Ordinal) || trimmed.StartsWith("---\r\n", StringComparison.Ordinal))
                return new UTF8Encoding(false).GetBytes(trimmed + "\n");

            string runtimeName = ToKebabCaseRuntimeName(skillName);
            string firstLine = trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                ?? ("Skill " + skillName);
            if (firstLine.Length > 200)
                firstLine = firstLine.Substring(0, 200);
            firstLine = firstLine.Replace("\"", "'");

            string md = "---\n"
                + "name: " + runtimeName + "\n"
                + "description: \"" + firstLine + "\"\n"
                + "fno-is-listed: true\n"
                + "---\n\n"
                + (string.IsNullOrEmpty(trimmed) ? firstLine : trimmed) + "\n";
            return new UTF8Encoding(false).GetBytes(md);
        }

        private static string ToKebabCaseRuntimeName(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier)) return "custom-skill";
            string s = Regex.Replace(identifier.Trim(), @"([a-z0-9])([A-Z])", "$1-$2");
            s = Regex.Replace(s, @"[^A-Za-z0-9]+", "-").Trim('-').ToLowerInvariant();
            return string.IsNullOrEmpty(s) ? "custom-skill" : s;
        }

        internal static void ValidateSkillResources(
            System.Collections.IEnumerable resources,
            string basePath,
            List<ValidationIssue> issues)
        {
            if (resources == null)
                return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int i = 0;
            foreach (object res in resources)
            {
                string itemPath = basePath + "[" + i + "]";
                i++;
                string resName = res?.GetType().GetProperty("Name")?.GetValue(res) as string;
                if (res == null || string.IsNullOrWhiteSpace(resName))
                {
                    issues.Add(new ValidationIssue(itemPath + ".Name", "AxSkillResource requires a non-empty Name."));
                    continue;
                }

                if (!seen.Add(resName))
                {
                    issues.Add(new ValidationIssue(itemPath + ".Name", "Duplicate skill resource '" + resName + "'."));
                }

                string relPath = res.GetType().GetProperty("RelativePath")?.GetValue(res) as string;
                if (!string.IsNullOrWhiteSpace(relPath))
                {
                    if (Path.IsPathRooted(relPath)
                        || ResourceContentPatcher.ContainsTraversalSegment(relPath)
                        || relPath.IndexOf(':') >= 0)
                    {
                        issues.Add(new ValidationIssue(
                            itemPath + ".RelativePath",
                            "RelativePath '" + relPath + "' must be a relative path without '..' or drive specifiers."));
                    }
                }
            }
        }
    }
}
