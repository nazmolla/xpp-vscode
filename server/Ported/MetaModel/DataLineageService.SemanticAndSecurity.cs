using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using XppVsCode.Server.Host;
using XppVsCode.Server.Tools;

namespace XppVsCode.Server.MetaModel
{
    internal sealed partial class DataLineageService
    {
        private const int MaxSemanticTables = 30;
        private const int MaxColumnsPerTable = 80;
        private const int MaxEnumTables = 15;
        internal const string CompanyTableName = "Company";
        internal const string SecurityBridgeTableName = "Security User Company";
        private const string SecurityBridgeView = "vw_fnoUserCompanyAccess";

        private static readonly HashSet<string> FactTableGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Transaction", "TransactionHeader", "TransactionLine", "WorksheetHeader", "WorksheetLine",
        };

        // Roles every user (or the administrator) has: filtering on them grants (nearly) everyone access.
        private static readonly HashSet<string> BaselineRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SystemUser", "-SYSADMIN-" };

        // ── Semantic model (TMDL) ──

        public string GenerateSemanticModelJson(string modelName, string[] tables, string[] entities, string[] measurements, string language, bool includeEnumTables, string mode)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string lang = LabelStore.IsLanguage(language) ? language : "en-US";
            string semName = string.IsNullOrWhiteSpace(modelName) ? "FnOSemanticModel" : SanitizeTmdlId(modelName.Trim());
            string storageMode = NormalizeStorageMode(mode);

            var notes = new List<string>();
            var resolved = ResolveModelTables(tables, entities, measurements, notes);
            if (resolved.Count == 0)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "No tables could be resolved. Provide tables, entities, or measurements." });

            var descs = DescribeModelTables(resolved, lang, out bool truncated);
            if (descs.Count == 0)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "None of the resolved tables exist in metadata." });

            var model = ComposeSemanticModel(semName, lang, storageMode, descs, includeEnumTables);
            notes.AddRange(model.Notes);
            if (truncated) notes.Add("Only the first " + MaxSemanticTables + " tables (by name) are in the model.");

            string summary = RenderSemanticSummaryMarkdown(semName, lang, storageMode, model, notes);
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["modelName"] = semName,
                ["language"] = lang,
                ["mode"] = storageMode,
                ["tableCount"] = model.Tables.Count,
                ["fileCount"] = model.Files.Count,
                ["files"] = model.Files,
                ["relationships"] = model.Relationships,
                ["skippedRelationships"] = model.SkippedRelationships,
                ["summary"] = summary,
            });
        }

        /// <summary>The physical tables of the requested tables, entities and Entity Store measurements (blueprints).</summary>
        private Dictionary<string, HashSet<string>> ResolveModelTables(string[] tables, string[] entities, string[] measurements, List<string> notes)
        {
            var resolved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in tables ?? new string[0])
                ResolveObjectToPhysicalTables(t, "Table", resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            foreach (string e in entities ?? new string[0])
                ResolveObjectToPhysicalTables(e, "Entity:" + e, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (measurements != null && measurements.Length > 0)
            {
                var measSet = new HashSet<string>(measurements.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase);
                var dimsByName = ScanAggregateDimensions(null).ToDictionary(d => d.Name, d => d, StringComparer.OrdinalIgnoreCase);
                foreach (var meas in ScanAggregateMeasurements(null, measSet))
                {
                    notes?.Add("Blueprint from Entity Store measurement '" + meas.Name + "' (Entity Store AxDW is Power BI Embedded-only; this model reads Fabric Link physical tables).");
                    foreach (string mgTable in meas.MeasureGroupTables)
                        ResolveObjectToPhysicalTables(mgTable, "Measurement:" + meas.Name, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    foreach (string dn in meas.DimensionNames)
                        if (dimsByName.TryGetValue(dn, out var dim) && !string.IsNullOrEmpty(dim.Table))
                            ResolveObjectToPhysicalTables(dim.Table, "Dimension:" + dim.Name, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
            }
            return resolved;
        }

        /// <summary>Describes the model's tables in a fixed order (by name, capped), so table names are the same in every tool.</summary>
        private List<Dictionary<string, object>> DescribeModelTables(Dictionary<string, HashSet<string>> resolved, string lang, out bool truncated)
        {
            truncated = resolved.Count > MaxSemanticTables;
            var descs = new List<Dictionary<string, object>>();
            foreach (string name in resolved.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(MaxSemanticTables))
            {
                var desc = DescribeTable(name, lang, maxRelations: 200, includeIncoming: false);
                if (desc != null) descs.Add(desc);
            }
            return descs;
        }

        internal sealed class SemanticModel
        {
            public readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<Dictionary<string, object>> Tables = new List<Dictionary<string, object>>();
            public readonly List<Dictionary<string, object>> Relationships = new List<Dictionary<string, object>>();
            public readonly List<string> SkippedRelationships = new List<string>();
            public readonly List<string> Notes = new List<string>();
        }

        private sealed class PlannedRelationship
        {
            public string FromTable, FromField, ToTable, ToField, Name;
            public bool IsActive = true, ToMany, Partial;
        }

        /// <summary>
        /// Builds the TMDL folder of a star schema from table descriptions (<see cref="DescribeTable"/>). Every F&amp;O relation
        /// between two model tables is emitted, kept loadable: a 'to' column that isn't unique (anything but RecId or the
        /// whole key of a global table) makes it many-to-many; a composite or fixed-value relation is emitted on its first
        /// field pair, inactive; a relation that would add a second filter path is inactive. Only relations whose fields
        /// aren't columns, or whose columns differ in type, are left out.
        /// </summary>
        internal static SemanticModel ComposeSemanticModel(string semName, string lang, string storageMode, IList<Dictionary<string, object>> descs, bool includeEnumTables)
        {
            var result = new SemanticModel();
            var byName = descs.ToDictionary(d => StrVal(d, "name"), d => d, StringComparer.OrdinalIgnoreCase);
            var displayNames = TableDisplayNames(descs);
            var usedNames = new HashSet<string>(displayNames.Values, StringComparer.OrdinalIgnoreCase) { CompanyTableName, SecurityBridgeTableName };
            bool anyPerCompany = descs.Any(d => BoolVal(d, "saveDataPerCompany"));

            // Relationships first: the columns they use are always in the model.
            var planned = new List<PlannedRelationship>();
            var required = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var relNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var relSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var desc in descs)
            {
                string from = StrVal(desc, "name");
                foreach (var r in ListVal(desc, "relations"))
                {
                    string to = StrVal(r, "relatedTable");
                    if (string.IsNullOrEmpty(to) || !byName.TryGetValue(to, out var toDesc) || string.Equals(to, from, StringComparison.OrdinalIgnoreCase))
                        continue;
                    to = StrVal(toDesc, "name");
                    string label = from + "." + StrVal(r, "name") + " -> " + to;
                    var constraints = ListVal(r, "constraints");
                    var pairs = constraints.Where(c => StrVal(c, "field") != "" && StrVal(c, "relatedField") != "").ToList();
                    if (pairs.Count == 0) continue;
                    string f = StrVal(pairs[0], "field"), rf = StrVal(pairs[0], "relatedField");
                    string fromType = FieldTypeOf(desc, f), toType = FieldTypeOf(toDesc, rf);
                    if (fromType == null || toType == null || MapTmdlType(fromType) != MapTmdlType(toType))
                    {
                        result.SkippedRelationships.Add(label + ": " + (fromType == null || toType == null ? "field isn't a column" : "data types differ") + ".");
                        continue;
                    }
                    if (!relSeen.Add(from + "." + f + "->" + to + "." + rf)) continue;
                    var p = new PlannedRelationship { FromTable = from, FromField = f, ToTable = to, ToField = rf, Name = UniqueId(SanitizeTmdlId(from + "_" + StrVal(r, "name")), relNames) };
                    var conditions = constraints.Where(c => c.ContainsKey("value")).ToList();
                    if (pairs.Count > 1 || conditions.Count > 0)
                    {
                        p.Partial = true;
                        result.SkippedRelationships.Add(label + ": emitted inactive on " + f + "=" + rf + " only; the F&O relation also needs "
                            + string.Join(", ", pairs.Skip(1).Select(x => StrVal(x, "field") + "=" + StrVal(x, "relatedField"))
                                .Concat(conditions.Select(c => (StrVal(c, "field") != "" ? StrVal(c, "field") : to + "." + StrVal(c, "relatedField")) + "=" + StrVal(c, "value"))))
                            + " (add a combined key column in a SQL view).");
                    }
                    if (!IsUniqueColumn(toDesc, rf))
                    {
                        p.ToMany = true;
                        result.SkippedRelationships.Add(label + ": many-to-many, " + to + "." + rf + " isn't unique"
                            + (BoolVal(toDesc, "saveDataPerCompany") ? " across companies (key is DataAreaId + " + rf + ")." : "."));
                    }
                    planned.Add(p);
                    Require(required, from, f);
                    Require(required, to, rf);
                }
            }
            if (anyPerCompany)
                foreach (var desc in descs.Where(d => BoolVal(d, "saveDataPerCompany")))
                {
                    string t = StrVal(desc, "name");
                    planned.Add(new PlannedRelationship { FromTable = t, FromField = "DataAreaId", ToTable = CompanyTableName, ToField = "DataAreaId", Name = UniqueId(SanitizeTmdlId(t + "_Company"), relNames) });
                }

            // Filters flow from the 'to' (one) side to the 'from' (many) side; a second filter path between two tables is ambiguous.
            var active = new List<KeyValuePair<string, string>>();
            foreach (var p in planned)
            {
                if (p.Partial)
                {
                    p.IsActive = false;
                    continue;
                }
                active.Add(new KeyValuePair<string, string>(p.ToTable, p.FromTable));
                if (!HasUniqueFilterPaths(active))
                {
                    active.RemoveAt(active.Count - 1);
                    p.IsActive = false;
                }
            }
            var inactiveCompany = planned.Where(p => !p.IsActive && p.ToTable == CompanyTableName).Select(p => p.FromTable).ToList();
            if (inactiveCompany.Count > 0)
                result.Notes.Add("Company relationships left inactive (another filter path already reaches them): " + string.Join(", ", inactiveCompany)
                    + ". The Company slicer doesn't filter these tables; row-level security filters them directly.");

            // Root files (PBIP / TMDL folder layout).
            result.Files["database.tmdl"] = "database " + QuoteTmdl(semName) + "\n\tcompatibilityLevel: 1604\n";
            var modelTmdl = new StringBuilder();
            modelTmdl.AppendLine("model Model");
            modelTmdl.AppendLine("\tculture: " + lang);
            modelTmdl.AppendLine("\tdefaultPowerBIDataSourceVersion: powerBI_V3");
            modelTmdl.AppendLine("\tdiscourageImplicitMeasures");
            result.Files["model.tmdl"] = modelTmdl.ToString();
            result.Files["expressions.tmdl"] = BuildExpressionsTmdl(storageMode);

            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var columnNames = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (anyPerCompany)
            {
                result.Files[UniqueFile("tables/", CompanyTableName, fileNames)] = BuildCompanyTableTmdl(storageMode);
                columnNames[CompanyTableName] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DataAreaId"] = "DataAreaId" };
            }

            var enumTables = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var desc in descs)
            {
                string tech = StrVal(desc, "name");
                string display = displayNames[tech];
                string tg = StrVal(desc, "tableGroup");
                bool isFact = FactTableGroups.Contains(tg);
                required.TryGetValue(tech, out var req);
                result.Files[UniqueFile("tables/", display, fileNames)] = BuildTableTmdl(desc, display, isFact, storageMode, req, out var cols, out int omitted);
                columnNames[tech] = cols;
                if (omitted > 0)
                    result.Notes.Add("Table '" + tech + "': " + omitted + " field(s) left out (more than " + MaxColumnsPerTable + " columns, or container fields).");
                if (!string.IsNullOrEmpty(StrVal(desc, "extends")))
                    result.Notes.Add("Table '" + tech + "' extends '" + StrVal(desc, "extends") + "': its partition reads the SQL view vw_" + tech
                        + " (create it from xpp_plan_fabric_link). Direct Lake falls back to DirectQuery for views.");
                string vts = StrVal(desc, "validTimeState");
                if (!string.IsNullOrEmpty(vts) && !string.Equals(vts, "None", StringComparison.OrdinalIgnoreCase))
                    result.Notes.Add("Table '" + tech + "' is date-effective (ValidTimeState=" + vts + "): filter by ValidFrom/ValidTo or model it as a slowly changing dimension.");
                if (includeEnumTables && desc.TryGetValue("enums", out object eo) && eo is Dictionary<string, Dictionary<string, object>> enums)
                    foreach (var kv in enums)
                        if (!enumTables.ContainsKey(kv.Key)) enumTables[kv.Key] = kv.Value;

                result.Tables.Add(new Dictionary<string, object>
                {
                    ["table"] = tech,
                    ["displayName"] = display,
                    ["role"] = isFact ? "Fact" : "Dimension",
                    ["tableGroup"] = tg,
                    ["saveDataPerCompany"] = BoolVal(desc, "saveDataPerCompany"),
                });
            }

            if (includeEnumTables && enumTables.Count > 0)
            {
                if (storageMode == "directLake")
                    result.Notes.Add("Enum lookup tables are not generated in Direct Lake mode (a Direct Lake model can't hold import tables): join Fabric Link's GlobalOptionsetMetadata table for enum labels.");
                else
                {
                    foreach (var kv in enumTables.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(MaxEnumTables))
                    {
                        string enumDisplay = UniqueName("Enum " + kv.Key, kv.Key, usedNames);
                        usedNames.Add(enumDisplay);
                        result.Files[UniqueFile("tables/", enumDisplay, fileNames)] = BuildEnumLookupTmdl(kv.Key, enumDisplay, kv.Value);
                    }
                    result.Notes.Add("Enum lookup tables (up to " + MaxEnumTables + ") hold the enum values of this environment; they aren't related to the tables. For extensible enums prefer Fabric Link's GlobalOptionsetMetadata table.");
                }
            }

            var rel = new StringBuilder();
            foreach (var p in planned)
            {
                string fromDisplay = displayNames[p.FromTable];
                string toDisplay = p.ToTable == CompanyTableName ? CompanyTableName : displayNames[p.ToTable];
                string fromCol = columnNames[p.FromTable][p.FromField];
                string toCol = columnNames[p.ToTable][p.ToField];
                if (rel.Length > 0) rel.AppendLine();
                rel.AppendLine("relationship " + p.Name);
                if (!p.IsActive) rel.AppendLine("\tisActive: false");
                rel.AppendLine("\tfromColumn: " + QuoteTmdl(fromDisplay) + "." + QuoteTmdl(fromCol));
                rel.AppendLine("\ttoColumn: " + QuoteTmdl(toDisplay) + "." + QuoteTmdl(toCol));
                if (p.ToMany) rel.AppendLine("\ttoCardinality: many");
                result.Relationships.Add(new Dictionary<string, object>
                {
                    ["name"] = p.Name,
                    ["from"] = p.FromTable + "." + p.FromField,
                    ["to"] = p.ToTable + "." + p.ToField,
                    ["active"] = p.IsActive,
                    ["manyToMany"] = p.ToMany,
                    ["partial"] = p.Partial,
                });
            }
            if (rel.Length > 0) result.Files["relationships.tmdl"] = rel.ToString();
            return result;
        }

        /// <summary>Business names of the tables (labels), unique in the model; the same descriptions give the same names.</summary>
        internal static Dictionary<string, string> TableDisplayNames(IEnumerable<Dictionary<string, object>> descs)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CompanyTableName, SecurityBridgeTableName };
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in descs)
            {
                string tech = StrVal(d, "name");
                string display = UniqueName(CleanName(StrVal(d, "label")) ?? tech, tech, used);
                used.Add(display);
                names[tech] = display;
            }
            return names;
        }

        private static bool IsUniqueColumn(Dictionary<string, object> desc, string field)
        {
            if (string.Equals(field, "RecId", StringComparison.OrdinalIgnoreCase)) return true;
            if (BoolVal(desc, "saveDataPerCompany")) return false;
            var pk = desc.TryGetValue("primaryKey", out object o) && o is IEnumerable<string> keys ? keys.ToList() : new List<string>();
            return pk.Count == 1 && string.Equals(pk[0], field, StringComparison.OrdinalIgnoreCase);
        }

        private static string FieldTypeOf(Dictionary<string, object> desc, string field)
        {
            if (string.Equals(field, "RecId", StringComparison.OrdinalIgnoreCase)) return "Int64";
            if (string.Equals(field, "DataAreaId", StringComparison.OrdinalIgnoreCase)) return BoolVal(desc, "saveDataPerCompany") ? "String" : null;
            var f = ListVal(desc, "fields").FirstOrDefault(x => string.Equals(StrVal(x, "name"), field, StringComparison.OrdinalIgnoreCase));
            string type = f == null ? null : StrVal(f, "type");
            return type == null || type.IndexOf("Container", StringComparison.OrdinalIgnoreCase) >= 0 ? null : type;
        }

        private static void Require(Dictionary<string, HashSet<string>> required, string table, string field)
        {
            if (!required.TryGetValue(table, out var set)) required[table] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(field);
        }

        /// <summary>True when every table reaches every other table along at most one filter path (and there's no cycle).</summary>
        private static bool HasUniqueFilterPaths(List<KeyValuePair<string, string>> edges)
        {
            var next = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in edges)
            {
                if (!next.TryGetValue(e.Key, out var list)) next[e.Key] = list = new List<string>();
                list.Add(e.Value);
            }
            foreach (string start in next.Keys)
            {
                var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
                var stack = new Stack<string>();
                stack.Push(start);
                while (stack.Count > 0)
                    if (next.TryGetValue(stack.Pop(), out var targets))
                        foreach (string t in targets)
                        {
                            if (!reached.Add(t)) return false;
                            stack.Push(t);
                        }
            }
            return true;
        }

        private static string BuildExpressionsTmdl(string storageMode)
        {
            var expr = new StringBuilder();
            if (storageMode == "directLake")
            {
                expr.AppendLine("expression DatabaseQuery =");
                expr.AppendLine("\t\tlet");
                expr.AppendLine("\t\t    database = Sql.Database(\"<fabric-sql-analytics-endpoint>.datawarehouse.fabric.microsoft.com\", \"<lakehouse-or-warehouse-name>\")");
                expr.AppendLine("\t\tin");
                expr.AppendLine("\t\t    database");
                expr.AppendLine("\tannotation PBI_IncludeFutureArtifacts = False");
            }
            else
            {
                expr.AppendLine("expression FabricSqlEndpoint = \"<fabric-sql-analytics-endpoint>.datawarehouse.fabric.microsoft.com\" meta [IsParameterQuery=true, Type=\"Text\", IsParameterQueryRequired=true]");
                expr.AppendLine();
                expr.AppendLine("expression FabricDatabase = \"<lakehouse-or-warehouse-name>\" meta [IsParameterQuery=true, Type=\"Text\", IsParameterQueryRequired=true]");
            }
            return expr.ToString();
        }

        private static void AppendPartition(StringBuilder sb, string partitionName, string schema, string item, string storageMode)
        {
            sb.AppendLine();
            sb.AppendLine("\tpartition " + QuoteTmdl(partitionName) + " = " + (storageMode == "directLake" ? "entity" : "m"));
            if (storageMode == "directLake")
            {
                sb.AppendLine("\t\tmode: directLake");
                sb.AppendLine("\t\tsource");
                sb.AppendLine("\t\t\tentityName: " + item);
                sb.AppendLine("\t\t\tschemaName: " + schema);
                sb.AppendLine("\t\t\texpressionSource: DatabaseQuery");
            }
            else
            {
                sb.AppendLine("\t\tmode: import");
                sb.AppendLine("\t\tsource =");
                sb.AppendLine("\t\t\t\tlet");
                sb.AppendLine("\t\t\t\t    Source = Sql.Database(FabricSqlEndpoint, FabricDatabase),");
                sb.AppendLine("\t\t\t\t    Data = Source{[Schema=\"" + EscapeM(schema) + "\", Item=\"" + EscapeM(item) + "\"]}[Data]");
                sb.AppendLine("\t\t\t\tin");
                sb.AppendLine("\t\t\t\t    Data");
            }
        }

        private static void AppendColumn(StringBuilder sb, string name, string dataType, string sourceColumn, bool isKey = false, bool isHidden = false, string description = null, string formatString = null, string enumType = null)
        {
            sb.AppendLine();
            if (!string.IsNullOrEmpty(description)) sb.AppendLine("\t/// " + OneLine(description));
            sb.AppendLine("\tcolumn " + QuoteTmdl(name));
            sb.AppendLine("\t\tdataType: " + dataType);
            if (formatString != null) sb.AppendLine("\t\tformatString: " + formatString);
            if (isKey) sb.AppendLine("\t\tisKey");
            if (isHidden) sb.AppendLine("\t\tisHidden");
            sb.AppendLine("\t\tsourceColumn: " + sourceColumn);
            if (!string.IsNullOrEmpty(enumType)) sb.AppendLine("\t\tannotation FnO_Enum = " + enumType);
        }

        private static string BuildCompanyTableTmdl(string storageMode)
        {
            var sb = new StringBuilder();
            sb.AppendLine("/// F&O legal entities (Fabric Link kernel table DATAAREA, refreshed every 24 hours).");
            sb.AppendLine("table " + CompanyTableName);
            AppendColumn(sb, "DataAreaId", "string", "id", isKey: true);
            AppendColumn(sb, "Company Name", "string", "name");
            AppendPartition(sb, CompanyTableName, "dbo", "dataarea", storageMode);
            return sb.ToString();
        }

        /// <summary>One table: DataAreaId (per company), RecId (the key), then fields by label; the required fields always.</summary>
        private static string BuildTableTmdl(Dictionary<string, object> desc, string displayName, bool isFact, string storageMode, HashSet<string> requiredFields,
            out Dictionary<string, string> columnNames, out int omitted)
        {
            string techName = StrVal(desc, "name");
            columnNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            string help = StrVal(desc, "helpText");
            if (!string.IsNullOrEmpty(help)) sb.AppendLine("/// " + OneLine(help));
            sb.AppendLine("table " + QuoteTmdl(displayName));
            sb.AppendLine("\tannotation FnO_Table = " + techName);
            sb.AppendLine("\tannotation FnO_Role = " + (isFact ? "Fact" : "Dimension"));

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (BoolVal(desc, "saveDataPerCompany"))
            {
                AppendColumn(sb, "DataAreaId", "string", "dataareaid");
                columnNames["DataAreaId"] = "DataAreaId";
                used.Add("DataAreaId");
            }
            AppendColumn(sb, "RecId", "int64", "recid", isKey: true, isHidden: true);
            columnNames["RecId"] = "RecId";
            used.Add("RecId");

            var fields = ListVal(desc, "fields").Where(f => StrVal(f, "type").IndexOf("Container", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            omitted = ListVal(desc, "fields").Count - fields.Count;
            int included = 0;
            foreach (var f in fields)
            {
                string fName = StrVal(f, "name");
                if (columnNames.ContainsKey(fName)) continue;
                bool isRequired = requiredFields != null && requiredFields.Contains(fName);
                if (!isRequired && included >= MaxColumnsPerTable) { omitted++; continue; }
                included++;
                string colName = UniqueName(CleanName(StrVal(f, "label")) ?? fName, fName, used);
                used.Add(colName);
                columnNames[fName] = colName;
                string tmdlType = MapTmdlType(StrVal(f, "type"));
                AppendColumn(sb, colName, tmdlType, fName.ToLowerInvariant(), description: StrVal(f, "helpText"),
                    formatString: tmdlType == "decimal" ? "#,0.00" : null, enumType: StrVal(f, "enumType"));
            }

            if (isFact)
            {
                string measure = UniqueName(displayName + " Count", "Rows", used);
                sb.AppendLine();
                sb.AppendLine("\tmeasure " + QuoteTmdl(measure) + " = COUNTROWS(" + QuoteTmdl(displayName) + ")");
                sb.AppendLine("\t\tformatString: #,0");
            }

            string sourceItem = string.IsNullOrEmpty(StrVal(desc, "extends")) ? techName.ToLowerInvariant() : "vw_" + techName;
            AppendPartition(sb, displayName, "dbo", sourceItem, storageMode);
            return sb.ToString();
        }

        private static string BuildEnumLookupTmdl(string enumName, string displayName, Dictionary<string, object> enumInfo)
        {
            var sb = new StringBuilder();
            bool ext = BoolVal(enumInfo, "isExtensible");
            sb.AppendLine("/// F&O enum " + enumName + (ext ? " (extensible: values differ per environment; prefer Fabric Link's GlobalOptionsetMetadata)." : "."));
            sb.AppendLine("table " + QuoteTmdl(displayName));
            sb.AppendLine("\tannotation FnO_Enum = " + enumName);
            AppendColumn(sb, "Value", "int64", "Value", isKey: true);
            AppendColumn(sb, "Symbol", "string", "Symbol");
            AppendColumn(sb, "Label", "string", "Label");
            var rows = ListVal(enumInfo, "values").Where(v => v.TryGetValue("value", out object val) && val != null)
                .Select(v => "{" + v["value"] + ", \"" + EscapeM(StrVal(v, "name")) + "\", \"" + EscapeM(StrVal(v, "label") != "" ? StrVal(v, "label") : StrVal(v, "name")) + "\"}");
            sb.AppendLine();
            sb.AppendLine("\tpartition " + QuoteTmdl(displayName) + " = m");
            sb.AppendLine("\t\tmode: import");
            sb.AppendLine("\t\tsource = #table(type table [Value = Int64.Type, Symbol = text, Label = text], {" + string.Join(", ", rows) + "})");
            return sb.ToString();
        }

        private static string RenderSemanticSummaryMarkdown(string modelName, string lang, string storageMode, SemanticModel model, List<string> notes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Semantic Model Generated (TMDL): `" + modelName + "`");
            sb.AppendLine("- **Language:** " + lang + " | **Storage Mode:** " + storageMode + " | **Files:** " + model.Files.Count
                + " | **Relationships:** " + model.Relationships.Count + " (" + model.Relationships.Count(r => !(bool)r["active"]) + " inactive)");
            sb.AppendLine();
            sb.AppendLine("## Star Schema Tables");
            sb.AppendLine("| F&O Table | Display Name | Role | TableGroup | Per Company |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var t in model.Tables)
                sb.AppendLine($"| `{StrVal(t, "table")}` | {MdCell(StrVal(t, "displayName"))} | **{StrVal(t, "role")}** | {StrVal(t, "tableGroup")} | {(BoolVal(t, "saveDataPerCompany") ? "Yes" : "No")} |");

            if (model.SkippedRelationships.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Relation Notes");
                foreach (string s in model.SkippedRelationships.Take(40)) sb.AppendLine("- " + MdCell(s));
                if (model.SkippedRelationships.Count > 40) sb.AppendLine("- … and " + (model.SkippedRelationships.Count - 40) + " more");
            }
            if (notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## F&O Modeling Notes");
                foreach (string n in notes) sb.AppendLine("- " + n);
            }
            sb.AppendLine();
            sb.AppendLine("## Generated TMDL Files");
            foreach (string f in model.Files.Keys.OrderBy(k => k, StringComparer.Ordinal)) sb.AppendLine("- `" + f + "`");
            sb.AppendLine();
            sb.AppendLine("## Next Step: Hand Off to Microsoft Power BI Authoring MCP Server");
            sb.AppendLine("Save these files to a PBIP semantic model `definition/` folder, replace the `<fabric-sql-analytics-endpoint>` and `<lakehouse-or-warehouse-name>` placeholders in `expressions.tmdl`, and connect **Power BI Authoring MCP** (`@microsoft/powerbi-modeling-mcp`) to add DAX measures, run modeling best-practice rules, and validate.");
            return sb.ToString();
        }

        // ── Draft BI row-level security ──

        public string DraftBiSecurityJson(string[] roles, string[] tables, string[] entities, string target, string language, string mode)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string targetKind = string.IsNullOrWhiteSpace(target) ? "both" : target.Trim();
            if (!new[] { "both", "tmdl", "fabricSql" }.Contains(targetKind))
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "target must be both, tmdl or fabricSql." });
            string lang = LabelStore.IsLanguage(language) ? language : "en-US";
            string storageMode = NormalizeStorageMode(mode);
            var roleNames = (roles ?? new string[0]).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (roleNames.Count == 0)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "Provide at least one F&O security role name in 'roles'." });

            var resolved = ResolveModelTables(tables, entities, null, null);
            var descs = DescribeModelTables(resolved, lang, out bool truncated);
            var displayNames = TableDisplayNames(descs);
            var perCompany = descs.Where(d => BoolVal(d, "saveDataPerCompany"))
                .Select(d => new KeyValuePair<string, string>(StrVal(d, "name"), displayNames[StrVal(d, "name")])).ToList();
            var targetTableSet = new HashSet<string>(descs.Select(d => StrVal(d, "name")), StringComparer.OrdinalIgnoreCase);

            var secIndex = _security.Get();
            var xdsPolicies = ScanSecurityPolicies();
            var specs = new List<BiSecurityRole>();
            var roleSummaries = new List<Dictionary<string, object>>();
            foreach (string roleName in roleNames)
            {
                secIndex.Roles.TryGetValue(roleName, out var role);
                var spec = new BiSecurityRole { Name = role?.Name ?? roleName, Label = role != null ? _core.ResolveLabel(role.Label) : null };
                spec.GrantingRoles.AddRange(RolesContaining(secIndex, spec.Name));
                if (role == null) spec.Warnings.Add("Role '" + roleName + "' isn't in the metadata (a role created in the client?): only its own assignments count.");
                if (BaselineRoles.Contains(spec.Name)) spec.Warnings.Add("'" + spec.Name + "' is a baseline role (every user, or the administrator, has it): filtering on it grants nearly everyone access.");

                var grants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in CollectRolePrivileges(secIndex, spec.Name))
                    foreach (var tp in p.Tables)
                        if (targetTableSet.Count == 0 || targetTableSet.Contains(tp.Name))
                            grants[tp.Name] = tp.Grant.Text;
                var xds = xdsPolicies.Where(x =>
                    (string.Equals(x.ContextType, "RoleName", StringComparison.OrdinalIgnoreCase) && string.Equals(x.RoleName, spec.Name, StringComparison.OrdinalIgnoreCase))
                    || targetTableSet.Contains(x.PrimaryTable) || x.ConstrainedTables.Any(targetTableSet.Contains)).ToList();
                foreach (var x in xds.Take(10))
                    spec.XdsNotes.Add("XDS policy " + x.Name + " (primary table " + x.PrimaryTable + ", query " + x.Query + ", context " + x.ContextType
                        + (x.UsesMyTempTable ? ", query or primary table starts with My*: inspect its implementation" : "") + ") is not translated.");
                if (xds.Count > 10)
                    spec.XdsNotes.Add((xds.Count - 10) + " additional matching XDS policies are listed in the role summary; none are translated.");
                specs.Add(spec);

                roleSummaries.Add(new Dictionary<string, object>
                {
                    ["role"] = spec.Name,
                    ["found"] = role != null,
                    ["label"] = spec.Label,
                    ["grantingRoles"] = spec.GrantingRoles,
                    ["warnings"] = spec.Warnings,
                    ["explicitTablePermissions"] = grants,
                    ["xdsPolicies"] = xds.Select(x => new Dictionary<string, object>
                    {
                        ["name"] = x.Name,
                        ["primaryTable"] = x.PrimaryTable,
                        ["query"] = x.Query,
                        ["contextType"] = x.ContextType,
                        ["contextString"] = x.ContextString,
                        ["operation"] = x.Operation,
                        ["roleName"] = x.RoleName,
                        ["usesMyTempTable"] = x.UsesMyTempTable,
                        ["constrainedTables"] = x.ConstrainedTables,
                    }).ToList(),
                });
            }

            var draft = ComposeBiSecurity(specs, perCompany, storageMode, targetKind);
            if (truncated) draft.Notes.Add("Only the first " + MaxSemanticTables + " tables (by name) are secured.");
            if (descs.Count == 0) draft.Notes.Add("No tables given: pass the tables of the semantic model to secure their companies.");
            string md = RenderBiSecurityMarkdown(roleSummaries, targetKind, draft);
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["target"] = targetKind,
                ["mode"] = storageMode,
                ["roles"] = roleSummaries,
                ["tmdlFiles"] = draft.TmdlFiles,
                ["fabricSql"] = draft.Sql,
                ["notes"] = draft.Notes,
                ["markdown"] = md,
            });
        }

        internal sealed class BiSecurityRole
        {
            public string Name, Label;
            /// <summary>AOT names of the roles whose assignment grants this role: itself and the roles containing it as a sub-role.</summary>
            public readonly List<string> GrantingRoles = new List<string>();
            public readonly List<string> XdsNotes = new List<string>();
            public readonly List<string> Warnings = new List<string>();
        }

        internal sealed class BiSecurityDraft
        {
            public readonly Dictionary<string, string> TmdlFiles = new Dictionary<string, string>(StringComparer.Ordinal);
            public string Sql = "";
            public readonly List<string> Notes = new List<string>();
        }

        /// <summary>The role and every role that contains it as a sub-role (directly or through other sub-roles).</summary>
        private static List<string> RolesContaining(SecurityAnalysis.Index idx, string roleName)
        {
            var result = new List<string> { roleName };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { roleName };
            for (int i = 0; i < result.Count; i++)
                if (idx.ParentRoles.TryGetValue(result[i], out var parents))
                    foreach (string p in parents.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                        if (seen.Add(p)) result.Add(p);
            return result;
        }

        /// <summary>
        /// Row-level security by company. A user sees a company when an enabled, currently valid assignment of a granting
        /// role has no organization restriction (SECURITYUSERROLECONDITION) or is restricted to that company, the same rule
        /// standard F&amp;O code applies (WorkflowRoleParticipantProvider.resolve). Power BI roles filter every per-company
        /// table on DataAreaId through the hidden bridge table; the SQL policy filters the same tables in Fabric.
        /// </summary>
        internal static BiSecurityDraft ComposeBiSecurity(IList<BiSecurityRole> roles, IList<KeyValuePair<string, string>> perCompanyTables, string storageMode, string target)
        {
            var draft = new BiSecurityDraft();
            bool tmdl = target == "both" || target == "tmdl";
            bool sql = target == "both" || target == "fabricSql";
            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (tmdl)
            {
                draft.TmdlFiles[UniqueFile("tables/", SecurityBridgeTableName, fileNames)] = BuildSecurityBridgeTableTmdl(storageMode);
                foreach (var role in roles)
                    draft.TmdlFiles[UniqueFile("roles/", role.Name, fileNames)] = BuildRoleTmdl(role, perCompanyTables.Select(t => t.Value).ToList());
                if (perCompanyTables.Count == 0)
                    draft.Notes.Add("None of the tables is saved per company: the Power BI roles only restrict the bridge table.");
                if (storageMode == "directLake")
                    draft.Notes.Add("The bridge table reads the SQL view sec." + SecurityBridgeView + "; Direct Lake falls back to DirectQuery for views (or materialize it as a table).");
            }

            var s = new StringBuilder();
            s.AppendLine("-- DRAFT row-level security by company for Fabric Data Warehouse / SQL analytics endpoint. Review before production use.");
            s.AppendLine("-- Reads the Fabric Link kernel tables USERINFO, SECURITYROLE, SECURITYUSERROLE, SECURITYUSERROLECONDITION and DATAAREA (refreshed every 24 hours).");
            s.AppendLine("-- Column names are the AxDB names in lower case (SECURITYUSERROLE.USER_ is user_): check them in your lakehouse.");
            s.AppendLine("-- USERINFO.networkalias must hold the user's Microsoft Entra user principal name (USER_NAME() in Fabric).");
            s.AppendLine("IF SCHEMA_ID(N'sec') IS NULL EXEC(N'CREATE SCHEMA [sec]');");
            s.AppendLine("GO");
            if (sql)
            {
                s.AppendLine("IF OBJECT_ID(N'sec.FnOCompanyRlsPolicy', N'SP') IS NOT NULL DROP SECURITY POLICY [sec].[FnOCompanyRlsPolicy];");
                s.AppendLine("GO");
                s.AppendLine("IF OBJECT_ID(N'sec.fn_fnoCompanyAccess', N'IF') IS NOT NULL DROP FUNCTION [sec].[fn_fnoCompanyAccess];");
                s.AppendLine("GO");
            }
            if (tmdl)
            {
                s.AppendLine("IF OBJECT_ID(N'sec." + SecurityBridgeView + "', N'V') IS NOT NULL DROP VIEW [sec].[" + SecurityBridgeView + "];");
                s.AppendLine("GO");
                s.AppendLine("-- Bridge for the Power BI roles: one row per user, requested role and company the user may see.");
                s.AppendLine("CREATE VIEW [sec].[" + SecurityBridgeView + "]");
                s.AppendLine("AS");
                s.AppendLine("SELECT DISTINCT");
                s.AppendLine("    LOWER(u.[networkalias]) AS userprincipalname,");
                s.AppendLine("    rm.requestedrole AS rolename,");
                s.AppendLine("    LOWER(d.[id]) AS dataareaid");
                AppendAssignmentJoins(s, roles);
                s.AppendLine("INNER JOIN [dbo].[dataarea] AS d");
                s.AppendLine("    ON NOT EXISTS (SELECT 1 FROM [dbo].[securityuserrolecondition] AS c WHERE c.[securityuserrole] = sur.[recid])");
                s.AppendLine("    OR EXISTS (SELECT 1 FROM [dbo].[securityuserrolecondition] AS c WHERE c.[securityuserrole] = sur.[recid] AND LOWER(c.[dataarea]) = LOWER(d.[id]))");
                AppendAssignmentFilter(s, "WHERE");
                s.AppendLine(";");
                s.AppendLine("GO");
            }
            if (sql)
            {
                s.AppendLine("-- Predicate: rows of a company are visible when the current user may see that company through a requested role.");
                s.AppendLine("CREATE FUNCTION [sec].[fn_fnoCompanyAccess](@dataareaid AS NVARCHAR(4))");
                s.AppendLine("RETURNS TABLE");
                s.AppendLine("WITH SCHEMABINDING");
                s.AppendLine("AS");
                s.AppendLine("RETURN");
                s.AppendLine("SELECT 1 AS allowed");
                AppendAssignmentJoins(s, roles);
                s.AppendLine("WHERE LOWER(u.[networkalias]) = LOWER(USER_NAME())");
                AppendAssignmentFilter(s, "  AND");
                s.AppendLine("  AND (NOT EXISTS (SELECT 1 FROM [dbo].[securityuserrolecondition] AS c WHERE c.[securityuserrole] = sur.[recid])");
                s.AppendLine("       OR EXISTS (SELECT 1 FROM [dbo].[securityuserrolecondition] AS c WHERE c.[securityuserrole] = sur.[recid] AND LOWER(c.[dataarea]) = LOWER(@dataareaid)));");
                s.AppendLine("GO");
                if (perCompanyTables.Count > 0)
                {
                    s.AppendLine("CREATE SECURITY POLICY [sec].[FnOCompanyRlsPolicy]");
                    for (int i = 0; i < perCompanyTables.Count; i++)
                        s.AppendLine("    ADD FILTER PREDICATE [sec].[fn_fnoCompanyAccess]([dataareaid]) ON [dbo]." + SqlName(perCompanyTables[i].Key.ToLowerInvariant()) + (i < perCompanyTables.Count - 1 ? "," : ""));
                    s.AppendLine("WITH (STATE = ON);");
                    s.AppendLine("GO");
                }
                else
                    draft.Notes.Add("No per-company tables: the SQL script creates the predicate function but no security policy.");
            }
            draft.Sql = s.ToString();
            return draft;
        }

        private static void AppendAssignmentJoins(StringBuilder s, IList<BiSecurityRole> roles)
        {
            var pairs = roles.SelectMany(r => r.GrantingRoles.Select(g => "(N'" + SqlString(r.Name) + "', N'" + SqlString(g) + "')")).Distinct().ToList();
            s.AppendLine("FROM [dbo].[userinfo] AS u");
            s.AppendLine("INNER JOIN [dbo].[securityuserrole] AS sur ON sur.[user_] = u.[id]");
            s.AppendLine("INNER JOIN [dbo].[securityrole] AS sr ON sr.[recid] = sur.[securityrole]");
            s.AppendLine("INNER JOIN (VALUES " + string.Join(", ", pairs) + ") AS rm (requestedrole, aotname) ON LOWER(sr.[aotname]) = LOWER(rm.aotname)");
        }

        private static void AppendAssignmentFilter(StringBuilder s, string keyword)
        {
            s.AppendLine(keyword + " u.[enable] = 1");
            s.AppendLine("  AND sur.[assignmentstatus] = 1");
            s.AppendLine("  AND sur.[validfrom] <= SYSUTCDATETIME()");
            s.AppendLine("  AND (sur.[validto] <= '19000101' OR sur.[validto] > SYSUTCDATETIME())");
        }

        private static string BuildSecurityBridgeTableTmdl(string storageMode)
        {
            var sb = new StringBuilder();
            sb.AppendLine("/// DRAFT security bridge: companies each user may see per F&O role (SQL view sec." + SecurityBridgeView + ").");
            sb.AppendLine("table " + QuoteTmdl(SecurityBridgeTableName));
            sb.AppendLine("\tisHidden");
            AppendColumn(sb, "UserPrincipalName", "string", "userprincipalname", isHidden: true);
            AppendColumn(sb, "RoleName", "string", "rolename", isHidden: true);
            AppendColumn(sb, "DataAreaId", "string", "dataareaid", isHidden: true);
            AppendPartition(sb, SecurityBridgeTableName, "sec", SecurityBridgeView, storageMode);
            return sb.ToString();
        }

        private static string BuildRoleTmdl(BiSecurityRole role, IList<string> perCompanyDisplayNames)
        {
            string bridge = QuoteTmdl(SecurityBridgeTableName);
            string allowed = "CALCULATETABLE(VALUES(" + bridge + "[DataAreaId]), " + bridge + "[UserPrincipalName] = LOWER(USERPRINCIPALNAME()), "
                + bridge + "[RoleName] = \"" + role.Name.Replace("\"", "\"\"") + "\")";
            var sb = new StringBuilder();
            sb.AppendLine("/// DRAFT row-level security from F&O role " + OneLine(role.Name) + (string.IsNullOrEmpty(role.Label) ? "" : " (" + OneLine(role.Label) + ")") + ". Review before production use.");
            if (role.GrantingRoles.Count > 1) sb.AppendLine("/// Also granted through: " + string.Join(", ", role.GrantingRoles.Skip(1)) + ".");
            foreach (string w in role.Warnings) sb.AppendLine("/// Warning: " + OneLine(w));
            foreach (string x in role.XdsNotes) sb.AppendLine("/// " + OneLine(x));
            sb.AppendLine("role " + QuoteTmdl(role.Name));
            sb.AppendLine("\tmodelPermission: read");
            var tables = perCompanyDisplayNames.Count > 0 ? new[] { CompanyTableName }.Concat(perCompanyDisplayNames) : perCompanyDisplayNames;
            foreach (string t in tables)
            {
                sb.AppendLine();
                sb.AppendLine("\ttablePermission " + QuoteTmdl(t) + " = " + QuoteTmdl(t) + "[DataAreaId] IN " + allowed);
            }
            sb.AppendLine();
            sb.AppendLine("\ttablePermission " + bridge + " = " + bridge + "[UserPrincipalName] = LOWER(USERPRINCIPALNAME())");
            return sb.ToString();
        }

        private static string RenderBiSecurityMarkdown(List<Dictionary<string, object>> roles, string target, BiSecurityDraft draft)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Draft BI Row-Level Security (RLS)");
            sb.AppendLine("> **DRAFT:** Generated from F&O security metadata (`AxSecurityRole`, sub-roles, `SaveDataPerCompany`) and the company restrictions of role assignments. Review with your security team before deploying to Power BI / Microsoft Fabric.");
            sb.AppendLine("> Object-level security is not generated: F&O grants most access through menu items, so the explicit table grants below aren't a complete picture.");
            sb.AppendLine();
            sb.AppendLine("## Role Summary");
            sb.AppendLine("| F&O Role | Label | Granted Through | Explicit Table Grants | Related XDS Policies |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var r in roles)
            {
                var grants = r["explicitTablePermissions"] as Dictionary<string, string>;
                var xds = r["xdsPolicies"] as List<Dictionary<string, object>>;
                var granting = r["grantingRoles"] as List<string>;
                sb.AppendLine($"| `{StrVal(r, "role")}` | {MdCell(StrVal(r, "label"))} | {MdCell(string.Join(", ", granting ?? new List<string>()))} | {(grants?.Count ?? 0)} | {(xds?.Count ?? 0)} |");
            }
            var warnings = roles.SelectMany(r => (r["warnings"] as List<string>) ?? new List<string>()).ToList();
            if (warnings.Count > 0 || draft.Notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Warnings and Notes");
                foreach (string w in warnings) sb.AppendLine("- **" + w + "**");
                foreach (string n in draft.Notes) sb.AppendLine("- " + n);
            }
            var xdsAll = roles.SelectMany(r => (r["xdsPolicies"] as List<Dictionary<string, object>>) ?? new List<Dictionary<string, object>>())
                .GroupBy(x => StrVal(x, "name"), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (xdsAll.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## XDS Policies (not translated; review)");
                foreach (var x in xdsAll.Take(20))
                    sb.AppendLine("- `" + StrVal(x, "name") + "` on `" + StrVal(x, "primaryTable") + "` (query `" + StrVal(x, "query") + "`, context " + StrVal(x, "contextType") + ")"
                        + (BoolVal(x, "usesMyTempTable") ? " uses a My* TempDB table: materialize it as a bridge table in Fabric." : ""));
            }
            if (target == "both" || target == "tmdl")
            {
                sb.AppendLine();
                sb.AppendLine("## Power BI / TMDL Files");
                sb.AppendLine("Add these files to the semantic model folder generated by `xpp_generate_semantic_model` (same tables, language and mode).");
                foreach (var kv in draft.TmdlFiles)
                {
                    sb.AppendLine("### `" + kv.Key + "`");
                    sb.AppendLine("```tmdl");
                    sb.AppendLine(kv.Value.TrimEnd());
                    sb.AppendLine("```");
                }
            }
            sb.AppendLine();
            sb.AppendLine("## Fabric SQL Script");
            sb.AppendLine("```sql");
            sb.AppendLine(draft.Sql.TrimEnd());
            sb.AppendLine("```");
            return sb.ToString();
        }

        // ── XDS policies and role privileges ──

        internal sealed class SecurityPolicyInfo
        {
            public string Name, PrimaryTable, Query, RoleName, ContextType, ContextString, Operation;
            public bool UsesMyTempTable;
            public List<string> ConstrainedTables = new List<string>();
        }

        private List<SecurityPolicyInfo> ScanSecurityPolicies()
        {
            var result = new System.Collections.Concurrent.ConcurrentBag<SecurityPolicyInfo>();
            var models = _readers.NamesWithModel("AxSecurityPolicy").GroupBy(n => n.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
            var order = _catalog.Models.ToDictionary(m => m.Name, m => (m.IsCustom ? "0|" : "1|") + m.Package + "|" + m.Name + "|", StringComparer.OrdinalIgnoreCase);
            _readers.ReadEach("AxSecurityPolicy", models.Keys, (name, element) =>
            {
                var info = ParseSecurityPolicy(element, name);
                if (info != null) result.Add(info);
            });
            // In the order of the models (yours first, then by package and model), then by name.
            return result.OrderBy(r => (models[r.Name] != null && order.TryGetValue(models[r.Name], out string o) ? o : "2|") + r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static SecurityPolicyInfo ParseSecurityPolicy(object policy, string name)
        {
            string Val(string property) => MetadataValues.Value(policy, property)?.Trim() ?? "";
            if (string.Equals(Val("Enabled"), "No", StringComparison.OrdinalIgnoreCase)) return null;
            var info = new SecurityPolicyInfo
            {
                Name = name, PrimaryTable = Val("PrimaryTable"), Query = Val("Query"),
                RoleName = Val("RoleName"), ContextType = Val("ContextType"),
                ContextString = Val("ContextString"), Operation = Val("Operation"),
            };
            info.UsesMyTempTable = info.Query.StartsWith("My", StringComparison.Ordinal) || info.PrimaryTable.StartsWith("My", StringComparison.Ordinal);
            AddConstrainedTables(info, MetadataValues.Items(policy, "ConstrainedTables"));
            return info;
        }

        // Expressions nest their own constrained tables.
        private static void AddConstrainedTables(SecurityPolicyInfo info, IEnumerable<object> entities)
        {
            foreach (var ct in entities)
            {
                string ctName = MetadataValues.Value(ct, "Name")?.Trim();
                if (!string.IsNullOrEmpty(ctName) && !info.ConstrainedTables.Contains(ctName, StringComparer.OrdinalIgnoreCase))
                    info.ConstrainedTables.Add(ctName);
                AddConstrainedTables(info, MetadataValues.Items(ct, "ConstrainedTables"));
            }
        }

        private static List<SecurityAnalysis.Privilege> CollectRolePrivileges(SecurityAnalysis.Index idx, string roleName)
        {
            var privs = new Dictionary<string, SecurityAnalysis.Privilege>(StringComparer.OrdinalIgnoreCase);
            var visitedRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            queue.Enqueue(roleName);
            while (queue.Count > 0)
            {
                string rn = queue.Dequeue();
                if (!visitedRoles.Add(rn) || !idx.Roles.TryGetValue(rn, out var role)) continue;
                foreach (string sr in role.SubRoles) queue.Enqueue(sr);
                foreach (string pn in role.Privileges)
                    if (idx.Privileges.TryGetValue(pn, out var p)) privs[p.Name] = p;
                foreach (string dn in role.Duties)
                    if (idx.Duties.TryGetValue(dn, out var d))
                        foreach (string pn in d.Privileges)
                            if (idx.Privileges.TryGetValue(pn, out var p)) privs[p.Name] = p;
            }
            return privs.Values.ToList();
        }

        // ── Naming helpers ──

        private static string NormalizeStorageMode(string mode) =>
            string.Equals(mode, "import", StringComparison.OrdinalIgnoreCase) ? "import" : "directLake";

        private static string MapTmdlType(string fnoType)
        {
            switch (fnoType)
            {
                case "Int": case "Int64": case "Enum": case "Time": return "int64";
                case "Real": return "decimal";
                case "Date": case "UtcDateTime": return "dateTime";
                case "Guid": return "string";
                default: return "string";
            }
        }

        private static List<Dictionary<string, object>> ListVal(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out object v) && v is IEnumerable<Dictionary<string, object>> list ? list.ToList() : new List<Dictionary<string, object>>();

        /// <summary>A label usable as an object name, or null (no label, or an unresolved label reference).</summary>
        private static string CleanName(string label)
        {
            if (string.IsNullOrWhiteSpace(label) || label.StartsWith("@", StringComparison.Ordinal)) return null;
            string s = Regex.Replace(label, @"[\u0000-\u001f]+", " ");
            s = Regex.Replace(s, @"\s{2,}", " ").Trim();
            return s.Length == 0 ? null : s;
        }

        private static string UniqueName(string candidate, string fallback, ICollection<string> used)
        {
            if (!used.Contains(candidate)) return candidate;
            string c = candidate + " (" + fallback + ")";
            for (int i = 2; used.Contains(c); i++) c = candidate + " (" + fallback + " " + i + ")";
            return c;
        }

        private static string UniqueId(string id, HashSet<string> used)
        {
            string c = id;
            for (int i = 2; !used.Add(c); i++) c = id + "_" + i;
            return c;
        }

        private static string UniqueFile(string folder, string name, HashSet<string> used)
        {
            string baseName = SanitizeFileName(name);
            if (baseName.Length == 0) baseName = "Table";
            string c = baseName;
            for (int i = 2; !used.Add(folder + c); i++) c = baseName + "_" + i;
            return folder + c + ".tmdl";
        }

        private static string OneLine(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();

        private static string QuoteTmdl(string name) =>
            Regex.IsMatch(name ?? "", @"^[A-Za-z_][A-Za-z0-9_]*$") ? name : "'" + (name ?? "").Replace("'", "''") + "'";

        private static string SanitizeTmdlId(string s) => Regex.Replace(s ?? "Model", @"[^A-Za-z0-9_]", "_");
        private static string SanitizeFileName(string s) => Regex.Replace(s ?? "Table", @"[^A-Za-z0-9_\- ]", "_").Trim();
        private static string EscapeM(string s) => (s ?? "").Replace("\"", "\"\"");
        private static string SqlString(string s) => (s ?? "").Replace("'", "''");
        private static string SqlName(string s) => "[" + (s ?? "").Replace("]", "]]") + "]";
    }
}
