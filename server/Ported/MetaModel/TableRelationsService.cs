using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Service;
using XppVsCode.Server.Host;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    // Entity relationship diagram data: a table's fields, primary key and relations (table extensions included),
    // and which tables have relations to a table (the cross-reference database does not record relations).
    internal sealed class TableRelationsService : ITableRelations
    {
        private readonly IMetadataCore _core;
        private readonly IMetadataReaders _readers;
        private readonly IModelCatalog _catalog;

        public TableRelationsService(IMetadataCore core, IMetadataReaders readers, IModelCatalog catalog)
        {
            _core = core;
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        private IMetaModelService MetaService => _core.MetaService;
        private IMetadataProvider MetadataProvider => _core.MetadataProvider;
        private bool IsCustomModel(string modelName) => _core.IsCustomModel(modelName);
        private string GetObjectModelName(string objectType, string objectName) => _core.ObjectModelName(objectType, objectName);
        private Dictionary<string, AxTableField> GetEffectiveTableFields(string tableName) => _core.EffectiveTableFields(tableName);

        public string TableErdJson(string[] tableNames)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var tables = new List<Dictionary<string, object>>();
            var missing = new List<string>();
            foreach (string name in (tableNames ?? new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).Take(200))
            {
                var table = MetaService.GetTable(name);
                if (table == null) { missing.Add(name); continue; }
                var extensions = GetExtensionNames(MetadataProvider.TableExtensions.GetPrimaryKeys(), table.Name)
                    .Select(n => MetadataProvider.TableExtensions.Read(n)).Where(e => e != null).ToList();

                var fields = (GetEffectiveTableFields(table.Name) ?? new Dictionary<string, AxTableField>()).Values
                    .Select(f => new Dictionary<string, object> { ["name"] = f.Name, ["type"] = FieldTypeName(f) }).ToList();

                var relations = new List<Dictionary<string, object>>();
                foreach (object r in Items(table.Relations).Concat(extensions.SelectMany(e => Items(e.Relations))))
                {
                    var constraints = new List<Dictionary<string, object>>();
                    foreach (object c in Items(r.GetType().GetProperty("Constraints")?.GetValue(r)))
                    {
                        var d = new Dictionary<string, object> { ["kind"] = c.GetType().Name.Replace("AxTableRelationConstraint", "") };
                        foreach (string p in new[] { "Field", "RelatedField", "Value", "ValueStr" })
                        {
                            object v = c.GetType().GetProperty(p)?.GetValue(c);
                            if (v != null && v.ToString() != "") d[p == "ValueStr" ? "value" : char.ToLowerInvariant(p[0]) + p.Substring(1)] = v.ToString();
                        }
                        constraints.Add(d);
                    }
                    relations.Add(new Dictionary<string, object>
                    {
                        ["name"] = GetStringProperty(r, "Name"),
                        ["relatedTable"] = GetStringProperty(r, "RelatedTable"),
                        ["cardinality"] = r.GetType().GetProperty("Cardinality")?.GetValue(r)?.ToString(),
                        ["relatedCardinality"] = r.GetType().GetProperty("RelatedTableCardinality")?.GetValue(r)?.ToString(),
                        ["relationshipType"] = r.GetType().GetProperty("RelationshipType")?.GetValue(r)?.ToString(),
                        ["constraints"] = constraints,
                    });
                }

                // Primary key: the PrimaryIndex's fields; a surrogate key is RecId.
                string primaryIndex = table.PrimaryIndex;
                var key = new List<string>();
                if (string.IsNullOrEmpty(primaryIndex) || primaryIndex.Equals("SurrogateKey", StringComparison.OrdinalIgnoreCase))
                    key.Add("RecId");
                else
                {
                    object index = Items(table.Indexes).FirstOrDefault(i => string.Equals(GetStringProperty(i, "Name"), primaryIndex, StringComparison.OrdinalIgnoreCase));
                    foreach (object f in Items(index?.GetType().GetProperty("Fields")?.GetValue(index)))
                        key.Add(GetStringProperty(f, "DataField"));
                }

                string model = GetObjectModelName("AxTable", table.Name);
                tables.Add(new Dictionary<string, object>
                {
                    ["name"] = table.Name,
                    ["label"] = table.Label,
                    ["model"] = model,
                    ["isCustom"] = IsCustomModel(model),
                    ["tableGroup"] = table.TableGroup.ToString(),
                    ["saveDataPerCompany"] = !string.Equals(table.SaveDataPerCompany.ToString(), "No", StringComparison.OrdinalIgnoreCase),
                    ["primaryIndex"] = primaryIndex,
                    ["primaryKey"] = key.Where(k => !string.IsNullOrEmpty(k)).ToList(),
                    ["fields"] = fields,
                    ["relations"] = relations,
                });
            }
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["tables"] = tables, ["missing"] = missing });
        }

        private static IEnumerable<object> Items(object collection) =>
            collection is IEnumerable e ? e.Cast<object>().Where(o => o != null) : Enumerable.Empty<object>();

        // ── Incoming relations ──

        private readonly object _relationIndexLock = new object();
        private Dictionary<string, HashSet<string>> _referenceRelations;
        private string _referenceRelationsKey;
        private int _referenceGeneration = -1;
        private static readonly Regex TableName = new Regex(@"^[A-Za-z_]\w*$", RegexOptions.Compiled);

        /// <summary>Tables (and table extensions' base tables) that have a relation to the table.</summary>
        public string IncomingRelationsJson(string tableName, bool force)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var index = RelationIndex(force, out bool fromCache);
            var sources = index.TryGetValue(tableName ?? "", out var set) ? set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true, ["table"] = tableName, ["tables"] = sources, ["ms"] = sw.ElapsedMilliseconds, ["cached"] = fromCache,
            });
        }

        // Microsoft's tables are read through the metadata API once and kept on disk (keyed by their models' versions and the
        // table names); your tables and table extensions are read on every call.
        private Dictionary<string, HashSet<string>> RelationIndex(bool force, out bool fromCache)
        {
            lock (_relationIndexLock)
            {
                var customModels = _catalog.CustomModels.Select(m => m.Name).ToList();
                var custom = new HashSet<string>(customModels, StringComparer.OrdinalIgnoreCase);
                bool Mine(KeyValuePair<string, string> n) => n.Value != null && custom.Contains(n.Value);
                fromCache = true;
                if (force || _referenceRelations == null || _referenceGeneration != _readers.Generation)
                {
                var tables = _readers.NamesWithModel("AxTable");
                var extensions = _readers.NamesWithModel("AxTableExtension");
                string key = "1|" + string.Join("|", _catalog.Models.Where(m => !m.IsCustom).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(m => m.Name + "=" + m.Info.VersionMajor + "." + m.Info.VersionMinor + "." + m.Info.VersionBuild + "." + m.Info.VersionRevision))
                    + "|" + Signature(tables.Where(n => !Mine(n))) + "|" + Signature(extensions.Where(n => !Mine(n)));
                _referenceGeneration = _readers.Generation;
                if (force || _referenceRelations == null || _referenceRelationsKey != key)
                {
                    string cacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode", "cache");
                    string file = Path.Combine(cacheFolder, "relations-api-" + string.Join("_", _catalog.Models.Where(m => !m.IsCustom).Select(m => m.PackageFolder).Distinct()).GetHashCode().ToString("x") + ".json");
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    _referenceRelations = null;
                    if (!force && File.Exists(file))
                    {
                        try
                        {
                            var cached = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                            if (cached != null && (cached["key"] as string) == key)
                            {
                                var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                                foreach (var kv in (Dictionary<string, object>)cached["incoming"])
                                    map[kv.Key] = new HashSet<string>(((IEnumerable)kv.Value).Cast<object>().Select(o => o.ToString()), StringComparer.OrdinalIgnoreCase);
                                _referenceRelations = map;
                            }
                        }
                        catch (Exception ex) { LogIgnored("Reading the relation index cache", ex); }
                    }
                    if (_referenceRelations == null)
                    {
                        fromCache = false;
                        _referenceRelations = ReadRelations(tables.Where(n => !Mine(n)).Select(n => n.Key), extensions.Where(n => !Mine(n)).Select(n => n.Key));
                        try
                        {
                            Directory.CreateDirectory(cacheFolder);
                            File.WriteAllText(file, serializer.Serialize(new Dictionary<string, object>
                            {
                                ["key"] = key, ["incoming"] = _referenceRelations.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
                            }));
                        }
                        catch (Exception ex) { LogIgnored("Writing the relation index cache", ex); }
                    }
                    _referenceRelationsKey = key;
                }
                }
                var result = _referenceRelations.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                foreach (var kv in ReadRelations(customModels.SelectMany(m => _readers.NamesInModel("AxTable", m)).ToList(), customModels.SelectMany(m => _readers.NamesInModel("AxTableExtension", m)).ToList()))
                {
                    if (!result.TryGetValue(kv.Key, out var set)) result[kv.Key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.UnionWith(kv.Value);
                }
                return result;
            }
        }

        private static string Signature(IEnumerable<KeyValuePair<string, string>> names)
        {
            var list = names.Select(n => n.Key + "@" + n.Value).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            return list.Count + ":" + string.Join(",", list).GetHashCode().ToString("x");
        }

        /// <summary>Related table -> tables (extensions: their base table) whose relations point to it, through the metadata API.</summary>
        private Dictionary<string, HashSet<string>> ReadRelations(IEnumerable<string> tables, IEnumerable<string> extensions)
        {
            var found = new ConcurrentDictionary<string, ConcurrentDictionary<string, byte>>(StringComparer.OrdinalIgnoreCase);
            void Visit(string name, object element)
            {
                string source = name.Split('.')[0];
                foreach (object relation in Items(element.GetType().GetProperty("Relations")?.GetValue(element)))
                {
                    string related = (GetStringProperty(relation, "RelatedTable") ?? "").Trim();
                    if (!TableName.IsMatch(related) || related.Equals(source, StringComparison.OrdinalIgnoreCase)) continue;
                    found.GetOrAdd(related, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))[source] = 0;
                }
            }
            _readers.ReadEach("AxTable", tables, Visit);
            _readers.ReadEach("AxTableExtension", extensions, Visit);
            return found.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value.Keys, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        }
    }
}
