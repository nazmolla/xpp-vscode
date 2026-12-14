using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.Conformance
{
    /// <summary>
    /// Reads every element of a model through the metadata API (each type's handler lists, reads and saves it), runs the
    /// conformance rules on it and reports the findings; the fix mode applies the safe fixes and saves through the same
    /// metadata provider, one element at a time, under the write policy, the agent's scope and its checkpoint.
    /// </summary>
    internal sealed class ModelConformanceChecker : IModelConformanceChecker
    {
        private const int DefaultMaxFindings = 50;
        private const int MaxFindingsLimit = 500;
        private const int MaxMessageChars = 600;
        private const int DefaultBudgetSeconds = 90;
        // Microsoft's validators take seconds per form, report or entity extension: keep each call well inside client timeouts.
        private const int DefaultPlatformBudgetSeconds = 45;

        private readonly IElementTypeRegistry _registry;
        private readonly IReadOnlyList<IConformanceRule> _rules;
        private readonly IMetadataCore _core;
        private readonly IWritePolicy _policy;
        private readonly IAgentSession _agentWrites;

        /// <param name="agentWrites">The agent's scope and checkpoints; null outside the agent's (MCP) server process.</param>
        public ModelConformanceChecker(
            IElementTypeRegistry registry,
            IReadOnlyList<IConformanceRule> rules,
            IMetadataCore core,
            IWritePolicy policy,
            IAgentSession agentWrites)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _agentWrites = agentWrites;
        }

        private sealed class Request
        {
            public string Model;
            public List<string> ObjectTypes = new List<string>();
            public HashSet<string> ObjectNames;
            public string Severity;
            public string Rule;
            public int Offset;
            public int MaxFindings = DefaultMaxFindings;
            public int MaxObjectsPerType = int.MaxValue;
            public int BudgetSeconds = DefaultBudgetSeconds;
            /// <summary>Resume after this element ("AxType/Name"), as returned in continueAfter by an incomplete check.</summary>
            public string ContinueAfter;
            public string Select;
            public bool Debug;
            public bool Platform;
            public List<Dictionary<string, object>> Fixes = new List<Dictionary<string, object>>();
        }

        private sealed class ScanResult
        {
            public readonly List<ConformanceFinding> Findings = new List<ConformanceFinding>();
            public int Objects;
            public readonly Dictionary<string, int> ObjectsByType = new Dictionary<string, int>(StringComparer.Ordinal);
            public bool Complete = true;
            /// <summary>The last element checked when the time budget ran out ("AxType/Name").</summary>
            public string StoppedAfter;
            /// <summary>Seconds spent per rule and per object type (debug).</summary>
            public readonly Dictionary<string, double> Seconds = new Dictionary<string, double>(StringComparer.Ordinal);

            public void Add(string key, TimeSpan elapsed) =>
                Seconds[key] = Math.Round((Seconds.TryGetValue(key, out double s) ? s : 0) + elapsed.TotalSeconds, 2);
        }

        public string CheckJson(string body)
        {
            var json = Serializer();
            var request = Parse(body);
            string error = Prepare(request, out var handlers);
            if (error != null) return Failure(json, error);

            var scan = Scan(request, handlers, null);
            var all = scan.Findings
                .OrderBy(f => f.Severity)
                .ThenBy(f => f.ObjectType, StringComparer.Ordinal)
                .ThenBy(f => f.ObjectName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var filtered = all.Where(f => Matches(f, request)).ToList();
            var page = filtered.Skip(request.Offset).Take(request.MaxFindings).ToList();
            int errors = all.Count(f => f.Severity == ConformanceSeverity.Error), warnings = all.Count - errors, safe = all.Count(f => f.SafeFix);

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["modelName"] = request.Model,
                ["customModel"] = _core.IsCustomModel(request.Model),
                ["objectsChecked"] = scan.Objects,
                ["complete"] = scan.Complete,
                ["continueAfter"] = scan.Complete ? null : scan.StoppedAfter,
                ["summary"] = new Dictionary<string, object>
                {
                    ["errors"] = errors,
                    ["warnings"] = warnings,
                    ["safeFixes"] = safe,
                    ["byRule"] = Count(all, f => f.Rule),
                    ["byType"] = Count(all, f => f.ObjectType),
                    ["objectsByType"] = scan.ObjectsByType,
                    ["seconds"] = request.Debug ? scan.Seconds : null,
                },
                ["total"] = filtered.Count,
                ["offset"] = request.Offset,
                ["nextOffset"] = request.Offset + page.Count < filtered.Count ? (object)(request.Offset + page.Count) : null,
                ["findings"] = page.Select(Describe).ToList(),
                ["message"] = scan.Objects + " element(s) of " + request.Model + " checked: " + errors + " error(s), " + warnings + " warning(s), "
                    + safe + " with a safe automatic fix." + (request.Platform ? "" : " Microsoft's metadata validators were not run (platform: true runs them; the build runs them too).") + (scan.Complete ? "" : " Stopped after " + request.BudgetSeconds + " s at " + scan.StoppedAfter + ": call again with the same arguments and continueAfter: '" + scan.StoppedAfter + "' to check the rest (findings are per call)."),
            });
        }

        public string FixJson(string body)
        {
            var json = Serializer();
            var request = Parse(body);
            string error = Prepare(request, out var handlers);
            if (error != null) return Failure(json, error);
            if (!_core.IsCustomModel(request.Model))
                return Failure(json, "Model '" + request.Model + "' is not a custom model: fixes are only applied to your own models.");
            bool all = string.Equals(request.Select, "safe", StringComparison.OrdinalIgnoreCase);
            if (!all && request.Fixes.Count == 0)
                return Failure(json, "Say which fixes to apply: select: 'safe' (every safe fix of the model) or fixes: [{ objectType, objectName, rule }].");
            if (!all)
                request.ObjectNames = new HashSet<string>(request.Fixes.Select(f => Str(f, "objectName")).Where(n => n != null), StringComparer.OrdinalIgnoreCase);

            ModelInfo model = _core.MetaService.GetModel(request.Model);
            var saveInfo = new ModelSaveInfo { Id = model.Id, Layer = model.Layer };
            var applied = new List<object>();
            var skipped = new List<object>();
            var manual = new List<object>();
            bool saved = false;
            ScanResult scan = null;
            try
            {
                scan = Scan(request, handlers, (handler, name, element, findings) =>
                {
                    var chosen = findings.Where(f => all ? Matches(f, request) : request.Fixes.Any(x => Selects(x, f))).ToList();
                    foreach (var f in chosen.Where(f => !f.SafeFix && !all))
                        manual.Add(new Dictionary<string, object> { ["objectType"] = f.ObjectType, ["objectName"] = f.ObjectName, ["rule"] = f.Rule, ["fix"] = f.Fix });
                    chosen = chosen.Where(f => f.SafeFix).ToList();
                    if (chosen.Count == 0) return;

                    string denial = _policy.EditDenial(handler.ObjectType, name) ?? _agentWrites?.AgentScopeDenial(handler.ObjectType, name);
                    if (denial != null)
                    {
                        skipped.Add(Skip(handler.ObjectType, name, denial));
                        return;
                    }

                    var before = new HashSet<string>(Problems(handler.CheckStored(element, request.Platform)), StringComparer.Ordinal);
                    var changes = new List<string>();
                    foreach (var f in chosen)
                        changes.Add(f.Apply());
                    var introduced = Problems(handler.CheckStored(element, request.Platform)).Where(p => !before.Contains(p)).ToList();
                    if (introduced.Count > 0)
                    {
                        skipped.Add(Skip(handler.ObjectType, name, "Not saved: the fix would make the element fail " + introduced[0]));
                        return;
                    }

                    _agentWrites?.BeforeAgentWrite(handler.ObjectType, name);
                    handler.SaveStored(element, saveInfo);
                    saved = true;
                    applied.Add(new Dictionary<string, object>
                    {
                        ["objectType"] = handler.ObjectType,
                        ["objectName"] = name,
                        ["rules"] = chosen.Select(f => f.Rule).Distinct().ToList(),
                        ["changes"] = changes,
                    });
                });
            }
            finally
            {
                if (saved)
                {
                    _core.ResetHost();
                    _core.InvalidateCaches();
                }
            }

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["modelName"] = request.Model,
                ["applied"] = applied,
                ["skipped"] = skipped,
                ["manual"] = manual.Take(MaxFindingsLimit).ToList(),
                ["message"] = "Fixed " + applied.Count + " element(s) of " + request.Model + (skipped.Count > 0 ? ", skipped " + skipped.Count : "")
                    + (manual.Count > 0 ? "; " + manual.Count + " selected finding(s) need a manual fix" : "") + "."
                    + (scan != null && !scan.Complete ? " Stopped after " + request.BudgetSeconds + " s at " + scan.StoppedAfter + ": call again with the same arguments and continueAfter: '" + scan.StoppedAfter + "' to fix the rest." : ""),
                ["complete"] = scan == null || scan.Complete,
                ["continueAfter"] = scan != null && !scan.Complete ? scan.StoppedAfter : null,
            });
        }

        /// <summary>Validates the request and picks the handlers of the requested types; null or the error.</summary>
        private string Prepare(Request request, out List<IElementHandler> handlers)
        {
            handlers = null;
            if (string.IsNullOrWhiteSpace(request.Model))
                return "modelName is required.";
            if (_core.MetaService?.GetModel(request.Model) == null)
                return "Model '" + request.Model + "' not found.";
            var all = _registry.All().Where(h => h.ObjectType != "AxLabelFile").OrderBy(h => h.ObjectType, StringComparer.Ordinal).ToList();
            if (request.ObjectTypes.Count == 0)
            {
                handlers = all;
                return null;
            }
            handlers = new List<IElementHandler>();
            foreach (string type in request.ObjectTypes)
            {
                var handler = all.FirstOrDefault(h => string.Equals(h.ObjectType, type, StringComparison.OrdinalIgnoreCase));
                if (handler == null)
                    return string.Equals(type, "AxLabelFile", StringComparison.OrdinalIgnoreCase)
                        ? "AxLabelFile is not checked: label files have no conformance rules (labels are checked by the build). Leave it out of objectTypes."
                        : "Unknown object type '" + type + "'. Use one of: " + string.Join(", ", all.Select(h => h.ObjectType)) + ".";
                handlers.Add(handler);
            }
            return null;
        }

        private ScanResult Scan(Request request, IReadOnlyList<IElementHandler> handlers, Action<IElementHandler, string, object, List<ConformanceFinding>> onObject)
        {
            var result = new ScanResult();
            var provider = _core.MetadataProvider;
            var clock = Stopwatch.StartNew();
            string resumeType = null, resumeName = null;
            if (!string.IsNullOrEmpty(request.ContinueAfter))
            {
                int slash = request.ContinueAfter.IndexOf('/');
                resumeType = slash > 0 ? request.ContinueAfter.Substring(0, slash) : request.ContinueAfter;
                resumeName = slash > 0 ? request.ContinueAfter.Substring(slash + 1) : null;
            }
            bool resumed = resumeType == null;
            string last = null;
            foreach (var handler in handlers)
            {
                if (!resumed && !string.Equals(handler.ObjectType, resumeType, StringComparison.OrdinalIgnoreCase)) continue;
                var names = handler.NamesInModel(request.Model)
                    .Where(n => request.ObjectNames == null || request.ObjectNames.Contains(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .Take(request.MaxObjectsPerType)
                    .ToList();
                if (!resumed)
                {
                    names = names.Where(n => resumeName == null || StringComparer.OrdinalIgnoreCase.Compare(n, resumeName) > 0).ToList();
                    resumed = true;
                }
                foreach (string name in names)
                {
                    if (clock.Elapsed.TotalSeconds > request.BudgetSeconds && last != null)
                    {
                        result.Complete = false;
                        result.StoppedAfter = last;
                        return result;
                    }
                    object element;
                    try { element = handler.ReadStoredCopy(name); }
                    catch (Exception ex) { Log.Write("Conformance: reading " + handler.ObjectType + " '" + name + "' failed: " + ex.Message); continue; }
                    if (element == null) continue;

                    var subject = new ConformanceSubject(handler.ObjectType, name, request.Model, element, provider, handler, request.Platform);
                    var started = clock.Elapsed;
                    var findings = Check(subject, result);
                    result.Add(handler.ObjectType, clock.Elapsed - started);
                    result.Objects++;
                    result.ObjectsByType[handler.ObjectType] = (result.ObjectsByType.TryGetValue(handler.ObjectType, out int n) ? n : 0) + 1;
                    result.Findings.AddRange(findings);
                    onObject?.Invoke(handler, name, element, findings);
                    last = handler.ObjectType + "/" + name;
                }
            }
            return result;
        }

        /// <summary>Every rule on one element; the save rules' findings that a specific rule reports with its fix are left out.</summary>
        private List<ConformanceFinding> Check(ConformanceSubject subject, ScanResult timing)
        {
            var findings = new List<ConformanceFinding>();
            foreach (var rule in _rules)
            {
                try
                {
                    var watch = Stopwatch.StartNew();
                    rule.Check(subject, findings);
                    timing.Add(rule.GetType().Name, watch.Elapsed);
                }
                catch (Exception ex)
                {
                    findings.Add(new ConformanceFinding("checker", ConformanceSeverity.Warning, "$",
                        "Rule " + string.Join("/", rule.Ids) + " could not check this element: " + MetaModelBridge.Cause(ex), null, "Check the element by hand."));
                }
            }
            var specific = findings.Where(f => !IsGeneric(f)).ToList();
            findings.RemoveAll(f => IsGeneric(f) && specific.Any(s => f.Path == s.Path || f.Path.StartsWith(s.Path + ".", StringComparison.Ordinal)
                || f.Path.StartsWith(s.Path + "[", StringComparison.Ordinal)));
            foreach (var f in findings)
            {
                f.ObjectType = subject.ObjectType;
                f.ObjectName = subject.ObjectName;
            }
            return findings;
        }

        private static bool IsGeneric(ConformanceFinding f) =>
            f.Rule == Rules.SaveRulesConformanceRule.SaveRules || f.Rule == Rules.SaveRulesConformanceRule.PlatformValidator;

        private static IEnumerable<string> Problems(StoredElementCheck check) =>
            check.RuleIssues.Select(i => i.Format()).Concat(check.PlatformErrors);

        private static bool Matches(ConformanceFinding f, Request request) =>
            (string.IsNullOrEmpty(request.Severity) || string.Equals(SeverityText(f.Severity), request.Severity, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(request.Rule) || string.Equals(f.Rule, request.Rule, StringComparison.OrdinalIgnoreCase));

        private static bool Selects(Dictionary<string, object> selection, ConformanceFinding f)
        {
            string type = Str(selection, "objectType"), name = Str(selection, "objectName"), rule = Str(selection, "rule");
            return string.Equals(name, f.ObjectName, StringComparison.OrdinalIgnoreCase)
                && (type == null || string.Equals(type, f.ObjectType, StringComparison.OrdinalIgnoreCase))
                && (rule == null || string.Equals(rule, f.Rule, StringComparison.OrdinalIgnoreCase));
        }

        private static Dictionary<string, object> Describe(ConformanceFinding f) => new Dictionary<string, object>
        {
            ["objectType"] = f.ObjectType,
            ["objectName"] = f.ObjectName,
            ["rule"] = f.Rule,
            ["severity"] = SeverityText(f.Severity),
            ["path"] = f.Path,
            ["message"] = Bound(f.Message),
            ["standard"] = f.Standard,
            ["fix"] = Bound(f.Fix),
            ["safeFix"] = f.SafeFix,
        };

        private static Dictionary<string, object> Skip(string type, string name, string reason) =>
            new Dictionary<string, object> { ["objectType"] = type, ["objectName"] = name, ["reason"] = Bound(reason) };

        private static string SeverityText(ConformanceSeverity s) => s == ConformanceSeverity.Error ? "error" : "warning";

        private static Dictionary<string, int> Count(IEnumerable<ConformanceFinding> findings, Func<ConformanceFinding, string> key) =>
            findings.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());

        private static string Bound(string text) =>
            text == null || text.Length <= MaxMessageChars ? text : text.Substring(0, MaxMessageChars) + "...";

        private static Request Parse(string body)
        {
            var values = Serializer().DeserializeObject(string.IsNullOrWhiteSpace(body) ? "{}" : body) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            var request = new Request
            {
                Model = Str(values, "modelName")?.Trim(),
                Severity = Str(values, "severity")?.Trim(),
                Rule = Str(values, "rule")?.Trim(),
                Select = Str(values, "select")?.Trim(),
                Debug = string.Equals(Str(values, "debug"), "true", StringComparison.OrdinalIgnoreCase),
                Platform = string.Equals(Str(values, "platform"), "true", StringComparison.OrdinalIgnoreCase),
                Offset = Math.Max(0, Int(values, "offset", 0)),
                MaxFindings = Math.Min(MaxFindingsLimit, Math.Max(1, Int(values, "maxFindings", DefaultMaxFindings))),
                MaxObjectsPerType = Math.Max(1, Int(values, "maxObjectsPerType", int.MaxValue)),
                BudgetSeconds = Math.Max(10, Int(values, "maxSeconds",
                    string.Equals(Str(values, "platform"), "true", StringComparison.OrdinalIgnoreCase) ? DefaultPlatformBudgetSeconds : DefaultBudgetSeconds)),
                ContinueAfter = Str(values, "continueAfter")?.Trim(),
            };
            request.ObjectTypes.AddRange(Strings(values, "objectTypes"));
            var names = Strings(values, "objectNames");
            if (names.Count > 0) request.ObjectNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            if (values.TryGetValue("fixes", out object fixes) && fixes is IEnumerable list && !(fixes is string))
                request.Fixes.AddRange(list.OfType<Dictionary<string, object>>().Where(f => Str(f, "objectName") != null));
            return request;
        }

        private static string Str(Dictionary<string, object> values, string key) =>
            values != null && values.TryGetValue(key, out object v) && v != null && !(v is IEnumerable && !(v is string)) ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;

        private static int Int(Dictionary<string, object> values, string key, int fallback) =>
            int.TryParse(Str(values, key), out int value) ? value : fallback;

        private static List<string> Strings(Dictionary<string, object> values, string key)
        {
            if (!values.TryGetValue(key, out object v) || v == null) return new List<string>();
            if (v is string s) return s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            return (v as IEnumerable)?.OfType<object>().Select(x => Convert.ToString(x)?.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
        }

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        private static string Failure(JavaScriptSerializer json, string message) =>
            json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = message });
    }
}
