using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Host;
using XppVsCode.Server.Tools;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    internal sealed partial class DataLineageService
    {
        private const int MaxSemanticTables = 30;
        private static readonly HashSet<string> FactTableGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Transaction", "TransactionHeader", "TransactionLine", "WorksheetHeader", "WorksheetLine",
        };

        // ── Feature 2: Semantic Model Generator (TMDL) ──

        public string GenerateSemanticModelJson(string modelName, string[] tables, string[] entities, string[] measurements, string language, bool includeEnumTables, string mode)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string lang = LabelStore.IsLanguage(language) ? language : "en-US";
            string semName = string.IsNullOrWhiteSpace(modelName) ? "FnOSemanticModel" : SanitizeTmdlId(modelName.Trim());
            string storageMode = string.Equals(mode, "import", StringComparison.OrdinalIgnoreCase) ? "import" : "directLake";

            var resolved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in tables ?? new string[0])
                ResolveObjectToPhysicalTables(t, "Table", resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            foreach (string e in entities ?? new string[0])
                ResolveObjectToPhysicalTables(e, "Entity:" + e, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            var notes = new List<string>();
            if (measurements != null && measurements.Length > 0)
            {
                var measSet = new HashSet<string>(measurements.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase);
                var dimsByName = ScanAggregateDimensions(null).ToDictionary(d => d.Name, d => d, StringComparer.OrdinalIgnoreCase);
                foreach (var meas in ScanAggregateMeasurements(null, measSet))
                {
                    notes.Add("Blueprint from Entity Store measurement '" + meas.Name + "' (Entity Store AxDW is Power BI Embedded-only; this TMDL targets Fabric Link physical tables).");
                    foreach (string mgTable in meas.MeasureGroupTables)
                        ResolveObjectToPhysicalTables(mgTable, "Measurement:" + meas.Name, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    foreach (string dn in meas.DimensionNames)
                        if (dimsByName.TryGetValue(dn, out var dim) && !string.IsNullOrEmpty(dim.Table))
                            ResolveObjectToPhysicalTables(dim.Table, "Dimension:" + dim.Name, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
            }

            if (resolved.Count == 0)
                return json.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["message"] = "No tables could be resolved. Provide tables, entities, or measurements.",
                });

            bool truncated = resolved.Count > MaxSemanticTables;
            var tableList = resolved.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(MaxSemanticTables).ToList();
            var tableSet = new HashSet<string>(tableList, StringComparer.OrdinalIgnoreCase);

            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            var tableRoles = new List<Dictionary<string, object>>();
            var enumTables = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var relationships = new List<string>();
            bool anyPerCompany = false;
            var tableDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // First pass: collect display names and metadata per table.
            var tableMeta = new List<Dictionary<string, object>>();
            foreach (string tblName in tableList)
            {
                var desc = DescribeTable(tblName, lang, maxRelations: 40, includeIncoming: false);
                if (desc == null) continue;
                string tg = StrVal(desc, "tableGroup");
                string role = FactTableGroups.Contains(tg) ? "Fact" : "Dimension";
                string display = MakeUniqueDisplayName(StrVal(desc, "label"), tblName, tableDisplayNames.Values);
                tableDisplayNames[tblName] = display;
                if (BoolVal(desc, "saveDataPerCompany")) anyPerCompany = true;
                if (!string.IsNullOrEmpty(StrVal(desc, "extends")))
                    notes.Add("Table '" + tblName + "' extends '" + StrVal(desc, "extends") + "': sync base table(s) in Fabric Link and point this partition at a combined SQL view (vw_" + tblName + ").");
                if (!string.IsNullOrEmpty(StrVal(desc, "validTimeState")) && !string.Equals(StrVal(desc, "validTimeState"), "None", StringComparison.OrdinalIgnoreCase))
                    notes.Add("Table '" + tblName + "' is date-effective (ValidTimeState=" + StrVal(desc, "validTimeState") + "): filter by ValidFrom/ValidTo or model as SCD Type 2.");

                tableMeta.Add(desc);
                tableRoles.Add(new Dictionary<string, object>
                {
                    ["table"] = tblName,
                    ["displayName"] = display,
                    ["role"] = role,
                    ["tableGroup"] = tg,
                    ["saveDataPerCompany"] = BoolVal(desc, "saveDataPerCompany"),
                });
            }

            if (tableMeta.Count == 0)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "None of the resolved tables exist in metadata." });

            // Emit root TMDL files (standard PBIP / TMDL folder layout per MS Learn).
            files["database.tmdl"] = "database " + QuoteTmdl(semName) + "\n\tcompatibilityLevel: 1604\n";

            var modelTmdl = new StringBuilder();
            modelTmdl.AppendLine("model Model");
            modelTmdl.AppendLine("\tculture: " + lang);
            modelTmdl.AppendLine("\tdefaultPowerBIDataSourceVersion: powerBI_V3");
            modelTmdl.AppendLine("\tdiscourageImplicitMeasures");
            modelTmdl.AppendLine("\tannotation PBI_ProTooling = [\"F&O Studio for VS Code\", \"PowerBI-Modeling-MCP\"]");
            files["model.tmdl"] = modelTmdl.ToString();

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
                expr.AppendLine("expression FabricDatabase = \"<lakehouse-or-warehouse-name>\" meta [IsParameterQuery=true, Type=\"Text\", IsParameterQueryRequired=true]");
            }
            files["expressions.tmdl"] = expr.ToString();

            // Company dimension (from DATAAREA kernel table) when any table is SaveDataPerCompany = Yes.
            if (anyPerCompany)
            {
                files["tables/Company.tmdl"] = BuildCompanyTableTmdl(storageMode);
            }

            // Emit each table's .tmdl file and relationships.
            var relSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var desc in tableMeta)
            {
                string tblName = StrVal(desc, "name");
                string display = tableDisplayNames[tblName];
                bool isFact = FactTableGroups.Contains(StrVal(desc, "tableGroup"));
                files["tables/" + SanitizeFileName(display) + ".tmdl"] = BuildTableTmdl(desc, display, isFact, storageMode);

                if (anyPerCompany && BoolVal(desc, "saveDataPerCompany"))
                {
                    string rKey = display + "->Company";
                    if (relSeen.Add(rKey))
                        relationships.Add(BuildRelationshipTmdl(display + "_Company", display, "DataAreaId", "Company", "DataAreaId", "manyToOne"));
                }

                if (includeEnumTables && desc.TryGetValue("enums", out object eo) && eo is Dictionary<string, Dictionary<string, object>> enums)
                {
                    foreach (var kv in enums)
                    {
                        if (!enumTables.ContainsKey(kv.Key)) enumTables[kv.Key] = kv.Value;
                    }
                }

                // Relationships to other tables included in the semantic model.
                if (desc.TryGetValue("relations", out object ro) && ro is List<Dictionary<string, object>> rels)
                {
                    foreach (var r in rels)
                    {
                        string related = StrVal(r, "relatedTable");
                        if (string.IsNullOrEmpty(related) || !tableSet.Contains(related) || string.Equals(related, tblName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!(r.TryGetValue("constraints", out object co) && co is List<Dictionary<string, object>> cs)) continue;
                        var fieldPairs = cs.Where(c => !string.IsNullOrEmpty(StrVal(c, "field")) && !string.IsNullOrEmpty(StrVal(c, "relatedField"))).ToList();
                        if (fieldPairs.Count == 0) continue;
                        string toDisplay = tableDisplayNames[related];
                        string relKey = display + "." + StrVal(fieldPairs[0], "field") + "->" + toDisplay + "." + StrVal(fieldPairs[0], "relatedField");
                        if (!relSeen.Add(relKey)) continue;
                        string note = fieldPairs.Count > 1
                            ? "/// Composite F&O relation (" + string.Join(", ", fieldPairs.Select(p => StrVal(p, "field") + "=" + StrVal(p, "relatedField"))) + "); consider a surrogate/composite key column in Fabric SQL view.\n"
                            : "";
                        relationships.Add(note + BuildRelationshipTmdl(
                            SanitizeTmdlId(tblName + "_" + StrVal(r, "name")),
                            display, StrVal(fieldPairs[0], "field"),
                            toDisplay, StrVal(fieldPairs[0], "relatedField"), "manyToOne"));
                    }
                }
            }

            // Emit lightweight enum lookup tables (capped at 15) + GlobalOptionsetMetadata guidance.
            if (includeEnumTables && enumTables.Count > 0)
            {
                notes.Add("Enum lookup tables generated for up to 15 enums; in Fabric Link you can also join the auto-exported `GlobalOptionsetMetadata` table (required for extensible enums whose integer values vary per environment).");
                foreach (var kv in enumTables.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(15))
                    files["tables/Enum_" + SanitizeFileName(kv.Key) + ".tmdl"] = BuildEnumLookupTmdl(kv.Key, kv.Value);
            }

            files["relationships.tmdl"] = relationships.Count > 0
                ? string.Join("\n", relationships)
                : "// Add relationships between Fact and Dimension tables.\n";

            string summary = RenderSemanticSummaryMarkdown(semName, lang, storageMode, tableRoles, files.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), notes, truncated);
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["modelName"] = semName,
                ["language"] = lang,
                ["mode"] = storageMode,
                ["tableCount"] = tableRoles.Count,
                ["fileCount"] = files.Count,
                ["files"] = files,
                ["summary"] = summary,
            });
        }

        // ── Feature 6a: Draft BI Row-Level Security (RLS) & Object-Level Security (OLS) ──

        public string DraftBiSecurityJson(string[] roles, string[] tables, string[] entities, string target)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string targetKind = string.IsNullOrWhiteSpace(target) ? "both" : target.Trim().ToLowerInvariant();
            var roleNames = (roles ?? new string[0]).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (roleNames.Count == 0)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "Provide at least one F&O security role name in 'roles'." });

            var resolved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in tables ?? new string[0]) ResolveObjectToPhysicalTables(t, "Table", resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            foreach (string e in entities ?? new string[0]) ResolveObjectToPhysicalTables(e, "Entity:" + e, resolved, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var targetTables = resolved.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(50).ToList();
            var targetTableSet = new HashSet<string>(targetTables, StringComparer.OrdinalIgnoreCase);

            var secIndex = SecurityAnalysis.Get();
            var xdsPolicies = ScanSecurityPolicies();

            var roleSummaries = new List<Dictionary<string, object>>();
            var tmdlRoles = new Dictionary<string, string>(StringComparer.Ordinal);
            var sqlSb = new StringBuilder();
            sqlSb.AppendLine("-- DRAFT Fabric Data Warehouse / SQL Analytics Endpoint Row-Level Security (RLS)");
            sqlSb.AppendLine("-- Requires review before production use. Uses Fabric Link synced kernel tables:");
            sqlSb.AppendLine("--   USERINFO, SECURITYROLE, SECURITYUSERROLE, USERDATAAREAFILTER, DATAAREA (24h refresh).");
            sqlSb.AppendLine("CREATE SCHEMA IF NOT EXISTS sec;");
            sqlSb.AppendLine("GO");
            sqlSb.AppendLine("CREATE OR ALTER FUNCTION sec.fn_fnoCompanyAccess(@DataAreaId NVARCHAR(4))");
            sqlSb.AppendLine("RETURNS TABLE WITH SCHEMABINDING AS");
            sqlSb.AppendLine("RETURN (");
            sqlSb.AppendLine("    SELECT 1 AS Allowed");
            sqlSb.AppendLine("    FROM dbo.userinfo AS u");
            sqlSb.AppendLine("    INNER JOIN dbo.securityuserrole AS sur ON sur.user_ = u.id AND sur.assignmentstatus = 1");
            sqlSb.AppendLine("    INNER JOIN dbo.securityrole AS sr ON sr.recid = sur.securityrole");
            sqlSb.AppendLine("    LEFT JOIN dbo.userdataareafilter AS udaf ON udaf.securityuserrole = sur.recid");
            sqlSb.AppendLine("    WHERE LOWER(u.networkalias) = LOWER(USER_NAME())");
            sqlSb.AppendLine("      AND u.enable = 1");
            sqlSb.AppendLine("      AND (udaf.dataarea IS NULL OR LOWER(udaf.dataarea) = LOWER(@DataAreaId))");
            sqlSb.AppendLine(");");
            sqlSb.AppendLine("GO");

            foreach (string roleName in roleNames)
            {
                secIndex.Roles.TryGetValue(roleName, out var role);
                var privs = CollectRolePrivileges(secIndex, roleName);
                var grantedTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in privs)
                    foreach (var tp in p.Tables)
                        if (targetTableSet.Count == 0 || targetTableSet.Contains(tp.Name))
                            grantedTables[tp.Name] = tp.Grant.Text;

                var matchingXds = xdsPolicies.Where(x =>
                    string.Equals(x.RoleName, roleName, StringComparison.OrdinalIgnoreCase)
                    || (targetTableSet.Count > 0 && (targetTableSet.Contains(x.PrimaryTable) || x.ConstrainedTables.Any(ct => targetTableSet.Contains(ct))))).ToList();

                var perCompanyTables = targetTables.Where(t =>
                {
                    var tbl = _core.MetaService.GetTable(t);
                    return tbl != null && !IsNo(tbl.SaveDataPerCompany.ToString());
                }).ToList();

                var tmdl = new StringBuilder();
                tmdl.AppendLine("/// DRAFT RLS/OLS role derived from F&O role '" + roleName + "' — review before production use.");
                tmdl.AppendLine("role " + QuoteTmdl(roleName));
                tmdl.AppendLine("\tmodelPermission: read");
                tmdl.AppendLine();
                tmdl.AppendLine("\ttablePermission Company =");
                tmdl.AppendLine("\t\t// Filter Company[DataAreaId] using Fabric-synced kernel tables (USERINFO + SECURITYUSERROLE + USERDATAAREAFILTER)");
                tmdl.AppendLine("\t\t// Replace with your user-company security bridge table linked to USERPRINCIPALNAME():");
                tmdl.AppendLine("\t\tCompany[DataAreaId] IN CALCULATETABLE(VALUES(UserCompanySecurity[DataAreaId]), LOWER(UserCompanySecurity[UserPrincipalName]) = LOWER(USERPRINCIPALNAME()))");
                if (matchingXds.Count > 0)
                {
                    tmdl.AppendLine();
                    foreach (var x in matchingXds.Take(10))
                        tmdl.AppendLine("\t// XDS Policy '" + x.Name + "' on " + x.PrimaryTable + " (Query: " + x.Query + (x.UsesMyTempTable ? " — uses TempDB My* construct; materialize as a security bridge table in Fabric" : "") + ")");
                }
                tmdlRoles["roles/" + SanitizeFileName(roleName) + ".tmdl"] = tmdl.ToString();

                roleSummaries.Add(new Dictionary<string, object>
                {
                    ["role"] = roleName,
                    ["found"] = role != null,
                    ["label"] = role != null ? _core.ResolveLabel(role.Label) : null,
                    ["privilegeCount"] = privs.Count,
                    ["explicitTablePermissions"] = grantedTables,
                    ["perCompanyTables"] = perCompanyTables,
                    ["xdsPolicies"] = matchingXds.Select(x => new Dictionary<string, object>
                    {
                        ["name"] = x.Name,
                        ["primaryTable"] = x.PrimaryTable,
                        ["query"] = x.Query,
                        ["roleName"] = x.RoleName,
                        ["usesMyTempTable"] = x.UsesMyTempTable,
                        ["constrainedTables"] = x.ConstrainedTables,
                    }).ToList(),
                });
            }

            // Add Fabric SQL security policy bindings for per-company tables.
            var allPerCompany = targetTables.Where(t =>
            {
                var tbl = _core.MetaService.GetTable(t);
                return tbl != null && !IsNo(tbl.SaveDataPerCompany.ToString());
            }).ToList();
            if (allPerCompany.Count > 0)
            {
                sqlSb.AppendLine("CREATE SECURITY POLICY sec.FnOCompanyRlsPolicy");
                for (int i = 0; i < allPerCompany.Count; i++)
                {
                    string comma = i < allPerCompany.Count - 1 ? "," : "";
                    sqlSb.AppendLine("    ADD FILTER PREDICATE sec.fn_fnoCompanyAccess(dataareaid) ON dbo." + allPerCompany[i].ToLowerInvariant() + comma);
                }
                sqlSb.AppendLine("WITH (STATE = ON);");
                sqlSb.AppendLine("GO");
            }

            string md = RenderBiSecurityMarkdown(roleSummaries, targetKind, tmdlRoles, sqlSb.ToString());
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["target"] = targetKind,
                ["roles"] = roleSummaries,
                ["tmdlRoles"] = tmdlRoles,
                ["fabricSql"] = sqlSb.ToString(),
                ["markdown"] = md,
            });
        }

        // ── Helpers for TMDL & XDS ──

        private sealed class SecurityPolicyInfo
        {
            public string Name, PrimaryTable, Query, RoleName, ContextType;
            public bool Enabled, UsesMyTempTable;
            public List<string> ConstrainedTables = new List<string>();
        }

        private static List<SecurityPolicyInfo> ScanSecurityPolicies()
        {
            var result = new List<SecurityPolicyInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in CodeSearch.Folders(new[] { "AxSecurityPolicy" }, null))
            {
                foreach (string file in Directory.EnumerateFiles(kv.Key, "*.xml"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (!seen.Add(name)) continue;
                    try
                    {
                        var doc = XDocument.Load(file);
                        var root = doc.Root;
                        if (root == null) continue;
                        string Val(string el) => root.Elements().FirstOrDefault(e => e.Name.LocalName == el)?.Value?.Trim() ?? "";
                        string enabled = Val("Enabled");
                        if (string.Equals(enabled, "No", StringComparison.OrdinalIgnoreCase)) continue;
                        string query = Val("Query");
                        var info = new SecurityPolicyInfo
                        {
                            Name = name,
                            PrimaryTable = Val("PrimaryTable"),
                            Query = query,
                            RoleName = Val("RoleName"),
                            ContextType = Val("ContextType"),
                            Enabled = true,
                            UsesMyTempTable = query.StartsWith("My", StringComparison.OrdinalIgnoreCase) || name.IndexOf("My", StringComparison.OrdinalIgnoreCase) >= 0,
                        };
                        foreach (var ct in root.Descendants().Where(e => e.Name.LocalName == "AxSecurityPolicyConstrainedTable"))
                        {
                            string ctName = ct.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(ctName)) info.ConstrainedTables.Add(ctName);
                        }
                        result.Add(info);
                    }
                    catch { }
                }
            }
            return result;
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

        private static string BuildCompanyTableTmdl(string storageMode)
        {
            var sb = new StringBuilder();
            sb.AppendLine("/// F&O Legal Entities (from Fabric Link kernel table DATAAREA, 24h refresh).");
            sb.AppendLine("table Company");
            sb.AppendLine("\tcolumn DataAreaId");
            sb.AppendLine("\t\tdataType: string");
            sb.AppendLine("\t\tisKey");
            sb.AppendLine("\t\tsourceColumn: id");
            sb.AppendLine("\tcolumn 'Company Name'");
            sb.AppendLine("\t\tdataType: string");
            sb.AppendLine("\t\tsourceColumn: name");
            sb.AppendLine("\tpartition Company = " + (storageMode == "directLake" ? "entity" : "m"));
            if (storageMode == "directLake")
            {
                sb.AppendLine("\t\tmode: directLake");
                sb.AppendLine("\t\tsource");
                sb.AppendLine("\t\t\tentityName: dataarea");
                sb.AppendLine("\t\t\tschemaName: dbo");
                sb.AppendLine("\t\t\texpressionSource: DatabaseQuery");
            }
            else
            {
                sb.AppendLine("\t\tmode: import");
                sb.AppendLine("\t\tsource =");
                sb.AppendLine("\t\t\tlet Source = Sql.Database(FabricSqlEndpoint, FabricDatabase), Tbl = Source{[Schema=\"dbo\", Item=\"dataarea\"]}[Data] in Tbl");
            }
            return sb.ToString();
        }

        private static string BuildTableTmdl(Dictionary<string, object> desc, string displayName, bool isFact, string storageMode)
        {
            string techName = StrVal(desc, "name");
            var sb = new StringBuilder();
            string help = StrVal(desc, "helpText");
            if (!string.IsNullOrEmpty(help)) sb.AppendLine("/// " + help.Replace("\r", " ").Replace("\n", " "));
            sb.AppendLine("table " + QuoteTmdl(displayName));
            sb.AppendLine("\tannotation FnO_Table = \"" + techName + "\"");
            sb.AppendLine("\tannotation FnO_Role = \"" + (isFact ? "Fact" : "Dimension") + "\"");

            if (BoolVal(desc, "saveDataPerCompany"))
            {
                sb.AppendLine("\tcolumn DataAreaId");
                sb.AppendLine("\t\tdataType: string");
                sb.AppendLine("\t\tsourceColumn: dataareaid");
            }
            sb.AppendLine("\tcolumn RecId");
            sb.AppendLine("\t\tdataType: int64");
            sb.AppendLine("\t\tisHidden");
            sb.AppendLine("\t\tsourceColumn: recid");

            var usedColNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DataAreaId", "RecId" };
            var fields = (desc.TryGetValue("fields", out object fo) ? fo as List<Dictionary<string, object>> : null) ?? new List<Dictionary<string, object>>();
            foreach (var f in fields.Take(80))
            {
                string fName = StrVal(f, "name");
                string fType = StrVal(f, "type");
                if (fType.IndexOf("Container", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string colDisplay = MakeUniqueDisplayName(StrVal(f, "label"), fName, usedColNames);
                usedColNames.Add(colDisplay);
                string fHelp = StrVal(f, "helpText");
                if (!string.IsNullOrEmpty(fHelp)) sb.AppendLine("\t/// " + fHelp.Replace("\r", " ").Replace("\n", " "));
                sb.AppendLine("\tcolumn " + QuoteTmdl(colDisplay));
                string tmdlType = MapTmdlType(fType);
                sb.AppendLine("\t\tdataType: " + tmdlType);
                if (tmdlType == "decimal") sb.AppendLine("\t\tformatString: #,0.00");
                if (BoolVal(f, "isKey")) sb.AppendLine("\t\tisKey");
                sb.AppendLine("\t\tsourceColumn: " + fName.ToLowerInvariant());
                if (!string.IsNullOrEmpty(StrVal(f, "enumType")))
                    sb.AppendLine("\t\tannotation FnO_Enum = \"" + StrVal(f, "enumType") + "\"");
            }

            if (isFact)
            {
                sb.AppendLine("\tmeasure " + QuoteTmdl(displayName + " Count") + " = COUNTROWS(" + QuoteTmdl(displayName) + ")");
                sb.AppendLine("\t\tformatString: #,0");
            }

            string sourceItem = string.IsNullOrEmpty(StrVal(desc, "extends")) ? techName.ToLowerInvariant() : "vw_" + techName;
            sb.AppendLine("\tpartition " + QuoteTmdl(displayName) + " = " + (storageMode == "directLake" ? "entity" : "m"));
            if (storageMode == "directLake")
            {
                sb.AppendLine("\t\tmode: directLake");
                sb.AppendLine("\t\tsource");
                sb.AppendLine("\t\t\tentityName: " + sourceItem);
                sb.AppendLine("\t\t\tschemaName: dbo");
                sb.AppendLine("\t\t\texpressionSource: DatabaseQuery");
            }
            else
            {
                sb.AppendLine("\t\tmode: import");
                sb.AppendLine("\t\tsource =");
                sb.AppendLine("\t\t\tlet Source = Sql.Database(FabricSqlEndpoint, FabricDatabase), Tbl = Source{[Schema=\"dbo\", Item=\"" + sourceItem + "\"]}[Data] in Tbl");
            }
            return sb.ToString();
        }

        private static string BuildEnumLookupTmdl(string enumName, Dictionary<string, object> enumInfo)
        {
            var sb = new StringBuilder();
            bool ext = BoolVal(enumInfo, "isExtensible");
            sb.AppendLine("/// F&O Enum '" + enumName + "'" + (ext ? " (extensible — in Fabric Link prefer joining GlobalOptionsetMetadata for environment-specific values)." : "."));
            sb.AppendLine("table " + QuoteTmdl("Enum " + enumName));
            sb.AppendLine("\tcolumn Value");
            sb.AppendLine("\t\tdataType: int64");
            sb.AppendLine("\t\tisKey");
            sb.AppendLine("\t\tsourceColumn: Value");
            sb.AppendLine("\tcolumn Symbol");
            sb.AppendLine("\t\tdataType: string");
            sb.AppendLine("\t\tsourceColumn: Symbol");
            sb.AppendLine("\tcolumn Label");
            sb.AppendLine("\t\tdataType: string");
            sb.AppendLine("\t\tsourceColumn: Label");
            var vals = (enumInfo.TryGetValue("values", out object vo) ? vo as List<Dictionary<string, object>> : null) ?? new List<Dictionary<string, object>>();
            var rows = vals.Where(v => v["value"] != null)
                .Select(v => "{" + v["value"] + ", \"" + EscapeM(StrVal(v, "name")) + "\", \"" + EscapeM(string.IsNullOrEmpty(StrVal(v, "label")) ? StrVal(v, "name") : StrVal(v, "label")) + "\"}");
            sb.AppendLine("\tpartition " + QuoteTmdl("Enum " + enumName) + " = m");
            sb.AppendLine("\t\tmode: import");
            sb.AppendLine("\t\tsource = #table(type table [Value = Int64.Type, Symbol = text, Label = text], {" + string.Join(", ", rows) + "})");
            return sb.ToString();
        }

        private static string BuildRelationshipTmdl(string id, string fromTable, string fromCol, string toTable, string toCol, string cardinality)
        {
            var sb = new StringBuilder();
            sb.AppendLine("relationship " + SanitizeTmdlId(id));
            sb.AppendLine("\tfromColumn: " + QuoteTmdl(fromTable) + "." + QuoteTmdl(fromCol));
            sb.AppendLine("\ttoColumn: " + QuoteTmdl(toTable) + "." + QuoteTmdl(toCol));
            sb.AppendLine("\tcrossFilteringBehavior: oneDirection");
            if (cardinality == "manyToOne") sb.AppendLine("\tfromCardinality: many");
            return sb.ToString();
        }

        private static string RenderSemanticSummaryMarkdown(string modelName, string lang, string storageMode, List<Dictionary<string, object>> tables, List<string> filePaths, List<string> notes, bool truncated)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Semantic Model Generated (TMDL): `" + modelName + "`");
            sb.AppendLine("- **Language:** " + lang + " | **Storage Mode:** " + storageMode + " | **Files:** " + filePaths.Count);
            if (truncated) sb.AppendLine("- _Capped at " + MaxSemanticTables + " tables._");
            sb.AppendLine();
            sb.AppendLine("## Star Schema Tables");
            sb.AppendLine("| F&O Table | Display Name | Role | TableGroup | Per Company |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var t in tables)
                sb.AppendLine($"| `{StrVal(t, "table")}` | {MdCell(StrVal(t, "displayName"))} | **{StrVal(t, "role")}** | {StrVal(t, "tableGroup")} | {(BoolVal(t, "saveDataPerCompany") ? "Yes" : "No")} |");

            if (notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## F&O Modeling Notes");
                foreach (string n in notes) sb.AppendLine("- " + n);
            }

            sb.AppendLine();
            sb.AppendLine("## Generated TMDL Files");
            foreach (string f in filePaths) sb.AppendLine("- `" + f + "`");

            sb.AppendLine();
            sb.AppendLine("## Next Step: Hand Off to Microsoft Power BI Authoring MCP Server");
            sb.AppendLine("Save these files to a PBIP semantic model `definition/` folder and connect **Power BI Authoring MCP** (`@microsoft/powerbi-modeling-mcp` / VS Code extension `analysis-services.powerbi-modeling-mcp`) to add DAX measures, run modeling best-practice rules, and validate.");
            return sb.ToString();
        }

        private static string RenderBiSecurityMarkdown(List<Dictionary<string, object>> roles, string target, Dictionary<string, string> tmdlRoles, string fabricSql)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Draft BI Row-Level Security (RLS) & Object-Level Security (OLS)");
            sb.AppendLine("> **DRAFT:** Generated from F&O security metadata (`AxSecurityRole`, `AxSecurityPolicy` XDS, `SaveDataPerCompany`). Review with your security team before deploying to Power BI / Microsoft Fabric.");
            sb.AppendLine();
            sb.AppendLine("## Role Summary");
            sb.AppendLine("| F&O Role | Label | Privileges | Explicit Table Grants | Matching XDS Policies |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var r in roles)
            {
                var grants = r["explicitTablePermissions"] as Dictionary<string, string>;
                var xds = r["xdsPolicies"] as List<Dictionary<string, object>>;
                sb.AppendLine($"| `{StrVal(r, "role")}` | {MdCell(StrVal(r, "label"))} | {r["privilegeCount"]} | {(grants?.Count ?? 0)} | {(xds?.Count ?? 0)} |");
            }

            if (target == "both" || target == "tmdl")
            {
                sb.AppendLine();
                sb.AppendLine("## Draft Power BI / TMDL Roles");
                foreach (var kv in tmdlRoles)
                {
                    sb.AppendLine("### `" + kv.Key + "`");
                    sb.AppendLine("```tmdl");
                    sb.AppendLine(kv.Value.TrimEnd());
                    sb.AppendLine("```");
                }
            }

            if (target == "both" || target == "fabricSql")
            {
                sb.AppendLine();
                sb.AppendLine("## Draft Fabric Data Warehouse / SQL Analytics Endpoint RLS");
                sb.AppendLine("```sql");
                sb.AppendLine(fabricSql.TrimEnd());
                sb.AppendLine("```");
            }
            return sb.ToString();
        }

        private static string MapTmdlType(string fnoType)
        {
            switch (fnoType)
            {
                case "Int": case "Int64": case "Enum": case "Time": return "int64";
                case "Real": return "decimal";
                case "Date": case "UtcDateTime": return "dateTime";
                default: return "string";
            }
        }

        private static string MakeUniqueDisplayName(string label, string fallback, IEnumerable<string> existing)
        {
            string candidate = !string.IsNullOrWhiteSpace(label) && !label.StartsWith("@", StringComparison.Ordinal) ? label.Trim() : fallback;
            var used = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            if (!used.Contains(candidate)) return candidate;
            return candidate + " (" + fallback + ")";
        }

        private static string QuoteTmdl(string name) =>
            Regex.IsMatch(name ?? "", @"^[A-Za-z_][A-Za-z0-9_]*$") ? name : "'" + (name ?? "").Replace("'", "''") + "'";

        private static string SanitizeTmdlId(string s) => Regex.Replace(s ?? "Model", @"[^A-Za-z0-9_]", "_");
        private static string SanitizeFileName(string s) => Regex.Replace(s ?? "Table", @"[^A-Za-z0-9_\- ]", "_").Trim();
        private static string EscapeM(string s) => (s ?? "").Replace("\"", "\"\"");
    }
}
