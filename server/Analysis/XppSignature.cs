using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace XppVsCode.Server.Analysis
{
    /// <summary>A class or interface header parsed from AxClass.Declaration.</summary>
    public sealed class XppClassDeclaration
    {
        public string Name;
        public bool IsInterface;
        public HashSet<string> Modifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Extends;
        public List<string> Implements = new List<string>();
        public List<string> Attributes = new List<string>();

        public bool IsFinal => Modifiers.Contains("final");
        public bool IsAbstract => Modifiers.Contains("abstract");
        public string Access => new[] { "private", "protected", "internal", "public" }.FirstOrDefault(Modifiers.Contains) ?? "public";

        public bool HasAttribute(string name, string argument = null) => XppSignature.MatchesAttribute(Attributes, name, argument);
    }

    /// <summary>A method's header as declared in X++: modifiers, return type, parameter types and attributes.</summary>
    public sealed class XppSignature
    {
        private static readonly Regex Header = new Regex(
            @"^(?<mods>(?:(?:public|protected|private|internal|static|final|abstract|client|server|display|edit|delegate|extern)\s+)*)(?<ret>[\w.]+(?:\s*\[\s*\])?)\s+(?<name>\w+)\s*\((?<params>.*)\)\s*$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ClassHeader = new Regex(
            @"^(?<mods>(?:(?:public|protected|private|internal|static|final|abstract)\s+)*)(?<kind>class|interface)\s+(?<name>\w+)(?:\s+extends\s+(?<ext>\w+))?(?:\s+implements\s+(?<impl>[\w\s,]+))?\s*$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Attribute = new Regex(@"^\s*\[(?<a>(?:[^\[\]]|\[[^\]]*\])*)\]", RegexOptions.Compiled);

        public string Name;
        public HashSet<string> Modifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string ReturnType;
        public List<string> ParameterTypes = new List<string>();
        public List<string> ParameterNames = new List<string>();
        public List<string> Attributes = new List<string>();

        public bool IsStatic => Modifiers.Contains("static");
        public bool IsFinal => Modifiers.Contains("final");
        public bool IsAbstract => Modifiers.Contains("abstract");
        public bool IsDelegate => Modifiers.Contains("delegate");
        public string Access => new[] { "private", "protected", "internal", "public" }.FirstOrDefault(Modifiers.Contains) ?? "public";

        /// <summary>The header of a method's source (doc comments and attributes before it), or null when it can't be read.</summary>
        public static XppSignature Parse(string source)
        {
            if (string.IsNullOrEmpty(source)) return null;
            int brace = IndexOfOutsideQuotesAndComments(source, '{');
            string head = StripComments(brace < 0 ? source : source.Substring(0, brace)).Trim();
            var signature = new XppSignature();
            Match attribute;
            while ((attribute = Attribute.Match(head)).Success)
            {
                signature.Attributes.AddRange(SplitTopLevel(attribute.Groups["a"].Value).Select(a => a.Trim()).Where(a => a.Length > 0));
                head = head.Substring(attribute.Length).Trim();
            }
            var m = Header.Match(head);
            if (!m.Success) return null;
            signature.Name = m.Groups["name"].Value;
            foreach (string mod in Regex.Split(m.Groups["mods"].Value.Trim(), @"\s+").Where(s => s.Length > 0))
                signature.Modifiers.Add(mod);
            signature.ReturnType = Normalize(m.Groups["ret"].Value);
            foreach (string parameter in SplitTopLevel(m.Groups["params"].Value).Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                string declaration = TopLevelBefore(parameter, '=').Trim();
                declaration = Regex.Replace(declaration, @"^(?:byref|out)\s+", "", RegexOptions.IgnoreCase);
                int lastSpace = declaration.LastIndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                if (lastSpace < 0)
                {
                    signature.ParameterTypes.Add(Normalize(declaration));
                    signature.ParameterNames.Add("");
                }
                else
                {
                    signature.ParameterTypes.Add(Normalize(declaration.Substring(0, lastSpace)));
                    signature.ParameterNames.Add(declaration.Substring(lastSpace + 1).Trim());
                }
            }
            return signature;
        }

        /// <summary>Parses a class or interface header from AxClass.Declaration.</summary>
        public static XppClassDeclaration ParseClassDeclaration(string declaration)
        {
            if (string.IsNullOrEmpty(declaration)) return null;
            int brace = IndexOfOutsideQuotesAndComments(declaration, '{');
            string head = StripComments(brace < 0 ? declaration : declaration.Substring(0, brace)).Trim();
            var cls = new XppClassDeclaration();
            Match attribute;
            while ((attribute = Attribute.Match(head)).Success)
            {
                cls.Attributes.AddRange(SplitTopLevel(attribute.Groups["a"].Value).Select(a => a.Trim()).Where(a => a.Length > 0));
                head = head.Substring(attribute.Length).Trim();
            }
            var m = ClassHeader.Match(head);
            if (!m.Success) return null;
            cls.Name = m.Groups["name"].Value;
            cls.IsInterface = string.Equals(m.Groups["kind"].Value, "interface", StringComparison.OrdinalIgnoreCase);
            foreach (string mod in Regex.Split(m.Groups["mods"].Value.Trim(), @"\s+").Where(s => s.Length > 0))
                cls.Modifiers.Add(mod);
            cls.Extends = m.Groups["ext"].Success ? m.Groups["ext"].Value.Trim() : null;
            if (m.Groups["impl"].Success)
                cls.Implements.AddRange(m.Groups["impl"].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0));
            return cls;
        }

        public static XppTarget ParseExtensionOf(string declaration) => XppTarget.ParseExtensionOf(declaration);
        public static IEnumerable<XppTarget> ParseEventHandlers(XppSignature signature) => XppTarget.ParseEventHandlers(signature);
        public static IEnumerable<XppTarget> ParseEventHandlers(string methodSource) => XppTarget.ParseEventHandlers(methodSource);

        /// <summary>True when the attribute list has the attribute (with "Attribute" suffix or not), e.g. Wrappable(false).</summary>
        public bool HasAttribute(string name, string argument = null) => MatchesAttribute(Attributes, name, argument);

        /// <summary>Evaluates boolean X++ attributes such as [Hookable], [Hookable(true)], [Hookable(false)]; null when absent.</summary>
        public bool? GetBooleanAttribute(string name)
        {
            foreach (string a in Attributes)
            {
                var m = Regex.Match(a, @"^(\w+?)(?:Attribute)?\s*(?:\((.*)\))?$", RegexOptions.Singleline);
                if (!m.Success || !string.Equals(m.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!m.Groups[2].Success || string.IsNullOrWhiteSpace(m.Groups[2].Value)) return true;
                string arg = m.Groups[2].Value.Trim();
                if (string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(arg, "false", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return null;
        }

        internal static bool MatchesAttribute(IEnumerable<string> attributes, string name, string argument)
        {
            foreach (string a in attributes ?? Enumerable.Empty<string>())
            {
                var m = Regex.Match(a, @"^(\w+?)(?:Attribute)?\s*(?:\((.*)\))?$", RegexOptions.Singleline);
                if (!m.Success || !string.Equals(m.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (argument == null || string.Equals(m.Groups[2].Value.Trim(), argument, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>Why a wrapper's signature no longer matches its target, or null when it matches.</summary>
        public static string Difference(XppSignature wrapper, XppSignature target)
        {
            if (wrapper.IsStatic != target.IsStatic) return target.IsStatic ? "the method is now static" : "the method is no longer static";
            if (!string.Equals(wrapper.ReturnType, target.ReturnType, StringComparison.OrdinalIgnoreCase))
                return "it now returns " + target.ReturnType + " (the wrapper returns " + wrapper.ReturnType + ")";
            if (wrapper.ParameterTypes.Count != target.ParameterTypes.Count)
                return "it now takes " + target.ParameterTypes.Count + " parameter(s) (" + string.Join(", ", target.ParameterTypes) + "), the wrapper " + wrapper.ParameterTypes.Count;
            for (int i = 0; i < wrapper.ParameterTypes.Count; i++)
                if (!string.Equals(wrapper.ParameterTypes[i], target.ParameterTypes[i], StringComparison.OrdinalIgnoreCase))
                    return "parameter " + (i + 1) + " is now " + target.ParameterTypes[i] + " (the wrapper has " + wrapper.ParameterTypes[i] + ")";
            return null;
        }

        internal static string StripComments(string text)
        {
            var sb = new StringBuilder(text.Length);
            bool inQuote = false;
            char quoteChar = '\0';
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuote)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
                    if (c == quoteChar)
                    {
                        if (i + 1 < text.Length && text[i + 1] == quoteChar) { sb.Append(text[++i]); continue; }
                        inQuote = false;
                    }
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    inQuote = true;
                    quoteChar = c;
                    sb.Append(c);
                }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    sb.Append('\n');
                }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 1;
                    sb.Append(' ');
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static int IndexOfOutsideQuotesAndComments(string text, char target)
        {
            bool inQuote = false;
            char quoteChar = '\0';
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuote)
                {
                    if (c == '\\' && i + 1 < text.Length) { i++; continue; }
                    if (c == quoteChar)
                    {
                        if (i + 1 < text.Length && text[i + 1] == quoteChar) { i++; continue; }
                        inQuote = false;
                    }
                    continue;
                }
                if (c == '\'' || c == '"') { inQuote = true; quoteChar = c; }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                }
                else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 1;
                }
                else if (c == target) return i;
            }
            return -1;
        }

        private static string Normalize(string type) => Regex.Replace(type, @"\s+", "");

        internal static IEnumerable<string> SplitTopLevel(string text)
        {
            int depth = 0, start = 0;
            bool quoted = false;
            char quote = '\0';
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted) { if (c == quote) quoted = false; continue; }
                if (c == '"' || c == '\'') { quoted = true; quote = c; }
                else if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;
                else if (c == ',' && depth == 0) { yield return text.Substring(start, i - start); start = i + 1; }
            }
            yield return text.Substring(start);
        }

        private static string TopLevelBefore(string text, char separator)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;
                else if (c == separator && depth == 0) return text.Substring(0, i);
            }
            return text;
        }
    }

    /// <summary>What an extension class or event handler points at: [ExtensionOf(...)], [Pre/PostHandlerFor(...)], [SubscribesTo(...)], [*EventHandler(...)].</summary>
    public sealed class XppTarget
    {
        private static readonly Dictionary<string, (string CanonicalKind, string ObjectType, int ArgCount)> TargetIntrinsics =
            new Dictionary<string, (string, string, int)>(StringComparer.OrdinalIgnoreCase)
            {
                ["classStr"] = ("classStr", "AxClass", 1),
                ["tableStr"] = ("tableStr", "AxTable", 1),
                ["formStr"] = ("formStr", "AxForm", 1),
                ["viewStr"] = ("viewStr", "AxView", 1),
                ["dataEntityViewStr"] = ("dataEntityViewStr", "AxDataEntityView", 1),
                ["mapStr"] = ("mapStr", "AxMap", 1),
                ["queryStr"] = ("queryStr", "AxQuery", 1),
                ["formDataSourceStr"] = ("formDataSourceStr", "AxForm", 2),
                ["formControlStr"] = ("formControlStr", "AxForm", 2),
                ["dataEntityDataSourceStr"] = ("dataEntityDataSourceStr", "AxDataEntityView", 2),
                ["formDataFieldStr"] = ("formDataFieldStr", "AxForm", 3),
            };

        private static readonly Dictionary<string, (string CanonicalAttr, string ExpectedIntrinsic, string ExpectedEventEnum)> TypedEventHandlers =
            new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["DataEventHandler"] = ("DataEventHandler", "tableStr", "DataEventType"),
                ["FormEventHandler"] = ("FormEventHandler", "formStr", "FormEventType"),
                ["FormDataSourceEventHandler"] = ("FormDataSourceEventHandler", "formDataSourceStr", "FormDataSourceEventType"),
                ["FormDataFieldEventHandler"] = ("FormDataFieldEventHandler", "formDataFieldStr", "FormDataFieldEventType"),
                ["FormControlEventHandler"] = ("FormControlEventHandler", "formControlStr", "FormControlEventType"),
            };

        private static readonly Regex RawExtensionOfCheck = new Regex(
            @"\bExtensionOf(?:Attribute)?\s*\(",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ExtensionOfCall = new Regex(
            @"^\s*ExtensionOf(?:Attribute)?\s*\(\s*(?<kind>\w+)\s*\((?<args>[^()]*)\)\s*\)\s*$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MethodOrDelegateHandler = new Regex(
            @"^\s*(?<attr>PreHandlerFor|PostHandlerFor|SubscribesTo)(?:Attribute)?\s*\(\s*(?<kind>\w+)\s*\((?<targs>[^()]*)\)\s*,\s*(?<mkind>\w+)\s*\((?<margs>[^()]*)\)\s*\)\s*$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex FrameworkEventHandler = new Regex(
            @"^\s*(?<attr>DataEventHandler|FormEventHandler|FormDataSourceEventHandler|FormDataFieldEventHandler|FormControlEventHandler)(?:Attribute)?\s*\(\s*(?<kind>\w+)\s*\((?<targs>[^()]*)\)\s*,\s*(?<enumType>\w+)\s*::\s*(?<ev>\w+)\s*\)\s*$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AnyHandlerPrefix = new Regex(
            @"^\s*(?<attr>PreHandlerFor|PostHandlerFor|SubscribesTo|DataEventHandler|FormEventHandler|FormDataSourceEventHandler|FormDataFieldEventHandler|FormControlEventHandler)(?:Attribute)?\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string Kind;             // classStr, tableStr, formStr, formDataSourceStr, formControlStr, formDataFieldStr, dataEntityViewStr, dataEntityDataSourceStr, viewStr, mapStr, queryStr
        public string Element;          // Root element name
        public string Member;           // Data source or control for sub-element targets; method or delegate for Pre/Post/SubscribesTo
        public string SubMember;        // Field name for formDataFieldStr
        public string Attribute;        // ExtensionOf, PreHandlerFor, PostHandlerFor, SubscribesTo, DataEventHandler, FormEventHandler, FormDataSourceEventHandler, FormDataFieldEventHandler, FormControlEventHandler
        public string MemberIntrinsic;  // methodStr, staticMethodStr, tableMethodStr, delegateStr, staticDelegateStr, ...
        public string EventEnumType;    // DataEventType, FormEventType, FormDataSourceEventType, FormDataFieldEventType, FormControlEventType
        public string EventTypeName;    // Inserting, Clicked, Initialized, ...
        public XppSignature HandlerSignature;

        /// <summary>Sub-element name (data source or control) when Kind targets a nested form or data-entity sub-element.</summary>
        public string SubElement => IsSubElementKind(Kind) ? Member : null;

        /// <summary>Field name when Kind is formDataFieldStr(Form, Ds, Field).</summary>
        public string Field => SubMember;

        /// <summary>D365FO root metadata type (AxClass, AxTable, AxForm, AxView, AxDataEntityView, AxMap, AxQuery) for Kind.</summary>
        public string ObjectType =>
            !string.IsNullOrEmpty(Kind) && TargetIntrinsics.TryGetValue(Kind, out var info) ? info.ObjectType : null;

        /// <summary>Parameter types of the handler method when parsed from a method signature.</summary>
        public IReadOnlyList<string> ParameterTypes =>
            HandlerSignature != null ? (IReadOnlyList<string>)HandlerSignature.ParameterTypes : Array.Empty<string>();

        private static bool IsSubElementKind(string kind) =>
            string.Equals(kind, "formDataSourceStr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "formControlStr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "formDataFieldStr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "dataEntityDataSourceStr", StringComparison.OrdinalIgnoreCase);

        public static XppTarget ParseExtensionOf(string declaration) =>
            TryParseExtensionOf(declaration, out var target, out _) ? target : null;

        public static bool TryParseExtensionOf(string declaration, out XppTarget target, out string error)
        {
            target = null;
            error = null;
            if (string.IsNullOrEmpty(declaration)) return false;

            var cls = XppSignature.ParseClassDeclaration(declaration);
            IEnumerable<string> attrs = cls?.Attributes;
            if (attrs == null)
            {
                string stripped = XppSignature.StripComments(declaration);
                var list = new List<string>();
                foreach (Match block in Regex.Matches(stripped, @"\[(?<a>(?:[^\[\]]|\[[^\]]*\])*)\]"))
                    list.AddRange(XppSignature.SplitTopLevel(block.Groups["a"].Value).Select(s => s.Trim()).Where(s => s.Length > 0));
                attrs = list;
            }

            foreach (string attr in attrs)
            {
                if (!RawExtensionOfCheck.IsMatch(attr)) continue;
                var m = ExtensionOfCall.Match(attr);
                if (!m.Success)
                {
                    error = "Malformed [ExtensionOf(...)] attribute: '" + attr + "'.";
                    return false;
                }
                string rawKind = m.Groups["kind"].Value;
                if (!TargetIntrinsics.TryGetValue(rawKind, out var info))
                {
                    error = "Unsupported [ExtensionOf] intrinsic '" + rawKind + "'. Supported intrinsics: "
                        + string.Join(", ", TargetIntrinsics.Keys) + ".";
                    return false;
                }
                var args = m.Groups["args"].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                if (args.Length != info.ArgCount || args.Any(a => !Regex.IsMatch(a, @"^\w+$")))
                {
                    error = "Intrinsic '" + info.CanonicalKind + "' requires " + info.ArgCount + " identifier argument(s), got: '" + m.Groups["args"].Value.Trim() + "'.";
                    return false;
                }
                target = new XppTarget
                {
                    Attribute = "ExtensionOf",
                    Kind = info.CanonicalKind,
                    Element = args[0],
                    Member = args.Length >= 2 ? args[1] : null,
                    SubMember = args.Length >= 3 ? args[2] : null,
                };
                return true;
            }

            return false;
        }

        /// <summary>Event handler subscriptions in a method's attributes (kept for backward compatibility).</summary>
        public static IEnumerable<XppTarget> ParseHandlers(XppSignature signature) => ParseEventHandlers(signature);

        /// <summary>All event handler attributes in a method source string.</summary>
        public static IEnumerable<XppTarget> ParseEventHandlers(string methodSource) =>
            ParseEventHandlers(XppSignature.Parse(methodSource));

        /// <summary>All event handler subscriptions in a method's attributes.</summary>
        public static IEnumerable<XppTarget> ParseEventHandlers(XppSignature signature) =>
            ParseEventHandlersWithDiagnostics(signature, out _);

        /// <summary>Parses all event handler attributes on a method signature and reports any malformed handler attributes.</summary>
        public static List<XppTarget> ParseEventHandlersWithDiagnostics(XppSignature signature, out List<string> malformedErrors)
        {
            malformedErrors = new List<string>();
            var results = new List<XppTarget>();
            if (signature?.Attributes == null) return results;

            foreach (string attribute in signature.Attributes)
            {
                var mh = MethodOrDelegateHandler.Match(attribute);
                if (mh.Success)
                {
                    string rawAttr = mh.Groups["attr"].Value;
                    string canonicalAttr = rawAttr.StartsWith("Pre", StringComparison.OrdinalIgnoreCase) ? "PreHandlerFor"
                        : rawAttr.StartsWith("Post", StringComparison.OrdinalIgnoreCase) ? "PostHandlerFor"
                        : "SubscribesTo";
                    string rawKind = mh.Groups["kind"].Value;
                    if (!TargetIntrinsics.TryGetValue(rawKind, out var tInfo))
                    {
                        malformedErrors.Add("Unsupported target intrinsic '" + rawKind + "' in [" + canonicalAttr + "].");
                        continue;
                    }
                    var tArgs = mh.Groups["targs"].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    var mArgs = mh.Groups["margs"].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    if (tArgs.Length != tInfo.ArgCount || tArgs.Any(a => !Regex.IsMatch(a, @"^\w+$")) || mArgs.Length < 2 || !Regex.IsMatch(mArgs[mArgs.Length - 1], @"^\w+$"))
                    {
                        malformedErrors.Add("Invalid intrinsic arguments in [" + attribute + "].");
                        continue;
                    }
                    results.Add(new XppTarget
                    {
                        Attribute = canonicalAttr,
                        Kind = tInfo.CanonicalKind,
                        Element = tArgs[0],
                        Member = mArgs[mArgs.Length - 1],
                        SubMember = tArgs.Length >= 2 ? tArgs[1] : null,
                        MemberIntrinsic = mh.Groups["mkind"].Value,
                        HandlerSignature = signature,
                    });
                    continue;
                }

                var fh = FrameworkEventHandler.Match(attribute);
                if (fh.Success)
                {
                    string rawAttr = fh.Groups["attr"].Value;
                    var hInfo = TypedEventHandlers[rawAttr];
                    string rawKind = fh.Groups["kind"].Value;
                    if (!TargetIntrinsics.TryGetValue(rawKind, out var tInfo)
                        || !string.Equals(tInfo.CanonicalKind, hInfo.ExpectedIntrinsic, StringComparison.OrdinalIgnoreCase))
                    {
                        malformedErrors.Add("[" + hInfo.CanonicalAttr + "] requires " + hInfo.ExpectedIntrinsic + "(...), got '" + rawKind + "'.");
                        continue;
                    }
                    var tArgs = fh.Groups["targs"].Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    if (tArgs.Length != tInfo.ArgCount || tArgs.Any(a => !Regex.IsMatch(a, @"^\w+$")))
                    {
                        malformedErrors.Add("Intrinsic '" + tInfo.CanonicalKind + "' in [" + hInfo.CanonicalAttr + "] requires " + tInfo.ArgCount + " identifier argument(s).");
                        continue;
                    }
                    results.Add(new XppTarget
                    {
                        Attribute = hInfo.CanonicalAttr,
                        Kind = tInfo.CanonicalKind,
                        Element = tArgs[0],
                        Member = tArgs.Length >= 2 ? tArgs[1] : null,
                        SubMember = tArgs.Length >= 3 ? tArgs[2] : null,
                        EventEnumType = fh.Groups["enumType"].Value,
                        EventTypeName = fh.Groups["ev"].Value,
                        HandlerSignature = signature,
                    });
                    continue;
                }

                if (AnyHandlerPrefix.IsMatch(attribute))
                    malformedErrors.Add("Malformed event handler attribute: [" + attribute + "].");
            }

            return results;
        }

        /// <summary>True when a Chain of Command method calls next on itself.</summary>
        public static bool IsWrapper(string methodSource, string name) =>
            !string.IsNullOrEmpty(methodSource) && Regex.IsMatch(XppSignature.StripComments(methodSource), @"\bnext\s+" + Regex.Escape(name) + @"\s*\(", RegexOptions.IgnoreCase);
    }
}
