using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
    /// <summary>
    /// Generic extension validation rules for <c>AxSkillExtension</c> (dynamically bound to the runtime CLR type
    /// so the server compiles cleanly against older 10.0.4x compiler packages that predate <c>AxSkillExtension</c>).
    /// </summary>
    public sealed class SkillExtensionRuleSet<TExt> : IExtensionRuleSet<TExt, AxSkill>
        where TExt : class, INamedObject
    {
        private static readonly Regex ExtensionNamePattern =
            new Regex(@"^(?<base>[A-Za-z_][A-Za-z0-9_]*)\.(?<suffix>[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.Compiled);

        public SkillExtensionRuleSet(ExtensionModificationCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            AllowedPropertyModifications = catalog.GetAllowedRootModifications("AxSkillExtension");
        }

        public string ExtensionObjectType => "AxSkillExtension";
        public string BaseObjectType => "AxSkill";
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public IReadOnlyList<ValidationIssue> ValidateExtension(TExt candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("$", "AxSkillExtension candidate cannot be null."));
                return issues;
            }

            var match = ExtensionNamePattern.Match(candidate.Name ?? string.Empty);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "AxSkillExtension name '" + candidate.Name + "' must follow '<BaseSkill>.<Suffix>' format."));
                return issues;
            }

            string prefixBase = match.Groups["base"].Value;
            var baseSkillProp = candidate.GetType().GetProperty("BaseSkill", BindingFlags.Public | BindingFlags.Instance);
            string currentBaseSkill = baseSkillProp?.GetValue(candidate) as string;
            if (string.IsNullOrWhiteSpace(currentBaseSkill))
            {
                baseSkillProp?.SetValue(candidate, prefixBase);
            }
            else if (!string.Equals(currentBaseSkill.Trim(), prefixBase, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ValidationIssue(
                    "BaseSkill",
                    "BaseSkill '" + currentBaseSkill + "' does not match the extension name prefix '" + prefixBase + "'."));
                return issues;
            }

            AxSkill baseSkill = provider?.Skills?.Read(prefixBase);
            if (baseSkill == null)
            {
                issues.Add(new ValidationIssue(
                    "objectName",
                    "Base AxSkill '" + prefixBase + "' was not found in Skills."));
                return issues;
            }

            issues.AddRange(ValidateExtension(candidate, baseSkill, provider));
            return issues;
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(
            TExt candidate,
            AxSkill baseElement,
            IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (baseElement == null)
            {
                issues.Add(new ValidationIssue("BaseSkill", "Base AxSkill does not exist."));
                return issues;
            }

            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            if (candidate.GetType().GetProperty("PropertyModifications", BindingFlags.Public | BindingFlags.Instance)?.GetValue(candidate) is IEnumerable mods)
            {
                foreach (object modObj in mods)
                {
                    var mod = modObj as AxPropertyModification;
                    string modName = mod?.Name ?? modObj?.GetType().GetProperty("Name")?.GetValue(modObj) as string;
                    if (modObj == null || string.IsNullOrWhiteSpace(modName))
                    {
                        issues.Add(new ValidationIssue("PropertyModifications", "PropertyModification Name cannot be empty."));
                        continue;
                    }
                    if (!allowed.Contains(modName))
                    {
                        issues.Add(new ValidationIssue(
                            "PropertyModifications." + modName,
                            "Property '" + modName + "' cannot be modified by AxSkillExtension.",
                            allowedValues: AllowedPropertyModifications.ToList()));
                    }
                }
            }

            AxSkillHandler.ValidateSkillResources(
                candidate.GetType().GetProperty("Resources", BindingFlags.Public | BindingFlags.Instance)?.GetValue(candidate) as IEnumerable,
                "Resources",
                issues);
            return issues;
        }
    }

    /// <summary>
    /// Creates an <see cref="IElementHandler"/> for <c>AxSkillExtension</c> when the installed D365FO platform
    /// version exposes <c>AxSkillExtension</c> / <c>IMetadataProvider.SkillExtensions</c> (10.0.45+), or returns <c>null</c>
    /// on earlier platform versions.
    /// </summary>
    public static class AxSkillExtensionHandlerFactory
    {
        public static IElementHandler TryCreate(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
        {
            Type extType = typeof(AxSkill).Assembly.GetType("Microsoft.Dynamics.AX.Metadata.MetaModel.AxSkillExtension", throwOnError: false);
            if (extType == null || typeof(IMetadataProvider).GetProperty("SkillExtensions", BindingFlags.Public | BindingFlags.Instance) == null)
                return null;

            Type closed = typeof(AxSkillExtensionHandlerCore<>).MakeGenericType(extType);
            return (IElementHandler)Activator.CreateInstance(
                closed,
                providerAccessor,
                schemaValidator,
                graphMapper,
                validatorRunner,
                modificationCatalog ?? new ExtensionModificationCatalog());
        }
    }

    internal sealed class AxSkillExtensionHandlerCore<TExt> : ElementHandler<TExt>
        where TExt : class, INamedObject
    {
        private static readonly AsyncLocal<string> ActiveExplicitContent = new AsyncLocal<string>();
        private readonly AsyncLocal<byte[]> _stagedMarkdown = new AsyncLocal<byte[]>();

        public AxSkillExtensionHandlerCore(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog = null)
            : base(
                "AxSkillExtension",
                providerAccessor,
                new DelegateElementTemplate<TExt>(name => (TExt)VsTemplateDefaults.CreateSkillExtension(name)),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: new SkillContentPatcher<TExt>(c => ActiveExplicitContent.Value = c),
                extensionRules: new SkillExtensionRuleSet<TExt>(modificationCatalog ?? new ExtensionModificationCatalog()))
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
            TExt candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var instrProp = candidate.GetType().GetProperty("Instructions", BindingFlags.Public | BindingFlags.Instance);
            var baseSkillProp = candidate.GetType().GetProperty("BaseSkill", BindingFlags.Public | BindingFlags.Instance);
            string explicitContent = ActiveExplicitContent.Value;
            string rawInstructions = instrProp?.GetValue(candidate) as string;
            string baseSkillName = baseSkillProp?.GetValue(candidate) as string;
            bool looksLikeInlineText = !string.IsNullOrWhiteSpace(rawInstructions)
                && (!rawInstructions.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || rawInstructions.IndexOfAny(new[] { ' ', '\n', '\r' }) >= 0);

            if (explicitContent != null)
            {
                instrProp?.SetValue(candidate, "SKILL.md");
                _stagedMarkdown.Value = new UTF8Encoding(false).GetBytes(explicitContent.Trim() + "\n");
            }
            else if (string.IsNullOrWhiteSpace(rawInstructions) && isCreate)
            {
                instrProp?.SetValue(candidate, "SKILL.md");
                _stagedMarkdown.Value = new UTF8Encoding(false).GetBytes("Additional instructions for " + baseSkillName + ".\n");
            }
            else if (looksLikeInlineText)
            {
                instrProp?.SetValue(candidate, "SKILL.md");
                _stagedMarkdown.Value = new UTF8Encoding(false).GetBytes(rawInstructions.Trim() + "\n");
            }

            return Array.Empty<ValidationIssue>();
        }

        protected override IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            TExt candidate,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate)
        {
            byte[] md = _stagedMarkdown.Value;
            if (md != null)
                return new[] { new OverlayEntry("AxSkillExtension", candidate.Name, candidate, input?.TargetModel, md) };
            return null;
        }

        protected override void OnAfterCommit(
            TExt committed,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate,
            List<string> reportLines)
        {
            byte[] md = _stagedMarkdown.Value;
            object skillExtProvider = provider?.GetType().GetProperty("SkillExtensions", BindingFlags.Public | BindingFlags.Instance)?.GetValue(provider);
            if (md == null || skillExtProvider == null || input?.TargetModel == null)
                return;

            var getKey = skillExtProvider.GetType().GetMethod("GetKey", new[] { typeof(TExt), typeof(ModelInfo) })
                ?? skillExtProvider.GetType().GetInterfaces().Select(i => i.GetMethod("GetKey", new[] { typeof(TExt), typeof(ModelInfo) })).FirstOrDefault(m => m != null);
            string keyPath = getKey?.Invoke(skillExtProvider, new object[] { committed, input.TargetModel }) as string;
            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                string dir = Path.GetDirectoryName(keyPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }

            var putContent = skillExtProvider.GetType().GetMethod("PutContent", new[] { typeof(TExt), typeof(ModelInfo), typeof(Stream) })
                ?? skillExtProvider.GetType().GetInterfaces().Select(i => i.GetMethod("PutContent", new[] { typeof(TExt), typeof(ModelInfo), typeof(Stream) })).FirstOrDefault(m => m != null);
            using (var ms = new MemoryStream(md, writable: false))
                putContent?.Invoke(skillExtProvider, new object[] { committed, input.TargetModel, ms });

            if (input.SaveInfo != null)
            {
                var update = skillExtProvider.GetType().GetMethod("Update", new[] { typeof(TExt), typeof(ModelSaveInfo) })
                    ?? skillExtProvider.GetType().GetInterfaces().Select(i => i.GetMethod("Update", new[] { typeof(TExt), typeof(ModelSaveInfo) })).FirstOrDefault(m => m != null);
                update?.Invoke(skillExtProvider, new object[] { committed, input.SaveInfo });
            }
        }
    }
}
