using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>The staging table of a data management entity.</summary>
    public interface IDataEntityStagingTableBuilder
    {
        /// <summary>The standard staging table name for an entity.</summary>
        string DefaultStagingName(string entityName);

        /// <summary>The staging table as Visual Studio's data entity wizard creates it; null with <paramref name="error"/> when it can't be built.</summary>
        AxTable BuildStagingTable(AxDataEntityView entity, string stagingName, IMetadataProvider provider, List<string> notStaged, out string error);

        /// <summary>
        /// The staging field of an unmapped (computed or virtual) entity field, named after it; null when it is not staged
        /// (Int64 and container fields, as the wizard does). Standard staging tables hold 1,803 of 1,811 computed and 1,000
        /// of 1,028 virtual fields of their entities and entity extensions.
        /// </summary>
        AxTableField UnmappedStagingField(AxDataEntityViewUnmappedField field);
    }

    /// <summary>Builds the staging table Visual Studio's data entity wizard generates (survey of PackagesLocalDirectory 10.0.2790.108).</summary>
    public sealed class DataEntityStagingTableBuilder : IDataEntityStagingTableBuilder
    {
        /// <summary>Standard name: the entity name without "Entity", plus "Staging" (4,513 of 4,653 standard staging tables).</summary>
        public string DefaultStagingName(string entityName)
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
        public AxTable BuildStagingTable(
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
                return UnmappedField(unmapped);
            return null;
        }

        public AxTableField UnmappedStagingField(AxDataEntityViewUnmappedField field)
        {
            var staged = field == null ? null : UnmappedField(field);
            if (staged == null) return null;
            staged.Name = field.Name;
            if (!string.IsNullOrWhiteSpace(field.Label)) staged.Label = field.Label;
            return staged;
        }

        private static AxTableField UnmappedField(AxDataEntityViewUnmappedField unmapped)
        {
            string kind = unmapped.GetType().Name.Substring("AxDataEntityViewUnmappedField".Length);
            if (kind == "Int64" || kind == "Container") return null;
            AxTableField f = DataModelReferenceLookup.InstantiateTableField(DataModelReferenceLookup.NormalizeFieldBaseKind(kind) ?? "String", unmapped.Name);
            if (f == null) return null;
            if (!string.IsNullOrWhiteSpace(unmapped.ExtendedDataType)) f.ExtendedDataType = unmapped.ExtendedDataType;
            if (unmapped is AxDataEntityViewUnmappedFieldEnum ue && f is AxTableFieldEnum fe && string.IsNullOrWhiteSpace(unmapped.ExtendedDataType)) fe.EnumType = ue.EnumType;
            return f;
        }
    }
}
