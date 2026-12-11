using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>Joins of query data sources (queries, views, data entities): whether the joined tables are related.</summary>
    public interface IQueryJoinRules
    {
        /// <summary>Warnings for joins with relations=true between two tables that no relation links (only data sources in <paramref name="onlyNames"/>).</summary>
        List<string> UnrelatedJoinWarnings(AxQuerySimple query, IMetadataProvider provider, ICollection<string> onlyNames);

        /// <summary>True when a relation or EDT reference links the two tables, or when either is not a table.</summary>
        bool TablesRelated(IMetadataProvider provider, string a, string b);
    }

    public sealed class QueryJoinRules : IQueryJoinRules
    {
        /// <summary>
        /// Warnings for joins with relations=true (UseRelations=Yes, no explicit link) between two tables that no relation links.
        /// Standard queries, views and entities do it rarely (8 of 1,434 such joins); the platform saves and compiles it, so it is
        /// reported, not refused. Only data sources in <paramref name="onlyNames"/> are checked.
        /// </summary>
        public List<string> UnrelatedJoinWarnings(AxQuerySimple query, IMetadataProvider provider, ICollection<string> onlyNames)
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
        public bool TablesRelated(IMetadataProvider provider, string a, string b)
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
    }
}
