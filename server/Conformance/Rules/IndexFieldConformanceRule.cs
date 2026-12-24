using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>Indexes of tables and table extensions that contain a field without a column (SaveContents No): the build fails.</summary>
    public sealed class IndexFieldConformanceRule : IConformanceRule
    {
        public const string VirtualIndexField = "index-virtual-field";

        private readonly IIndexFieldRules _indexFields;

        public IndexFieldConformanceRule(IIndexFieldRules indexFields)
        {
            _indexFields = indexFields ?? throw new System.ArgumentNullException(nameof(indexFields));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { VirtualIndexField };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            IEnumerable<AxTableIndex> indexes;
            Dictionary<string, AxTableField> fields;
            if (subject.Element is AxTable table)
            {
                indexes = table.Indexes;
                fields = DataModelReferenceLookup.GetEffectiveTableFields(subject.Provider, table.Name, unsavedTable: table);
            }
            else if (subject.Element is AxTableExtension extension && DataModelReferenceLookup.TrySplitExtensionName(extension.Name, out string baseTable, out _))
            {
                indexes = extension.Indexes;
                fields = DataModelReferenceLookup.GetEffectiveTableFields(subject.Provider, baseTable, unsavedExtension: extension);
            }
            else return;

            foreach (var v in _indexFields.FindVirtualFields(indexes, fields))
                findings.Add(new ConformanceFinding(VirtualIndexField, ConformanceSeverity.Error, "Indexes." + v.Index + ".Fields." + v.Field,
                    "Index '" + v.Index + "' contains field '" + v.Field + "', which has SaveContents No and so no database column. "
                    + "The compiler reports IndexCannotContainVirtualField.",
                    "an index holds only fields with a database column",
                    "Manual (changes the database index): take the field out of the index with xpp_update_object (indexes replaces the index by name), "
                    + "or set SaveContents Yes on the field if it should be stored."));
        }
    }
}
