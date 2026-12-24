using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace XppVsCode.Server.Analysis
{
    /// <summary>One platform change that breaks or changes existing X++ code (an entry of Resources/PlatformChanges.json).</summary>
    public sealed class PlatformChange
    {
        public string Id { get; set; }
        public string Version { get; set; }
        /// <summary>error: the code stops building; change: it builds but behaves differently.</summary>
        public string Severity { get; set; }
        public string Message { get; set; }
        public string Fix { get; set; }
        public string Source { get; set; }
        /// <summary>references (cross-reference target) or code (regular expression over the X++ code).</summary>
        public string DetectorKind { get; set; }
        /// <summary>references: the cross-reference path of the API, e.g. /Classes/Struct/Methods/remove.</summary>
        public string Target { get; set; }
        /// <summary>code: the pattern, case-insensitive; its 'remove' group (if any) is what the automatic fix deletes.</summary>
        public Regex Pattern { get; set; }
        /// <summary>code: apply the fix until the pattern no longer matches (several keywords on one line).</summary>
        public bool Repeat { get; set; }

        public bool IsError => string.Equals(Severity, "error", StringComparison.OrdinalIgnoreCase);
        public bool HasAutomaticFix => Pattern != null && Pattern.GetGroupNames().Contains("remove");

        /// <summary>The source with the 'remove' group of every match taken out; unchanged when the pattern has none.</summary>
        public string ApplyFix(string source)
        {
            if (!HasAutomaticFix || string.IsNullOrEmpty(source)) return source;
            string current = source;
            for (int pass = 0; pass < 10; pass++)
            {
                string next = Pattern.Replace(current, m =>
                {
                    var group = m.Groups["remove"];
                    return group.Success ? m.Value.Remove(group.Index - m.Index, group.Length) : m.Value;
                });
                if (next == current || !Repeat) return next;
                current = next;
            }
            return current;
        }
    }

    /// <summary>The platform changes F&amp;O Studio checks custom code for.</summary>
    public interface IPlatformChangeCatalog
    {
        IReadOnlyList<PlatformChange> Changes { get; }
    }

    /// <summary>Reads the platform changes from JSON (the embedded Resources/PlatformChanges.json by default).</summary>
    public sealed class PlatformChangeCatalog : IPlatformChangeCatalog
    {
        public const string ResourceName = "XppVsCode.Server.PlatformChanges.json";

        public PlatformChangeCatalog() : this(ReadResource()) { }

        public PlatformChangeCatalog(string json)
        {
            var root = new JavaScriptSerializer().DeserializeObject(json ?? "{}") as Dictionary<string, object>;
            var list = new List<PlatformChange>();
            foreach (var entry in ((root != null && root.TryGetValue("changes", out object c) ? c as object[] : null) ?? new object[0]).OfType<Dictionary<string, object>>())
            {
                string Str(Dictionary<string, object> d, string key) => d != null && d.TryGetValue(key, out object v) ? v as string : null;
                var detector = entry.TryGetValue("detector", out object det) ? det as Dictionary<string, object> : null;
                string pattern = Str(detector, "pattern");
                list.Add(new PlatformChange
                {
                    Id = Str(entry, "id"),
                    Version = Str(entry, "version"),
                    Severity = Str(entry, "severity"),
                    Message = Str(entry, "message"),
                    Fix = Str(entry, "fix"),
                    Source = Str(entry, "source"),
                    DetectorKind = Str(detector, "kind"),
                    Target = Str(detector, "target"),
                    Pattern = string.IsNullOrEmpty(pattern) ? null
                        : new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)),
                    Repeat = detector != null && detector.TryGetValue("repeat", out object r) && r is bool repeat && repeat,
                });
            }
            Changes = list;
        }

        public IReadOnlyList<PlatformChange> Changes { get; }

        private static string ReadResource()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
            {
                if (stream == null) throw new InvalidOperationException("Embedded resource " + ResourceName + " is missing.");
                using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
            }
        }
    }
}
