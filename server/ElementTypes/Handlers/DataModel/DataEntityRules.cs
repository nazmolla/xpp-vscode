using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// Rules for data entities that rest on how Microsoft builds the standard ones (survey of PackagesLocalDirectory
    /// 10.0.2790.108): unique public names, the staging table Visual Studio's data entity wizard generates, and the
    /// rarely intended second mapping of one data-source field.
    /// </summary>
    internal static class DataEntityRules
    {
        // ── Public (OData) names ──

        private static readonly object PublicNamesLock = new object();
        private static Dictionary<string, string> _entityNames;      // PublicEntityName -> entity
        private static Dictionary<string, string> _collectionNames;  // PublicCollectionName -> entity

        /// <summary>
        /// The entity (other than <paramref name="self"/>) that already uses the public entity or collection name, or null.
        /// Standard entities all have their own names (4,766 public entities, no name used twice).
        /// </summary>
        public static string FindPublicNameOwner(IMetadataProvider provider, string self, string name, bool collection)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return null;
            EnsurePublicNameIndex(provider);
            Dictionary<string, string> index = collection ? _collectionNames : _entityNames;
            string owner;
            lock (PublicNamesLock)
                index.TryGetValue(name.Trim(), out owner);
            if (owner == null || string.Equals(owner, self, StringComparison.OrdinalIgnoreCase)) return null;

            // The index is built once; confirm against the entity as it is now.
            var current = provider.DataEntityViews.Read(owner);
            string currentName = current == null ? null : collection ? current.PublicCollectionName : current.PublicEntityName;
            if (string.Equals(currentName, name.Trim(), StringComparison.OrdinalIgnoreCase)) return owner;
            lock (PublicNamesLock)
                index.Remove(name.Trim());
            return null;
        }

        /// <summary>Keeps the public name index current after an entity is saved.</summary>
        public static void RecordPublicNames(AxDataEntityView entity)
        {
            if (entity == null) return;
            lock (PublicNamesLock)
            {
                if (_entityNames == null) return;
                Record(_entityNames, entity.Name, entity.PublicEntityName);
                Record(_collectionNames, entity.Name, entity.PublicCollectionName);
            }
        }

        private static void Record(Dictionary<string, string> index, string entity, string name)
        {
            foreach (var stale in index.Where(kv => string.Equals(kv.Value, entity, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                index.Remove(stale);
            if (!string.IsNullOrWhiteSpace(name)) index[name.Trim()] = entity;
        }

        private static void EnsurePublicNameIndex(IMetadataProvider provider)
        {
            lock (PublicNamesLock)
            {
                if (_entityNames != null) return;
                var entities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var collections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!ScanEntityFiles(provider, entities, collections))
                {
                    foreach (string key in provider.DataEntityViews.GetPrimaryKeys())
                    {
                        AxDataEntityView e;
                        try { e = provider.DataEntityViews.Read(key); } catch { continue; }
                        if (e == null) continue;
                        if (!string.IsNullOrWhiteSpace(e.PublicEntityName)) entities[e.PublicEntityName.Trim()] = e.Name;
                        if (!string.IsNullOrWhiteSpace(e.PublicCollectionName)) collections[e.PublicCollectionName.Trim()] = e.Name;
                    }
                }
                _entityNames = entities;
                _collectionNames = collections;
            }
        }

        // Reading ~6,000 entities through the provider takes about a minute; their files' root properties take seconds.
        // Only candidates come from the files: a hit is confirmed through the metadata API (FindPublicNameOwner).
        private static bool ScanEntityFiles(IMetadataProvider provider, Dictionary<string, string> entities, Dictionary<string, string> collections)
        {
            if (!(provider.ModelManifest is Microsoft.Dynamics.AX.Metadata.Storage.DiskProviders.IDiskModelManifestProvider disk)) return false;
            try
            {
                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var model in provider.ModelManifest.ListModelInfos())
                {
                    string folder = disk.GetFolderForModel(model);
                    if (!string.IsNullOrEmpty(folder)) folders.Add(System.IO.Path.Combine(folder, "AxDataEntityView"));
                }
                foreach (string dir in folders.Where(System.IO.Directory.Exists))
                {
                    foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*.xml"))
                    {
                        string entity = System.IO.Path.GetFileNameWithoutExtension(file), publicName = null, collection = null;
                        foreach (string line in System.IO.File.ReadLines(file))
                        {
                            if (line.StartsWith("\t<DeleteActions", StringComparison.Ordinal) || line.StartsWith("\t<FieldGroups", StringComparison.Ordinal)
                                || line.StartsWith("\t<Fields", StringComparison.Ordinal)) break;
                            publicName = publicName ?? ElementText(line, "PublicEntityName");
                            collection = collection ?? ElementText(line, "PublicCollectionName");
                            if (publicName != null && collection != null) break;
                        }
                        if (!string.IsNullOrWhiteSpace(publicName)) entities[publicName.Trim()] = entity;
                        if (!string.IsNullOrWhiteSpace(collection)) collections[collection.Trim()] = entity;
                    }
                }
                return true;
            }
            catch (Exception)
            {
                entities.Clear();
                collections.Clear();
                return false;
            }
        }

        private static string ElementText(string line, string element)
        {
            string open = "<" + element + ">";
            int a = line.IndexOf(open, StringComparison.Ordinal);
            if (a < 0) return null;
            int b = line.IndexOf("</" + element + ">", a, StringComparison.Ordinal);
            return b < 0 ? null : System.Net.WebUtility.HtmlDecode(line.Substring(a + open.Length, b - a - open.Length));
        }

        // ── A data-source field mapped twice ──

        /// <summary>
        /// Warnings for the <paramref name="newFields"/> that map a data-source field another entity field already maps.
        /// Standard entities rarely do it (105 of 5,887 entities, 3 of 1,099 entity-extension fields), so it is reported, not refused.
        /// </summary>
        public static List<string> DuplicateMappingWarnings(
            IEnumerable<AxDataEntityViewMappedField> newFields,
            IEnumerable<KeyValuePair<AxDataEntityViewMappedField, string>> otherFields)
        {
            var warnings = new List<string>();
            var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in otherFields ?? Enumerable.Empty<KeyValuePair<AxDataEntityViewMappedField, string>>())
            {
                string key = MappingKey(kv.Key);
                if (key != null && !taken.ContainsKey(key)) taken[key] = kv.Key.Name + (kv.Value != null ? " (" + kv.Value + ")" : "");
            }
            foreach (var f in newFields ?? Enumerable.Empty<AxDataEntityViewMappedField>())
            {
                string key = MappingKey(f);
                if (key == null) continue;
                if (taken.TryGetValue(key, out string other))
                    warnings.Add("Entity field '" + f.Name + "' maps " + f.DataSource + "." + f.DataField + ", which field '" + other
                        + "' already maps. Standard entities rarely map one data-source field twice (105 of 5,887); an import or OData write that "
                        + "sets both fields to different values is ambiguous. Use the existing field, or keep this one only if it is meant (e.g. read-only with AllowEdit No).");
                else
                    taken[key] = f.Name;
            }
            return warnings;
        }

        private static string MappingKey(AxDataEntityViewMappedField f) =>
            f == null || string.IsNullOrWhiteSpace(f.DataSource) || string.IsNullOrWhiteSpace(f.DataField)
                ? null
                : f.DataSource.Trim() + "." + f.DataField.Trim();

        // ── Staging table (Visual Studio's data entity wizard) ──

        /// <summary>Standard name: the entity name without "Entity", plus "Staging" (4,513 of 4,653 standard staging tables).</summary>
        public static string DefaultStagingName(string entityName)
        {
            string stem = entityName ?? "";
            if (stem.EndsWith("Entity", StringComparison.Ordinal) && stem.Length > "Entity".Length)
                stem = stem.Substring(0, stem.Length - "Entity".Length);
            return stem + "Staging";
        }

        /// <summary>
        /// The staging table of a data management entity, as Visual Studio's data entity wizard creates it: the data
        /// management fields (DefinitionGroup and ExecutionId mandatory and not editable, IsSelected, TransferStatus) in field
        /// group ExtensionList, one field per entity field (source type and EDT, entity key fields mandatory), the unique
        /// StagingIdx (DefinitionGroup, ExecutionId, entity key) as primary index and replacement key, relation DataEntity to
        /// the entity, TableGroup Staging and SaveDataPerCompany No.
        /// </summary>
        public static AxTable BuildStagingTable(
            AxDataEntityView entity,
            string stagingName,
            IMetadataProvider provider,
            List<string> notStaged,
            out string error)
        {
            error = null;
            var keyFields = new List<string>();
            var primaryKey = entity.Keys?.FirstOrDefault(k => string.Equals(k.Name, entity.PrimaryKey, StringComparison.OrdinalIgnoreCase));
            if (primaryKey != null)
                keyFields.AddRange(primaryKey.Fields.Select(f => f.DataField ?? f.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
            if (keyFields.Count == 0)
            {
                error = "DataManagementEnabled=Yes: the staging table '" + stagingName + "' is generated from the entity key, but the entity has no "
                    + "PrimaryKey with fields. Add keys (e.g. [{\"name\":\"EntityKey\",\"fields\":[\"<natural key field>\"]}]) and set PrimaryKey, "
                    + "or create the staging table first.";
                return null;
            }

            var table = new AxTable
            {
                Name = stagingName,
                Declaration = "public class " + stagingName + " extends common\n{\n}",
                TableGroup = TableGroup.Staging,
                SaveDataPerCompany = NoYes.No,
                PrimaryIndex = "StagingIdx",
                ReplacementKey = "StagingIdx",
                DeveloperDocumentation = "@DMF:StagingDeveloperDocumentation",
            };
            if (!string.IsNullOrWhiteSpace(entity.Label)) table.Label = entity.Label;
            if (!string.IsNullOrWhiteSpace(entity.ConfigurationKey)) table.ConfigurationKey = entity.ConfigurationKey;
            if (!string.IsNullOrWhiteSpace(entity.FormRef)) table.FormRef = entity.FormRef;
            Templates.VsTemplateDefaults.PopulateStandardFieldGroups(table.FieldGroups);

            table.Fields.Add(SystemGenerated(new AxTableFieldString { Name = "DefinitionGroup", ExtendedDataType = "DMFDefinitionGroupName", AllowEdit = NoYes.No, Mandatory = NoYes.Yes }));
            table.Fields.Add(SystemGenerated(new AxTableFieldString { Name = "ExecutionId", ExtendedDataType = "DMFExecutionId", AllowEdit = NoYes.No, Mandatory = NoYes.Yes }));
            table.Fields.Add(SystemGenerated(new AxTableFieldEnum { Name = "IsSelected", ExtendedDataType = "DMFIsSelected", EnumType = "NoYes" }));
            table.Fields.Add(SystemGenerated(new AxTableFieldEnum { Name = "TransferStatus", EnumType = "DMFTransferStatus" }));

            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(entity.ViewMetadata?.DataSources);
            foreach (var ef in entity.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
            {
                if (ef == null || string.IsNullOrWhiteSpace(ef.Name) || HasField(table, ef.Name)) continue;
                AxTableField staged = StagingField(ef, dsTables, provider);
                if (staged == null)
                {
                    notStaged?.Add(ef.Name);
                    continue;
                }
                staged.Name = ef.Name;
                if (!string.IsNullOrWhiteSpace(ef.Label)) staged.Label = ef.Label;
                if (keyFields.Contains(ef.Name, StringComparer.OrdinalIgnoreCase)) staged.Mandatory = NoYes.Yes;
                table.Fields.Add(SystemGenerated(staged));
            }

            var missingKeys = keyFields.Where(k => !HasField(table, k)).ToList();
            if (missingKeys.Count > 0)
            {
                error = "DataManagementEnabled=Yes: the entity key field(s) " + string.Join(", ", missingKeys) + " can't be staged (no table field with a "
                    + "staging type behind them), so the staging table '" + stagingName + "' can't get its StagingIdx. Use other key fields or create the staging table first.";
                return null;
            }

            var group = new AxTableFieldGroup { Name = "ExtensionList", Label = "@DMF:StagingExtensionGroup", IsSystemGenerated = NoYes.Yes };
            foreach (string f in new[] { "DefinitionGroup", "IsSelected", "TransferStatus", "ExecutionId" })
                group.Fields.Add(new AxTableFieldGroupField { Name = f, DataField = f });
            table.FieldGroups.Add(group);

            var index = new AxTableIndex { Name = "StagingIdx", AlternateKey = NoYes.Yes, IsSystemGenerated = NoYes.Yes };
            foreach (string f in new[] { "DefinitionGroup", "ExecutionId" }.Concat(keyFields))
                index.Fields.Add(new AxTableIndexField { Name = f, DataField = f });
            table.Indexes.Add(index);

            var relation = new AxTableRelationForeignKey
            {
                Name = "DataEntity",
                RelatedTable = entity.Name,
                Cardinality = Cardinality.ExactlyOne,
                RelatedTableCardinality = RelatedTableCardinality.ZeroOne,
                RelationshipType = RelationshipType.Link,
                EntityRelationshipRole = "@DMF:StagingToDataEntityRelationshipRole",
                Validate = NoYes.No,
                IsSystemGenerated = NoYes.Yes,
            };
            foreach (string k in keyFields)
                relation.Constraints.Add(new AxTableRelationConstraintField { Name = k, Field = k, RelatedField = k });
            table.Relations.Add(relation);

            table.TitleField1 = keyFields[0];
            var second = (entity.Fields ?? Enumerable.Empty<AxDataEntityViewField>())
                .Select(f => f?.Name).FirstOrDefault(n => n != null && !keyFields.Contains(n, StringComparer.OrdinalIgnoreCase) && HasField(table, n));
            if (second != null) table.TitleField2 = second;
            return table;
        }

        private static bool HasField(AxTable table, string name) =>
            table.Fields.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

        private static AxTableField SystemGenerated(AxTableField f)
        {
            f.IsSystemGenerated = NoYes.Yes;
            return f;
        }

        // Same rule as the wizard (src/scaffolding/dataEntity.ts): Int64 (RecId references) and containers are not staged.
        private static AxTableField StagingField(AxDataEntityViewField ef, Dictionary<string, string> dsTables, IMetadataProvider provider)
        {
            if (ef is AxDataEntityViewMappedField mapped)
            {
                if (string.IsNullOrWhiteSpace(mapped.DataSource) || !dsTables.TryGetValue(mapped.DataSource, out string source)) return null;
                var source_ = DataModelReferenceLookup.ResolveSourceField(provider, source, mapped.DataField).UnderlyingTableField;
                if (source_ == null || source_ is AxTableFieldInt64 || source_ is AxTableFieldContainer) return null;
                AxTableField copy;
                try { copy = (AxTableField)Activator.CreateInstance(source_.GetType()); } catch { return null; }
                if (!string.IsNullOrWhiteSpace(source_.ExtendedDataType)) copy.ExtendedDataType = source_.ExtendedDataType;
                if (source_ is AxTableFieldEnum se && copy is AxTableFieldEnum ce && string.IsNullOrWhiteSpace(source_.ExtendedDataType)) ce.EnumType = se.EnumType;
                if (source_ is AxTableFieldString ss && copy is AxTableFieldString cs && ss.StringSize > 0) cs.StringSize = ss.StringSize;
                return copy;
            }
            if (ef is AxDataEntityViewUnmappedField unmapped)
            {
                string kind = unmapped.GetType().Name.Substring("AxDataEntityViewUnmappedField".Length);
                if (kind == "Int64" || kind == "Container") return null;
                AxTableField f = DataModelReferenceLookup.InstantiateTableField(DataModelReferenceLookup.NormalizeFieldBaseKind(kind) ?? "String", ef.Name);
                if (f == null) return null;
                if (!string.IsNullOrWhiteSpace(unmapped.ExtendedDataType)) f.ExtendedDataType = unmapped.ExtendedDataType;
                if (unmapped is AxDataEntityViewUnmappedFieldEnum ue && f is AxTableFieldEnum fe && string.IsNullOrWhiteSpace(unmapped.ExtendedDataType)) fe.EnumType = ue.EnumType;
                return f;
            }
            return null;
        }

        // ── Read output that round-trips (same keys and shapes as xpp_create_object / xpp_update_object) ──

        /// <summary>Adds a read-output section (JSON array) unless it is empty.</summary>
        public static void AddReadArray(XppVsCode.Server.MetaModel.ReadObjectResult result, string key, System.Collections.ICollection items)
        {
            if (result == null || items == null || items.Count == 0) return;
            if (result.RawArrays == null) result.RawArrays = new List<KeyValuePair<string, string>>();
            result.RawArrays.RemoveAll(kv => kv.Key == key);
            result.RawArrays.Add(new KeyValuePair<string, string>(key, ToJson(items)));
        }

        /// <summary>Compact JSON of strings, booleans, numbers, dictionaries and lists (no HTML escaping, unlike JavaScriptSerializer).</summary>
        public static string ToJson(object value)
        {
            var sb = new StringBuilder();
            WriteJson(sb, value);
            return sb.ToString();
        }

        private static void WriteJson(StringBuilder sb, object value)
        {
            switch (value)
            {
                case null: sb.Append("null"); return;
                case string s: WriteString(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case int _:
                case long _:
                case decimal _:
                case double _:
                    sb.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); return;
                case System.Collections.IDictionary dict:
                    sb.Append('{');
                    bool first = true;
                    foreach (System.Collections.DictionaryEntry kv in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, kv.Key.ToString());
                        sb.Append(':');
                        WriteJson(sb, kv.Value);
                    }
                    sb.Append('}');
                    return;
                case System.Collections.IEnumerable list:
                    sb.Append('[');
                    bool firstItem = true;
                    foreach (object item in list)
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        WriteJson(sb, item);
                    }
                    sb.Append(']');
                    return;
                default: WriteString(sb, value.ToString()); return;
            }
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>
        /// Query data sources in the shape <c>dataSources</c> takes: nested <c>dataSources</c>, and <c>relations</c> as the
        /// explicit links when the data source has them (else true/false for UseRelations).
        /// </summary>
        public static List<Dictionary<string, object>> QueryDataSourcesForRead(AxQuerySimple query)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var ds in query?.DataSources ?? Enumerable.Empty<AxQuerySimpleRootDataSource>())
                if (ds != null) list.Add(DataSourceForRead(ds, null));
            return list;
        }

        public static Dictionary<string, object> DataSourceForRead(AxQuerySimpleDataSource ds, string parent)
        {
            var d = new Dictionary<string, object> { ["name"] = ds.Name ?? "" };
            if (!string.IsNullOrEmpty(ds.Table)) d["table"] = ds.Table;
            if (!string.IsNullOrEmpty(parent)) d["parentDataSource"] = parent;
            var embedded = ds as AxQuerySimpleEmbeddedDataSource;
            if (embedded != null) d["joinMode"] = embedded.JoinMode.ToString();
            d["dynamicFields"] = ds.DynamicFields == QueryFieldListDynamic.Yes;
            if (ds.Fields != null && ds.Fields.Count > 0)
                d["fields"] = ds.Fields.Where(f => f != null && !string.IsNullOrEmpty(f.Field ?? f.Name)).Select(f => (object)(f.Field ?? f.Name)).ToList();
            if (embedded != null)
            {
                if (embedded.Relations != null && embedded.Relations.Count > 0)
                {
                    d["relations"] = embedded.Relations.Where(r => r != null).Select(r =>
                    {
                        var rd = new Dictionary<string, object> { ["name"] = r.Name };
                        if (!string.IsNullOrEmpty(r.JoinDataSource)) rd["joinDataSource"] = r.JoinDataSource;
                        if (!string.IsNullOrEmpty(r.JoinRelationName)) rd["joinRelationName"] = r.JoinRelationName;
                        if (!string.IsNullOrEmpty(r.Field)) rd["field"] = r.Field;
                        if (!string.IsNullOrEmpty(r.RelatedField)) rd["relatedField"] = r.RelatedField;
                        return rd;
                    }).ToList();
                    if (embedded.UseRelations == NoYes.Yes) d["useRelations"] = true;
                }
                else
                {
                    d["relations"] = embedded.UseRelations == NoYes.Yes;
                }
            }
            d["firstOnly"] = ds.FirstOnly == NoYes.Yes;
            if (ds.Ranges != null && ds.Ranges.Count > 0)
            {
                d["ranges"] = ds.Ranges.Where(r => r != null).Select(r =>
                {
                    var rd = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(r.Name)) rd["name"] = r.Name;
                    if (!string.IsNullOrEmpty(r.Field)) rd["field"] = r.Field;
                    if (!string.IsNullOrEmpty(r.Value)) rd["value"] = r.Value;
                    return rd;
                }).ToList();
            }
            if (ds.DataSources != null && ds.DataSources.Count > 0)
                d["dataSources"] = ds.DataSources.Where(c => c != null).Select(c => DataSourceForRead(c, ds.Name)).ToList();
            return d;
        }

        public static List<Dictionary<string, object>> EntityFieldsForRead(IEnumerable<AxDataEntityViewField> fields)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var f in fields ?? Enumerable.Empty<AxDataEntityViewField>())
            {
                if (f == null) continue;
                var d = new Dictionary<string, object> { ["name"] = f.Name };
                var props = NonDefaultScalars(f, "Name", "DataSource", "DataField", "Label", "HelpText", "Mandatory", "ExtendedDataType",
                    "EnumType", "IsComputedField", "ComputedFieldMethod");
                if (f is AxDataEntityViewMappedField m)
                {
                    d["dataSource"] = m.DataSource ?? "";
                    d["dataField"] = m.DataField ?? "";
                }
                else if (f is AxDataEntityViewUnmappedField u)
                {
                    d["fieldType"] = "Unmapped" + u.GetType().Name.Substring("AxDataEntityViewUnmappedField".Length);
                    if (!string.IsNullOrEmpty(u.ExtendedDataType)) d["extendedDataType"] = u.ExtendedDataType;
                    if (u is AxDataEntityViewUnmappedFieldEnum ue && !string.IsNullOrEmpty(ue.EnumType)) d["enumType"] = ue.EnumType;
                    if (u.IsComputedField == NoYes.Yes) d["isComputedField"] = true;
                    if (!string.IsNullOrEmpty(u.ComputedFieldMethod)) d["computedFieldMethod"] = u.ComputedFieldMethod;
                }
                if (!string.IsNullOrEmpty(f.Label)) d["label"] = f.Label;
                if (!string.IsNullOrEmpty(f.HelpText)) d["helpText"] = f.HelpText;
                if (f.Mandatory == AutoNoYes.Yes) d["mandatory"] = true;
                else if (f.Mandatory == AutoNoYes.No) d["mandatory"] = false;
                if (props.Count > 0) d["properties"] = props;
                list.Add(d);
            }
            return list;
        }

        public static List<Dictionary<string, object>> EntityKeysForRead(IEnumerable<AxDataEntityViewKey> keys) =>
            (keys ?? Enumerable.Empty<AxDataEntityViewKey>()).Where(k => k != null).Select(k => new Dictionary<string, object>
            {
                ["name"] = k.Name,
                ["fields"] = k.Fields.Select(f => f.DataField ?? f.Name).ToList(),
            }).ToList();

        public static List<Dictionary<string, object>> EntityRelationsForRead(IEnumerable<AxDataEntityViewRelation> relations)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var r in relations ?? Enumerable.Empty<AxDataEntityViewRelation>())
            {
                if (r == null) continue;
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["relatedDataEntity"] = r.RelatedDataEntity ?? "" };
                var props = NonDefaultScalars(r, "Name", "RelatedDataEntity");
                if (props.Count > 0) d["properties"] = props;
                var constraints = new List<Dictionary<string, object>>();
                foreach (var c in r.Constraints ?? Enumerable.Empty<AxDataEntityViewRelationConstraint>())
                {
                    if (c is AxDataEntityViewRelationConstraintField cf)
                        constraints.Add(new Dictionary<string, object> { ["field"] = cf.Field, ["relatedField"] = cf.RelatedField });
                    else if (c is AxDataEntityViewRelationConstraintFixed fx)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "Fixed", ["field"] = fx.Field, ["value"] = fx.Value });
                    else if (c is AxDataEntityViewRelationConstraintRelatedFixed rf)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "RelatedFixed", ["relatedField"] = rf.RelatedField, ["value"] = rf.Value });
                }
                d["constraints"] = constraints;
                list.Add(d);
            }
            return list;
        }

        public static List<Dictionary<string, object>> EntityRangesForRead(IEnumerable<AxDataEntityViewRange> ranges) =>
            (ranges ?? Enumerable.Empty<AxDataEntityViewRange>()).Where(r => r != null).Select(r =>
            {
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["field"] = r.Field };
                if (r.Value != null) d["value"] = r.Value;
                return d;
            }).ToList();

        /// <summary>Public scalar properties that differ from a new instance, except the ones the caller writes itself.</summary>
        public static Dictionary<string, string> NonDefaultScalars(object element, params string[] exclude)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (element == null) return dict;
            object blank = null;
            try { blank = Activator.CreateInstance(element.GetType()); } catch { }
            foreach (var prop in element.GetType().GetProperties())
            {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0 || exclude.Contains(prop.Name)) continue;
                Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (pt != typeof(string) && !pt.IsPrimitive && !pt.IsEnum) continue;
                object val;
                try { val = prop.GetValue(element); } catch { continue; }
                if (val == null || (pt == typeof(string) && string.IsNullOrEmpty((string)val))) continue;
                if (blank != null && Equals(val, prop.GetValue(blank))) continue;
                dict[prop.Name] = val.ToString();
            }
            return dict;
        }
    }
}
