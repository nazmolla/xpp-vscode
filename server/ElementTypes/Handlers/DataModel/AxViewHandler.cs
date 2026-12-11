using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class ViewFieldPatchEntry
    {
        public string Name { get; set; }
        public bool IsComputed { get; set; }
        public string ComputedKind { get; set; }
        public string DataSource { get; set; }
        public string DataField { get; set; }
        public string ViewMethod { get; set; }
        public string ExtendedDataType { get; set; }
        public string EnumType { get; set; }
        public string Label { get; set; }
        public string HelpText { get; set; }
        public Dictionary<string, string> Properties { get; set; }
    }

    public sealed class ViewRangePatchEntry
    {
        public string DataSource { get; set; }
        public string Name { get; set; }
        public string Field { get; set; }
        public string Value { get; set; }
    }

    public sealed class ViewPatch
    {
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<ViewFieldPatchEntry> Fields { get; } = new List<ViewFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<string> RemoveRanges { get; } = new List<string>();
        public List<TableFieldGroupPatchEntry> FieldGroups { get; } = new List<TableFieldGroupPatchEntry>();
        public List<string> RemoveFieldGroups { get; } = new List<string>();
        public List<TableRelationPatchEntry> Relations { get; } = new List<TableRelationPatchEntry>();
        public List<string> RemoveRelations { get; } = new List<string>();
    }

    public sealed class QueryDataSourceRelationPatchEntry
    {
        public string Name { get; set; }
        public string JoinDataSource { get; set; }
        public string JoinRelationName { get; set; }
        public string Field { get; set; }
        public string RelatedField { get; set; }
    }

    public sealed class QueryDataSourcePatchNode
    {
        public string Name { get; set; }
        public string Table { get; set; }
        public string ParentDataSource { get; set; }
        public JoinMode_ITxt? JoinMode { get; set; }
        public bool? DynamicFields { get; set; }
        public bool? UseRelations { get; set; }
        public bool? FirstOnly { get; set; }
        public List<string> Fields { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<QueryDataSourceRelationPatchEntry> Relations { get; } = new List<QueryDataSourceRelationPatchEntry>();
        public List<QueryDataSourcePatchNode> Children { get; } = new List<QueryDataSourcePatchNode>();
    }

    /// <summary>
    /// Shared query data-source parsing, tree materialization, and reference validation for <c>AxQuerySimple</c>,
    /// <c>AxView.ViewMetadata</c>, and <c>AxDataEntityView.ViewMetadata</c>.
    /// </summary>
    internal static class QueryMetadataBuilder
    {
        public static void ParseDataSources(
            IReadOnlyDictionary<string, object> rawRequest,
            string key,
            List<QueryDataSourcePatchNode> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(rawRequest, key, key, errors);
            if (objs == null) return;

            var flatNodes = new List<QueryDataSourcePatchNode>();
            for (int i = 0; i < objs.Count; i++)
            {
                var node = ParseSingleDataSource(objs[i], key + "[" + i + "]", errors);
                if (node != null) flatNodes.Add(node);
            }

            if (errors.Count > 0 || flatNodes.Count == 0)
                return;

            // Support both nested ChildDataSources and flat ParentDataSource representations!
            bool anyNested = flatNodes.Any(n => n.Children.Count > 0);
            if (anyNested || flatNodes.All(n => string.IsNullOrWhiteSpace(n.ParentDataSource)))
            {
                target.AddRange(flatNodes);
                return;
            }

            var byName = new Dictionary<string, QueryDataSourcePatchNode>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in flatNodes)
                byName[n.Name] = n;

            // Detect parentDataSource cycles before building nested tree.
            foreach (var n in flatNodes)
            {
                if (string.IsNullOrWhiteSpace(n.ParentDataSource)) continue;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { n.Name };
                string cur = n.ParentDataSource;
                while (!string.IsNullOrWhiteSpace(cur) && byName.TryGetValue(cur, out var nextNode))
                {
                    if (!seen.Add(nextNode.Name))
                    {
                        errors.Add(new ValidationIssue(
                            key + ".parentDataSource",
                            "Circular parentDataSource reference involving '" + n.Name + "'."));
                        return;
                    }
                    cur = nextNode.ParentDataSource;
                }
            }

            foreach (var n in flatNodes)
            {
                if (string.IsNullOrWhiteSpace(n.ParentDataSource))
                {
                    target.Add(n);
                }
                else if (byName.TryGetValue(n.ParentDataSource, out var parentNode) && !ReferenceEquals(parentNode, n))
                {
                    parentNode.Children.Add(n);
                }
                else
                {
                    // Parent must resolve to an existing data source on the query/view/entity (validated in ValidateDataSourcePatchNodes).
                    target.Add(n);
                }
            }
        }

        public static void ValidateDataSourcePatchNodes(
            AxQuerySimple existingQuery,
            IReadOnlyList<QueryDataSourcePatchNode> nodes,
            IReadOnlyList<string> removeNames,
            List<ValidationIssue> errors,
            string pathPrefix = "dataSources")
        {
            if (nodes == null || nodes.Count == 0)
                return;

            var removed = new HashSet<string>(removeNames ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var availableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectSurviving(IEnumerable<AxQuerySimpleDataSource> list)
            {
                if (list == null) return;
                foreach (var ds in list)
                {
                    if (ds == null || string.IsNullOrEmpty(ds.Name) || removed.Contains(ds.Name))
                        continue;
                    availableNames.Add(ds.Name);
                    CollectSurviving(ds.DataSources);
                }
            }

            CollectSurviving(existingQuery?.DataSources);

            void IndexPatchNames(IEnumerable<QueryDataSourcePatchNode> patchList)
            {
                if (patchList == null) return;
                foreach (var n in patchList)
                {
                    if (n == null) continue;
                    if (!string.IsNullOrWhiteSpace(n.Name))
                        availableNames.Add(n.Name);
                    IndexPatchNames(n.Children);
                }
            }

            IndexPatchNames(nodes);

            for (int i = 0; i < nodes.Count; i++)
                CheckNode(nodes[i], pathPrefix + "[" + i + "]");

            void CheckNode(QueryDataSourcePatchNode node, string nodePath)
            {
                if (node == null) return;
                if (!string.IsNullOrWhiteSpace(node.ParentDataSource))
                {
                    if (string.Equals(node.ParentDataSource, node.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new ValidationIssue(
                            nodePath + ".parentDataSource",
                            "Data source '" + node.Name + "' cannot set parentDataSource to itself."));
                    }
                    else if (!availableNames.Contains(node.ParentDataSource))
                    {
                        var allowed = availableNames
                            .Where(x => !string.Equals(x, node.Name, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(x => x, StringComparer.Ordinal)
                            .ToList();
                        errors.Add(new ValidationIssue(
                            nodePath + ".parentDataSource",
                            "ParentDataSource '" + node.ParentDataSource + "' was not found on query/view.",
                            allowedValues: allowed));
                    }
                }

                for (int c = 0; c < node.Children.Count; c++)
                    CheckNode(node.Children[c], nodePath + ".childDataSources[" + c + "]");
            }
        }

        private static QueryDataSourcePatchNode ParseSingleDataSource(
            IReadOnlyDictionary<string, object> d,
            string path,
            List<ValidationIssue> errors)
        {
            string table = PatchJsonReader.ReadString(d, "table", "Table")?.Trim();
            string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? table;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(new ValidationIssue(path + ".name", "Data source 'name' (or 'table') is required."));
                return null;
            }
            if (string.IsNullOrWhiteSpace(table))
            {
                errors.Add(new ValidationIssue(path + ".table", "Data source '" + name + "' requires 'table'."));
                return null;
            }

            var node = new QueryDataSourcePatchNode
            {
                Name = name,
                Table = table,
                ParentDataSource = PatchJsonReader.ReadString(d, "parentDataSource", "ParentDataSource", "parent", "Parent")?.Trim(),
                DynamicFields = PatchJsonReader.ReadOptionalBool(d, "dynamicFields", path, errors)
                                ?? PatchJsonReader.ReadOptionalBool(d, "DynamicFields", path, errors),
                UseRelations = PatchJsonReader.ReadOptionalBool(d, "useRelations", path, errors)
                               ?? (PatchJsonReader.TryGetRaw(d, "relations", out object rawRel) && rawRel is bool bRel ? (bool?)bRel : null),
                FirstOnly = PatchJsonReader.ReadOptionalBool(d, "firstOnly", path, errors)
                            ?? PatchJsonReader.ReadOptionalBool(d, "FirstOnly", path, errors)
            };

            string rawJoin = PatchJsonReader.ReadString(d, "joinMode", "JoinMode")?.Trim();
            if (!string.IsNullOrWhiteSpace(rawJoin))
            {
                if (Enum.TryParse(rawJoin, ignoreCase: true, out JoinMode_ITxt jm) && Enum.IsDefined(typeof(JoinMode_ITxt), jm))
                    node.JoinMode = jm;
                else
                    errors.Add(new ValidationIssue(path + ".joinMode", "Invalid JoinMode '" + rawJoin + "'.", allowedValues: Enum.GetNames(typeof(JoinMode_ITxt))));
            }

            if (PatchJsonReader.TryGetRaw(d, "fields", out object rawFields) && rawFields != null)
            {
                if (rawFields is System.Collections.IEnumerable fSeq && !(rawFields is string) && !(rawFields is System.Collections.IDictionary))
                {
                    foreach (object item in fSeq)
                    {
                        if (item is string fs && !string.IsNullOrWhiteSpace(fs))
                            node.Fields.Add(fs.Trim());
                        else if (PatchJsonReader.AsDictionary(item) is IReadOnlyDictionary<string, object> fd)
                        {
                            string fn = PatchJsonReader.ReadString(fd, "field", "Field", "dataField", "DataField", "name", "Name")?.Trim();
                            if (!string.IsNullOrWhiteSpace(fn)) node.Fields.Add(fn);
                        }
                    }
                }
                else
                {
                    errors.Add(new ValidationIssue(path + ".fields", "Expected JSON array of field names.", "array"));
                }
            }

            if (node.DynamicFields == false && node.Fields.Count == 0)
            {
                errors.Add(new ValidationIssue(
                    path + ".fields",
                    "Data source '" + node.Name + "' sets dynamicFields=false with an empty 'fields' list (causes FieldListEmpty compile error)."));
            }

            var rangeObjs = PatchJsonReader.ReadObjectArray(d, "ranges", path + ".ranges", errors);
            if (rangeObjs != null)
            {
                for (int rIdx = 0; rIdx < rangeObjs.Count; rIdx++)
                {
                    var rd = rangeObjs[rIdx];
                    string rField = PatchJsonReader.ReadString(rd, "field", "Field")?.Trim();
                    string rName = PatchJsonReader.ReadString(rd, "name", "Name")?.Trim();
                    if (string.IsNullOrWhiteSpace(rField) && string.IsNullOrWhiteSpace(rName))
                    {
                        errors.Add(new ValidationIssue(path + ".ranges[" + rIdx + "].field", "Range 'field' is required."));
                        continue;
                    }
                    node.Ranges.Add(new ViewRangePatchEntry
                    {
                        DataSource = node.Name,
                        Name = rName,
                        Field = rField ?? rName,
                        Value = PatchJsonReader.ReadString(rd, "value", "Value")
                    });
                }
            }

            if (PatchJsonReader.TryGetRaw(d, "relations", out object relVal) && relVal != null && !(relVal is bool))
            {
                var relObjs = PatchJsonReader.ReadObjectArray(d, "relations", path + ".relations", errors);
                if (relObjs != null)
                {
                    for (int relIdx = 0; relIdx < relObjs.Count; relIdx++)
                    {
                        var rld = relObjs[relIdx];
                        node.Relations.Add(new QueryDataSourceRelationPatchEntry
                        {
                            Name = PatchJsonReader.ReadString(rld, "name", "Name")?.Trim(),
                            JoinDataSource = PatchJsonReader.ReadString(rld, "joinDataSource", "JoinDataSource")?.Trim(),
                            JoinRelationName = PatchJsonReader.ReadString(rld, "joinRelationName", "JoinRelationName")?.Trim(),
                            Field = PatchJsonReader.ReadString(rld, "field", "Field")?.Trim(),
                            RelatedField = PatchJsonReader.ReadString(rld, "relatedField", "RelatedField")?.Trim()
                        });
                    }
                }
            }

            string childKey = PatchJsonReader.HasKey(d, "childDataSources") ? "childDataSources" : "dataSources";
            if (PatchJsonReader.HasKey(d, childKey))
            {
                var childObjs = PatchJsonReader.ReadObjectArray(d, childKey, path + "." + childKey, errors);
                if (childObjs != null)
                {
                    for (int cIdx = 0; cIdx < childObjs.Count; cIdx++)
                    {
                        var childNode = ParseSingleDataSource(childObjs[cIdx], path + "." + childKey + "[" + cIdx + "]", errors);
                        if (childNode != null) node.Children.Add(childNode);
                    }
                }
            }

            return node;
        }

        public static void ApplyDataSourcesToQuery(
            AxQuerySimple query,
            IReadOnlyList<QueryDataSourcePatchNode> nodes,
            IReadOnlyList<string> removeNames,
            List<string> report)
        {
            if (query == null) return;

            if (removeNames != null)
            {
                foreach (string rm in removeNames)
                {
                    if (RemoveDataSourceByName(query.DataSources, rm))
                        report?.Add("Data source removed: " + rm);
                }
            }

            if (nodes == null || nodes.Count == 0)
                return;

            foreach (var node in nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.ParentDataSource))
                {
                    var parentDs = FindDataSourceByName(query.DataSources, node.ParentDataSource);
                    if (parentDs == null)
                    {
                        throw new InvalidOperationException(
                            "ParentDataSource '" + node.ParentDataSource + "' for '" + node.Name + "' was not found.");
                    }

                    var existingChild = parentDs.DataSources.FirstOrDefault(x => string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase));
                    if (existingChild != null)
                    {
                        MergeEmbeddedDataSourceInPlace(existingChild, node, report);
                        report?.Add("Embedded data source updated: " + node.Name + " under " + parentDs.Name);
                    }
                    else
                    {
                        var embedded = BuildEmbeddedDataSource(node);
                        parentDs.DataSources.Add(embedded);
                        report?.Add("Embedded data source added: " + node.Name + " under " + parentDs.Name);
                    }
                    continue;
                }

                var existingRoot = query.DataSources.FirstOrDefault(x => string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase));
                if (existingRoot != null)
                {
                    MergeRootDataSourceInPlace(existingRoot, node, report);
                    report?.Add("Root data source updated: " + node.Name + " (" + existingRoot.Table + ")");
                    continue;
                }

                // If updating an existing embedded data source by name without repeating parentDataSource, merge in place.
                if (FindDataSourceByName(query.DataSources, node.Name) is AxQuerySimpleEmbeddedDataSource existingEmbeddedAnywhere)
                {
                    MergeEmbeddedDataSourceInPlace(existingEmbeddedAnywhere, node, report);
                    report?.Add("Embedded data source updated: " + node.Name);
                    continue;
                }

                var rootDs = BuildRootDataSource(node);
                query.DataSources.Add(rootDs);
                report?.Add("Root data source added: " + node.Name + " (" + node.Table + ")");
            }
        }

        private static void MergeRootDataSourceInPlace(
            AxQuerySimpleRootDataSource target,
            QueryDataSourcePatchNode node,
            List<string> report)
        {
            if (!string.IsNullOrWhiteSpace(node.Table))
                target.Table = node.Table;
            MergeCommonDataSourceInPlace(target, node);
            MergeChildDataSourcesInPlace(target, node.Children, report);
        }

        private static void MergeEmbeddedDataSourceInPlace(
            AxQuerySimpleEmbeddedDataSource target,
            QueryDataSourcePatchNode node,
            List<string> report)
        {
            if (!string.IsNullOrWhiteSpace(node.Table))
                target.Table = node.Table;
            if (node.JoinMode.HasValue)
                target.JoinMode = node.JoinMode.Value;
            if (node.UseRelations.HasValue)
                target.UseRelations = node.UseRelations.Value ? NoYes.Yes : NoYes.No;
            else if (node.Relations.Count > 0)
                target.UseRelations = NoYes.No;

            MergeCommonDataSourceInPlace(target, node);

            foreach (var rel in node.Relations)
            {
                string rName = !string.IsNullOrWhiteSpace(rel.Name)
                    ? rel.Name
                    : (!string.IsNullOrWhiteSpace(rel.JoinRelationName) ? rel.JoinRelationName : (rel.Field ?? "") + "_" + (rel.RelatedField ?? "Rel"));
                var existingRel = target.Relations.FirstOrDefault(x => string.Equals(x.Name, rName, StringComparison.OrdinalIgnoreCase));
                if (existingRel != null)
                    target.Relations.Remove(existingRel);

                var axRel = new AxQuerySimpleDataSourceRelation
                {
                    Name = rName,
                    JoinDataSource = rel.JoinDataSource ?? node.ParentDataSource ?? existingRel?.JoinDataSource,
                    JoinRelationName = rel.JoinRelationName,
                    Field = rel.Field,
                    RelatedField = rel.RelatedField
                };
                target.Relations.Add(axRel);
            }

            MergeChildDataSourcesInPlace(target, node.Children, report);
        }

        private static void MergeCommonDataSourceInPlace(AxQuerySimpleDataSource ds, QueryDataSourcePatchNode node)
        {
            if (node.DynamicFields.HasValue)
                ds.DynamicFields = node.DynamicFields.Value ? QueryFieldListDynamic.Yes : QueryFieldListDynamic.No;
            else if (node.Fields.Count > 0)
                ds.DynamicFields = QueryFieldListDynamic.No;

            if (node.FirstOnly.HasValue)
                ds.FirstOnly = node.FirstOnly.Value ? NoYes.Yes : NoYes.No;

            foreach (string f in node.Fields)
            {
                if (ds.Fields.All(x => !string.Equals(x.Field ?? x.Name, f, StringComparison.OrdinalIgnoreCase)))
                    ds.Fields.Add(new AxQuerySimpleDataSourceField { Name = f, Field = f });
            }

            AddRangesToDataSource(ds, node.Ranges);
        }

        private static void MergeChildDataSourcesInPlace(
            AxQuerySimpleDataSource parent,
            IReadOnlyList<QueryDataSourcePatchNode> children,
            List<string> report)
        {
            if (children == null || children.Count == 0)
                return;

            foreach (var child in children)
            {
                if (string.IsNullOrWhiteSpace(child.ParentDataSource))
                    child.ParentDataSource = parent.Name;

                var existingChild = parent.DataSources.FirstOrDefault(x => string.Equals(x.Name, child.Name, StringComparison.OrdinalIgnoreCase));
                if (existingChild != null)
                {
                    MergeEmbeddedDataSourceInPlace(existingChild, child, report);
                    report?.Add("Embedded data source updated: " + child.Name + " under " + parent.Name);
                }
                else
                {
                    parent.DataSources.Add(BuildEmbeddedDataSource(child));
                    report?.Add("Embedded data source added: " + child.Name + " under " + parent.Name);
                }
            }
        }

        public static AxQuerySimpleRootDataSource BuildRootDataSource(QueryDataSourcePatchNode node)
        {
            var ds = new AxQuerySimpleRootDataSource
            {
                Name = node.Name,
                Table = node.Table
            };
            PopulateCommonDataSource(ds, node);
            foreach (var child in node.Children)
                ds.DataSources.Add(BuildEmbeddedDataSource(child));
            return ds;
        }

        public static AxQuerySimpleEmbeddedDataSource BuildEmbeddedDataSource(QueryDataSourcePatchNode node)
        {
            var ds = new AxQuerySimpleEmbeddedDataSource
            {
                Name = node.Name,
                Table = node.Table
            };
            if (node.JoinMode.HasValue) ds.JoinMode = node.JoinMode.Value;
            if (node.UseRelations.HasValue) ds.UseRelations = node.UseRelations.Value ? NoYes.Yes : NoYes.No;
            else if (node.Relations.Count > 0) ds.UseRelations = NoYes.No;

            PopulateCommonDataSource(ds, node);

            foreach (var rel in node.Relations)
            {
                string rName = !string.IsNullOrWhiteSpace(rel.Name)
                    ? rel.Name
                    : (!string.IsNullOrWhiteSpace(rel.JoinRelationName) ? rel.JoinRelationName : (rel.Field ?? "") + "_" + (rel.RelatedField ?? "Rel"));
                var axRel = new AxQuerySimpleDataSourceRelation
                {
                    Name = rName,
                    JoinDataSource = rel.JoinDataSource ?? node.ParentDataSource,
                    JoinRelationName = rel.JoinRelationName,
                    Field = rel.Field,
                    RelatedField = rel.RelatedField
                };
                ds.Relations.Add(axRel);
            }

            foreach (var child in node.Children)
                ds.DataSources.Add(BuildEmbeddedDataSource(child));
            return ds;
        }

        private static void PopulateCommonDataSource(AxQuerySimpleDataSource ds, QueryDataSourcePatchNode node)
        {
            bool hasExplicitFields = node.Fields.Count > 0;
            bool isDynamic = node.DynamicFields ?? !hasExplicitFields;
            ds.DynamicFields = isDynamic ? QueryFieldListDynamic.Yes : QueryFieldListDynamic.No;
            if (node.FirstOnly.HasValue)
                ds.FirstOnly = node.FirstOnly.Value ? NoYes.Yes : NoYes.No;

            foreach (string f in node.Fields)
            {
                if (ds.Fields.All(x => !string.Equals(x.Name, f, StringComparison.OrdinalIgnoreCase)))
                    ds.Fields.Add(new AxQuerySimpleDataSourceField { Name = f, Field = f });
            }

            AddRangesToDataSource(ds, node.Ranges);
        }

        public static void AddRangesToDataSource(AxQuerySimpleDataSource ds, IEnumerable<ViewRangePatchEntry> ranges)
        {
            if (ds == null || ranges == null) return;
            var used = new HashSet<string>(ds.Ranges.Select(r => r.Name).Where(n => !string.IsNullOrEmpty(n)), StringComparer.OrdinalIgnoreCase);
            foreach (var r in ranges)
            {
                string baseName = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : r.Field;
                string uniqueName = baseName;
                if (string.IsNullOrWhiteSpace(r.Name))
                {
                    for (int n = 1; used.Contains(uniqueName); n++)
                        uniqueName = baseName + n;
                }
                else
                {
                    var existing = ds.Ranges.FirstOrDefault(x => string.Equals(x.Name, uniqueName, StringComparison.OrdinalIgnoreCase));
                    if (existing != null) ds.Ranges.Remove(existing.Name);
                }
                used.Add(uniqueName);
                var axRange = new AxQuerySimpleDataSourceRange
                {
                    Name = uniqueName,
                    Field = r.Field
                };
                if (r.Value != null) axRange.Value = r.Value;
                ds.Ranges.Add(axRange);
            }
        }

        public static AxQuerySimpleDataSource FindDataSourceByName(IEnumerable<AxQuerySimpleDataSource> roots, string name)
        {
            if (roots == null || string.IsNullOrWhiteSpace(name)) return null;
            foreach (var ds in roots)
            {
                if (ds == null) continue;
                if (string.Equals(ds.Name, name, StringComparison.OrdinalIgnoreCase))
                    return ds;
                var nested = FindDataSourceByName(ds.DataSources, name);
                if (nested != null) return nested;
            }
            return null;
        }

        public static bool RemoveDataSourceByName(KeyedObjectCollection<AxQuerySimpleRootDataSource> roots, string name)
        {
            if (roots == null || string.IsNullOrWhiteSpace(name)) return false;
            var rootMatch = roots.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (rootMatch != null)
                return roots.Remove(rootMatch.Name);

            foreach (var r in roots)
            {
                if (RemoveEmbeddedByName(r?.DataSources, name))
                    return true;
            }
            return false;
        }

        private static bool RemoveEmbeddedByName(KeyedObjectCollection<AxQuerySimpleEmbeddedDataSource> list, string name)
        {
            if (list == null) return false;
            var hit = list.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return list.Remove(hit.Name);
            foreach (var item in list)
            {
                if (RemoveEmbeddedByName(item?.DataSources, name))
                    return true;
            }
            return false;
        }

        /// <summary>Names of the data sources (nested ones included) in the request's <c>dataSources</c>.</summary>
        public static HashSet<string> RequestedDataSourceNames(IReadOnlyDictionary<string, object> request)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request == null) return names;
            var nodes = new List<QueryDataSourcePatchNode>();
            ParseDataSources(request, "dataSources", nodes, new List<ValidationIssue>());
            void Collect(IEnumerable<QueryDataSourcePatchNode> list)
            {
                foreach (var n in list)
                {
                    if (!string.IsNullOrWhiteSpace(n?.Name)) names.Add(n.Name);
                    if (n != null) Collect(n.Children);
                }
            }
            Collect(nodes);
            return names;
        }

        /// <summary>
        /// Warnings for joins with relations=true (UseRelations=Yes, no explicit link) between two tables that no relation links.
        /// Standard queries, views and entities do it rarely (8 of 1,434 such joins); the platform saves and compiles it, so it is
        /// reported, not refused. Only data sources in <paramref name="onlyNames"/> are checked.
        /// </summary>
        public static List<string> UnrelatedJoinWarnings(AxQuerySimple query, IMetadataProvider provider, ICollection<string> onlyNames)
        {
            var warnings = new List<string>();
            if (query?.DataSources == null || provider == null || onlyNames == null || onlyNames.Count == 0) return warnings;

            void Walk(AxQuerySimpleDataSource parent)
            {
                foreach (var child in parent.DataSources ?? Enumerable.Empty<AxQuerySimpleEmbeddedDataSource>())
                {
                    if (child == null) continue;
                    if (onlyNames.Contains(child.Name)
                        && child.UseRelations == NoYes.Yes
                        && (child.Relations == null || child.Relations.Count == 0)
                        && !string.IsNullOrWhiteSpace(parent.Table) && !string.IsNullOrWhiteSpace(child.Table)
                        && !TablesRelated(provider, parent.Table, child.Table))
                    {
                        warnings.Add("Data source '" + child.Name + "' (" + child.Table + ") joins '" + parent.Name + "' (" + parent.Table
                            + ") with relations=true, but no relation links " + child.Table + " and " + parent.Table
                            + " (no table relation either way, including extensions and base tables, and no EDT reference), so the join has no link to use. "
                            + "Standard joins with relations=true are between related tables (1,426 of 1,434). Join a related table, or give the link: "
                            + "\"relations\":[{\"field\":\"<" + parent.Table + " field>\",\"relatedField\":\"<" + child.Table + " field>\"}].");
                    }
                    Walk(child);
                }
            }

            foreach (var root in query.DataSources)
                if (root != null) Walk(root);
            return warnings;
        }

        /// <summary>
        /// True when a table relation (on either table, its extensions or base tables) or an EDT reference of a field links the
        /// two tables; also true when either is not a table (views, entities, maps: not checked).
        /// </summary>
        public static bool TablesRelated(IMetadataProvider provider, string a, string b)
        {
            var chainA = TableChain(provider, a);
            var chainB = TableChain(provider, b);
            if (chainA.Count == 0 || chainB.Count == 0) return true;
            return LinksTo(provider, chainA, chainB) || LinksTo(provider, chainB, chainA);
        }

        private static List<AxTable> TableChain(IMetadataProvider provider, string name)
        {
            var chain = new List<AxTable>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cur = name;
            while (!string.IsNullOrWhiteSpace(cur) && seen.Add(cur) && chain.Count < 12)
            {
                var t = DataModelReferenceLookup.ReadTable(provider, cur);
                if (t == null) break;
                chain.Add(t);
                cur = t.Extends;
            }
            return chain;
        }

        private static bool LinksTo(IMetadataProvider provider, List<AxTable> from, List<AxTable> to)
        {
            var toNames = new HashSet<string>(to.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            // A relation to a table derived from the other one counts too.
            bool Hits(string target) =>
                !string.IsNullOrWhiteSpace(target) && TableChain(provider, target).Select(t => t.Name).Concat(new[] { target }).Any(toNames.Contains);

            foreach (var table in from)
            {
                var relations = new List<AxTableRelation>(table.Relations ?? Enumerable.Empty<AxTableRelation>());
                var fields = new List<AxTableField>(table.Fields ?? Enumerable.Empty<AxTableField>());
                foreach (string key in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), table.Name))
                {
                    var ext = provider.TableExtensions.Read(key);
                    if (ext?.Relations != null) relations.AddRange(ext.Relations);
                    if (ext?.Fields != null) fields.AddRange(ext.Fields);
                }
                if (relations.Any(r => r != null && Hits(r.RelatedTable))) return true;
                foreach (var f in fields)
                {
                    if (f == null || string.IsNullOrWhiteSpace(f.ExtendedDataType)) continue;
                    if (EdtReferencedTables(provider, f.ExtendedDataType).Any(Hits)) return true;
                }
            }
            return false;
        }

        private static IEnumerable<string> EdtReferencedTables(IMetadataProvider provider, string edtName)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cur = edtName;
            while (!string.IsNullOrWhiteSpace(cur) && seen.Add(cur) && seen.Count <= 12)
            {
                var edt = DataModelReferenceLookup.ReadEdt(provider, cur);
                if (edt == null) yield break;
                if (!string.IsNullOrWhiteSpace(edt.ReferenceTable)) yield return edt.ReferenceTable;
                foreach (var tr in edt.TableReferences ?? Enumerable.Empty<AxEdtTableReference>())
                    if (!string.IsNullOrWhiteSpace(tr?.Table)) yield return tr.Table;
                if (edt.Relations != null)
                {
                    foreach (object rel in edt.Relations)
                    {
                        string t = rel?.GetType().GetProperty("Table")?.GetValue(rel) as string;
                        if (!string.IsNullOrWhiteSpace(t)) yield return t;
                    }
                }
                cur = edt.Extends;
            }
        }

        public static void ValidateQuerySimpleDataSources(
            AxQuerySimple query,
            IMetadataProvider provider,
            string pathPrefix,
            List<ValidationIssue> issues)
        {
            if (query?.DataSources == null || provider == null) return;
            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(query.DataSources);

            foreach (var root in query.DataSources)
                ValidateSingleDataSource(root, parentDs: null, dsTables, provider, pathPrefix + ".DataSources", issues);
        }

        private static void ValidateSingleDataSource(
            AxQuerySimpleDataSource ds,
            AxQuerySimpleDataSource parentDs,
            Dictionary<string, string> allDsTables,
            IMetadataProvider provider,
            string pathPrefix,
            List<ValidationIssue> issues)
        {
            if (ds == null) return;
            string dsPath = pathPrefix + "[" + ds.Name + "]";

            if (string.IsNullOrWhiteSpace(ds.Table))
            {
                issues.Add(new ValidationIssue(dsPath + ".Table", "Data source '" + ds.Name + "' requires Table."));
                return;
            }

            if (!DataModelReferenceLookup.QuerySourceExists(provider, ds.Table))
            {
                issues.Add(new ValidationIssue(dsPath + ".Table", "Source '" + ds.Table + "' not found in Tables, Views, Maps, DataEntityViews, or Queries."));
                return;
            }

            if (ds.DynamicFields == QueryFieldListDynamic.No && (ds.Fields == null || ds.Fields.Count == 0))
            {
                issues.Add(new ValidationIssue(dsPath + ".Fields", "Data source '" + ds.Name + "' has DynamicFields=No with an empty Fields list."));
            }

            if (ds.Fields != null)
            {
                foreach (var f in ds.Fields)
                {
                    if (f == null) continue;
                    string targetTable = !string.IsNullOrWhiteSpace(f.DerivedTable) ? f.DerivedTable : ds.Table;
                    string fieldName = !string.IsNullOrWhiteSpace(f.Field) ? f.Field : f.Name;
                    if (!string.IsNullOrWhiteSpace(fieldName)
                        && !DataModelReferenceLookup.TableOrViewHasField(provider, targetTable, fieldName, out _))
                    {
                        issues.Add(new ValidationIssue(dsPath + ".Fields[" + f.Name + "]", "Field '" + fieldName + "' not found on '" + targetTable + "' or its extensions."));
                    }
                }
            }

            if (ds.Ranges != null)
            {
                foreach (var r in ds.Ranges)
                {
                    if (r == null || string.IsNullOrWhiteSpace(r.Field)) continue;
                    string targetTable = !string.IsNullOrWhiteSpace(r.DerivedTable) ? r.DerivedTable : ds.Table;
                    if (!DataModelReferenceLookup.TableOrViewHasField(provider, targetTable, r.Field, out _))
                    {
                        issues.Add(new ValidationIssue(dsPath + ".Ranges[" + r.Name + "].Field", "Range field '" + r.Field + "' not found on '" + targetTable + "' or its extensions."));
                    }
                }
            }

            if (ds is AxQuerySimpleEmbeddedDataSource embedded && embedded.Relations != null)
            {
                foreach (var rel in embedded.Relations)
                {
                    if (rel == null) continue;
                    string joinDsName = !string.IsNullOrWhiteSpace(rel.JoinDataSource) ? rel.JoinDataSource : parentDs?.Name;
                    if (!string.IsNullOrWhiteSpace(joinDsName) && !allDsTables.TryGetValue(joinDsName, out _))
                    {
                        issues.Add(new ValidationIssue(dsPath + ".Relations[" + rel.Name + "].JoinDataSource", "JoinDataSource '" + joinDsName + "' not found on query."));
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(rel.Field) && !string.IsNullOrWhiteSpace(joinDsName) && allDsTables.TryGetValue(joinDsName, out string parentTable))
                    {
                        string pTbl = !string.IsNullOrWhiteSpace(rel.JoinDerivedTable) ? rel.JoinDerivedTable : parentTable;
                        if (!DataModelReferenceLookup.TableOrViewHasField(provider, pTbl, rel.Field, out _))
                            issues.Add(new ValidationIssue(dsPath + ".Relations[" + rel.Name + "].Field", "Field '" + rel.Field + "' not found on '" + pTbl + "'."));
                    }
                    if (!string.IsNullOrWhiteSpace(rel.RelatedField))
                    {
                        string cTbl = !string.IsNullOrWhiteSpace(rel.DerivedTable) ? rel.DerivedTable : ds.Table;
                        if (!DataModelReferenceLookup.TableOrViewHasField(provider, cTbl, rel.RelatedField, out _))
                            issues.Add(new ValidationIssue(dsPath + ".Relations[" + rel.Name + "].RelatedField", "RelatedField '" + rel.RelatedField + "' not found on '" + cTbl + "'."));
                    }
                }
            }

            if (ds.DataSources != null)
            {
                foreach (var child in ds.DataSources)
                    ValidateSingleDataSource(child, ds, allDsTables, provider, dsPath + ".DataSources", issues);
            }
        }
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxView"/> supporting <c>dataSources</c>, <c>fields</c> (bound + computed
    /// validating <c>ViewMethod</c> in <c>Methods</c>), <c>ranges</c>, <c>fieldGroups</c>, and <c>relations</c> + <c>remove*</c>.
    /// </summary>
    public sealed class ViewIncrementalPatcher : IncrementalPatcherBase<AxView, ViewPatch>
    {
        private static readonly string[] CreateKeys = { "dataSources", "fields", "ranges", "fieldGroups", "relations" };
        private static readonly string[] UpdateKeys =
        {
            "dataSources", "removeDataSources",
            "fields", "removeFields",
            "ranges", "removeRanges",
            "fieldGroups", "removeFieldGroups",
            "relations", "removeRelations"
        };

        private readonly IMetadataGraphMapper _graphMapper;

        public ViewIncrementalPatcher(IMetadataGraphMapper graphMapper)
            : base(CreateKeys, UpdateKeys)
        {
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override PatchPlan<ViewPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxView current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new ViewPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ViewPatch>(patch, errors, warnings);

            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);
            ReadRemovals(rawRequest, "removeRanges", patch.RemoveRanges, errors);
            ReadRemovals(rawRequest, "removeFieldGroups", patch.RemoveFieldGroups, errors);
            ReadRemovals(rawRequest, "removeRelations", patch.RemoveRelations, errors);

            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            ParseViewFields(rawRequest, "fields", patch.Fields, errors);
            ParseViewRanges(rawRequest, "ranges", patch.Ranges, errors);
            ParseFieldGroups(rawRequest, patch.FieldGroups, errors);
            ParseRelations(rawRequest, patch.Relations, errors);

            if (errors.Count > 0)
                return new PatchPlan<ViewPatch>(patch, errors, warnings);

            QueryMetadataBuilder.ValidateDataSourcePatchNodes(
                current?.ViewMetadata,
                patch.DataSources,
                patch.RemoveDataSources,
                errors);
            if (errors.Count > 0)
                return new PatchPlan<ViewPatch>(patch, errors, warnings);

            // Compute effective method set (existing Methods + request methods - request removeMethodNames)
            // so computed columns added in the same call as their X++ ViewMethod validate cleanly!
            var effectiveMethods = new HashSet<string>(
                (current?.Methods ?? Enumerable.Empty<AxMethod>()).Where(m => m != null && !string.IsNullOrEmpty(m.Name)).Select(m => m.Name),
                StringComparer.OrdinalIgnoreCase);

            var removedMethods = PatchJsonReader.ReadStringArray(rawRequest, "removeMethodNames", "removeMethodNames", null);
            if (removedMethods != null)
            {
                foreach (string rm in removedMethods)
                    if (!string.IsNullOrWhiteSpace(rm)) effectiveMethods.Remove(rm.Trim());
            }

            var addedMethodSources = PatchJsonReader.ReadStringArray(rawRequest, "methods", "methods", null);
            if (addedMethodSources != null)
            {
                foreach (string src in addedMethodSources)
                {
                    string mName = ExtractMethodName(src);
                    if (!string.IsNullOrEmpty(mName)) effectiveMethods.Add(mName);
                }
            }

            for (int i = 0; i < patch.Fields.Count; i++)
            {
                var vf = patch.Fields[i];
                string fPath = "fields[" + i + "]";
                if (vf.IsComputed)
                {
                    if (string.IsNullOrWhiteSpace(vf.ViewMethod))
                        errors.Add(new ValidationIssue(fPath + ".viewMethod", "Computed view field '" + vf.Name + "' requires 'viewMethod'."));
                    else if (!effectiveMethods.Contains(vf.ViewMethod))
                        errors.Add(new ValidationIssue(fPath + ".viewMethod", "ViewMethod '" + vf.ViewMethod + "' does not exist in Methods on view '" + (current?.Name ?? "") + "'."));
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(vf.DataSource) || string.IsNullOrWhiteSpace(vf.DataField))
                        errors.Add(new ValidationIssue(fPath, "Bound view field '" + vf.Name + "' requires both 'dataSource' and 'dataField'."));
                }
            }

            return new PatchPlan<ViewPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxView target, ViewPatch patch)
        {
            var report = new List<string>();
            if (target.ViewMetadata == null)
                target.ViewMetadata = new AxQuerySimple { Name = "Metadata" };

            QueryMetadataBuilder.ApplyDataSourcesToQuery(target.ViewMetadata, patch.DataSources, patch.RemoveDataSources, report);

            foreach (string rmRange in patch.RemoveRanges)
            {
                bool removedAny = false;
                foreach (var ds in WalkAllDataSources(target.ViewMetadata.DataSources))
                {
                    var hit = ds.Ranges.FirstOrDefault(r => string.Equals(r.Name, rmRange, StringComparison.OrdinalIgnoreCase));
                    if (hit != null && ds.Ranges.Remove(hit.Name))
                        removedAny = true;
                }
                if (removedAny) report.Add("Range removed: " + rmRange);
            }

            foreach (var r in patch.Ranges)
            {
                AxQuerySimpleDataSource ds = !string.IsNullOrWhiteSpace(r.DataSource)
                    ? QueryMetadataBuilder.FindDataSourceByName(target.ViewMetadata.DataSources, r.DataSource)
                    : target.ViewMetadata.DataSources.FirstOrDefault();
                if (ds != null)
                {
                    QueryMetadataBuilder.AddRangesToDataSource(ds, new[] { r });
                    report.Add("Range added on " + ds.Name + ": " + (r.Name ?? r.Field));
                }
            }

            foreach (string rf in patch.RemoveFields)
            {
                var hit = target.Fields.FirstOrDefault(f => string.Equals(f.Name, rf, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Fields.Remove(hit.Name))
                    report.Add("View field removed: " + hit.Name);
            }

            foreach (var vf in patch.Fields)
            {
                var prev = target.Fields.FirstOrDefault(f => string.Equals(f.Name, vf.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Fields.Remove(prev.Name);
                var axField = InstantiateViewField(vf, _graphMapper);
                target.Fields.Add(axField);
                report.Add((prev != null ? "View field replaced: " : "View field added: ") + vf.Name);
            }

            foreach (string rfg in patch.RemoveFieldGroups)
            {
                var hit = target.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, rfg, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.FieldGroups.Remove(hit.Name))
                    report.Add("Field group removed: " + hit.Name);
            }

            foreach (var fg in patch.FieldGroups)
            {
                var prev = target.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, fg.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.FieldGroups.Remove(prev.Name);
                var axFg = new AxTableFieldGroup { Name = fg.Name };
                if (!string.IsNullOrEmpty(fg.Label)) axFg.Label = fg.Label;
                foreach (string fn in fg.Fields)
                    axFg.Fields.Add(new AxTableFieldGroupField { Name = fn, DataField = fn });
                target.FieldGroups.Add(axFg);
                report.Add((prev != null ? "Field group replaced: " : "Field group added: ") + fg.Name);
            }

            foreach (string rr in patch.RemoveRelations)
            {
                var hit = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rr, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Relations.Remove(hit.Name))
                    report.Add("View relation removed: " + hit.Name);
            }

            foreach (var rel in patch.Relations)
            {
                var prev = target.Relations.FirstOrDefault(r => string.Equals(r.Name, rel.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Relations.Remove(prev.Name);
                var axRel = new AxViewRelation { Name = rel.Name, RelatedTable = rel.RelatedTable };
                if (rel.Properties != null && rel.Properties.Count > 0)
                    _graphMapper.ApplyScalarProperties(axRel, rel.Properties);
                foreach (var c in rel.Constraints)
                {
                    if ("Fixed".Equals(c.ConstraintKind, StringComparison.OrdinalIgnoreCase))
                    {
                        axRel.Constraints.Add(new AxViewRelationConstraintFixed
                        {
                            Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.Field ?? "Fixed"),
                            Field = c.Field,
                            Value = c.Value ?? 0
                        });
                    }
                    else if ("RelatedFixed".Equals(c.ConstraintKind, StringComparison.OrdinalIgnoreCase))
                    {
                        axRel.Constraints.Add(new AxViewRelationConstraintRelatedFixed
                        {
                            Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.RelatedField ?? "RelatedFixed"),
                            RelatedField = c.RelatedField,
                            Value = c.Value ?? 0
                        });
                    }
                    else
                    {
                        axRel.Constraints.Add(new AxViewRelationConstraintField
                        {
                            Name = !string.IsNullOrEmpty(c.Name) ? c.Name : (c.Field ?? "") + "_" + (c.RelatedField ?? ""),
                            Field = c.Field,
                            RelatedField = c.RelatedField
                        });
                    }
                }
                target.Relations.Add(axRel);
                report.Add((prev != null ? "View relation replaced: " : "View relation added: ") + rel.Name);
            }

            return report;
        }

        internal static AxViewField InstantiateViewField(ViewFieldPatchEntry vf, IMetadataGraphMapper mapper)
        {
            AxViewField field;
            if (!vf.IsComputed)
            {
                field = new AxViewFieldBound
                {
                    Name = vf.Name,
                    DataSource = vf.DataSource,
                    DataField = vf.DataField
                };
            }
            else
            {
                AxViewFieldComputed comp;
                switch (vf.ComputedKind)
                {
                    case "Int": comp = new AxViewFieldComputedInt(); break;
                    case "Int64": comp = new AxViewFieldComputedInt64(); break;
                    case "Real": comp = new AxViewFieldComputedReal(); break;
                    case "Enum":
                        var ce = new AxViewFieldComputedEnum();
                        if (!string.IsNullOrEmpty(vf.EnumType)) ce.EnumType = vf.EnumType;
                        comp = ce;
                        break;
                    case "Date": comp = new AxViewFieldComputedDate(); break;
                    case "UtcDateTime": comp = new AxViewFieldComputedUtcDateTime(); break;
                    default: comp = new AxViewFieldComputedString(); break;
                }
                comp.Name = vf.Name;
                comp.ViewMethod = vf.ViewMethod;
                if (!string.IsNullOrEmpty(vf.ExtendedDataType))
                    comp.ExtendedDataType = vf.ExtendedDataType;
                field = comp;
            }

            if (vf.Label != null) field.Label = vf.Label;
            if (vf.HelpText != null) field.HelpText = vf.HelpText;
            if (vf.Properties != null && vf.Properties.Count > 0)
                mapper.ApplyScalarProperties(field, vf.Properties);

            return field;
        }

        internal static void ParseViewFields(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<ViewFieldPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                string dataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource")?.Trim();
                string dataField = PatchJsonReader.ReadString(d, "dataField", "DataField")?.Trim();
                string viewMethod = PatchJsonReader.ReadString(d, "viewMethod", "ViewMethod", "method", "Method")?.Trim();
                string rawType = PatchJsonReader.ReadString(d, "fieldType", "FieldType", "$type")?.Trim();

                if (string.IsNullOrWhiteSpace(name))
                    name = dataField;
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "View field 'name' is required."));
                    continue;
                }

                bool isComputed = !string.IsNullOrWhiteSpace(viewMethod)
                    || (!string.IsNullOrWhiteSpace(rawType)
                        && !string.Equals(rawType, "Bound", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(rawType, "AxViewFieldBound", StringComparison.OrdinalIgnoreCase));

                string computedKind = "String";
                if (isComputed && !string.IsNullOrWhiteSpace(rawType))
                {
                    string stripped = rawType.StartsWith("Computed", StringComparison.OrdinalIgnoreCase)
                        ? rawType.Substring("Computed".Length)
                        : rawType;
                    computedKind = DataModelReferenceLookup.NormalizeFieldBaseKind(stripped) ?? "String";
                }

                target.Add(new ViewFieldPatchEntry
                {
                    Name = name,
                    IsComputed = isComputed,
                    ComputedKind = computedKind,
                    DataSource = dataSource,
                    DataField = dataField,
                    ViewMethod = viewMethod,
                    ExtendedDataType = PatchJsonReader.ReadString(d, "extendedDataType", "ExtendedDataType")?.Trim(),
                    EnumType = PatchJsonReader.ReadString(d, "enumType", "EnumType")?.Trim(),
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    HelpText = PatchJsonReader.ReadString(d, "helpText", "HelpText"),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                });
            }
        }

        internal static void ParseViewRanges(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<ViewRangePatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string field = PatchJsonReader.ReadString(d, "field", "Field")?.Trim();
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(field) && string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".field", "Range 'field' is required."));
                    continue;
                }
                target.Add(new ViewRangePatchEntry
                {
                    DataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource", "parent", "Parent")?.Trim(),
                    Name = name,
                    Field = field ?? name,
                    Value = PatchJsonReader.ReadString(d, "value", "Value")
                });
            }
        }

        private static void ParseFieldGroups(
            IReadOnlyDictionary<string, object> req,
            List<TableFieldGroupPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "fieldGroups", "fieldGroups", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue("fieldGroups[" + i + "].name", "Field group 'name' is required."));
                    continue;
                }
                var fg = new TableFieldGroupPatchEntry { Name = name, Label = PatchJsonReader.ReadString(d, "label", "Label") };
                var fList = PatchJsonReader.ReadStringArray(d, "fields", "fieldGroups[" + i + "].fields", errors);
                if (fList != null) fg.Fields.AddRange(fList.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                target.Add(fg);
            }
        }

        private static void ParseRelations(
            IReadOnlyDictionary<string, object> req,
            List<TableRelationPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "relations", "relations", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "relations[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Relation 'name' is required."));
                    continue;
                }
                var rel = new TableRelationPatchEntry
                {
                    Name = name,
                    RelatedTable = PatchJsonReader.ReadString(d, "relatedTable", "RelatedTable")?.Trim(),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                };
                var cObjs = PatchJsonReader.ReadObjectArray(d, "constraints", itemPath + ".constraints", errors);
                if (cObjs != null)
                {
                    for (int cIdx = 0; cIdx < cObjs.Count; cIdx++)
                    {
                        var cd = cObjs[cIdx];
                        rel.Constraints.Add(new TableRelationConstraintPatchEntry
                        {
                            ConstraintKind = PatchJsonReader.ReadString(cd, "$type", "constraintType", "type") ?? "Field",
                            Name = PatchJsonReader.ReadString(cd, "name", "Name"),
                            Field = PatchJsonReader.ReadString(cd, "field", "Field")?.Trim(),
                            RelatedField = PatchJsonReader.ReadString(cd, "relatedField", "RelatedField")?.Trim(),
                            Value = PatchJsonReader.ReadOptionalInt(cd, "value", itemPath + ".constraints[" + cIdx + "]", errors)
                        });
                    }
                }
                target.Add(rel);
            }
        }

        private static void ReadRemovals(IReadOnlyDictionary<string, object> req, string key, List<string> target, List<ValidationIssue> errors)
        {
            var arr = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (arr == null) return;
            foreach (string s in arr)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    target.Add(s.Trim());
            }
        }

        private static IEnumerable<AxQuerySimpleDataSource> WalkAllDataSources(IEnumerable<AxQuerySimpleDataSource> list)
        {
            if (list == null) yield break;
            foreach (var ds in list)
            {
                if (ds == null) continue;
                yield return ds;
                foreach (var child in WalkAllDataSources(ds.DataSources))
                    yield return child;
            }
        }

        private static string ExtractMethodName(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            int paren = source.IndexOf('(');
            if (paren <= 0) return null;
            int end = paren - 1;
            while (end >= 0 && char.IsWhiteSpace(source[end])) end--;
            int start = end;
            while (start >= 0 && (char.IsLetterOrDigit(source[start]) || source[start] == '_')) start--;
            string token = source.Substring(start + 1, end - start);
            return token.Length > 0 ? token : null;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxView"/> (<c>IMetadataProvider.Views</c>).
    /// </summary>
    public sealed class AxViewHandler : ElementHandler<AxView>
    {
        public AxViewHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ViewIncrementalPatcher patcher = null,
            IElementTemplate<AxView> template = null)
            : base(
                "AxView",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxView>("AxView"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new ViewIncrementalPatcher(graphMapper))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxView candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.Query) && !provider.Queries.Exists(candidate.Query))
                issues.Add(new ValidationIssue("Query", "Query '" + candidate.Query + "' not found."));

            var dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.ViewMetadata != null)
            {
                QueryMetadataBuilder.ValidateQuerySimpleDataSources(candidate.ViewMetadata, provider, "ViewMetadata", issues);
                foreach (var kv in DataModelReferenceLookup.CollectQueryDataSourcesMap(candidate.ViewMetadata.DataSources))
                    dsMap[kv.Key] = kv.Value;
            }
            if (!string.IsNullOrWhiteSpace(candidate.Query))
            {
                foreach (var kv in DataModelReferenceLookup.CollectQueryElementDataSourcesMap(provider, candidate.Query))
                    if (!dsMap.ContainsKey(kv.Key)) dsMap[kv.Key] = kv.Value;
            }

            var methodNames = new HashSet<string>(
                (candidate.Methods ?? Enumerable.Empty<AxMethod>()).Where(m => m != null && !string.IsNullOrEmpty(m.Name)).Select(m => m.Name),
                StringComparer.OrdinalIgnoreCase);

            var ownViewFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (candidate.Fields != null)
            {
                foreach (var f in candidate.Fields)
                {
                    if (f == null) continue;
                    ownViewFieldNames.Add(f.Name);
                    string fPath = "Fields[" + f.Name + "]";

                    if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, f.ConfigurationKey))
                        issues.Add(new ValidationIssue(fPath + ".ConfigurationKey", "ConfigurationKey '" + f.ConfigurationKey + "' not found."));

                    if (f is AxViewFieldBound bound)
                    {
                        if (string.IsNullOrWhiteSpace(bound.DataSource) || !dsMap.TryGetValue(bound.DataSource, out string dsTable))
                        {
                            issues.Add(new ValidationIssue(fPath + ".DataSource", "DataSource '" + bound.DataSource + "' not found on view '" + candidate.Name + "'."));
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(bound.DataField)
                            || !DataModelReferenceLookup.TableOrViewHasField(provider, dsTable, bound.DataField, out _))
                        {
                            issues.Add(new ValidationIssue(fPath + ".DataField", "DataField '" + bound.DataField + "' not found on '" + dsTable + "' or its extensions."));
                        }
                    }
                    else if (f is AxViewFieldComputed computed)
                    {
                        string vm = !string.IsNullOrWhiteSpace(computed.ViewMethod) ? computed.ViewMethod : computed.Method;
                        if (string.IsNullOrWhiteSpace(vm))
                            issues.Add(new ValidationIssue(fPath + ".ViewMethod", "Computed view field '" + f.Name + "' requires ViewMethod."));
                        else if (!methodNames.Contains(vm))
                            issues.Add(new ValidationIssue(fPath + ".ViewMethod", "ViewMethod '" + vm + "' does not exist in Methods on view '" + candidate.Name + "'."));

                        if (!string.IsNullOrWhiteSpace(computed.ExtendedDataType) && !DataModelReferenceLookup.EdtExists(provider, computed.ExtendedDataType))
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + computed.ExtendedDataType + "' not found."));

                        if (computed is AxViewFieldComputedEnum compEnum
                            && !string.IsNullOrWhiteSpace(compEnum.EnumType)
                            && !DataModelReferenceLookup.EnumExists(provider, compEnum.EnumType))
                        {
                            issues.Add(new ValidationIssue(fPath + ".EnumType", "Enum '" + compEnum.EnumType + "' not found."));
                        }
                    }
                }
            }

            if (candidate.FieldGroups != null)
            {
                foreach (var fg in candidate.FieldGroups)
                {
                    if (fg?.Fields == null) continue;
                    foreach (var fgf in fg.Fields)
                    {
                        string df = fgf?.DataField ?? fgf?.Name;
                        if (!string.IsNullOrWhiteSpace(df) && !ownViewFieldNames.Contains(df) && !DataModelReferenceLookup.IsSystemField(df, out _))
                            issues.Add(new ValidationIssue("FieldGroups[" + fg.Name + "].Fields", "Field '" + df + "' not found in view '" + candidate.Name + "' Fields."));
                    }
                }
            }

            if (candidate.Relations != null)
            {
                foreach (var rel in candidate.Relations)
                {
                    if (rel == null) continue;
                    string rPath = "Relations[" + rel.Name + "]";
                    if (string.IsNullOrWhiteSpace(rel.RelatedTable) || !DataModelReferenceLookup.TableLikeExists(provider, rel.RelatedTable))
                    {
                        issues.Add(new ValidationIssue(rPath + ".RelatedTable", "RelatedTable '" + rel.RelatedTable + "' not found."));
                        continue;
                    }
                    foreach (var c in (rel.Constraints ?? Enumerable.Empty<AxViewRelationConstraint>()).OfType<AxViewRelationConstraintField>())
                    {
                        if (!string.IsNullOrWhiteSpace(c.Field) && !ownViewFieldNames.Contains(c.Field) && !DataModelReferenceLookup.IsSystemField(c.Field, out _))
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + c.Name + "].Field", "Field '" + c.Field + "' not found on view '" + candidate.Name + "'."));
                        if (!string.IsNullOrWhiteSpace(c.RelatedField) && !DataModelReferenceLookup.TableOrViewHasField(provider, rel.RelatedTable, c.RelatedField, out _))
                            issues.Add(new ValidationIssue(rPath + ".Constraints[" + c.Name + "].RelatedField", "RelatedField '" + c.RelatedField + "' not found on '" + rel.RelatedTable + "' or its extensions."));
                    }
                }
            }

            return issues;
        }

        protected override void OnAfterCommit(AxView committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            foreach (string w in QueryMetadataBuilder.UnrelatedJoinWarnings(
                committed.ViewMetadata, provider, QueryMetadataBuilder.RequestedDataSourceNames(input.ParsedRequest)))
                reportLines.Add("WARNING: " + w);
        }

        protected override void EnrichReadResult(AxView element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (element.ViewMetadata != null)
                DataEntityRules.AddReadArray(result, "dataSources", DataEntityRules.QueryDataSourcesForRead(element.ViewMetadata));
            DataEntityRules.AddReadArray(result, "fields", ViewFieldsForRead(element.Fields));
            var groups = (element.FieldGroups ?? Enumerable.Empty<AxTableFieldGroup>()).Where(g => g?.Fields != null && g.Fields.Count > 0).ToList();
            if (groups.Count > 0)
                result.FieldGroups = DataModelReferenceLookup.ExtractTableFieldGroups(groups);
            DataEntityRules.AddReadArray(result, "relations", ViewRelationsForRead(element.Relations));
        }

        private static List<Dictionary<string, object>> ViewFieldsForRead(IEnumerable<AxViewField> fields)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var f in fields ?? Enumerable.Empty<AxViewField>())
            {
                if (f == null) continue;
                var d = new Dictionary<string, object> { ["name"] = f.Name };
                if (f is AxViewFieldBound b)
                {
                    d["dataSource"] = b.DataSource ?? "";
                    d["dataField"] = b.DataField ?? "";
                }
                else if (f is AxViewFieldComputed c)
                {
                    d["fieldType"] = "Computed" + c.GetType().Name.Substring("AxViewFieldComputed".Length);
                    d["viewMethod"] = !string.IsNullOrEmpty(c.ViewMethod) ? c.ViewMethod : c.Method;
                    if (!string.IsNullOrEmpty(c.ExtendedDataType)) d["extendedDataType"] = c.ExtendedDataType;
                    if (c is AxViewFieldComputedEnum ce && !string.IsNullOrEmpty(ce.EnumType)) d["enumType"] = ce.EnumType;
                }
                if (!string.IsNullOrEmpty(f.Label)) d["label"] = f.Label;
                if (!string.IsNullOrEmpty(f.HelpText)) d["helpText"] = f.HelpText;
                var props = DataEntityRules.NonDefaultScalars(f, "Name", "DataSource", "DataField", "Label", "HelpText", "ViewMethod", "Method",
                    "ExtendedDataType", "EnumType");
                if (props.Count > 0) d["properties"] = props;
                list.Add(d);
            }
            return list;
        }

        private static List<Dictionary<string, object>> ViewRelationsForRead(IEnumerable<AxViewRelation> relations)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var r in relations ?? Enumerable.Empty<AxViewRelation>())
            {
                if (r == null) continue;
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["relatedTable"] = r.RelatedTable ?? "" };
                var props = DataEntityRules.NonDefaultScalars(r, "Name", "RelatedTable");
                if (props.Count > 0) d["properties"] = props;
                var constraints = new List<Dictionary<string, object>>();
                foreach (var c in r.Constraints ?? Enumerable.Empty<AxViewRelationConstraint>())
                {
                    if (c is AxViewRelationConstraintField cf)
                        constraints.Add(new Dictionary<string, object> { ["field"] = cf.Field, ["relatedField"] = cf.RelatedField });
                    else if (c is AxViewRelationConstraintFixed fx)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "Fixed", ["field"] = fx.Field, ["value"] = fx.Value });
                    else if (c is AxViewRelationConstraintRelatedFixed rf)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "RelatedFixed", ["relatedField"] = rf.RelatedField, ["value"] = rf.Value });
                }
                d["constraints"] = constraints;
                list.Add(d);
            }
            return list;
        }
    }
}
