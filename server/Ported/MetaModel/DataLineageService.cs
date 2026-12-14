using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.Host;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>
    /// Data lineage and reporting metadata for BI/Fabric: effective table/view/entity schemas (base + extensions),
    /// localized business labels and HelpText, enum values (with extensible-enum notes), table inheritance chains,
    /// Microsoft Fabric / Synapse Link row-version change tracking eligibility, and client-ready data dictionaries.
    /// </summary>
    internal sealed partial class DataLineageService : IDataLineage
    {
        private const int MaxDictionaryObjects = 50;
        private static readonly Regex LabelRef = new Regex(@"^@(?<file>[A-Za-z0-9_]+):(?<id>[A-Za-z0-9_]+)$|^@(?<file>[A-Za-z]{3})(?<id>\d+)$", RegexOptions.Compiled);

        // Microsoft-documented kernel tables supported by Fabric Link & Synapse Link (24h refresh, no change tracking needed).
        private static readonly HashSet<string> KernelTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DATAAREA", "USERINFO", "SECURITYROLE", "SECURITYUSERROLE", "SQLDICTIONARY", "PARTITIONS",
            "SECURITYPRIVILEGE", "TIMEZONESLIST", "SECURITYDUTY", "SECURITYSUBROLE", "SECURITYUSERROLECONDITION",
            "DATABASELOG", "SECURITYROLERUNTIME", "SECURITYROLEPRIVILEGEEXPLODEDGRAPH", "SECURITYROLEDUTYEXPLODEDGRAPH",
            "TIMEZONESRULESDATA", "SECURITYROLEEXPLODEDGRAPH", "USERDATAAREAFILTER", "SYSINHERITANCERELATIONS",
        };

        private readonly IMetadataCore _core;
        private readonly LabelStore _labels;
        private readonly ITableRelations _relations;
        private readonly Tools.ISecurityIndex _security;
        private readonly IMetadataReaders _readers;
        private readonly IModelCatalog _catalog;
        private readonly Dictionary<string, KeyValuePair<DateTime, Dictionary<string, string>>> _labelCache =
            new Dictionary<string, KeyValuePair<DateTime, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);

        public DataLineageService(IMetadataCore core, LabelStore labels, ITableRelations relations, Tools.ISecurityIndex security,
            IMetadataReaders readers, IModelCatalog catalog)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _labels = labels ?? throw new ArgumentNullException(nameof(labels));
            _relations = relations ?? throw new ArgumentNullException(nameof(relations));
            _security = security ?? throw new ArgumentNullException(nameof(security));
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        /// <summary>
        /// Lookups cached while one request runs (a model's tables share EDTs, enums and extension lists; reading them
        /// again for every field made a request take seconds per table). Dropped when the request ends, so nothing
        /// outlives a metadata change.
        /// </summary>
        private sealed class RequestCache
        {
            public readonly Dictionary<string, AxEdt> Edts = new Dictionary<string, AxEdt>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, AxEnum> Enums = new Dictionary<string, AxEnum>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, Dictionary<string, object>> EnumDescriptions = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal);
            public List<string> TableExtensionKeys, EnumExtensionKeys;
        }

        private readonly System.Threading.ThreadLocal<RequestCache> _request = new System.Threading.ThreadLocal<RequestCache>();

        private sealed class RequestScope : IDisposable
        {
            private readonly DataLineageService _owner;
            public RequestScope(DataLineageService owner) { _owner = owner; }
            public void Dispose() { if (_owner != null) _owner._request.Value = null; }
        }

        /// <summary>Starts the request cache; nested calls share the outer request's.</summary>
        private IDisposable BeginRequest()
        {
            if (_request.Value != null) return new RequestScope(null);
            _request.Value = new RequestCache();
            return new RequestScope(this);
        }

        private AxEdt Edt(string name)
        {
            var cache = _request.Value;
            if (cache == null) return _core.MetaService.GetExtendedDataType(name);
            if (!cache.Edts.TryGetValue(name, out var edt)) cache.Edts[name] = edt = _core.MetaService.GetExtendedDataType(name);
            return edt;
        }

        private AxEnum EnumOf(string name)
        {
            var cache = _request.Value;
            if (cache == null) return _core.MetaService.GetEnum(name);
            if (!cache.Enums.TryGetValue(name, out var enm)) cache.Enums[name] = enm = _core.MetaService.GetEnum(name);
            return enm;
        }

        private IEnumerable<string> TableExtensionKeys()
        {
            var cache = _request.Value;
            if (cache == null) return _core.MetadataProvider.TableExtensions.GetPrimaryKeys().Cast<string>();
            return cache.TableExtensionKeys ?? (cache.TableExtensionKeys = _core.MetadataProvider.TableExtensions.GetPrimaryKeys().Cast<string>().ToList());
        }

        private IEnumerable<string> EnumExtensionKeys()
        {
            var cache = _request.Value;
            if (cache == null) return _core.MetadataProvider.EnumExtensions.GetPrimaryKeys().Cast<string>();
            return cache.EnumExtensionKeys ?? (cache.EnumExtensionKeys = _core.MetadataProvider.EnumExtensions.GetPrimaryKeys().Cast<string>().ToList());
        }

        public string DescribeDataModelJson(string objectType, string objectName, string language, int maxRelations)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            if (string.IsNullOrWhiteSpace(objectName))
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "objectName is required." });

            string lang = LabelStore.IsLanguage(language) ? language : "en-US";
            int relLimit = Math.Max(1, Math.Min(maxRelations > 0 ? maxRelations : 40, 200));
            string name = objectName.Trim();
            string type = string.IsNullOrWhiteSpace(objectType) ? "AxTable" : objectType.Trim();

            Dictionary<string, object> model;
            if (string.Equals(type, "AxTable", StringComparison.OrdinalIgnoreCase))
                model = DescribeTable(name, lang, relLimit, includeIncoming: true);
            else if (string.Equals(type, "AxDataEntityView", StringComparison.OrdinalIgnoreCase))
                model = DescribeDataEntity(name, lang, relLimit);
            else if (string.Equals(type, "AxView", StringComparison.OrdinalIgnoreCase))
                model = DescribeView(name, lang, relLimit);
            else
                return json.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["message"] = "Unsupported objectType '" + type + "'. Use AxTable, AxView or AxDataEntityView.",
                });

            if (model == null)
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = type + " '" + name + "' not found." });

            model["success"] = true;
            model["language"] = lang;
            return json.Serialize(model);
        }

        public string GenerateDataDictionaryJson(string[] tables, string[] entities, string modelName, string language, string format, bool includeEnums, bool includeRelations)
        {
            using var request = BeginRequest();
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string lang = LabelStore.IsLanguage(language) ? language : "en-US";
            string fmt = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "markdown";

            var targets = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddTarget(string t, string n)
            {
                if (string.IsNullOrWhiteSpace(n)) return;
                string key = t + ":" + n.Trim();
                if (seen.Add(key)) targets.Add(new KeyValuePair<string, string>(t, n.Trim()));
            }

            foreach (string t in tables ?? new string[0]) AddTarget("AxTable", t);
            foreach (string e in entities ?? new string[0]) AddTarget("AxDataEntityView", e);

            if (targets.Count == 0 && !string.IsNullOrWhiteSpace(modelName))
            {
                string m = modelName.Trim();
                foreach (string name in _core.MetadataProvider.Tables.GetPrimaryKeys())
                    if (string.Equals(_core.ObjectModelName("AxTable", name), m, StringComparison.OrdinalIgnoreCase))
                        AddTarget("AxTable", name);
                foreach (string name in _core.MetadataProvider.DataEntityViews.GetPrimaryKeys())
                    if (string.Equals(_core.ObjectModelName("AxDataEntityView", name), m, StringComparison.OrdinalIgnoreCase))
                        AddTarget("AxDataEntityView", name);
            }

            if (targets.Count == 0)
                return json.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["message"] = "Provide at least one table, entity, or modelName.",
                });

            bool truncated = targets.Count > MaxDictionaryObjects;
            int totalRequested = targets.Count;
            var selected = targets.Take(MaxDictionaryObjects).ToList();

            var items = new List<Dictionary<string, object>>();
            var missing = new List<string>();
            foreach (var pair in selected)
            {
                Dictionary<string, object> desc = pair.Key == "AxTable"
                    ? DescribeTable(pair.Value, lang, includeRelations ? 40 : 0, includeIncoming: false)
                    : DescribeDataEntity(pair.Value, lang, includeRelations ? 40 : 0);
                if (desc == null) missing.Add(pair.Key + ":" + pair.Value);
                else items.Add(desc);
            }

            if (items.Count == 0)
                return json.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["message"] = "None of the requested objects were found: " + string.Join(", ", missing),
                });

            string content = fmt == "csv"
                ? RenderDictionaryCsv(items)
                : RenderDictionaryMarkdown(items, lang, includeEnums, includeRelations, truncated, totalRequested);

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["format"] = fmt,
                ["language"] = lang,
                ["objectCount"] = items.Count,
                ["truncated"] = truncated,
                ["missing"] = missing,
                ["content"] = content,
            });
        }

        // ── Table description ──

        private Dictionary<string, object> DescribeTable(string tableName, string language, int maxRelations, bool includeIncoming)
        {
            var table = _core.MetaService.GetTable(tableName);
            if (table == null) return null;

            string model = _core.ObjectModelName("AxTable", table.Name);
            var extNames = GetExtensionNames(TableExtensionKeys(), table.Name).ToList();
            var extensions = new List<KeyValuePair<string, AxTableExtension>>();
            foreach (string en in extNames)
            {
                var ext = _core.MetadataProvider.TableExtensions.Read(en);
                if (ext != null) extensions.Add(new KeyValuePair<string, AxTableExtension>(en, ext));
            }

            // Track which extension added each field/relation and its model.
            var fieldAddedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fieldModel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in extensions)
            {
                string em = _core.ObjectModelName("AxTableExtension", kv.Key);
                foreach (var f in Items(kv.Value.Fields).OfType<AxTableField>())
                {
                    if (!fieldAddedBy.ContainsKey(f.Name)) fieldAddedBy[f.Name] = kv.Key;
                    if (!fieldModel.ContainsKey(f.Name)) fieldModel[f.Name] = em;
                }
            }

            // Inheritance chain (derived -> base -> ... -> root).
            var inheritance = new List<string>();
            var ancestorTables = new List<AxTable>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table.Name };
            string parentName = table.Extends;
            while (!string.IsNullOrEmpty(parentName) && visited.Add(parentName))
            {
                inheritance.Add(parentName);
                var parent = _core.MetaService.GetTable(parentName);
                if (parent == null) break;
                ancestorTables.Add(parent);
                parentName = parent.Extends;
            }

            // Effective change tracking & Fabric/Synapse Link eligibility per MS Learn rules.
            bool allowCt = !IsNo(PropStr(table, "AllowChangeTracking"));
            bool allowRvCt = EffectiveRowVersionChangeTracking(table, extensions);
            bool isKernel = KernelTables.Contains(table.Name);
            string tableType = table.TableType.ToString();
            string tableGroup = table.TableGroup.ToString();
            var fabricNotes = new List<string>();
            bool fabricEligible = EvaluateFabricLinkEligibility(table, ancestorTables, allowRvCt, isKernel, fabricNotes);

            // Primary key fields; a natural key of a per-company table is unique only together with DataAreaId.
            var primaryKey = ExtractPrimaryKey(table);
            bool perCompany = !IsNo(table.SaveDataPerCompany.ToString());
            if (perCompany && !(primaryKey.Count == 1 && string.Equals(primaryKey[0], "RecId", StringComparison.OrdinalIgnoreCase)))
                primaryKey.Insert(0, "DataAreaId");
            var pkSet = new HashSet<string>(primaryKey, StringComparer.OrdinalIgnoreCase);

            // Fields & enums.
            var enums = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var fields = new List<Dictionary<string, object>>();
            var effectiveFields = _core.EffectiveTableFields(table.Name) ?? new Dictionary<string, AxTableField>();
            foreach (var field in effectiveFields.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                string edt = GetStringProperty(field, "ExtendedDataType");
                string enumType = ResolveEnumType(field, edt);
                if (enumType != null && !enums.ContainsKey(enumType))
                    enums[enumType] = DescribeEnum(enumType, language);

                ResolveFieldText(field, edt, enumType, language, out string label, out string helpText);
                fieldAddedBy.TryGetValue(field.Name, out string addedBy);
                string fModel = addedBy != null && fieldModel.TryGetValue(field.Name, out string fm) ? fm : model;

                fields.Add(new Dictionary<string, object>
                {
                    ["name"] = field.Name,
                    ["type"] = field.GetType().Name.Replace("AxTableField", ""),
                    ["extendedDataType"] = string.IsNullOrEmpty(edt) ? null : edt,
                    ["enumType"] = enumType,
                    ["label"] = label,
                    ["helpText"] = helpText,
                    ["mandatory"] = IsYes(PropStr(field, "Mandatory")),
                    ["isKey"] = pkSet.Contains(field.Name),
                    ["isCustom"] = addedBy != null ? _core.IsCustomModel(fModel) : _core.IsCustomModel(model),
                    ["addedBy"] = addedBy,
                    ["model"] = fModel,
                });
            }

            // Outgoing relations.
            var relations = new List<Dictionary<string, object>>();
            if (maxRelations > 0)
            {
                foreach (object r in Items(table.Relations))
                    relations.Add(ExtractRelation(r, null));
                foreach (var kv in extensions)
                    foreach (object r in Items(kv.Value.Relations))
                        relations.Add(ExtractRelation(r, kv.Key));
            }
            int totalRelations = relations.Count;
            if (maxRelations > 0 && relations.Count > maxRelations)
                relations = relations.Take(maxRelations).ToList();

            // Incoming relations (bounded).
            var incoming = new List<string>();
            int totalIncoming = 0;
            if (includeIncoming && maxRelations > 0)
            {
                try
                {
                    var incObj = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                        .Deserialize<Dictionary<string, object>>(_relations.IncomingRelationsJson(table.Name, force: false));
                    if (incObj != null && incObj.TryGetValue("tables", out object arr) && arr is IEnumerable list)
                    {
                        var allInc = list.Cast<object>().Select(o => o?.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                        totalIncoming = allInc.Count;
                        incoming = allInc.Take(maxRelations).ToList();
                    }
                }
                catch { }
            }

            return new Dictionary<string, object>
            {
                ["objectType"] = "AxTable",
                ["name"] = table.Name,
                ["label"] = ResolveLabel(table.Label, language),
                ["helpText"] = ResolveLabel(GetStringProperty(table, "DeveloperDocumentation"), language),
                ["model"] = model,
                ["isCustom"] = _core.IsCustomModel(model),
                ["extensions"] = extNames,
                ["tableType"] = tableType,
                ["tableGroup"] = tableGroup,
                ["saveDataPerCompany"] = perCompany,
                ["validTimeState"] = table.ValidTimeStateFieldType.ToString(),
                ["extends"] = string.IsNullOrEmpty(table.Extends) ? null : table.Extends,
                ["inheritanceChain"] = inheritance,
                ["configurationKey"] = GetStringProperty(table, "ConfigurationKey"),
                ["allowChangeTracking"] = allowCt,
                ["allowRowVersionChangeTracking"] = allowRvCt,
                ["isKernelTable"] = isKernel,
                ["fabricLinkEligible"] = fabricEligible,
                ["fabricLinkNotes"] = fabricNotes,
                ["primaryIndex"] = table.PrimaryIndex,
                ["primaryKey"] = primaryKey,
                ["fieldCount"] = fields.Count,
                ["fields"] = fields,
                ["enums"] = enums,
                ["relations"] = relations,
                ["totalRelations"] = totalRelations,
                ["incomingRelations"] = incoming,
                ["totalIncomingRelations"] = totalIncoming,
            };
        }

        // ── Data Entity description ──

        private Dictionary<string, object> DescribeDataEntity(string entityName, string language, int maxRelations)
        {
            var entity = _core.MetaService.GetDataEntityView(entityName);
            if (entity == null) return null;

            string model = _core.ObjectModelName("AxDataEntityView", entity.Name);
            var extNames = GetExtensionNames(_core.MetadataProvider.DataEntityViewExtensions.GetPrimaryKeys(), entity.Name).ToList();
            var extensions = new List<KeyValuePair<string, AxDataEntityViewExtension>>();
            foreach (string en in extNames)
            {
                var ext = _core.MetadataProvider.DataEntityViewExtensions.Read(en);
                if (ext != null) extensions.Add(new KeyValuePair<string, AxDataEntityViewExtension>(en, ext));
            }

            // Collect data sources (table per data source alias).
            var dsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dataSources = new List<Dictionary<string, object>>();
            if (entity.ViewMetadata?.DataSources != null)
                foreach (var ds in entity.ViewMetadata.DataSources)
                    CollectQueryDataSources(ds, null, dsTables, dataSources);

            // Keys.
            var keyFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var primaryKey = new List<string>();
            if (entity.Keys != null)
            {
                var firstKey = entity.Keys.FirstOrDefault();
                if (firstKey?.Fields != null)
                    foreach (var kf in firstKey.Fields)
                    {
                        if (!string.IsNullOrEmpty(kf.DataField))
                        {
                            keyFields.Add(kf.DataField);
                            primaryKey.Add(kf.DataField);
                        }
                    }
            }

            // Fields (base + extensions).
            var enums = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var fields = new List<Dictionary<string, object>>();
            var tableFieldCache = new Dictionary<string, Dictionary<string, AxTableField>>(StringComparer.OrdinalIgnoreCase);

            void AddEntityField(object ef, string addedBy, string fieldModel)
            {
                string fName = GetStringProperty(ef, "Name");
                if (string.IsNullOrEmpty(fName)) return;
                string dsName = GetStringProperty(ef, "DataSource");
                string dataField = GetStringProperty(ef, "DataField");
                string computedMethod = GetStringProperty(ef, "ComputedFieldMethod");
                bool isVirtual = IsYes(PropStr(ef, "IsVirtual"));
                string fLabel = ResolveLabel(GetStringProperty(ef, "Label"), language);
                string fHelp = ResolveLabel(GetStringProperty(ef, "HelpText"), language);
                string fType = ef.GetType().Name.Replace("AxDataEntityView", "");
                string edt = null;
                string enumType = null;

                if (!string.IsNullOrEmpty(dsName) && !string.IsNullOrEmpty(dataField) && dsTables.TryGetValue(dsName, out string tblName))
                {
                    if (!tableFieldCache.TryGetValue(tblName, out var tblFields))
                        tableFieldCache[tblName] = tblFields = _core.EffectiveTableFields(tblName) ?? new Dictionary<string, AxTableField>();
                    if (tblFields.TryGetValue(dataField, out var srcField))
                    {
                        fType = srcField.GetType().Name.Replace("AxTableField", "");
                        edt = GetStringProperty(srcField, "ExtendedDataType");
                        enumType = ResolveEnumType(srcField, edt);
                        if (enumType != null && !enums.ContainsKey(enumType))
                            enums[enumType] = DescribeEnum(enumType, language);
                        ResolveFieldText(srcField, edt, enumType, language, out string srcLabel, out string srcHelp);
                        if (string.IsNullOrEmpty(fLabel)) fLabel = srcLabel;
                        if (string.IsNullOrEmpty(fHelp)) fHelp = srcHelp;
                    }
                }

                fields.Add(new Dictionary<string, object>
                {
                    ["name"] = fName,
                    ["type"] = fType,
                    ["extendedDataType"] = string.IsNullOrEmpty(edt) ? null : edt,
                    ["enumType"] = enumType,
                    ["dataSource"] = string.IsNullOrEmpty(dsName) ? null : dsName,
                    ["dataField"] = string.IsNullOrEmpty(dataField) ? null : dataField,
                    ["computedFieldMethod"] = string.IsNullOrEmpty(computedMethod) ? null : computedMethod,
                    ["isVirtual"] = isVirtual,
                    ["label"] = fLabel,
                    ["helpText"] = fHelp,
                    ["mandatory"] = IsYes(PropStr(ef, "Mandatory")),
                    ["isKey"] = keyFields.Contains(fName),
                    ["isCustom"] = addedBy != null ? _core.IsCustomModel(fieldModel) : _core.IsCustomModel(model),
                    ["addedBy"] = addedBy,
                    ["model"] = fieldModel,
                });
            }

            foreach (object ef in Items(entity.Fields)) AddEntityField(ef, null, model);
            foreach (var kv in extensions)
            {
                string em = _core.ObjectModelName("AxDataEntityViewExtension", kv.Key);
                foreach (object ef in Items(kv.Value.Fields)) AddEntityField(ef, kv.Key, em);
            }

            var relations = new List<Dictionary<string, object>>();
            if (maxRelations > 0)
                foreach (object r in Items(entity.Relations).Take(maxRelations))
                    relations.Add(ExtractRelation(r, null));

            return new Dictionary<string, object>
            {
                ["objectType"] = "AxDataEntityView",
                ["name"] = entity.Name,
                ["label"] = ResolveLabel(entity.Label, language),
                ["helpText"] = ResolveLabel(GetStringProperty(entity, "DeveloperDocumentation"), language),
                ["model"] = model,
                ["isCustom"] = _core.IsCustomModel(model),
                ["extensions"] = extNames,
                ["publicEntityName"] = entity.PublicEntityName,
                ["publicCollectionName"] = entity.PublicCollectionName,
                ["isPublic"] = IsYes(entity.IsPublic.ToString()),
                ["dataManagementEnabled"] = IsYes(entity.DataManagementEnabled.ToString()),
                ["dataManagementStagingTable"] = entity.DataManagementStagingTable,
                ["entityCategory"] = entity.EntityCategory.ToString(),
                ["saveDataPerCompany"] = !string.IsNullOrEmpty(entity.PrimaryCompanyContext),
                ["primaryCompanyContext"] = entity.PrimaryCompanyContext,
                ["allowRowVersionChangeTracking"] = IsYes(PropStr(entity, "AllowRowVersionChangeTracking")),
                ["primaryKey"] = primaryKey,
                ["dataSources"] = dataSources,
                ["fieldCount"] = fields.Count,
                ["fields"] = fields,
                ["enums"] = enums,
                ["relations"] = relations,
                ["totalRelations"] = Items(entity.Relations).Count(),
            };
        }

        // ── View description ──

        private Dictionary<string, object> DescribeView(string viewName, string language, int maxRelations)
        {
            var view = _core.MetaService.GetView(viewName);
            if (view == null) return null;

            string model = _core.ObjectModelName("AxView", view.Name);
            var dsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dataSources = new List<Dictionary<string, object>>();
            if (view.ViewMetadata?.DataSources != null)
                foreach (var ds in view.ViewMetadata.DataSources)
                    CollectQueryDataSources(ds, null, dsTables, dataSources);

            var enums = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var fields = new List<Dictionary<string, object>>();
            var tableFieldCache = new Dictionary<string, Dictionary<string, AxTableField>>(StringComparer.OrdinalIgnoreCase);
            foreach (object vf in Items(view.Fields))
            {
                string fName = GetStringProperty(vf, "Name");
                if (string.IsNullOrEmpty(fName)) continue;
                string dsName = GetStringProperty(vf, "DataSource");
                string dataField = GetStringProperty(vf, "DataField");
                string computedMethod = GetStringProperty(vf, "ViewMethod");
                string fLabel = ResolveLabel(GetStringProperty(vf, "Label"), language);
                string fHelp = ResolveLabel(GetStringProperty(vf, "HelpText"), language);
                string fType = vf.GetType().Name.Replace("AxViewField", "");
                string edt = null;
                string enumType = null;

                if (!string.IsNullOrEmpty(dsName) && !string.IsNullOrEmpty(dataField) && dsTables.TryGetValue(dsName, out string tblName))
                {
                    if (!tableFieldCache.TryGetValue(tblName, out var tblFields))
                        tableFieldCache[tblName] = tblFields = _core.EffectiveTableFields(tblName) ?? new Dictionary<string, AxTableField>();
                    if (tblFields.TryGetValue(dataField, out var srcField))
                    {
                        fType = srcField.GetType().Name.Replace("AxTableField", "");
                        edt = GetStringProperty(srcField, "ExtendedDataType");
                        enumType = ResolveEnumType(srcField, edt);
                        if (enumType != null && !enums.ContainsKey(enumType))
                            enums[enumType] = DescribeEnum(enumType, language);
                        ResolveFieldText(srcField, edt, enumType, language, out string srcLabel, out string srcHelp);
                        if (string.IsNullOrEmpty(fLabel)) fLabel = srcLabel;
                        if (string.IsNullOrEmpty(fHelp)) fHelp = srcHelp;
                    }
                }

                fields.Add(new Dictionary<string, object>
                {
                    ["name"] = fName,
                    ["type"] = fType,
                    ["extendedDataType"] = string.IsNullOrEmpty(edt) ? null : edt,
                    ["enumType"] = enumType,
                    ["dataSource"] = string.IsNullOrEmpty(dsName) ? null : dsName,
                    ["dataField"] = string.IsNullOrEmpty(dataField) ? null : dataField,
                    ["computedFieldMethod"] = string.IsNullOrEmpty(computedMethod) ? null : computedMethod,
                    ["label"] = fLabel,
                    ["helpText"] = fHelp,
                    ["isCustom"] = _core.IsCustomModel(model),
                    ["model"] = model,
                });
            }

            var relations = new List<Dictionary<string, object>>();
            if (maxRelations > 0)
                foreach (object r in Items(view.Relations).Take(maxRelations))
                    relations.Add(ExtractRelation(r, null));

            return new Dictionary<string, object>
            {
                ["objectType"] = "AxView",
                ["name"] = view.Name,
                ["label"] = ResolveLabel(view.Label, language),
                ["model"] = model,
                ["isCustom"] = _core.IsCustomModel(model),
                ["saveDataPerCompany"] = !IsNo(PropStr(view, "SaveDataPerCompany")),
                ["dataSources"] = dataSources,
                ["fieldCount"] = fields.Count,
                ["fields"] = fields,
                ["enums"] = enums,
                ["relations"] = relations,
                ["totalRelations"] = Items(view.Relations).Count(),
            };
        }

        // ── Helpers ──

        private bool EffectiveRowVersionChangeTracking(AxTable table, List<KeyValuePair<string, AxTableExtension>> extensions)
        {
            if (IsYes(PropStr(table, "AllowRowVersionChangeTracking"))) return true;
            foreach (var kv in extensions)
            {
                foreach (object mod in Items(kv.Value.PropertyModifications))
                {
                    if (string.Equals(GetStringProperty(mod, "Name"), "AllowRowVersionChangeTracking", StringComparison.OrdinalIgnoreCase)
                        && IsYes(PropStr(mod, "Value")))
                        return true;
                }
            }
            return false;
        }

        private bool EvaluateFabricLinkEligibility(AxTable table, List<AxTable> ancestors, bool allowRvCt, bool isKernel, List<string> notes)
        {
            if (isKernel)
            {
                notes.Add("Kernel table: supported by Fabric Link and Synapse Link without enabling change tracking (refreshes every 24 hours).");
                return true;
            }
            bool eligible = true;
            if (!string.Equals(table.TableType.ToString(), "Regular", StringComparison.OrdinalIgnoreCase))
            {
                eligible = false;
                notes.Add("Ineligible: TableType is " + table.TableType + " (must be Regular).");
            }
            if (string.Equals(table.TableGroup.ToString(), "Staging", StringComparison.OrdinalIgnoreCase))
            {
                eligible = false;
                notes.Add("Ineligible: TableGroup is Staging.");
            }
            if (table.Name.StartsWith("DEL_", StringComparison.OrdinalIgnoreCase))
            {
                eligible = false;
                notes.Add("Ineligible: deprecated DEL_ table is excluded by Fabric/Synapse Link.");
            }
            if (!allowRvCt)
            {
                notes.Add("AllowRowVersionChangeTracking is No on this table; enable via a table extension (or check if excluded) before syncing in Fabric/Synapse Link.");
            }
            if (ancestors.Count > 0)
            {
                var missingAncestors = new List<string>();
                foreach (var anc in ancestors)
                {
                    var ancExts = GetExtensionNames(TableExtensionKeys(), anc.Name)
                        .Select(n => new KeyValuePair<string, AxTableExtension>(n, _core.MetadataProvider.TableExtensions.Read(n)))
                        .Where(p => p.Value != null).ToList();
                    if (!EffectiveRowVersionChangeTracking(anc, ancExts))
                        missingAncestors.Add(anc.Name);
                }
                notes.Add("Derived table (extends " + string.Join(" -> ", ancestors.Select(a => a.Name))
                    + "): Fabric/Synapse Link does NOT include base table columns when selecting only the derived table; select all base tables too and join on RecId.");
                if (missingAncestors.Count > 0)
                    notes.Add("Ancestor table(s) without AllowRowVersionChangeTracking=Yes: " + string.Join(", ", missingAncestors) + ".");
            }
            return eligible && allowRvCt;
        }

        private static List<string> ExtractPrimaryKey(AxTable table)
        {
            var key = new List<string>();
            string primaryIndex = table.PrimaryIndex;
            if (string.IsNullOrEmpty(primaryIndex) || primaryIndex.Equals("SurrogateKey", StringComparison.OrdinalIgnoreCase))
                key.Add("RecId");
            else
            {
                object index = Items(table.Indexes).FirstOrDefault(i => string.Equals(GetStringProperty(i, "Name"), primaryIndex, StringComparison.OrdinalIgnoreCase));
                foreach (object f in Items(index?.GetType().GetProperty("Fields")?.GetValue(index)))
                {
                    string df = GetStringProperty(f, "DataField");
                    if (!string.IsNullOrEmpty(df)) key.Add(df);
                }
            }
            return key;
        }

        private string ResolveEnumType(AxTableField field, string edt)
        {
            if (!(field is AxTableFieldEnum)) return null;
            string enumType = GetStringProperty(field, "EnumType");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (string cur = edt; string.IsNullOrEmpty(enumType) && !string.IsNullOrEmpty(cur) && seen.Add(cur);)
            {
                var type = Edt(cur);
                if (type == null) break;
                enumType = GetStringProperty(type, "EnumType");
                cur = type.Extends;
            }
            return string.IsNullOrEmpty(enumType) ? null : enumType;
        }

        private void ResolveFieldText(AxTableField field, string edt, string enumType, string language, out string label, out string helpText)
        {
            label = ResolveLabel(field.Label, language);
            helpText = ResolveLabel(GetStringProperty(field, "HelpText"), language);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (string cur = edt; (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(helpText)) && !string.IsNullOrEmpty(cur) && seen.Add(cur);)
            {
                var type = Edt(cur);
                if (type == null) break;
                if (string.IsNullOrEmpty(label)) label = ResolveLabel(type.Label, language);
                if (string.IsNullOrEmpty(helpText)) helpText = ResolveLabel(type.HelpText, language);
                cur = type.Extends;
            }
            if ((string.IsNullOrEmpty(label) || string.IsNullOrEmpty(helpText)) && !string.IsNullOrEmpty(enumType))
            {
                var enm = EnumOf(enumType);
                if (enm != null)
                {
                    if (string.IsNullOrEmpty(label)) label = ResolveLabel(enm.Label, language);
                    if (string.IsNullOrEmpty(helpText)) helpText = ResolveLabel(enm.Help, language);
                }
            }
        }

        private Dictionary<string, object> DescribeEnum(string enumName, string language)
        {
            var cache = _request.Value;
            string key = enumName + "|" + language;
            if (cache != null && cache.EnumDescriptions.TryGetValue(key, out var described)) return described;
            var result = DescribeEnumUncached(enumName, language);
            if (cache != null) cache.EnumDescriptions[key] = result;
            return result;
        }

        private Dictionary<string, object> DescribeEnumUncached(string enumName, string language)
        {
            var enm = EnumOf(enumName);
            bool extensible = enm != null && IsYes(enm.IsExtensible.ToString());
            var values = new List<Dictionary<string, object>>();
            if (enm != null && enm.EnumValues != null)
            {
                foreach (var v in enm.EnumValues)
                {
                    values.Add(new Dictionary<string, object>
                    {
                        ["value"] = v.Value,
                        ["name"] = v.Name,
                        ["label"] = ResolveLabel(v.Label, language),
                    });
                }
            }
            // Include enum extension values (their numeric values are environment-specific at DB sync).
            foreach (string extName in GetExtensionNames(EnumExtensionKeys(), enumName))
            {
                var ext = _core.MetadataProvider.EnumExtensions.Read(extName);
                if (ext?.EnumValues == null) continue;
                foreach (var v in ext.EnumValues)
                {
                    values.Add(new Dictionary<string, object>
                    {
                        ["value"] = null,
                        ["name"] = v.Name,
                        ["label"] = ResolveLabel(v.Label, language),
                        ["addedBy"] = extName,
                    });
                }
            }
            return new Dictionary<string, object>
            {
                ["label"] = enm != null ? ResolveLabel(enm.Label, language) : null,
                ["isExtensible"] = extensible,
                ["values"] = values,
            };
        }

        private static Dictionary<string, object> ExtractRelation(object r, string addedBy)
        {
            var constraints = new List<Dictionary<string, object>>();
            foreach (object c in Items(r.GetType().GetProperty("Constraints")?.GetValue(r)))
            {
                var d = new Dictionary<string, object>
                {
                    ["kind"] = c.GetType().Name.Replace("AxTableRelationConstraint", "").Replace("AxDataEntityViewRelationConstraint", ""),
                };
                foreach (string p in new[] { "Field", "RelatedField", "Value", "ValueStr" })
                {
                    object v = c.GetType().GetProperty(p)?.GetValue(c);
                    if (v != null && v.ToString() != "")
                        d[p == "ValueStr" ? "value" : char.ToLowerInvariant(p[0]) + p.Substring(1)] = v.ToString();
                }
                constraints.Add(d);
            }
            return new Dictionary<string, object>
            {
                ["name"] = GetStringProperty(r, "Name"),
                ["relatedTable"] = GetStringProperty(r, "RelatedTable") ?? GetStringProperty(r, "RelatedDataEntity"),
                ["cardinality"] = r.GetType().GetProperty("Cardinality")?.GetValue(r)?.ToString(),
                ["relatedCardinality"] = r.GetType().GetProperty("RelatedTableCardinality")?.GetValue(r)?.ToString(),
                ["relationshipType"] = r.GetType().GetProperty("RelationshipType")?.GetValue(r)?.ToString(),
                ["addedBy"] = addedBy,
                ["constraints"] = constraints,
            };
        }

        private static void CollectQueryDataSources(AxQuerySimpleDataSource ds, string parent, Dictionary<string, string> dsTables, List<Dictionary<string, object>> list)
        {
            if (ds == null) return;
            if (!string.IsNullOrEmpty(ds.Name) && !string.IsNullOrEmpty(ds.Table))
                dsTables[ds.Name] = ds.Table;
            var joinRelations = new List<Dictionary<string, object>>();
            foreach (object r in Items(ds.GetType().GetProperty("Relations")?.GetValue(ds)))
                joinRelations.Add(new Dictionary<string, object>
                {
                    ["joinDataSource"] = GetStringProperty(r, "JoinDataSource"),
                    ["field"] = GetStringProperty(r, "Field"),
                    ["relatedField"] = GetStringProperty(r, "RelatedField"),
                    ["relationName"] = GetStringProperty(r, "JoinRelationName"),
                });
            list.Add(new Dictionary<string, object>
            {
                ["name"] = ds.Name,
                ["table"] = ds.Table,
                ["parent"] = parent,
                ["joinMode"] = PropStr(ds, "JoinMode"),
                ["useRelations"] = IsYes(PropStr(ds, "UseRelations")),
                ["joinRelations"] = joinRelations,
            });
            if (ds.DataSources != null)
                foreach (var child in ds.DataSources)
                    CollectQueryDataSources(child, ds.Name, dsTables, list);
        }

        private string ResolveLabel(string value, string language)
        {
            if (string.IsNullOrEmpty(value) || value[0] != '@') return value;
            var cache = _request.Value;
            string key = value + "|" + language;
            if (cache != null && cache.Labels.TryGetValue(key, out string resolved)) return resolved;
            resolved = ResolveLabelUncached(value, language);
            if (cache != null) cache.Labels[key] = resolved;
            return resolved;
        }

        private string ResolveLabelUncached(string value, string language)
        {
            if (string.Equals(language, "en-US", StringComparison.OrdinalIgnoreCase))
                return _core.ResolveLabel(value);

            var m = LabelRef.Match(value);
            if (!m.Success) return value;
            string file = m.Groups["file"].Value;
            string cacheKey = file + "|" + language;
            string path = _labels.FindLabelFile(file, language);
            if (path == null) return _core.ResolveLabel(value);

            DateTime stamp = File.GetLastWriteTimeUtc(path);
            if (!_labelCache.TryGetValue(cacheKey, out var cached) || cached.Key != stamp)
            {
                var read = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in _labels.Read(path, null, null, int.MaxValue))
                    read[entry.Id] = entry.Text;
                _labelCache[cacheKey] = cached = new KeyValuePair<DateTime, Dictionary<string, string>>(stamp, read);
            }
            string id = value.Contains(":") ? m.Groups["id"].Value : value;
            if (cached.Value.TryGetValue(id, out string text)) return text;
            return _core.ResolveLabel(value);
        }

        private static string PropStr(object obj, string name) =>
            obj?.GetType().GetProperty(name)?.GetValue(obj)?.ToString();

        private static bool IsYes(string v) => string.Equals(v, "Yes", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "True", StringComparison.OrdinalIgnoreCase);
        private static bool IsNo(string v) => string.Equals(v, "No", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "False", StringComparison.OrdinalIgnoreCase);
        private static IEnumerable<object> Items(object collection) =>
            collection is IEnumerable e ? e.Cast<object>().Where(o => o != null) : Enumerable.Empty<object>();

        // ── Data Dictionary rendering ──

        private static string RenderDictionaryMarkdown(List<Dictionary<string, object>> items, string language, bool includeEnums, bool includeRelations, bool truncated, int totalRequested)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# F&O Reporting Data Dictionary (" + language + ")");
            sb.AppendLine();
            if (truncated)
                sb.AppendLine("> Showing first " + items.Count + " of " + totalRequested + " requested objects (cap: " + MaxDictionaryObjects + ").");

            sb.AppendLine("## Object Summary");
            sb.AppendLine("| Type | Technical Name | Business Name | Model | Per Company | ValidTimeState | Fabric Link Eligible | Columns |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var obj in items)
            {
                string type = StrVal(obj, "objectType");
                string name = StrVal(obj, "name");
                string label = MdCell(StrVal(obj, "label"));
                string model = StrVal(obj, "model") + (BoolVal(obj, "isCustom") ? " (custom)" : "");
                string perCo = BoolVal(obj, "saveDataPerCompany") ? "Yes" : "No";
                string vts = StrVal(obj, "validTimeState");
                string fabric = type == "AxTable" ? (BoolVal(obj, "fabricLinkEligible") ? "Yes" : "Check") : "Via base tables";
                int colCount = obj.TryGetValue("fieldCount", out object fc) && fc is int c ? c : 0;
                sb.AppendLine($"| {type} | `{name}` | {label} | {MdCell(model)} | {perCo} | {MdCell(vts)} | {fabric} | {colCount} |");
            }

            foreach (var obj in items)
            {
                sb.AppendLine();
                string name = StrVal(obj, "name");
                string label = StrVal(obj, "label");
                sb.AppendLine("## " + name + (string.IsNullOrEmpty(label) ? "" : " — " + label));
                var pk = obj.TryGetValue("primaryKey", out object pko) && pko is IEnumerable<string> pks ? string.Join(", ", pks) : "";
                if (!string.IsNullOrEmpty(pk)) sb.AppendLine("- **Primary Key:** `" + pk + "`");
                string extendsTbl = StrVal(obj, "extends");
                if (!string.IsNullOrEmpty(extendsTbl)) sb.AppendLine("- **Extends:** `" + extendsTbl + "` (select base table(s) in Fabric Link too)");
                if (obj.TryGetValue("fabricLinkNotes", out object fno) && fno is List<string> notes && notes.Count > 0)
                    foreach (string n in notes) sb.AppendLine("- **Fabric Link note:** " + n);

                sb.AppendLine();
                sb.AppendLine("| Column | Business Name | Type | EDT / Enum | Key | Mandatory | Origin | Description |");
                sb.AppendLine("|---|---|---|---|---|---|---|---|");
                if (obj.TryGetValue("fields", out object fo) && fo is List<Dictionary<string, object>> fields)
                {
                    foreach (var f in fields)
                    {
                        string edtOrEnum = !string.IsNullOrEmpty(StrVal(f, "enumType")) ? "Enum: " + StrVal(f, "enumType") : StrVal(f, "extendedDataType");
                        string origin = !string.IsNullOrEmpty(StrVal(f, "addedBy"))
                            ? "Ext: " + StrVal(f, "addedBy")
                            : (BoolVal(f, "isCustom") ? "Custom" : "Standard");
                        sb.AppendLine($"| `{StrVal(f, "name")}` | {MdCell(StrVal(f, "label"))} | {StrVal(f, "type")} | {MdCell(edtOrEnum)} | {(BoolVal(f, "isKey") ? "PK" : "")} | {(BoolVal(f, "mandatory") ? "Yes" : "")} | {MdCell(origin)} | {MdCell(StrVal(f, "helpText"))} |");
                    }
                }

                if (includeEnums && obj.TryGetValue("enums", out object eo) && eo is Dictionary<string, Dictionary<string, object>> enums && enums.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("### Enumerations (Fabric Link: join `GlobalOptionsetMetadata`)");
                    foreach (var kv in enums.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        bool ext = BoolVal(kv.Value, "isExtensible");
                        sb.AppendLine("- **`" + kv.Key + "`**" + (ext ? " *(extensible — integer values are environment-specific; use `GlobalOptionsetMetadata`)*" : ""));
                        if (kv.Value.TryGetValue("values", out object vo) && vo is List<Dictionary<string, object>> vals)
                        {
                            var parts = vals.Select(v => (v["value"] != null ? v["value"].ToString() : "ext") + "=" + StrVal(v, "name")
                                + (!string.IsNullOrEmpty(StrVal(v, "label")) ? " (\"" + StrVal(v, "label") + "\")" : ""));
                            sb.AppendLine("  " + string.Join(", ", parts));
                        }
                    }
                }

                if (includeRelations && obj.TryGetValue("relations", out object ro) && ro is List<Dictionary<string, object>> rels && rels.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("### Relationships");
                    sb.AppendLine("| Relation | Related Table | Cardinality | Join Condition |");
                    sb.AppendLine("|---|---|---|---|");
                    foreach (var r in rels)
                    {
                        string join = "";
                        if (r.TryGetValue("constraints", out object co) && co is List<Dictionary<string, object>> cs)
                            join = string.Join(" AND ", cs.Select(c =>
                                !string.IsNullOrEmpty(StrVal(c, "relatedField"))
                                    ? StrVal(c, "field") + " = " + StrVal(c, "relatedField")
                                    : StrVal(c, "field") + " = " + StrVal(c, "value")));
                        sb.AppendLine($"| `{StrVal(r, "name")}` | `{StrVal(r, "relatedTable")}` | {MdCell(StrVal(r, "cardinality"))} | `{MdCell(join)}` |");
                    }
                }
            }
            return sb.ToString();
        }

        private static string RenderDictionaryCsv(List<Dictionary<string, object>> items)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ObjectType,ObjectName,ObjectLabel,Model,SaveDataPerCompany,ValidTimeState,FabricLinkEligible,ColumnName,BusinessName,DataType,EDT,EnumType,IsKey,Mandatory,IsCustom,AddedBy,Description");
            foreach (var obj in items)
            {
                string type = StrVal(obj, "objectType");
                string oName = StrVal(obj, "name");
                string oLabel = StrVal(obj, "label");
                string oModel = StrVal(obj, "model");
                string perCo = BoolVal(obj, "saveDataPerCompany") ? "Yes" : "No";
                string vts = StrVal(obj, "validTimeState");
                string fabric = type == "AxTable" ? (BoolVal(obj, "fabricLinkEligible") ? "Yes" : "Check") : "ViaBaseTables";
                if (!(obj.TryGetValue("fields", out object fo) && fo is List<Dictionary<string, object>> fields)) continue;
                foreach (var f in fields)
                {
                    sb.AppendLine(string.Join(",", new[]
                    {
                        type, oName, oLabel, oModel, perCo, vts, fabric,
                        StrVal(f, "name"), StrVal(f, "label"), StrVal(f, "type"), StrVal(f, "extendedDataType"),
                        StrVal(f, "enumType"), BoolVal(f, "isKey") ? "Yes" : "No", BoolVal(f, "mandatory") ? "Yes" : "No",
                        BoolVal(f, "isCustom") ? "Yes" : "No", StrVal(f, "addedBy"), StrVal(f, "helpText"),
                    }.Select(CsvCell)));
                }
            }
            return sb.ToString();
        }

        private static string StrVal(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out object v) && v != null ? v.ToString() : "";

        private static bool BoolVal(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out object v) && v is bool b && b;

        private static string MdCell(string s) =>
            string.IsNullOrEmpty(s) ? "" : s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

        private static string CsvCell(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
