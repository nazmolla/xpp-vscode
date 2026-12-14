using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.MetaModel
{
    // #46: security roles, duties and privileges are named in requirements by their label ("Sales administrator"),
    // not their AOT name, so name searches for these types also match the label text.
    public sealed partial class MetaModelBridge
    {
        private static readonly HashSet<string> LabelSearchTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AxSecurityRole", "AxSecurityDuty", "AxSecurityPrivilege" };

        private readonly Dictionary<string, Dictionary<string, string>> _labelIndex =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, LabelEntry>> _labelTexts =
            new Dictionary<string, Dictionary<string, LabelEntry>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Object name to label text (en-US) for a security type, built once per metadata load through the metadata API.
        /// The label references of Microsoft's models are kept on disk (keyed by the models' versions and the object names),
        /// your models are read every time the index is built.
        /// </summary>
        private Dictionary<string, string> SecurityLabelIndex(string objectType)
        {
            if (_labelIndex.TryGetValue(objectType, out var cached) && _labelIndexGeneration == _host.Generation) return cached;
            if (_labelIndexGeneration != _host.Generation)
            {
                _labelIndex.Clear();
                _labelIndexGeneration = _host.Generation;
            }
            var sw = Stopwatch.StartNew();
            var custom = new HashSet<string>(_models.CustomModels.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
            var names = _readers.NamesWithModel(objectType);
            var reference = names.Where(n => n.Value == null || !custom.Contains(n.Value)).Select(n => n.Key).ToList();
            string key = "1|" + string.Join("|", _models.Models.Where(m => !m.IsCustom).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => m.Name + "=" + m.Info.VersionMajor + "." + m.Info.VersionMinor + "." + m.Info.VersionBuild + "." + m.Info.VersionRevision))
                + "|" + reference.Count + "|" + string.Join(",", reference.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)).GetHashCode();
            string file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode", "cache", "labels-" + objectType + ".json");
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, string> labels = null;
            try
            {
                if (System.IO.File.Exists(file))
                {
                    var stored = serializer.Deserialize<Dictionary<string, object>>(System.IO.File.ReadAllText(file));
                    if ((stored["key"] as string) == key)
                        labels = ((Dictionary<string, object>)stored["labels"]).ToDictionary(kv => kv.Key, kv => kv.Value as string, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) { LogIgnored("Reading the security label cache", ex); }
            if (labels == null)
            {
                labels = ReadLabels(objectType, reference);
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
                    System.IO.File.WriteAllText(file, serializer.Serialize(new Dictionary<string, object> { ["key"] = key, ["labels"] = labels }));
                }
                catch (Exception ex) { LogIgnored("Writing the security label cache", ex); }
            }
            // Your models win over a reference element of the same name.
            foreach (var kv in ReadLabels(objectType, names.Where(n => n.Value != null && custom.Contains(n.Value)).Select(n => n.Key).ToList()))
                labels[kv.Key] = kv.Value;

            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in labels.OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase))
            {
                string text = ResolveLabelText(kv.Value);
                if (!string.IsNullOrEmpty(text)) index[kv.Key] = text;
            }
            BridgeLogStatic("security label index " + objectType + ": " + index.Count + " labels in " + sw.ElapsedMilliseconds + " ms");
            _labelIndex[objectType] = index;
            return index;
        }

        private int _labelIndexGeneration = -1;

        /// <summary>The Label property of the elements (name to label reference or text), read in parallel through the metadata API.</summary>
        private Dictionary<string, string> ReadLabels(string objectType, List<string> names)
        {
            var labels = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _readers.ReadEach(objectType, names, (name, element) =>
            {
                string label = MetadataValues.Value(element, "Label");
                if (!string.IsNullOrEmpty(label)) labels[name] = label;
            });
            return new Dictionary<string, string>(labels, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Text of "@File:Id" or legacy "@SYS1234" in en-US; plain text is returned as is.</summary>
        private string ResolveLabelText(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return null;
            if (!label.StartsWith("@", StringComparison.Ordinal)) return label;
            int colon = label.IndexOf(':');
            string file, id;
            if (colon > 1) { file = label.Substring(1, colon - 1); id = label.Substring(colon + 1); }
            else
            {
                int digits = 1;
                while (digits < label.Length && !char.IsDigit(label[digits])) digits++;
                file = label.Substring(1, digits - 1);
                id = label;
            }
            if (!_labelTexts.TryGetValue(file, out var texts))
            {
                string path = _labels.FindLabelFile(file, "en-US");
                texts = path == null ? new Dictionary<string, LabelEntry>() : _labels.ReadAll(path);
                _labelTexts[file] = texts;
            }
            return texts.TryGetValue(id, out var entry) ? entry.Text : null;
        }

        private static readonly HashSet<string> StopWords =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a", "an", "the", "of", "and", "or", "for", "to", "in", "on", "with" };

        /// <summary>
        /// Security objects by label text: labels containing every word first (exact, then prefix, then shortest);
        /// if none, the closest labels by number of matching words. allWords tells which case applied.
        /// </summary>
        private List<KeyValuePair<string, string>> FindSecurityByLabel(string objectType, string text, int max, out bool allWords)
        {
            // Light stemming: "accountant" also matches "accounting", "administrator" "administration".
            var stems = text.Split(new[] { ' ', '\t', '-', '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !StopWords.Contains(w))
                .Select(w => w.Length > 6 ? w.Substring(0, Math.Max(5, w.Length - 3)) : w).ToList();
            allWords = true;
            if (stems.Count == 0) return new List<KeyValuePair<string, string>>();
            var scored = SecurityLabelIndex(objectType)
                .Select(kv => new { kv, hits = stems.Count(w => kv.Value.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) })
                .Where(x => x.hits > 0).ToList();
            var all = scored.Where(x => x.hits == stems.Count).ToList();
            allWords = all.Count > 0;
            return (allWords ? all : scored)
                .OrderByDescending(x => x.hits)
                .ThenBy(x => string.Equals(x.kv.Value, text, StringComparison.OrdinalIgnoreCase) ? 0 : x.kv.Value.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenBy(x => x.kv.Value.Length)
                .Take(max)
                .Select(x => x.kv)
                .ToList();
        }
    }
}
