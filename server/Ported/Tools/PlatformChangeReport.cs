using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using XppVsCode.Server.Analysis;

namespace XppVsCode.Server.Tools
{
    /// <summary>Where a model's code is hit by a platform change (Resources/PlatformChanges.json).</summary>
    internal interface IPlatformChangeReport
    {
        /// <param name="model">The model whose code is searched (code detectors).</param>
        /// <param name="package">Its package in the cross-reference database (references detectors).</param>
        string Report(string model, string package);
    }

    internal sealed class PlatformChangeReport : IPlatformChangeReport
    {
        private const int MaxPerChange = 100;
        private readonly IPlatformChangeCatalog _catalog;
        private readonly XRefQuery _xref;
        private readonly ICodeSearch _code;

        public PlatformChangeReport(IPlatformChangeCatalog catalog, XRefQuery xref, ICodeSearch code)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _xref = xref ?? throw new ArgumentNullException(nameof(xref));
            _code = code ?? throw new ArgumentNullException(nameof(code));
        }

        public string Report(string model, string package)
        {
            var sb = new StringBuilder("Platform changes (Microsoft's platform update notes):");
            int total = 0;
            foreach (var change in _catalog.Changes)
            {
                var places = new List<string>();
                string problem = null;
                bool more = false;
                if (string.Equals(change.DetectorKind, "references", StringComparison.OrdinalIgnoreCase))
                    problem = References(change.Target, package, places, out more);
                else if (string.Equals(change.DetectorKind, "code", StringComparison.OrdinalIgnoreCase) && change.Pattern != null)
                {
                    var result = _code.SearchMethods(change.Pattern, CodeSearch.CodeTypes, model, MaxPerChange);
                    problem = result.Error;
                    more = result.Truncated;
                    places.AddRange(result.Hits.Select(h => h.ObjectType + " " + h.ObjectName + "." + string.Join("/", h.MemberPath) + " line " + h.Line + ": " + h.Text));
                }
                if (places.Count == 0 && problem == null) continue;
                total += places.Count;
                sb.Append("\n\n[").Append(change.IsError ? "error" : "behaviour change").Append("] ").Append(change.Id).Append(" (").Append(change.Version).Append("): ")
                  .Append(change.Message);
                if (problem != null) sb.Append("\n  Not checked: ").Append(problem);
                foreach (string place in places) sb.Append("\n- ").Append(place);
                if (more) sb.Append("\n- ... more (first ").Append(MaxPerChange).Append(" shown)");
                if (places.Count > 0)
                    sb.Append("\n  Fix: ").Append(change.Fix).Append(change.HasAutomaticFix ? " Automatic: xpp_check_conformance fix with rule platform-change." : "")
                      .Append("\n  Source: ").Append(change.Source);
            }
            if (total == 0) sb.Append(" none of the ").Append(_catalog.Changes.Count).Append(" known changes hit this model.");
            return sb.ToString();
        }

        private string References(string target, string package, List<string> places, out bool more)
        {
            more = false;
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(package)) return null;
            using (var conn = _xref.TryOpen(out string problem))
            {
                if (conn == null) return "the cross-reference database is not available: " + problem;
                using (var cmd = new SqlCommand(@"
SELECT TOP (@max) src.Path, r.Line
FROM [References] r
JOIN Names tgt ON tgt.Id = r.TargetId
JOIN Names src ON src.Id = r.SourceId
JOIN Modules m ON m.Id = src.ModuleId
WHERE m.Module = @package AND tgt.Path = @target
ORDER BY src.Path, r.Line", conn) { CommandTimeout = 120 })
                {
                    cmd.Parameters.AddWithValue("@max", MaxPerChange + 1);
                    cmd.Parameters.AddWithValue("@package", package.Trim());
                    cmd.Parameters.AddWithValue("@target", target.Trim());
                    using (var reader = cmd.ExecuteReader())
                        while (reader.Read())
                            places.Add(reader.GetString(0).TrimStart('/') + " line " + (reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1))));
                }
            }
            if (places.Count > MaxPerChange) { more = true; places.RemoveAt(MaxPerChange); }
            return null;
        }
    }
}
