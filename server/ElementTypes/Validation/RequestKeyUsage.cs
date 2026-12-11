using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// A request object (JSON object of a tool request) that remembers which of its keys a handler looked up
    /// (<c>PatchJsonReader</c> records them), so the keys nobody read can be reported after the handler applied the request.
    /// The record lives on the request object itself: it ends with the request.
    /// </summary>
    public sealed class KeyUsageDictionary : Dictionary<string, object>
    {
        private readonly object _gate = new object();
        private readonly HashSet<string> _keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _used;
        private bool _enumerated;

        public KeyUsageDictionary(IEqualityComparer<string> comparer) : base(comparer)
        {
        }

        /// <summary>A handler looked up <paramref name="key"/>.</summary>
        public void RecordLookup(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_gate) { _used = true; _keys.Add(key); }
        }

        /// <summary>A handler read every key (e.g. a nested properties bag).</summary>
        public void MarkEnumerated()
        {
            lock (_gate) { _used = true; _enumerated = true; }
        }

        /// <summary>False when no handler looked into this object (a pass-through value).</summary>
        internal bool TryGetUsage(out HashSet<string> keys, out bool enumerated)
        {
            lock (_gate)
            {
                keys = _used ? new HashSet<string>(_keys, StringComparer.OrdinalIgnoreCase) : null;
                enumerated = _enumerated;
                return _used;
            }
        }
    }

    /// <summary>Request keys a handler ignored.</summary>
    public interface IRequestKeyUsage
    {
        /// <summary>
        /// False reports ignored keys as a WARNING in the result (the object is saved); true refuses the request before
        /// anything is saved.
        /// </summary>
        bool IgnoredKeysAreErrors { get; }

        /// <summary>The request with every nested JSON object replaced by a <see cref="KeyUsageDictionary"/> (same keys, values and comparer).</summary>
        IReadOnlyDictionary<string, object> Track(IReadOnlyDictionary<string, object> request);

        /// <summary>One line per ignored key ("fields[0].mandatry (allowed: ...)"), bounded; empty when none.</summary>
        IReadOnlyList<string> FindIgnored(IReadOnlyDictionary<string, object> request, bool isCreate);

        /// <summary>The message part for ignored keys, or "" when there are none.</summary>
        string Report(IReadOnlyList<string> ignored);
    }

    /// <summary>
    /// Finds request keys a handler ignored. Every key a handler looks up in a tracked request object is recorded on that
    /// object; after the handler applied the request, the keys of item objects (fields[], relations[], dataSources[].ranges[] ...)
    /// that were never looked up are reported, with the keys the handler does read plus the keys Tools.json documents for
    /// that position. Top-level keys, <c>properties</c> and <c>typedMetadata</c> are checked by <see cref="SchemaValidator"/> already.
    /// </summary>
    public sealed class RequestKeyUsage : IRequestKeyUsage
    {
        private const int MaxReported = 10;
        private const int MaxTrackDepth = 64;

        private static readonly HashSet<string> SchemaCheckedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "properties", "typedMetadata", "metadata"
        };

        private readonly Lazy<Dictionary<string, object>> _tools;

        /// <param name="toolDefinitions">Tools.json (the documented keys per tool).</param>
        /// <param name="ignoredKeysAreErrors">True refuses the request (Tools.json documents every key the handlers read).</param>
        public RequestKeyUsage(Func<string> toolDefinitions, bool ignoredKeysAreErrors = false)
        {
            if (toolDefinitions == null) throw new ArgumentNullException(nameof(toolDefinitions));
            IgnoredKeysAreErrors = ignoredKeysAreErrors;
            _tools = new Lazy<Dictionary<string, object>>(() => LoadTools(toolDefinitions));
        }

        public bool IgnoredKeysAreErrors { get; }

        public IReadOnlyDictionary<string, object> Track(IReadOnlyDictionary<string, object> request)
        {
            if (request == null) return null;
            var tracked = new Dictionary<string, object>((request as Dictionary<string, object>)?.Comparer ?? StringComparer.Ordinal);
            foreach (var kv in request) tracked[kv.Key] = TrackValue(kv.Value, 0);
            return tracked;
        }

        private static object TrackValue(object value, int depth)
        {
            if (value == null || value is string || depth > MaxTrackDepth) return value;
            if (value is Dictionary<string, object> dict)
            {
                var copy = new KeyUsageDictionary(dict.Comparer);
                foreach (var kv in dict) copy[kv.Key] = TrackValue(kv.Value, depth + 1);
                return copy;
            }
            if (value is object[] array)
            {
                var copy = new object[array.Length];
                for (int i = 0; i < array.Length; i++) copy[i] = TrackValue(array[i], depth + 1);
                return copy;
            }
            if (value is ArrayList list)
            {
                var copy = new ArrayList(list.Count);
                foreach (object item in list) copy.Add(TrackValue(item, depth + 1));
                return copy;
            }
            return value;
        }

        /// <summary>One line per ignored key ("fields[0].mandatry (allowed: ...)"), bounded; empty when none.</summary>
        public IReadOnlyList<string> FindIgnored(IReadOnlyDictionary<string, object> request, bool isCreate)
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
        public string Report(IReadOnlyList<string> ignored) =>
            ignored == null || ignored.Count == 0 ? ""
            : (IgnoredKeysAreErrors ? "Unknown input keys (not applied): " : "WARNING - input keys NOT applied (unknown here): ")
              + string.Join("; ", ignored) + ". Check the spelling and where the key belongs (xpp_get_object_type_schema).";

        private static void Walk(object value, string path, string pattern, List<KeyValuePair<string, string>> ignored,
            Dictionary<string, HashSet<string>> readAt, int depth)
        {
            if (value == null || value is string || depth > 8) return;
            if (value is IDictionary<string, object> dict)
            {
                HashSet<string> keys = null;
                bool enumerated = false;
                bool seen = dict is KeyUsageDictionary tracked && tracked.TryGetUsage(out keys, out enumerated);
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

        private static Dictionary<string, object> LoadTools(Func<string> toolDefinitions)
        {
            try
            {
                var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(toolDefinitions());
                return ((ArrayList)root["tools"]).Cast<Dictionary<string, object>>()
                    .Where(t => t.ContainsKey("name"))
                    .GroupBy(t => (string)t["name"]).ToDictionary(g => g.Key, g => (object)g.First());
            }
            catch
            {
                return new Dictionary<string, object>();
            }
        }

        /// <summary>The item keys Tools.json documents at <paramref name="pattern"/> (e.g. "dataSources[].ranges[]") for a tool.</summary>
        private IEnumerable<string> DocumentedKeys(string tool, string pattern)
        {
            try
            {
                if (!_tools.Value.TryGetValue(tool, out object def)) return Array.Empty<string>();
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
