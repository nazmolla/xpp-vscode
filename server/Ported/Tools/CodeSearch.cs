using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace XppVsCode.Server.Tools
{
    /// <summary>X++ code search over the declarations and method sources of every model.</summary>
    internal interface ICodeSearch
    {
        CodeSearch.Result Search(string pattern, bool regex, bool caseSensitive, IEnumerable<string> objectTypes, string model, int maxResults, int timeoutMs = 90000);
        /// <summary>Methods (and declarations) whose whole source matches: one hit per match, at the line where it starts
        /// (for patterns that span lines, such as a statement over several lines).</summary>
        CodeSearch.Result SearchMethods(System.Text.RegularExpressions.Regex pattern, IEnumerable<string> objectTypes, string model, int maxResults, int timeoutMs = 90000);
        /// <summary>The declaration and method sources of one object (member path, source), or null if it is not found.</summary>
        List<KeyValuePair<string[], string>> SourcesOf(string objectType, string objectName);
    }

    /// <summary>
    /// X++ code search over every package (standard and custom): the method sources and declarations of classes,
    /// tables, forms, views, data entities, queries and maps, read through the metadata API (<see cref="ISourceStore"/>):
    /// each element's sources are checked against the pattern in parallel, and only matching ones are split into lines.
    /// </summary>
    internal sealed class CodeSearch : ICodeSearch
    {
        internal static readonly string[] CodeTypes = { "AxClass", "AxTable", "AxForm", "AxView", "AxDataEntityView", "AxQuery", "AxMap" };

        internal sealed class Hit
        {
            public string ObjectType, ObjectName, Model, Member;
            public string[] MemberPath;
            public int Line, Column;
            public string Text;
        }

        internal sealed class Result
        {
            public List<Hit> Hits = new List<Hit>();
            public bool Truncated;
            public int Scanned;
            public long Ms;
            public string Error;
        }

        private readonly ISourceStore _sources;

        public CodeSearch(ISourceStore sources)
        {
            _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        }

        public List<KeyValuePair<string[], string>> SourcesOf(string objectType, string objectName) => _sources.SourcesOf(objectType, objectName);
        public Result Search(string pattern, bool regex, bool caseSensitive, IEnumerable<string> objectTypes, string model, int maxResults, int timeoutMs = 90000)
        {
            var result = new Result();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (string.IsNullOrEmpty(pattern) || pattern.Trim().Length < 3)
            {
                result.Error = "pattern must have at least 3 characters.";
                return result;
            }
            maxResults = Math.Max(1, Math.Min(maxResults <= 0 ? 100 : maxResults, 500));
            Regex rx;
            try
            {
                var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                rx = new Regex(regex ? pattern : Regex.Escape(pattern), options, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                result.Error = "Invalid regular expression: " + ex.Message;
                return result;
            }
            return Scan(rx, objectTypes, model, maxResults, timeoutMs, HitsIn, result, watch);
        }

        public Result SearchMethods(Regex pattern, IEnumerable<string> objectTypes, string model, int maxResults, int timeoutMs = 90000)
        {
            var result = new Result();
            if (pattern == null) { result.Error = "pattern is required."; return result; }
            maxResults = Math.Max(1, Math.Min(maxResults <= 0 ? 100 : maxResults, 500));
            return Scan(pattern, objectTypes, model, maxResults, timeoutMs, MatchesIn, result, System.Diagnostics.Stopwatch.StartNew());
        }

        private Result Scan(Regex rx, IEnumerable<string> objectTypes, string model, int maxResults, int timeoutMs,
            Func<SourceRecord, Regex, IEnumerable<Hit>> hitsOf, Result result, System.Diagnostics.Stopwatch watch)
        {
            var hits = new ConcurrentBag<Hit>();
            int scanned = 0, count = 0;
            bool truncated = false, timedOut = false;
            var units = _sources.Units(objectTypes ?? CodeTypes, model);
            if (!string.IsNullOrEmpty(model) && units.Count == 0)
            {
                result.Error = "No model or package named '" + model + "' has code to search. Check the name with xpp_list_models.";
                return result;
            }
            foreach (var unit in units)
            {
                if (truncated) break;
                if (watch.ElapsedMilliseconds > timeoutMs) { timedOut = true; break; }
                var records = _sources.Records(unit);
                Parallel.ForEach(records, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, (record, state) =>
                {
                    if (watch.ElapsedMilliseconds > timeoutMs) { timedOut = true; state.Stop(); return; }
                    System.Threading.Interlocked.Increment(ref scanned);
                    bool any;
                    try { any = record.Sources.Any(s => rx.IsMatch(s.Value)); } catch (RegexMatchTimeoutException) { return; }
                    if (!any) return;
                    foreach (var hit in hitsOf(record, rx))
                    {
                        if (System.Threading.Interlocked.Increment(ref count) > maxResults) { truncated = true; state.Stop(); return; }
                        hits.Add(hit);
                    }
                });
            }
            result.Hits = hits.OrderBy(h => h.ObjectType).ThenBy(h => h.ObjectName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => string.Join("/", h.MemberPath)).ThenBy(h => h.Line).ToList();
            result.Truncated = truncated || timedOut;
            result.Scanned = scanned;
            result.Ms = watch.ElapsedMilliseconds;
            if (timedOut) result.Error = "Stopped after " + timeoutMs / 1000 + " s; narrow the search (objectTypes, model, a more specific pattern).";
            return result;
        }

        /// <summary>Every match in an element's sources, at the line where it starts.</summary>
        private static IEnumerable<Hit> MatchesIn(SourceRecord record, Regex rx)
        {
            foreach (var source in record.Sources)
            {
                string text = source.Value.Replace("\r\n", "\n");
                MatchCollection matches;
                try { matches = rx.Matches(text); } catch (RegexMatchTimeoutException) { continue; }
                foreach (Match m in matches)
                {
                    int lineStart = m.Index == 0 ? 0 : text.LastIndexOf('\n', m.Index - 1) + 1;
                    int lineEnd = text.IndexOf('\n', m.Index);
                    string line = text.Substring(lineStart, (lineEnd < 0 ? text.Length : lineEnd) - lineStart).Trim();
                    yield return new Hit
                    {
                        ObjectType = record.ObjectType, ObjectName = record.ObjectName, Model = record.Model,
                        MemberPath = source.Key, Member = source.Key[source.Key.Length - 1],
                        Line = text.Take(m.Index).Count(c => c == '\n') + 1, Column = m.Index - lineStart,
                        Text = line.Length > 300 ? line.Substring(0, 300) : line,
                    };
                }
            }
        }

        /// <summary>The matching lines of an element's sources, per method (path in the element designer's terms).</summary>
        private static IEnumerable<Hit> HitsIn(SourceRecord record, Regex rx)
        {
            foreach (var source in record.Sources)
            {
                var lines = source.Value.Replace("\r\n", "\n").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    Match m;
                    try { m = rx.Match(lines[i]); } catch (RegexMatchTimeoutException) { continue; }
                    if (!m.Success) continue;
                    yield return new Hit
                    {
                        ObjectType = record.ObjectType, ObjectName = record.ObjectName, Model = record.Model,
                        MemberPath = source.Key, Member = source.Key[source.Key.Length - 1],
                        Line = i + 1, Column = m.Index, Text = lines[i].Trim().Length > 300 ? lines[i].Trim().Substring(0, 300) : lines[i].Trim(),
                    };
                }
            }
        }
    }
}