using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.MetaModel;
using XppVsCode.Server.Ownership;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxClass"/> supporting Visual Studio template variants
    /// (<c>Class</c>, <c>Interface</c>, <c>RunnableClass</c>, <c>TestClass</c>), X++ code formatting,
    /// <c>Extends</c>/<c>Implements</c> reference validation, and pre-save <see cref="ICodeExtensionValidator"/>
    /// enforcement for Chain of Command and event-handler classes.
    /// </summary>
    public sealed class AxClassHandler : ElementHandler<AxClass>
    {
        private static readonly HashSet<string> KernelBaseTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Object", "Common", "FormRun", "QueryRun", "ReportRun", "Args", "xArgs",
            "xGlobal", "xInfo", "xSession", "xApplication", "xClassFactory", "Exception"
        };

        private static readonly Regex CDataWrapper = new Regex(
            @"^\s*<!\[CDATA\[(?<body>[\s\S]*?)\]\]>\s*$",
            RegexOptions.Compiled);

        private readonly ICodeExtensionValidator _codeExtensionValidator;
        private readonly AsyncLocal<ElementWriteInput> _activeInput = new AsyncLocal<ElementWriteInput>();

        public AxClassHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ICodeExtensionValidator codeExtensionValidator = null)
            : base(
                "AxClass",
                providerAccessor,
                new DelegateElementTemplate<AxClass>(VsTemplateDefaults.CreateClassFromProperties),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _codeExtensionValidator = codeExtensionValidator;
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var normalized = NormalizeWriteInput(input);
            _activeInput.Value = normalized;
            try
            {
                return base.Create(normalized);
            }
            finally
            {
                _activeInput.Value = null;
            }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var normalized = NormalizeWriteInput(input);
            _activeInput.Value = normalized;
            try
            {
                return base.Update(normalized);
            }
            finally
            {
                _activeInput.Value = null;
            }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxClass candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            var active = _activeInput.Value;

            // Repair method names when attributes/comments precede '(' (e.g. [SubscribesTo(...)], [SysTestMethod])
            // and apply FormatCode indentation consistently.
            if (active != null)
            {
                RepairAndSyncCode(candidate, active);
            }

            if (string.IsNullOrWhiteSpace(candidate.Declaration))
            {
                issues.Add(new ValidationIssue("declaration", "AxClass '" + candidate.Name + "' must have a non-empty class or interface Declaration."));
                return issues;
            }

            XppClassDeclaration parsedDecl = XppSignature.ParseClassDeclaration(candidate.Declaration);
            if (parsedDecl != null)
            {
                if (!string.IsNullOrEmpty(parsedDecl.Name)
                    && !string.Equals(parsedDecl.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(
                        "declaration",
                        "Declared type name '" + parsedDecl.Name + "' in Declaration does not match objectName '" + candidate.Name + "'."));
                }

                candidate.IsInterface = parsedDecl.IsInterface;
                candidate.IsAbstract = parsedDecl.IsAbstract;
                candidate.IsFinal = parsedDecl.IsFinal;
            }

            // Validate Extends reference (from metadata property and/or parsed Declaration).
            string extendsName = !string.IsNullOrWhiteSpace(candidate.Extends)
                ? candidate.Extends.Trim()
                : parsedDecl?.Extends;

            if (!string.IsNullOrWhiteSpace(extendsName))
            {
                if (string.Equals(extendsName, candidate.Name, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue("Extends", "AxClass '" + candidate.Name + "' cannot extend itself."));
                }
                else if (candidate.IsInterface)
                {
                    var parentIface = provider.Classes.Read(extendsName);
                    if (parentIface == null)
                    {
                        issues.Add(new ValidationIssue("Extends", "Extended interface '" + extendsName + "' was not found in Classes."));
                    }
                    else if (!IsInterfaceClass(parentIface))
                    {
                        issues.Add(new ValidationIssue("Extends", "Interface '" + candidate.Name + "' cannot extend non-interface class '" + extendsName + "'."));
                    }
                }
                else if (!KernelBaseTypes.Contains(extendsName))
                {
                    var baseClass = provider.Classes.Read(extendsName);
                    if (baseClass == null)
                    {
                        issues.Add(new ValidationIssue("Extends", "Base class '" + extendsName + "' was not found in Classes."));
                    }
                    else if (IsInterfaceClass(baseClass))
                    {
                        issues.Add(new ValidationIssue("Extends", "Class '" + candidate.Name + "' cannot use 'extends' with interface '" + extendsName + "'; use 'implements' instead."));
                    }
                    else if (IsFinalClass(baseClass))
                    {
                        issues.Add(new ValidationIssue("Extends", "Base class '" + extendsName + "' is final and cannot be extended via inheritance."));
                    }
                }
            }

            // Validate Implements interface references (from metadata collection and/or parsed Declaration).
            var implemented = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Implements != null)
            {
                foreach (string imp in candidate.Implements)
                    if (!string.IsNullOrWhiteSpace(imp)) implemented.Add(imp.Trim());
            }
            if (parsedDecl?.Implements != null)
            {
                foreach (string imp in parsedDecl.Implements)
                    if (!string.IsNullOrWhiteSpace(imp)) implemented.Add(imp.Trim());
            }

            foreach (string ifaceName in implemented)
            {
                var iface = provider.Classes.Read(ifaceName);
                if (iface == null)
                {
                    issues.Add(new ValidationIssue("Implements", "Implemented interface '" + ifaceName + "' was not found in Classes."));
                }
                else if (!IsInterfaceClass(iface))
                {
                    issues.Add(new ValidationIssue("Implements", "'" + ifaceName + "' is a class, not an interface, and cannot appear in 'implements'."));
                }
            }

            // Run pre-save Chain of Command / Event Handler ownership & wrappability validator if injected.
            if (_codeExtensionValidator != null)
            {
                string targetModelName = active?.TargetModel?.Name;
                OwnershipDecisionInput decision = ExtractOwnershipDecision(active?.ParsedRequest) ?? new OwnershipDecisionInput();

                // If updating an existing cross-custom-model [ExtensionOf] class on the exact same target,
                // preserve the prior Extend decision without re-prompting while still enforcing same-model & wrappability rules.
                if (!isCreate && decision.Choice == OwnershipChoice.None)
                {
                    var existingCls = provider?.Classes?.Read(candidate.Name);
                    if (existingCls != null)
                    {
                        var priorTarget = XppTarget.ParseExtensionOf(existingCls.Declaration ?? "");
                        var nextTarget = XppTarget.ParseExtensionOf(candidate.Declaration ?? "");
                        if (priorTarget != null && nextTarget != null
                            && string.Equals(priorTarget.ObjectType, nextTarget.ObjectType, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(priorTarget.Element, nextTarget.Element, StringComparison.OrdinalIgnoreCase))
                        {
                            decision = new OwnershipDecisionInput
                            {
                                Choice = OwnershipChoice.Extend,
                                Reason = "Existing cross-model extension class",
                                ConfirmSameModelUiOverride = decision.ConfirmSameModelUiOverride,
                            };
                        }
                    }
                }

                CodeExtensionValidationResult extResult = _codeExtensionValidator.Validate(candidate, targetModelName, decision);
                if (extResult != null && !extResult.IsValid)
                {
                    if (extResult.RequiresOwnershipChoice || extResult.RequiresUiWarning)
                    {
                        string msg = extResult.OwnershipEvaluation?.Message;
                        if (string.IsNullOrWhiteSpace(msg))
                            msg = "Cross-model or same-model code extension requires explicit ownership resolution.";
                        issues.Add(new ValidationIssue("ownershipChoice", msg));
                    }

                    foreach (var err in extResult.Errors)
                    {
                        string path = string.IsNullOrWhiteSpace(err.MethodName)
                            ? "declaration"
                            : "methods." + err.MethodName;
                        issues.Add(new ValidationIssue(path, err.Message));
                    }
                }
            }

            return issues;
        }

        private static ElementWriteInput NormalizeWriteInput(ElementWriteInput input)
        {
            string decl = input.Declaration != null
                ? PrepareSource(input.Declaration, input.FormatCode)
                : null;

            IReadOnlyList<string> methods = input.Methods;
            if (input.Methods != null && input.Methods.Count > 0)
            {
                var formatted = new List<string>(input.Methods.Count);
                foreach (string raw in input.Methods)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string clean = PrepareSource(raw, input.FormatCode);
                    if (input.FormatCode)
                        clean = IndentMethodSource(clean);
                    formatted.Add(clean);
                }
                methods = formatted;
            }

            return new ElementWriteInput(
                input.ObjectType,
                input.ObjectName,
                input.RawJson,
                input.ParsedRequest,
                input.SaveInfo,
                input.TargetModel,
                input.TypedMetadataJson,
                input.Properties,
                decl,
                methods,
                input.RemoveMethodNames,
                input.FormatCode);
        }

        private static void RepairAndSyncCode(AxClass candidate, ElementWriteInput input)
        {
            if (input.Methods == null || input.Methods.Count == 0 || candidate.Methods == null)
                return;

            // Remove bogus entries keyed from '(' inside leading [Attribute(...)] by base ExtractMethodName,
            // and re-upsert by accurate X++ signature method name.
            var bogus = candidate.Methods
                .Where(m => m != null && (m.Name == "unknownMethod" || m.Name.IndexOfAny(new[] { '(', ')', '[', ']', ',', '"' }) >= 0))
                .ToList();
            foreach (var b in bogus)
                candidate.Methods.Remove(b);

            foreach (string src in input.Methods)
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                string accurateName = ExtractAccurateMethodName(src);
                if (string.IsNullOrEmpty(accurateName)) continue;

                // Also clean up if base ExtractMethodName matched the attribute name (e.g. "SubscribesTo" or "ExtensionOf").
                string naiveName = NaiveExtractMethodName(src);
                if (!string.Equals(naiveName, accurateName, StringComparison.OrdinalIgnoreCase))
                {
                    var wrongEntry = candidate.Methods.FirstOrDefault(m =>
                        string.Equals(m.Name, naiveName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Source, src, StringComparison.Ordinal));
                    if (wrongEntry != null)
                        candidate.Methods.Remove(wrongEntry);
                }

                var existing = candidate.Methods.FirstOrDefault(m =>
                    string.Equals(m.Name, accurateName, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    existing.Source = src;
                else
                    candidate.Methods.Add(new AxMethod { Name = accurateName, Source = src });
            }
        }

        internal static string ExtractAccurateMethodName(string source)
        {
            var sig = XppSignature.Parse(source);
            if (sig != null && !string.IsNullOrWhiteSpace(sig.Name))
                return sig.Name;

            string text = (source ?? string.Empty).Replace("\r\n", "\n");
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i >= text.Length) break;
                if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
                {
                    int nl = text.IndexOf('\n', i + 2);
                    i = nl < 0 ? text.Length : nl + 1;
                }
                else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 2;
                }
                else if (text[i] == '[')
                {
                    int depth = 0;
                    for (; i < text.Length; i++)
                    {
                        char c = text[i];
                        if (c == '"' || c == '\'')
                        {
                            for (i++; i < text.Length && text[i] != c; i++)
                                if (text[i] == '\\') i++;
                        }
                        else if (c == '[') depth++;
                        else if (c == ']' && --depth == 0) { i++; break; }
                    }
                }
                else if (text[i] == '#')
                {
                    int nl = text.IndexOf('\n', i + 1);
                    i = nl < 0 ? text.Length : nl + 1;
                }
                else break;
            }

            int paren = text.IndexOf('(', Math.Min(i, text.Length));
            if (paren <= i) return "unknownMethod";
            string[] tokens = text.Substring(i, paren - i).Trim().Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 0 ? tokens[tokens.Length - 1] : "unknownMethod";
        }

        private static string NaiveExtractMethodName(string source)
        {
            string text = (source ?? string.Empty).Replace("\r\n", "\n");
            int paren = text.IndexOf('(');
            if (paren <= 0) return "unknownMethod";
            int end = paren - 1;
            while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
            int start = end;
            while (start >= 0 && (char.IsLetterOrDigit(text[start]) || text[start] == '_')) start--;
            string token = text.Substring(start + 1, end - start);
            return string.IsNullOrEmpty(token) ? "unknownMethod" : token;
        }

        internal static string PrepareSource(string source, bool formatCode)
        {
            if (source == null) return null;
            var match = CDataWrapper.Match(source);
            string clean = match.Success ? match.Groups["body"].Value : source;
            if (!formatCode || string.IsNullOrWhiteSpace(clean))
                return clean;

            string normalized = clean.Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                lines[i] = lines[i].Replace("\t", "    ").TrimEnd();
            return string.Join("\n", lines).TrimEnd();
        }

        internal new static string IndentMethodSource(string source) =>
            ElementHandler<AxClass>.IndentMethodSource(source);

        private static bool IsInterfaceClass(AxClass cls)
        {
            if (cls == null) return false;
            if (cls.IsInterface) return true;
            var decl = XppSignature.ParseClassDeclaration(cls.Declaration);
            return decl != null && decl.IsInterface;
        }

        private static bool IsFinalClass(AxClass cls)
        {
            if (cls == null) return false;
            if (cls.IsFinal) return true;
            var decl = XppSignature.ParseClassDeclaration(cls.Declaration);
            return decl != null && decl.IsFinal;
        }

        private static OwnershipDecisionInput ExtractOwnershipDecision(IReadOnlyDictionary<string, object> parsed)
        {
            if (parsed == null || parsed.Count == 0)
                return null;
            string choice = ReadRequestString(parsed, "ownershipChoice");
            string reason = ReadRequestString(parsed, "ownershipReason");
            bool confirmUi = ReadRequestBool(parsed, "confirmSameModelExtension");
            if (string.IsNullOrWhiteSpace(choice) && string.IsNullOrWhiteSpace(reason) && !confirmUi)
                return null;
            return OwnershipDecisionInput.Parse(choice, reason, confirmUi);
        }

        private static string ReadRequestString(IReadOnlyDictionary<string, object> dict, string key)
        {
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    return kv.Value.ToString();
            }
            return null;
        }

        private static bool ReadRequestBool(IReadOnlyDictionary<string, object> dict, string key)
        {
            foreach (var kv in dict)
            {
                if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value == null)
                    continue;
                if (kv.Value is bool b) return b;
                if (bool.TryParse(kv.Value.ToString(), out bool parsed)) return parsed;
            }
            return false;
        }
    }
}
