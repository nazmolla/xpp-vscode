using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Tools;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    internal sealed partial class DataLineageService
    {
        private const int MaxPlanTables = 120;
        private const int MaxAssessItems = 100;

        // ── Feature 4: Fabric Link & Synapse Link Planner ──

        public string PlanFabricLinkJson(string[] tables, string[] entities, string[] forms, string[] measurements, string[] models, string target, bool includeViews)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string targetKind = string.Equals(target, "synapse", StringComparison.OrdinalIgnoreCase) ? "synapse" : "fabric";

            var requestedEntities = new List<string>();
            var requestedMeasurements = new List<string>();
            var seedTables = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase); // table -> sources
            void AddTableSource(string tbl, string source)
            {
                if (string.IsNullOrWhiteSpace(tbl)) return;
                string t = tbl.Trim();
                if (!seedTables.TryGetValue(t, out var set)) seedTables[t] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(source);
            }

            foreach (string t in tables ?? new string[0]) AddTableSource(t, "Direct table");
            foreach (string e in entities ?? new string[0]) if (!string.IsNullOrWhiteSpace(e)) requestedEntities.Add(e.Trim());
            foreach (string m in measurements ?? new string[0]) if (!string.IsNullOrWhiteSpace(m)) requestedMeasurements.Add(m.Trim());

            // Expand forms -> data source tables.
            foreach (string fn in forms ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(fn)) continue;
                var form = _core.MetaService.GetForm(fn.Trim());
                if (form?.DataSources == null) continue;
                foreach (var ds in form.DataSources)
                    if (!string.IsNullOrEmpty(ds.Table))
                        ResolveObjectToPhysicalTables(ds.Table, "Form:" + form.Name, seedTables, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }

            // Expand models -> tables, table extensions' base tables, entities, and aggregate measurements.
            var modelSet = new HashSet<string>((models ?? new string[0]).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase);
            if (modelSet.Count > 0)
            {
                foreach (string name in _core.MetadataProvider.Tables.GetPrimaryKeys())
                    if (modelSet.Contains(_core.ObjectModelName("AxTable", name) ?? ""))
                        AddTableSource(name, "Model:" + _core.ObjectModelName("AxTable", name));
                foreach (string extName in TableExtensionKeys())
                    if (modelSet.Contains(_core.ObjectModelName("AxTableExtension", extName) ?? ""))
                    {
                        int dot = extName.IndexOf('.');
                        if (dot > 0) AddTableSource(extName.Substring(0, dot), "TableExt:" + extName);
                    }
                foreach (string name in _core.MetadataProvider.DataEntityViews.GetPrimaryKeys())
                    if (modelSet.Contains(_core.ObjectModelName("AxDataEntityView", name) ?? ""))
                        requestedEntities.Add(name);
                foreach (var meas in ScanAggregateMeasurements(modelSet, null))
                    requestedMeasurements.Add(meas.Name);
            }

            // Expand data entities -> underlying physical tables (and capture view DDL info).
            var entityViews = new List<Dictionary<string, object>>();
            foreach (string en in requestedEntities.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var entity = _core.MetaService.GetDataEntityView(en);
                if (entity == null) continue;
                var entityTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var computed = new List<string>();
                var virtualFields = new List<string>();
                var dataSources = new List<Dictionary<string, object>>();
                var dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (entity.ViewMetadata?.DataSources != null)
                    foreach (var ds in entity.ViewMetadata.DataSources)
                        CollectQueryDataSources(ds, null, dsMap, dataSources);

                foreach (var ds in dataSources)
                {
                    string dsTable = StrVal(ds, "table");
                    if (!string.IsNullOrEmpty(dsTable))
                    {
                        var found = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                        ResolveObjectToPhysicalTables(dsTable, "Entity:" + entity.Name, found, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        foreach (var kv in found)
                        {
                            entityTables.Add(kv.Key);
                            AddTableSource(kv.Key, "Entity:" + entity.Name);
                        }
                    }
                }
                var viewColumns = new List<EntityViewColumn>();
                foreach (object ef in Items(entity.Fields))
                {
                    string fName = GetStringProperty(ef, "Name");
                    if (!string.IsNullOrEmpty(GetStringProperty(ef, "ComputedFieldMethod"))) computed.Add(fName);
                    if (IsYes(PropStr(ef, "IsVirtual"))) virtualFields.Add(fName);
                    viewColumns.Add(new EntityViewColumn { Name = fName, DataSource = GetStringProperty(ef, "DataSource"), Field = GetStringProperty(ef, "DataField") });
                }

                entityViews.Add(new Dictionary<string, object>
                {
                    ["name"] = entity.Name,
                    ["tables"] = entityTables.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    ["computedColumns"] = computed,
                    ["virtualFields"] = virtualFields,
                    ["sqlView"] = includeViews ? BuildEntitySqlView(entity.Name, ResolveEntityViewSources(dataSources), viewColumns, computed, virtualFields) : null,
                });
            }

            // Expand Entity Store aggregate measurements -> physical tables.
            var measurementNotes = new List<string>();
            if (requestedMeasurements.Count > 0)
            {
                var measSet = new HashSet<string>(requestedMeasurements, StringComparer.OrdinalIgnoreCase);
                var dimsByName = ScanAggregateDimensions(null).ToDictionary(d => d.Name, d => d, StringComparer.OrdinalIgnoreCase);
                foreach (var meas in ScanAggregateMeasurements(null, measSet))
                {
                    measurementNotes.Add(meas.Name + " (Entity Store / Power BI Embedded only — decomposed to physical tables for Fabric Link).");
                    foreach (string mgTable in meas.MeasureGroupTables)
                        ResolveObjectToPhysicalTables(mgTable, "Measurement:" + meas.Name, seedTables, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    foreach (string dimName in meas.DimensionNames)
                        if (dimsByName.TryGetValue(dimName, out var dim) && !string.IsNullOrEmpty(dim.Table))
                            ResolveObjectToPhysicalTables(dim.Table, "Dimension:" + dim.Name, seedTables, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
            }

            // Also resolve any seed entries that are actually views or entities, and expand Extends inheritance ancestors.
            var resolvedTables = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in seedTables)
                foreach (string src in kv.Value)
                    ResolveObjectToPhysicalTables(kv.Key, src, resolvedTables, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            if (resolvedTables.Count == 0)
                return json.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["message"] = "No tables could be resolved. Provide tables, entities, forms, measurements, or models.",
                });

            // Expand inheritance ancestors (MS Learn: Fabric/Synapse Link requires selecting base table(s) alongside derived tables).
            var initialNames = resolvedTables.Keys.ToList();
            foreach (string tblName in initialNames)
            {
                var tbl = _core.MetaService.GetTable(tblName);
                if (tbl == null) continue;
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tbl.Name };
                for (string parent = tbl.Extends; !string.IsNullOrEmpty(parent) && visited.Add(parent);)
                {
                    if (!resolvedTables.TryGetValue(parent, out var pset)) resolvedTables[parent] = pset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    pset.Add("Base table of " + tbl.Name);
                    parent = _core.MetaService.GetTable(parent)?.Extends;
                }
            }

            bool truncated = resolvedTables.Count > MaxPlanTables;
            int totalTables = resolvedTables.Count;
            var tablePlans = new List<Dictionary<string, object>>();
            var derivedViews = new List<Dictionary<string, object>>();
            bool needsOptionsetMetadata = false;

            foreach (string tblName in resolvedTables.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(MaxPlanTables))
            {
                var table = _core.MetaService.GetTable(tblName);
                if (table == null)
                {
                    if (KernelTables.Contains(tblName))
                    {
                        tablePlans.Add(new Dictionary<string, object>
                        {
                            ["table"] = tblName.ToUpperInvariant(),
                            ["label"] = "Kernel table",
                            ["model"] = "Kernel",
                            ["isCustom"] = false,
                            ["tableGroup"] = "System",
                            ["saveDataPerCompany"] = false,
                            ["status"] = "Kernel24h",
                            ["allowRowVersionChangeTracking"] = false,
                            ["customFields"] = new List<string>(),
                            ["hasEnums"] = false,
                            ["sources"] = resolvedTables[tblName].OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                            ["notes"] = new List<string> { "Kernel table: supported by Fabric Link and Synapse Link without enabling change tracking (refreshes every 24 hours)." },
                        });
                    }
                    continue;
                }

                string model = _core.ObjectModelName("AxTable", table.Name);
                var extNames = GetExtensionNames(TableExtensionKeys(), table.Name).ToList();
                var extensions = extNames.Select(n => new KeyValuePair<string, AxTableExtension>(n, _core.MetadataProvider.TableExtensions.Read(n)))
                    .Where(p => p.Value != null).ToList();

                var customFields = new List<string>();
                foreach (var kv in extensions)
                {
                    string em = _core.ObjectModelName("AxTableExtension", kv.Key);
                    if (_core.IsCustomModel(em))
                        foreach (var f in Items(kv.Value.Fields).OfType<AxTableField>())
                            customFields.Add(f.Name + " (" + kv.Key + ")");
                }

                var ancestors = new List<AxTable>();
                var seenAnc = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table.Name };
                for (string p = table.Extends; !string.IsNullOrEmpty(p) && seenAnc.Add(p);)
                {
                    var pt = _core.MetaService.GetTable(p);
                    if (pt == null) break;
                    ancestors.Add(pt);
                    p = pt.Extends;
                }

                bool allowRvCt = EffectiveRowVersionChangeTracking(table, extensions);
                bool isKernel = KernelTables.Contains(table.Name);
                var notes = new List<string>();
                bool eligible = EvaluateFabricLinkEligibility(table, ancestors, allowRvCt, isKernel, notes);

                var effectiveFields = _core.EffectiveTableFields(table.Name) ?? new Dictionary<string, AxTableField>();
                bool hasEnums = effectiveFields.Values.Any(f => f is AxTableFieldEnum);
                if (hasEnums) needsOptionsetMetadata = true;
                var containerFields = effectiveFields.Values
                    .Where(f => f.GetType().Name.IndexOf("Container", StringComparison.OrdinalIgnoreCase) >= 0)
                    .Select(f => f.Name).ToList();
                if (containerFields.Count > 0)
                    notes.Add("Container field(s) (" + string.Join(", ", containerFields.Take(5)) + "): binary/memo columns may not be directly queryable in BI.");

                string status;
                if (isKernel) status = "Kernel24h";
                else if (eligible) status = "Ready";
                else if (string.Equals(table.TableType.ToString(), "Regular", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(table.TableGroup.ToString(), "Staging", StringComparison.OrdinalIgnoreCase)
                    && !table.Name.StartsWith("DEL_", StringComparison.OrdinalIgnoreCase))
                    status = "NeedsExtension";
                else status = "Ineligible";

                if (includeViews && ancestors.Count > 0)
                    derivedViews.Add(new Dictionary<string, object>
                    {
                        ["table"] = table.Name,
                        ["ancestors"] = ancestors.Select(a => a.Name).ToList(),
                        ["sqlView"] = BuildDerivedTableSqlView(table.Name, ancestors.Select(a => a.Name).ToList()),
                    });

                tablePlans.Add(new Dictionary<string, object>
                {
                    ["table"] = table.Name,
                    ["label"] = _core.ResolveLabel(table.Label),
                    ["model"] = model,
                    ["isCustom"] = _core.IsCustomModel(model),
                    ["tableGroup"] = table.TableGroup.ToString(),
                    ["saveDataPerCompany"] = !IsNo(table.SaveDataPerCompany.ToString()),
                    ["status"] = status,
                    ["allowRowVersionChangeTracking"] = allowRvCt,
                    ["customFields"] = customFields,
                    ["hasEnums"] = hasEnums,
                    ["sources"] = resolvedTables[tblName].OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                    ["notes"] = notes,
                });
            }

            string markdown = RenderFabricPlanMarkdown(targetKind, tablePlans, entityViews, derivedViews, measurementNotes, needsOptionsetMetadata, truncated, totalTables);
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["target"] = targetKind,
                ["tableCount"] = tablePlans.Count,
                ["truncated"] = truncated,
                ["needsOptionsetMetadata"] = needsOptionsetMetadata,
                ["tables"] = tablePlans,
                ["entityViews"] = entityViews,
                ["derivedViews"] = derivedViews,
                ["markdown"] = markdown,
            });
        }

        // ── Feature 5: BYOD & Entity Store Migration Assessor ──

        public string AssessBiMigrationJson(string[] models, string[] entities, string[] measurements, string format)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string fmt = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "markdown";

            var modelSet = new HashSet<string>((models ?? new string[0]).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase);
            bool explicitObjects = (entities != null && entities.Length > 0) || (measurements != null && measurements.Length > 0);
            if (modelSet.Count == 0 && !explicitObjects)
            {
                // Default to all custom models.
                foreach (string name in _core.MetadataProvider.ModelManifest.ListModels())
                    if (_core.IsCustomModel(name)) modelSet.Add(name);
            }

            // Track A: BYOD (Data Entities with DataManagementEnabled = Yes)
            var entityNames = new HashSet<string>((entities ?? new string[0]).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()), StringComparer.OrdinalIgnoreCase);
            if (modelSet.Count > 0)
            {
                foreach (string name in _core.MetadataProvider.DataEntityViews.GetPrimaryKeys())
                    if (modelSet.Contains(_core.ObjectModelName("AxDataEntityView", name) ?? ""))
                        entityNames.Add(name);
                foreach (string ext in _core.MetadataProvider.DataEntityViewExtensions.GetPrimaryKeys())
                    if (modelSet.Contains(_core.ObjectModelName("AxDataEntityViewExtension", ext) ?? ""))
                    {
                        int dot = ext.IndexOf('.');
                        if (dot > 0) entityNames.Add(ext.Substring(0, dot));
                    }
            }

            var byodItems = new List<Dictionary<string, object>>();
            var allFabricTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string en in entityNames.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Take(MaxAssessItems))
            {
                var entity = _core.MetaService.GetDataEntityView(en);
                if (entity == null) continue;
                bool dmEnabled = IsYes(entity.DataManagementEnabled.ToString());
                if (entities == null || entities.Length == 0)
                    if (!dmEnabled) continue; // BYOD requires DataManagementEnabled

                string model = _core.ObjectModelName("AxDataEntityView", entity.Name);
                var dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var dataSources = new List<Dictionary<string, object>>();
                if (entity.ViewMetadata?.DataSources != null)
                    foreach (var ds in entity.ViewMetadata.DataSources)
                        CollectQueryDataSources(ds, null, dsMap, dataSources);

                var phys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                bool hasTempDb = false;
                foreach (var ds in dataSources)
                {
                    string t = StrVal(ds, "table");
                    if (string.IsNullOrEmpty(t)) continue;
                    var tbl = _core.MetaService.GetTable(t);
                    if (tbl != null && !string.Equals(tbl.TableType.ToString(), "Regular", StringComparison.OrdinalIgnoreCase))
                        hasTempDb = true;
                    ResolveObjectToPhysicalTables(t, entity.Name, phys, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
                foreach (string pt in phys.Keys) allFabricTables.Add(pt);

                int computedCount = 0, virtualCount = 0;
                foreach (object ef in Items(entity.Fields))
                {
                    if (!string.IsNullOrEmpty(GetStringProperty(ef, "ComputedFieldMethod"))) computedCount++;
                    if (IsYes(PropStr(ef, "IsVirtual"))) virtualCount++;
                }
                bool hasPostLoad = Items(entity.Methods).OfType<AxMethod>().Any(m => string.Equals(m.Name, "postLoad", StringComparison.OrdinalIgnoreCase));
                int customMethodCount = Items(entity.Methods).Count();
                bool rvEnabled = IsYes(PropStr(entity, "AllowRowVersionChangeTracking"));

                string complexity, effort, targetPath;
                if (hasPostLoad || virtualCount > 0 || computedCount > 3 || hasTempDb)
                {
                    complexity = "High";
                    effort = "3-5 days";
                    targetPath = "Fabric Link physical tables + Spark Notebook / SQL transformation (rewrite postLoad/virtual/computed logic)";
                }
                else if (phys.Count > 3 || computedCount > 0 || customMethodCount > 2)
                {
                    complexity = "Medium";
                    effort = "1-3 days";
                    targetPath = "Fabric Link physical tables + Lakehouse/Warehouse SQL View (rebuild computed columns in SQL)";
                }
                else
                {
                    complexity = "Low";
                    effort = "0.5-1 day";
                    targetPath = "Fabric Link physical tables + Lakehouse/Warehouse SQL View";
                }

                var risks = new List<string>();
                if (hasPostLoad) risks.Add("postLoad() X++ logic");
                if (virtualCount > 0) risks.Add(virtualCount + " virtual field(s)");
                if (computedCount > 0) risks.Add(computedCount + " computed column(s)");
                if (hasTempDb) risks.Add("TempDB/InMemory source");
                if (!rvEnabled) risks.Add("entity row-version tracking off (sync raw tables instead)");

                byodItems.Add(new Dictionary<string, object>
                {
                    ["track"] = "BYOD (Data Entity)",
                    ["name"] = entity.Name,
                    ["model"] = model,
                    ["isCustom"] = _core.IsCustomModel(model),
                    ["tableCount"] = phys.Count,
                    ["tables"] = phys.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    ["complexity"] = complexity,
                    ["effort"] = effort,
                    ["target"] = targetPath,
                    ["risks"] = string.Join("; ", risks),
                });
            }

            // Track B: Entity Store / Power BI Embedded (AxAggregateMeasurement)
            var measFilter = measurements != null && measurements.Length > 0
                ? new HashSet<string>(measurements.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase)
                : null;
            var measModels = measFilter != null ? null : (modelSet.Count > 0 ? modelSet : null);
            var scannedMeasurements = ScanAggregateMeasurements(measModels, measFilter).Take(MaxAssessItems).ToList();
            var dimsByName = ScanAggregateDimensions(null).ToDictionary(d => d.Name, d => d, StringComparer.OrdinalIgnoreCase);

            var entityStoreItems = new List<Dictionary<string, object>>();
            foreach (var meas in scannedMeasurements)
            {
                var phys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (string mgTable in meas.MeasureGroupTables)
                    ResolveObjectToPhysicalTables(mgTable, meas.Name, phys, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                foreach (string dimName in meas.DimensionNames)
                    if (dimsByName.TryGetValue(dimName, out var dim) && !string.IsNullOrEmpty(dim.Table))
                        ResolveObjectToPhysicalTables(dim.Table, dim.Name, phys, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                foreach (string pt in phys.Keys) allFabricTables.Add(pt);

                string complexity, effort;
                if (meas.MeasureGroupCount > 3 || meas.CalculatedMeasureCount > 3 || phys.Count > 15)
                {
                    complexity = "High";
                    effort = "4-7 days";
                }
                else if (meas.MeasureGroupCount > 1 || meas.DimensionNames.Count > 5 || meas.CalculatedMeasureCount > 0)
                {
                    complexity = "Medium";
                    effort = "2-4 days";
                }
                else
                {
                    complexity = "Low";
                    effort = "1-2 days";
                }

                var risks = new List<string> { "Entity Store (AxDW) is Power BI Embedded-only; external Fabric/Power BI cannot connect directly" };
                if (meas.CalculatedMeasureCount > 0) risks.Add(meas.CalculatedMeasureCount + " calculated measure(s) -> rewrite as DAX");

                entityStoreItems.Add(new Dictionary<string, object>
                {
                    ["track"] = "Entity Store (Power BI Embedded)",
                    ["name"] = meas.Name,
                    ["model"] = meas.Model,
                    ["isCustom"] = _core.IsCustomModel(meas.Model),
                    ["measureGroups"] = meas.MeasureGroupCount,
                    ["dimensions"] = meas.DimensionNames.Count,
                    ["tableCount"] = phys.Count,
                    ["tables"] = phys.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    ["complexity"] = complexity,
                    ["effort"] = effort,
                    ["target"] = "Fabric Link physical tables + Silver SQL Views + Gold TMDL Semantic Model (Direct Lake)",
                    ["risks"] = string.Join("; ", risks),
                });
            }

            string content = fmt == "csv"
                ? RenderMigrationCsv(byodItems, entityStoreItems)
                : RenderMigrationMarkdown(byodItems, entityStoreItems, allFabricTables.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList());

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["format"] = fmt,
                ["byodCount"] = byodItems.Count,
                ["entityStoreCount"] = entityStoreItems.Count,
                ["fabricTableCount"] = allFabricTables.Count,
                ["fabricTables"] = allFabricTables.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
                ["content"] = content,
            });
        }

        // ── Recursive view/entity -> physical table resolver ──

        private void ResolveObjectToPhysicalTables(string name, string source, Dictionary<string, HashSet<string>> acc, HashSet<string> visited)
        {
            if (string.IsNullOrWhiteSpace(name) || !visited.Add(name)) return;
            var table = _core.MetaService.GetTable(name);
            if (table != null)
            {
                if (!acc.TryGetValue(table.Name, out var set)) acc[table.Name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(source);
                return;
            }
            if (KernelTables.Contains(name))
            {
                string key = name.ToUpperInvariant();
                if (!acc.TryGetValue(key, out var set)) acc[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(source);
                return;
            }
            var view = _core.MetaService.GetView(name);
            if (view?.ViewMetadata?.DataSources != null)
            {
                var dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var dsList = new List<Dictionary<string, object>>();
                foreach (var ds in view.ViewMetadata.DataSources) CollectQueryDataSources(ds, null, dsMap, dsList);
                foreach (var ds in dsList)
                    ResolveObjectToPhysicalTables(StrVal(ds, "table"), source + " -> View:" + view.Name, acc, visited);
                return;
            }
            var entity = _core.MetaService.GetDataEntityView(name);
            if (entity?.ViewMetadata?.DataSources != null)
            {
                var dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var dsList = new List<Dictionary<string, object>>();
                foreach (var ds in entity.ViewMetadata.DataSources) CollectQueryDataSources(ds, null, dsMap, dsList);
                foreach (var ds in dsList)
                    ResolveObjectToPhysicalTables(StrVal(ds, "table"), source + " -> Entity:" + entity.Name, acc, visited);
            }
        }

        // ── Entity Store XML readers (AxAggregateMeasurement / AxAggregateDimension) ──

        private sealed class AggregateMeasurementInfo
        {
            public string Name, Model;
            public int MeasureGroupCount, CalculatedMeasureCount;
            public List<string> MeasureGroupTables = new List<string>();
            public List<string> DimensionNames = new List<string>();
        }

        private sealed class AggregateDimensionInfo
        {
            public string Name, Model, Table;
        }

        private static List<AggregateMeasurementInfo> ScanAggregateMeasurements(HashSet<string> modelFilter, HashSet<string> nameFilter)
        {
            var result = new List<AggregateMeasurementInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in CodeSearch.Folders(new[] { "AxAggregateMeasurement" }, null))
            {
                string model = kv.Value;
                if (modelFilter != null && !modelFilter.Contains(model)) continue;
                foreach (string file in Directory.EnumerateFiles(kv.Key, "*.xml"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (nameFilter != null && !nameFilter.Contains(name)) continue;
                    if (!seen.Add(name)) continue;
                    try
                    {
                        var doc = XDocument.Load(file);
                        var info = new AggregateMeasurementInfo { Name = name, Model = model };
                        foreach (var mg in doc.Descendants().Where(e => e.Name.LocalName == "AxMeasureGroup"))
                        {
                            info.MeasureGroupCount++;
                            string tbl = mg.Elements().FirstOrDefault(e => e.Name.LocalName == "Table")?.Value;
                            if (!string.IsNullOrWhiteSpace(tbl) && !info.MeasureGroupTables.Contains(tbl, StringComparer.OrdinalIgnoreCase))
                                info.MeasureGroupTables.Add(tbl.Trim());
                            info.CalculatedMeasureCount += mg.Descendants().Count(e => e.Name.LocalName == "AxCalculatedMeasure");
                            foreach (var dim in mg.Descendants().Where(e => e.Name.LocalName == "AxDimension"))
                            {
                                string dn = dim.Elements().FirstOrDefault(e => e.Name.LocalName == "DimensionName")?.Value;
                                if (!string.IsNullOrWhiteSpace(dn) && !info.DimensionNames.Contains(dn, StringComparer.OrdinalIgnoreCase))
                                    info.DimensionNames.Add(dn.Trim());
                            }
                        }
                        result.Add(info);
                    }
                    catch { }
                }
            }
            return result.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<AggregateDimensionInfo> ScanAggregateDimensions(HashSet<string> modelFilter)
        {
            var result = new List<AggregateDimensionInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in CodeSearch.Folders(new[] { "AxAggregateDimension" }, null))
            {
                string model = kv.Value;
                if (modelFilter != null && !modelFilter.Contains(model)) continue;
                foreach (string file in Directory.EnumerateFiles(kv.Key, "*.xml"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (!seen.Add(name)) continue;
                    try
                    {
                        var doc = XDocument.Load(file);
                        string tbl = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Table")?.Value;
                        result.Add(new AggregateDimensionInfo { Name = name, Model = model, Table = tbl?.Trim() });
                    }
                    catch { }
                }
            }
            return result;
        }

        // ── SQL View generators & Markdown/CSV renderers ──

        internal static string BuildDerivedTableSqlView(string derivedTable, List<string> ancestors)
        {
            var sb = new StringBuilder();
            sb.AppendLine("-- Derived table view: combines " + derivedTable + " with base table(s) synced in Fabric/Synapse Link");
            sb.AppendLine("CREATE OR ALTER VIEW [dbo]." + SqlName("vw_" + derivedTable) + " AS");
            sb.AppendLine("SELECT");
            sb.AppendLine("    d.*");
            for (int i = 0; i < ancestors.Count; i++)
                sb.AppendLine("    -- , b" + i + ".<BaseColumn> -- select needed columns from " + ancestors[i]);
            sb.AppendLine("FROM [dbo]." + SqlName(derivedTable.ToLowerInvariant()) + " AS d");
            for (int i = 0; i < ancestors.Count; i++)
                sb.AppendLine("INNER JOIN [dbo]." + SqlName(ancestors[i].ToLowerInvariant()) + " AS b" + i + " ON b" + i + ".recid = d.recid AND ISNULL(b" + i + ".IsDelete, 0) = 0");
            sb.AppendLine("WHERE ISNULL(d.IsDelete, 0) = 0;");
            return sb.ToString();
        }

        internal sealed class EntityViewSource
        {
            public string Name, Table, Parent, JoinMode = "InnerJoin";
            public bool IsTable = true, PerCompany, ParentPerCompany;
            /// <summary>Join condition: (alias of the data source joined to, its field, this data source's field).</summary>
            public readonly List<Tuple<string, string, string>> On = new List<Tuple<string, string, string>>();
            public readonly List<string> Conditions = new List<string>();
            /// <summary>Why the join couldn't be built (it's emitted as ON 1 = 0 then).</summary>
            public string Problem;
            public bool IsRoot;
        }

        internal sealed class EntityViewColumn
        {
            public string Name, DataSource, Field;
        }

        private EntityViewSource[] ResolveEntityViewSources(List<Dictionary<string, object>> dataSources)
        {
            var byName = dataSources.Where(d => StrVal(d, "name") != "").GroupBy(d => StrVal(d, "name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var result = new List<EntityViewSource>();
            foreach (var ds in dataSources)
            {
                string table = StrVal(ds, "table");
                var tbl = _core.MetaService.GetTable(table);
                var src = new EntityViewSource
                {
                    Name = StrVal(ds, "name"),
                    Table = table,
                    Parent = StrVal(ds, "parent"),
                    JoinMode = StrVal(ds, "joinMode") == "" ? "InnerJoin" : StrVal(ds, "joinMode"),
                    IsTable = tbl != null,
                    PerCompany = tbl != null && !IsNo(tbl.SaveDataPerCompany.ToString()),
                    IsRoot = StrVal(ds, "parent") == "",
                };
                result.Add(src);
                if (src.IsRoot || !src.IsTable) continue;

                string parentName = StrVal(ds, "parent");
                byName.TryGetValue(parentName, out var parentDs);
                string parentTable = StrVal(parentDs, "table");
                var parentTbl = _core.MetaService.GetTable(parentTable);
                src.ParentPerCompany = parentTbl != null && !IsNo(parentTbl.SaveDataPerCompany.ToString());

                var joins = ListOf(ds, "joinRelations");
                foreach (var j in joins.Where(j => StrVal(j, "field") != "" && StrVal(j, "relatedField") != ""))
                    src.On.Add(Tuple.Create(StrVal(j, "joinDataSource") != "" ? StrVal(j, "joinDataSource") : parentName, StrVal(j, "field"), StrVal(j, "relatedField")));
                if (src.On.Count > 0) continue;

                // Named table relation, or (UseRelations) the only relation between the two tables.
                string relName = joins.Select(j => StrVal(j, "relationName")).FirstOrDefault(n => n != "");
                var candidates = new List<Tuple<Dictionary<string, object>, bool>>();   // relation, defined on the child table
                foreach (var r in TableRelations(table).Where(r => string.Equals(StrVal(r, "relatedTable"), parentTable, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(Tuple.Create(r, true));
                foreach (var r in TableRelations(parentTable).Where(r => string.Equals(StrVal(r, "relatedTable"), table, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(Tuple.Create(r, false));
                if (relName != null)
                    candidates = candidates.Where(c => string.Equals(StrVal(c.Item1, "name"), relName, StringComparison.OrdinalIgnoreCase)).ToList();
                else if (!BoolVal(ds, "useRelations"))
                    candidates.Clear();
                if (candidates.Count != 1)
                {
                    src.Problem = candidates.Count == 0
                        ? "no join relation found between " + parentTable + " and " + table + (relName != null ? " named " + relName : "")
                        : candidates.Count + " relations between " + parentTable + " and " + table + "; pick one";
                    continue;
                }
                var rel = candidates[0].Item1;
                bool onChild = candidates[0].Item2;
                foreach (var c in ListOf(rel, "constraints"))
                {
                    string f = StrVal(c, "field"), rf = StrVal(c, "relatedField"), v = StrVal(c, "value");
                    if (f != "" && rf != "")
                        src.On.Add(onChild ? Tuple.Create(parentName, rf, f) : Tuple.Create(parentName, f, rf));
                    else if (v != "")
                        src.Conditions.Add(((f != "") == onChild ? src.Name : parentName) + "." + (f != "" ? f : rf) + " = " + v);
                }
                if (src.On.Count == 0) src.Problem = "relation " + StrVal(rel, "name") + " has no field pairs";
            }
            return result.ToArray();
        }

        private List<Dictionary<string, object>> TableRelations(string tableName)
        {
            var table = string.IsNullOrEmpty(tableName) ? null : _core.MetaService.GetTable(tableName);
            if (table == null) return new List<Dictionary<string, object>>();
            var list = Items(table.Relations).Select(r => ExtractRelation(r, null)).ToList();
            foreach (string en in GetExtensionNames(TableExtensionKeys(), table.Name))
            {
                var ext = _core.MetadataProvider.TableExtensions.Read(en);
                if (ext != null) list.AddRange(Items(ext.Relations).Select(r => ExtractRelation(r, en)));
            }
            return list;
        }

        private static List<Dictionary<string, object>> ListOf(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out object v) && v is IEnumerable<Dictionary<string, object>> l ? l.ToList() : new List<Dictionary<string, object>>();

        /// <summary>
        /// Starter view of a data entity over Fabric/Synapse Link tables: its mapped fields, the joins of its data sources
        /// (with DATAAREAID between per-company tables), exists joins as EXISTS, soft-deleted rows left out. Data sources
        /// that aren't tables, and joins not found in metadata, are reported in the comments.
        /// </summary>
        internal static string BuildEntitySqlView(string entityName, IList<EntityViewSource> sources, IList<EntityViewColumn> columns, IList<string> computed, IList<string> virtualFields)
        {
            const int MaxColumns = 200;
            var sb = new StringBuilder();
            sb.AppendLine("-- Starter Fabric Lakehouse/Warehouse view replacing data entity " + entityName + " over synced physical tables. Review before use.");
            if (computed.Count > 0) sb.AppendLine("-- TODO: rebuild computed column(s) in SQL: " + string.Join(", ", computed));
            if (virtualFields.Count > 0) sb.AppendLine("-- TODO: rebuild virtual field(s) in SQL or Spark: " + string.Join(", ", virtualFields));

            // A data source is in the view when it's a table and the data source it joins to is too.
            var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var root = sources.FirstOrDefault(s => s.IsRoot);
            if (root == null || !root.IsTable)
            {
                sb.AppendLine("-- The root data source " + (root?.Table ?? "(none)") + " isn't a table synced by Fabric Link: build its view first, then join this entity to it.");
                return sb.ToString();
            }
            included.Add(root.Name);
            var joins = new List<string>();
            var exists = new List<string>();
            foreach (var s in sources.Where(s => !s.IsRoot))
            {
                if (!s.IsTable)
                {
                    sb.AppendLine("-- Data source " + s.Name + " (" + s.Table + ") is a view or entity, not a Fabric Link table: left out with its fields.");
                    continue;
                }
                if (!included.Contains(s.Parent ?? "") || s.On.Any(o => !included.Contains(o.Item1)))
                {
                    sb.AppendLine("-- Data source " + s.Name + " joins a data source that is left out: left out with its fields.");
                    continue;
                }
                var on = new List<string>();
                if (s.Problem != null)
                {
                    sb.AppendLine("-- TODO: join of " + s.Name + " not built (" + s.Problem + "): ON 1 = 0 until you add it.");
                    on.Add("1 = 0");
                }
                else
                    on.AddRange(s.On.Select(o => SqlName(s.Name) + "." + SqlName(o.Item3.ToLowerInvariant()) + " = " + SqlName(o.Item1) + "." + SqlName(o.Item2.ToLowerInvariant())));
                if (s.PerCompany && s.ParentPerCompany && s.Problem == null)
                {
                    string parentAlias = s.On[0].Item1;
                    on.Add(SqlName(s.Name) + ".[dataareaid] = " + SqlName(parentAlias) + ".[dataareaid]");
                }
                else if (s.PerCompany && !s.ParentPerCompany)
                    sb.AppendLine("-- " + s.Name + " is per company but the data source it joins isn't: filter " + s.Name + ".dataareaid to the company you need.");
                if (s.Conditions.Count > 0)
                    sb.AppendLine("-- TODO: relation of " + s.Name + " has fixed value(s), add them to the join: " + string.Join(" AND ", s.Conditions));
                on.Add("ISNULL(" + SqlName(s.Name) + ".[IsDelete], 0) = 0");
                string from = "[dbo]." + SqlName(s.Table.ToLowerInvariant()) + " AS " + SqlName(s.Name);
                if (s.JoinMode == "ExistsJoin" || s.JoinMode == "NoExistsJoin")
                {
                    exists.Add((s.JoinMode == "NoExistsJoin" ? "NOT EXISTS" : "EXISTS") + " (SELECT 1 FROM " + from + " WHERE " + string.Join(" AND ", on) + ")");
                    continue;   // its fields and children aren't in the view
                }
                joins.Add((s.JoinMode == "OuterJoin" ? "LEFT JOIN " : "INNER JOIN ") + from + " ON " + string.Join(" AND ", on));
                included.Add(s.Name);
            }

            var cols = columns.Where(c => included.Contains(c.DataSource) && !string.IsNullOrEmpty(c.Field)).ToList();
            if (cols.Count > MaxColumns) sb.AppendLine("-- Only the first " + MaxColumns + " of " + cols.Count + " mapped fields are listed.");
            sb.AppendLine("CREATE OR ALTER VIEW [dbo]." + SqlName("vw_" + entityName) + " AS");
            sb.AppendLine("SELECT");
            sb.AppendLine(cols.Count > 0
                ? string.Join(",\n", cols.Take(MaxColumns).Select(c => "    " + SqlName(c.DataSource) + "." + SqlName(c.Field.ToLowerInvariant()) + " AS " + SqlName(c.Name)))
                : "    " + SqlName(root.Name) + ".*");
            sb.AppendLine("FROM [dbo]." + SqlName(root.Table.ToLowerInvariant()) + " AS " + SqlName(root.Name));
            foreach (string j in joins) sb.AppendLine(j);
            sb.AppendLine("WHERE ISNULL(" + SqlName(root.Name) + ".[IsDelete], 0) = 0" + string.Concat(exists.Select(e => "\n  AND " + e)) + ";");
            return sb.ToString();
        }

        private static string RenderFabricPlanMarkdown(string target, List<Dictionary<string, object>> tables, List<Dictionary<string, object>> entityViews, List<Dictionary<string, object>> derivedViews, List<string> measurementNotes, bool needsOptionset, bool truncated, int totalTables)
        {
            var sb = new StringBuilder();
            string targetLabel = target == "synapse" ? "Azure Synapse Link for Dataverse" : "Link to Microsoft Fabric (Delta Parquet / OneLake)";
            sb.AppendLine("# " + targetLabel + " — Table & View Plan");
            sb.AppendLine();
            sb.AppendLine("> **Table-first reporting:** Sync physical F&O tables directly rather than building custom data entities for BI.");
            if (truncated)
                sb.AppendLine("> Showing first " + tables.Count + " of " + totalTables + " resolved tables (cap: " + MaxPlanTables + ").");
            if (needsOptionset)
                sb.AppendLine("> **Enum labels:** Exported tables store integer enum codes; `GlobalOptionsetMetadata` is automatically exported by Fabric/Synapse Link—join it for localized choice labels.");
            foreach (string mn in measurementNotes)
                sb.AppendLine("> " + mn);

            sb.AppendLine();
            sb.AppendLine("## Physical Tables to Select (" + tables.Count + ")");
            sb.AppendLine("| Table | Business Name | Model | Group | Per Co | Status | Custom Fields | Sources |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var t in tables)
            {
                var cf = (t["customFields"] as List<string>) ?? new List<string>();
                var src = (t["sources"] as List<string>) ?? new List<string>();
                sb.AppendLine($"| `{StrVal(t, "table")}` | {MdCell(StrVal(t, "label"))} | {MdCell(StrVal(t, "model") + (BoolVal(t, "isCustom") ? " (custom)" : ""))} | {StrVal(t, "tableGroup")} | {(BoolVal(t, "saveDataPerCompany") ? "Yes" : "No")} | **{StrVal(t, "status")}** | {MdCell(string.Join(", ", cf.Take(5)) + (cf.Count > 5 ? " +" + (cf.Count - 5) : ""))} | {MdCell(string.Join(", ", src.Take(3)))} |");
            }

            var caveats = tables.Where(t => ((t["notes"] as List<string>)?.Count ?? 0) > 0).ToList();
            if (caveats.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Eligibility & Sync Notes");
                foreach (var t in caveats)
                    foreach (string n in (List<string>)t["notes"])
                        sb.AppendLine("- **`" + StrVal(t, "table") + "`** (" + StrVal(t, "status") + "): " + n);
            }

            if (derivedViews.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Derived Table Views (Base + Derived Inheritance)");
                foreach (var dv in derivedViews)
                {
                    sb.AppendLine("### `" + StrVal(dv, "table") + "`");
                    sb.AppendLine("```sql");
                    sb.AppendLine(StrVal(dv, "sqlView").TrimEnd());
                    sb.AppendLine("```");
                }
            }

            if (entityViews.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Entity Replacement Views (" + entityViews.Count + ")");
                foreach (var ev in entityViews)
                {
                    if (string.IsNullOrEmpty(StrVal(ev, "sqlView"))) continue;
                    sb.AppendLine("### `" + StrVal(ev, "name") + "`");
                    sb.AppendLine("```sql");
                    sb.AppendLine(StrVal(ev, "sqlView").TrimEnd());
                    sb.AppendLine("```");
                }
            }
            return sb.ToString();
        }

        private static string RenderMigrationMarkdown(List<Dictionary<string, object>> byod, List<Dictionary<string, object>> entityStore, List<string> fabricTables)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# BYOD & Entity Store Migration Assessment (to Microsoft Fabric)");
            sb.AppendLine();
            sb.AppendLine("## Executive Summary");
            sb.AppendLine("- **Track A — BYOD (Data Entities, `AxDataEntityView`):** " + byod.Count + " entity(ies) assessed");
            sb.AppendLine("- **Track B — Entity Store / Power BI Embedded (`AxAggregateMeasurement`):** " + entityStore.Count + " aggregate measurement(s) assessed");
            sb.AppendLine("- **Deduplicated physical F&O tables for Fabric Link:** " + fabricTables.Count + " table(s)");
            sb.AppendLine();
            sb.AppendLine("> **Two distinct F&O pathways:** BYOD uses **Data Entities** (`DataManagementEnabled = Yes`, SQL change tracking) for external SQL databases. **Entity Store (`AxDW`)** uses **Aggregate Measurements** and is exposed **only to Power BI Embedded inside F&O workspaces**—external Power BI, Fabric, Synapse, and OData cannot connect to `AxDW` directly. Both migrate to **table-first Link to Microsoft Fabric** (Delta Parquet in OneLake).");

            sb.AppendLine();
            sb.AppendLine("## Track A: BYOD Migration (Data Entities → Fabric Link Tables + Views)");
            if (byod.Count == 0)
                sb.AppendLine("_No data-management-enabled data entities found in scope._");
            else
            {
                sb.AppendLine("| Entity | Model | Physical Tables | Complexity | Effort (est.) | Recommended Fabric Target | Risks / Caveats |");
                sb.AppendLine("|---|---|---|---|---|---|---|");
                foreach (var item in byod)
                    sb.AppendLine($"| `{StrVal(item, "name")}` | {MdCell(StrVal(item, "model"))} | {item["tableCount"]} | **{StrVal(item, "complexity")}** | {StrVal(item, "effort")} | {MdCell(StrVal(item, "target"))} | {MdCell(StrVal(item, "risks"))} |");
            }

            sb.AppendLine();
            sb.AppendLine("## Track B: Entity Store / Power BI Embedded Migration (Aggregate Measurements → Fabric Semantic Model)");
            if (entityStore.Count == 0)
                sb.AppendLine("_No aggregate measurements found in scope._");
            else
            {
                sb.AppendLine("| Measurement | Model | Measure Groups | Dimensions | Physical Tables | Complexity | Effort (est.) | Recommended Fabric Target | Risks / Caveats |");
                sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
                foreach (var item in entityStore)
                    sb.AppendLine($"| `{StrVal(item, "name")}` | {MdCell(StrVal(item, "model"))} | {item["measureGroups"]} | {item["dimensions"]} | {item["tableCount"]} | **{StrVal(item, "complexity")}** | {StrVal(item, "effort")} | {MdCell(StrVal(item, "target"))} | {MdCell(StrVal(item, "risks"))} |");
            }

            if (fabricTables.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Deduplicated Fabric Link Physical Tables (" + fabricTables.Count + ")");
                sb.AppendLine(string.Join(", ", fabricTables.Select(t => "`" + t + "`")));
                sb.AppendLine();
                sb.AppendLine("_Run `xpp_plan_fabric_link` on these tables to check `AllowRowVersionChangeTracking` eligibility, inheritance base tables, and starter SQL views._");
            }

            sb.AppendLine();
            sb.AppendLine("## Optional: Confirm Active Usage in Live AxDB (`xppQueryData`)");
            sb.AppendLine("```sql");
            sb.AppendLine("-- Active BYOD export entities:");
            sb.AppendLine("SELECT TOP 50 dge.DEFINITIONGROUP, dge.ENTITY, dge.SOURCE FROM DMFDEFINITIONGROUPENTITY dge");
            sb.AppendLine("INNER JOIN DMFSOURCENAME s ON s.SOURCENAME = dge.SOURCE WHERE s.TYPE = 5; -- EntityDB (BYOD)");
            sb.AppendLine("-- Active Entity Store measurements:");
            sb.AppendLine("SELECT TOP 50 NAME, ENABLED, LASTREFRESHED FROM BIMEASUREMENT WHERE ENABLED = 1;");
            sb.AppendLine("```");
            return sb.ToString();
        }

        private static string RenderMigrationCsv(List<Dictionary<string, object>> byod, List<Dictionary<string, object>> entityStore)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Track,ObjectName,Model,IsCustom,PhysicalTableCount,Complexity,EffortEstimate,RecommendedFabricTarget,Risks");
            foreach (var item in byod.Concat(entityStore))
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    StrVal(item, "track"), StrVal(item, "name"), StrVal(item, "model"), BoolVal(item, "isCustom") ? "Yes" : "No",
                    item["tableCount"]?.ToString() ?? "0", StrVal(item, "complexity"), StrVal(item, "effort"), StrVal(item, "target"), StrVal(item, "risks"),
                }.Select(CsvCell)));
            }
            return sb.ToString();
        }
    }
}
