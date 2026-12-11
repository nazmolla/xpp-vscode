using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>How standard forms show a bound Int64 field.</summary>
    public enum BoundFieldKind { Plain, RecIdReference, DimensionSet, LedgerDimension }

    /// <summary>
    /// Standard binding rules of form controls and data sources, shared by the form handlers (through
    /// <see cref="FormAuthoringSupport"/>) and the form pattern engine.
    /// </summary>
    public interface IFormFieldRules
    {
        /// <summary>How standard forms show the field: plain, RecId reference group, default dimension or ledger dimension.</summary>
        BoundFieldKind ClassifyBoundField(IMetadataProvider provider, string tableName, AxTableField field);

        /// <summary>What to use instead of a plain control for a dimension field.</summary>
        string DimensionHint(BoundFieldKind kind, string dataSource, string field);

        /// <summary>The field list Visual Studio writes on a new form data source; null when the source is not a table.</summary>
        List<string> DataSourceFieldNames(IMetadataProvider provider, string tableName);

        /// <summary>The kernel control type of an extension control whose kernel is not the plain form control.</summary>
        bool TryGetCustomControlKernel(string extension, out Type kernel);
    }

    public sealed class FormFieldRules : IFormFieldRules
    {
        /// <summary>Extension controls whose kernel control is not the plain form control (as standard forms declare them).</summary>
        private static readonly IReadOnlyDictionary<string, Type> CustomControlKernels = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            ["FormPartControl"] = typeof(AxFormContainerControl),
            ["SysChart"] = typeof(AxFormContainerControl),
            ["DimensionEntryControl"] = typeof(AxFormContainerControl),
            ["DimensionExpressionBuilder"] = typeof(AxFormContainerControl),
            ["TileButtonControl"] = typeof(AxFormMenuFunctionButtonControl),
        };

        private const string DimensionSetTable = "DimensionAttributeValueSet";
        private const string LedgerDimensionTable = "DimensionAttributeValueCombination";

        /// <summary>
        /// How standard forms show an Int64 field: a RecId foreign key (relation to another table's RecId) as a ReferenceGroup,
        /// a default dimension (DimensionAttributeValueSet) with a DimensionEntryControl, a ledger dimension
        /// (DimensionAttributeValueCombination) with a segmented entry control. Anything else is Plain.
        /// </summary>
        public BoundFieldKind ClassifyBoundField(IMetadataProvider provider, string tableName, AxTableField field)
        {
            if (!(field is AxTableFieldInt64) || provider == null) return BoundFieldKind.Plain;
            var targets = new List<string>();
            foreach (var table in TableChain(provider, tableName))
            {
                var relations = table.Relations.Cast<AxTableRelation>().ToList();
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), table.Name))
                    relations.AddRange(provider.TableExtensions.Read(extKey)?.Relations?.Cast<AxTableRelation>() ?? Enumerable.Empty<AxTableRelation>());
                foreach (var rel in relations.Where(r => r != null))
                {
                    var constraint = rel.Constraints.OfType<AxTableRelationConstraintField>()
                        .FirstOrDefault(c => string.Equals(c.Field, field.Name, StringComparison.OrdinalIgnoreCase));
                    if (constraint != null && string.Equals(constraint.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase))
                        targets.Add(rel.RelatedTable);
                }
            }
            string edtName = field.ExtendedDataType;
            for (int depth = 0; depth < 12 && !string.IsNullOrEmpty(edtName); depth++)
            {
                var edt = provider.Edts.Read(edtName);
                if (edt == null) break;
                if (!string.IsNullOrEmpty(edt.ReferenceTable)) targets.Add(edt.ReferenceTable);
                targets.AddRange(edt.TableReferences.Cast<AxEdtTableReference>()
                    .Where(r => string.Equals(r.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase)).Select(r => r.Table));
                targets.AddRange(edt.Relations.Cast<AxEdtRelation>()
                    .Where(r => string.Equals(r.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase)).Select(r => r.Table));
                edtName = edt.Extends;
            }
            if (targets.Contains(DimensionSetTable, StringComparer.OrdinalIgnoreCase)) return BoundFieldKind.DimensionSet;
            if (targets.Contains(LedgerDimensionTable, StringComparer.OrdinalIgnoreCase)) return BoundFieldKind.LedgerDimension;
            return targets.Count > 0 && provider.Tables.Exists(tableName) ? BoundFieldKind.RecIdReference : BoundFieldKind.Plain;
        }

        public string DimensionHint(BoundFieldKind kind, string dataSource, string field) =>
            kind == BoundFieldKind.DimensionSet
                ? "'" + field + "' is a financial dimension set (DimensionAttributeValueSet); standard forms never show it as a field. Edit it with a "
                  + "DimensionEntryControl on its own tab page: {\"name\":\"TabFinancialDimensions\",\"controlType\":\"TabPage\",\"label\":\"@SYS101181\","
                  + "\"properties\":{\"Pattern\":\"DimensionEntryControl\"},\"controls\":[{\"name\":\"DimensionEntryControl\",\"controlType\":\"Custom\","
                  + "\"extension\":\"DimensionEntryControl\",\"extensionProperties\":{\"parmDataSourceName\":\"" + dataSource + "\",\"parmValueSetReferenceField\":\""
                  + field + "\",\"parmControlLabelText\":\"@SYS138487\"}}]}."
                : "'" + field + "' is a ledger dimension (DimensionAttributeValueCombination); standard forms edit it with a segmented entry control "
                  + "(controlType 'Custom', extension 'SegmentedEntryControl'), never as a raw Int64. Copy the control from a standard form that shows the same EDT (xpp_find_examples).";

        private static IEnumerable<AxTable> TableChain(IMetadataProvider provider, string tableName)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var table = string.IsNullOrEmpty(tableName) ? null : provider.Tables.Read(tableName);
                 table != null && seen.Add(table.Name) && seen.Count <= 12;
                 table = string.IsNullOrEmpty(table.Extends) ? null : provider.Tables.Read(table.Extends))
                yield return table;
        }

        /// <summary>
        /// The field list Visual Studio writes on a new form data source: the table's own fields (and its base tables') plus
        /// the system fields it carries, sorted by name (standard: RecId listed on 1,938 of 1,942 SimpleList data sources).
        /// Fields that other models add through table extensions are left out. Null when the source is not a table.
        /// </summary>
        public List<string> DataSourceFieldNames(IMetadataProvider provider, string tableName)
        {
            if (provider == null || string.IsNullOrWhiteSpace(tableName)) return null;
            var chain = TableChain(provider, tableName.Trim()).ToList();
            if (chain.Count == 0) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in chain)
                foreach (var f in table.Fields.Cast<AxTableField>())
                    if (!string.IsNullOrEmpty(f?.Name)) names.Add(f.Name);
            var top = chain[chain.Count - 1];
            names.Add("RecId");
            names.Add("TableId");
            if (top.SaveDataPerPartition != NoYes.No) names.Add("Partition");
            if (top.SaveDataPerCompany != NoYes.No) names.Add("dataAreaId");
            if (top.CreatedBy == NoYes.Yes) names.Add("CreatedBy");
            if (top.CreatedDateTime == NoYes.Yes) names.Add("CreatedDateTime");
            if (top.ModifiedBy == NoYes.Yes) names.Add("ModifiedBy");
            if (top.ModifiedDateTime == NoYes.Yes) names.Add("ModifiedDateTime");
            return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool TryGetCustomControlKernel(string extension, out Type kernel) =>
            CustomControlKernels.TryGetValue(extension ?? "", out kernel);
    }
}
