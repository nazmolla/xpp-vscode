using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using XppVsCode.Server.ElementTypes;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>
    /// Comparison helpers for <see cref="ValidateObject"/> that work for every element shape (tables, views, data entities,
    /// queries, composite entities, extensions), and the platform validator re-run of xpp_validate_object.
    /// </summary>
    public sealed partial class MetaModelBridge
    {
        private const int MaxReportedPlatformItems = 15;

        /// <summary>Named items of the collection property <paramref name="collectionProperty"/> of <paramref name="element"/>, by name.</summary>
        private static Dictionary<string, object> NamedChildren(object element, string collectionProperty)
        {
            var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (element?.GetType().GetProperty(collectionProperty, BindingFlags.Public | BindingFlags.Instance)?.GetValue(element) is IEnumerable items)
            {
                foreach (object item in items)
                    if (item is INamedObject named && !string.IsNullOrEmpty(named.Name) && !map.ContainsKey(named.Name))
                        map[named.Name] = item;
            }
            return map;
        }

        /// <summary>
        /// Every data source node of an element, by name, wherever it sits: nested child data sources of queries and views,
        /// data sources an extension adds under a base data source, the root data entities of composite entities.
        /// </summary>
        private static Dictionary<string, object> DataSourceNodes(object element)
        {
            var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<object>();
            void Walk(object node, int depth)
            {
                if (node == null || depth > 12 || node is string || !visited.Add(node)) return;
                foreach (var prop in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.GetIndexParameters().Length > 0) continue;
                    string name = prop.Name;
                    bool dataSourceList = name.IndexOf("DataSource", StringComparison.Ordinal) >= 0 || name.IndexOf("DataEntit", StringComparison.Ordinal) >= 0;
                    bool container = name == "ViewMetadata" || name == "Query";
                    if (!dataSourceList && !container) continue;
                    object value;
                    try { value = prop.GetValue(node); } catch { continue; }
                    if (value is string || value == null) continue;
                    if (value is IEnumerable items)
                    {
                        foreach (object item in items)
                        {
                            if (item is INamedObject named && !string.IsNullOrEmpty(named.Name) && !map.ContainsKey(named.Name))
                                map[named.Name] = item;
                            Walk(item, depth + 1);
                        }
                    }
                    else if (container || value is INamedObject)
                    {
                        Walk(value, depth + 1);
                    }
                }
            }
            Walk(element, 0);
            return map;
        }

        private static IEnumerable<KeyValuePair<QueryDataSourceDto, string>> FlattenDataSources(IEnumerable<QueryDataSourceDto> list, string parent)
        {
            if (list == null) yield break;
            foreach (var ds in list)
            {
                if (ds == null) continue;
                yield return new KeyValuePair<QueryDataSourceDto, string>(ds, string.IsNullOrEmpty(ds.ParentDataSource) ? parent : ds.ParentDataSource);
                foreach (var child in FlattenDataSources(ds.ChildDataSources, ds.Name))
                    yield return child;
            }
        }

        /// <summary>
        /// Compares requested data sources with the saved element. Requests describe child data sources either nested
        /// (childDataSources) or flat (parentDataSource), while the element nests them: both sides are flattened and matched by
        /// name, and the parent is checked when the request names one. A range without a value matches a saved range without one.
        /// </summary>
        private void ValidateDataSources(string objectType, string objectName, List<QueryDataSourceDto> expected, List<QueryDataSourceDto> actual, List<string> mismatches)
        {
            if (expected == null || expected.Count == 0) return;

            var actualMap = new Dictionary<string, KeyValuePair<QueryDataSourceDto, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in FlattenDataSources(actual, null))
                if (!string.IsNullOrEmpty(entry.Key.Name) && !actualMap.ContainsKey(entry.Key.Name))
                    actualMap[entry.Key.Name] = entry;
            Dictionary<string, object> liveNodes = null;

            foreach (var entry in FlattenDataSources(expected, null))
            {
                var ds = entry.Key;
                string dsPath = "DataSource '" + ds.Name + "'";
                if (!actualMap.TryGetValue(ds.Name ?? "", out var found))
                {
                    // Extensions and entities do not list their data sources in the read result; look at the element itself.
                    if (liveNodes == null)
                        liveNodes = DataSourceNodes(ReadViaMetadataProvider(objectType, objectName, out _));
                    if (liveNodes.TryGetValue(ds.Name ?? "", out object node))
                    {
                        string table = (node.GetType().GetProperty("Table") ?? node.GetType().GetProperty("DataEntity"))?.GetValue(node) as string;
                        if (!string.IsNullOrEmpty(ds.Table) && table != null && !string.Equals(ds.Table, table, StringComparison.OrdinalIgnoreCase))
                            mismatches.Add(dsPath + ".Table: expected '" + ds.Table + "', actual '" + table + "'");
                        continue;
                    }
                    mismatches.Add(dsPath + ": expected to exist, not found");
                    continue;
                }

                var act = found.Key;
                string expectedParent = entry.Value;
                if (!string.IsNullOrEmpty(expectedParent) && !string.IsNullOrEmpty(found.Value)
                    && !string.Equals(expectedParent, found.Value, StringComparison.OrdinalIgnoreCase))
                    mismatches.Add(dsPath + ": expected under '" + expectedParent + "', actual under '" + found.Value + "'");
                if (!string.IsNullOrEmpty(ds.Table) &&
                    !string.Equals(ds.Table, act.Table, StringComparison.OrdinalIgnoreCase))
                    mismatches.Add(dsPath + ".Table: expected '" + ds.Table + "', actual '" + (act.Table ?? "") + "'");
                if (!string.IsNullOrEmpty(ds.JoinMode) && !string.IsNullOrEmpty(act.JoinMode) &&
                    !string.Equals(ds.JoinMode, act.JoinMode, StringComparison.OrdinalIgnoreCase))
                    mismatches.Add(dsPath + ".JoinMode: expected '" + ds.JoinMode + "', actual '" + act.JoinMode + "'");
                if (!string.IsNullOrEmpty(ds.LinkType) && !string.IsNullOrEmpty(act.LinkType) &&
                    !string.Equals(ds.LinkType, act.LinkType, StringComparison.OrdinalIgnoreCase))
                    mismatches.Add(dsPath + ".LinkType: expected '" + ds.LinkType + "', actual '" + act.LinkType + "'");
                if (ds.DynamicFields.HasValue && act.DynamicFields.HasValue && ds.DynamicFields != act.DynamicFields)
                    mismatches.Add(dsPath + ".DynamicFields: expected " + ds.DynamicFields + ", actual " + act.DynamicFields);
                if (ds.Relations.HasValue && act.Relations.HasValue && ds.Relations != act.Relations)
                    mismatches.Add(dsPath + ".Relations: expected " + ds.Relations + ", actual " + act.Relations);
                if (ds.FirstOnly.HasValue && act.FirstOnly.HasValue && ds.FirstOnly != act.FirstOnly)
                    mismatches.Add(dsPath + ".FirstOnly: expected " + ds.FirstOnly + ", actual " + act.FirstOnly);
                if (ds.Ranges != null && ds.Ranges.Count > 0)
                {
                    var actualRanges = act.Ranges ?? new List<QueryRangeDto>();
                    foreach (var r in ds.Ranges)
                    {
                        string field = r.Field ?? r.Name;
                        bool rangeFound = actualRanges.Any(ar =>
                            (string.Equals(ar.Field, field, StringComparison.OrdinalIgnoreCase)
                                || (!string.IsNullOrEmpty(r.Name) && string.Equals(ar.Name, r.Name, StringComparison.OrdinalIgnoreCase)))
                            && string.Equals(ar.Value ?? "", r.Value ?? "", StringComparison.OrdinalIgnoreCase));
                        if (!rangeFound)
                            mismatches.Add(dsPath + ".Range: expected Field='" + (field ?? "") + "' Value='" + (r.Value ?? "") + "', not found");
                    }
                }
            }
        }

        /// <summary>
        /// Re-runs Microsoft's platform validators on the saved element (xpp_validate_object). Blocking results (errors and the
        /// warnings <see cref="PlatformDiagnosticPolicy"/> classifies as broken) go to <paramref name="blocking"/>, the rest to
        /// <paramref name="advisory"/>; both are bounded.
        /// </summary>
        private void RunPlatformValidators(string objectType, string objectName, List<string> blocking, List<string> advisory)
        {
            if (ValidatorRunner == null) return;
            object element = ReadViaMetadataProvider(objectType, objectName, out _);
            if (element == null) return;
            PlatformValidationResult result;
            try
            {
                string model = ModelOf(objectType, objectName);
                result = ValidatorRunner.ValidateCandidate(MetadataProvider, objectType, objectName, element,
                    targetModel: string.IsNullOrEmpty(model) ? null : MetaService.GetModel(model));
            }
            catch (Exception ex)
            {
                advisory.Add("Platform validators could not run: " + Cause(ex));
                return;
            }
            AddBounded(blocking, result.NewErrors.Select(d => ValidatorRunner.DescribeDiagnostic(d, blocking: true)));
            AddBounded(advisory, result.NewWarnings.Select(d => ValidatorRunner.DescribeDiagnostic(d, blocking: false)));
        }

        private static void AddBounded(List<string> target, IEnumerable<string> items)
        {
            var all = items.Distinct().ToList();
            target.AddRange(all.Take(MaxReportedPlatformItems));
            if (all.Count > MaxReportedPlatformItems)
                target.Add("... and " + (all.Count - MaxReportedPlatformItems) + " more");
        }
    }
}
