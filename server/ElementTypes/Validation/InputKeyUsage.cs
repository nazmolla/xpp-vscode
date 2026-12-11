using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Web.Script.Serialization;
using XppVsCode.Server.Tools;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Finds request keys a handler ignored. Every key a handler looks up in a request object is recorded per object
    /// (<see cref="RecordLookup"/>, called by <c>PatchJsonReader</c>); after the handler applied the request, the keys of
    /// item objects (fields[], relations[], dataSources[].ranges[] ...) that were never looked up are reported, with the
    /// keys the handler does read plus the keys Tools.json documents for that position.
    /// Top-level keys, <c>properties</c> and <c>typedMetadata</c> are checked by <see cref="SchemaValidator"/> already.
    /// </summary>
    public static class InputKeyUsage
    {
        /// <summary>
        /// The one switch: false reports ignored keys as a WARNING in the result (the object is saved); true refuses the
        /// request before anything is saved. Flip once Tools.json documents every accepted key.
        /// </summary>
        public static readonly bool IgnoredKeysAreErrors = false;

        private const int MaxReported = 10;

        private sealed class Usage
        {
            public readonly HashSet<string> Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool Enumerated;
        }

        private static readonly ConditionalWeakTable<object, Usage> Lookups = new ConditionalWeakTable<object, Usage>();
        private static readonly HashSet<string> SchemaCheckedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "properties", "typedMetadata", "metadata"
        };

        /// <summary>A handler looked up <paramref name="key"/> in the request object <paramref name="dictionary"/>.</summary>
        public static void RecordLookup(object dictionary, string key)
        {
            if (dictionary == null || string.IsNullOrEmpty(key)) return;
            var usage = Lookups.GetValue(dictionary, _ => new Usage());
            lock (usage) usage.Keys.Add(key);
        }

        /// <summary>A handler read every key of <paramref name="dictionary"/> (e.g. a nested properties bag).</summary>
        public static void RecordEnumerated(object dictionary)
        {
            if (dictionary == null) return;
            var usage = Lookups.GetValue(dictionary, _ => new Usage());
            lock (usage) usage.Enumerated = true;
        }

        /// <summary>One line per ignored key ("fields[0].mandatry (allowed: ...)"), bounded; empty when none.</summary>
        public static IReadOnlyList<string> FindIgnored(IReadOnlyDictionary<string, object> request, bool isCreate)
        {
            var ignored = new List<KeyValuePair<string, string>>();          // (path, pattern)
            var readAt = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase); // pattern -> keys read there
            if (request == null) return Array.Empty<string>();

            foreach (var kv in request)
            {
                if (SchemaCheckedKeys.Contains(kv.Key)) continue;
                Walk(kv.Value, kv.Key, kv.Key, ignored, readAt, 0);
            }
            if (ignored.Count == 0) return Array.Empty<string>();

            string tool = isCreate ? "xpp_create_object" : "xpp_update_object";
            var lines = new List<string>();
            foreach (var item in ignored.Take(MaxReported))
            {
                var allowed = new SortedSet<string>(StringComparer.Ordinal);
                if (readAt.TryGetValue(item.Value, out var read)) allowed.UnionWith(read);
                allowed.UnionWith(DocumentedKeys(tool, item.Value));
                lines.Add(item.Key + (allowed.Count > 0 ? " (allowed: " + string.Join(", ", allowed) + ")" : ""));
            }
            if (ignored.Count > MaxReported) lines.Add("... and " + (ignored.Count - MaxReported) + " more");
            return lines;
        }

        /// <summary>The message part for ignored keys, or "" when there are none.</summary>
        public static string Report(IReadOnlyList<string> ignored) =>
            ignored == null || ignored.Count == 0 ? ""
            : (IgnoredKeysAreErrors ? "Unknown input keys (not applied): " : "WARNING - input keys NOT applied (unknown here): ")
              + string.Join("; ", ignored) + ". Check the spelling and where the key belongs (xpp_get_object_type_schema).";

        private static void Walk(object value, string path, string pattern, List<KeyValuePair<string, string>> ignored,
            Dictionary<string, HashSet<string>> readAt, int depth)
        {
            if (value == null || value is string || depth > 8) return;
            if (value is IDictionary<string, object> dict)
            {
                Usage usage;
                bool seen = Lookups.TryGetValue(dict, out usage);
                HashSet<string> keys = null;
                bool enumerated = false;
                if (seen) lock (usage) { keys = new HashSet<string>(usage.Keys, StringComparer.OrdinalIgnoreCase); enumerated = usage.Enumerated; }
                if (keys != null)
                {
                    if (!readAt.TryGetValue(pattern, out var at)) readAt[pattern] = at = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    at.UnionWith(keys);
                }
                foreach (var kv in dict)
                {
                    // Only objects a handler looked into: an object no handler read is a pass-through value.
                    if (seen && !enumerated && !keys.Contains(kv.Key))
                        ignored.Add(new KeyValuePair<string, string>(path + "." + kv.Key, pattern));
                    else if (!SchemaCheckedKeys.Contains(kv.Key))
                        Walk(kv.Value, path + "." + kv.Key, pattern + "." + kv.Key, ignored, readAt, depth + 1);
                }
                return;
            }
            if (value is IEnumerable list)
            {
                int i = 0;
                foreach (object item in list)
                    Walk(item, path + "[" + i++ + "]", pattern + "[]", ignored, readAt, depth + 1);
            }
        }

        private static Dictionary<string, object> _tools;

        /// <summary>The item keys Tools.json documents at <paramref name="pattern"/> (e.g. "dataSources[].ranges[]") for a tool.</summary>
        private static IEnumerable<string> DocumentedKeys(string tool, string pattern)
        {
            try
            {
                if (_tools == null)
                {
                    var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(McpToolRegistry.LoadDefinitions());
                    _tools = ((ArrayList)root["tools"]).Cast<Dictionary<string, object>>()
                        .Where(t => t.ContainsKey("name"))
                        .GroupBy(t => (string)t["name"]).ToDictionary(g => g.Key, g => (object)g.First());
                }
                if (!_tools.TryGetValue(tool, out object def)) return Array.Empty<string>();
                object node = Get(Get(def, "inputSchema"), "properties");
                // "dataSources[].ranges[]" -> properties.dataSources.items.properties.ranges.items.properties
                foreach (string segment in pattern.Split('.'))
                {
                    string name = segment.TrimEnd('[', ']');
                    node = Get(node, name);
                    for (string rest = segment.Substring(name.Length); rest.StartsWith("[]", StringComparison.Ordinal); rest = rest.Substring(2))
                        node = Get(node, "items");
                    node = Get(node, "properties");
                    if (node == null) return Array.Empty<string>();
                }
                return node is Dictionary<string, object> props ? props.Keys.ToList() : (IEnumerable<string>)Array.Empty<string>();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static object Get(object node, string key) =>
            node is Dictionary<string, object> d && d.TryGetValue(key, out object v) ? v : null;
    }
}
