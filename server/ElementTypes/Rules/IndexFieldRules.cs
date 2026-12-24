using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>An index field that names a field without a database column (SaveContents No).</summary>
    public sealed class VirtualIndexField
    {
        public VirtualIndexField(string index, string field)
        {
            Index = index;
            Field = field;
        }

        public string Index { get; }
        public string Field { get; }
    }

    /// <summary>
    /// Fields an index may contain. A field with SaveContents No has no column, so an index can't contain it
    /// (the compiler reports IndexCannotContainVirtualField).
    /// </summary>
    public interface IIndexFieldRules
    {
        /// <summary>Index fields of <paramref name="indexes"/> that name a field of <paramref name="fields"/> with SaveContents No.</summary>
        IReadOnlyList<VirtualIndexField> FindVirtualFields(IEnumerable<AxTableIndex> indexes, IReadOnlyDictionary<string, AxTableField> fields);

        /// <summary>
        /// Errors for the virtual index fields of the element being saved. Ones the stored element already had are left out,
        /// so an unrelated change isn't blocked by them (model conformance reports those).
        /// </summary>
        IReadOnlyList<ValidationIssue> Check(
            IEnumerable<AxTableIndex> indexes, IReadOnlyDictionary<string, AxTableField> fields,
            IEnumerable<AxTableIndex> storedIndexes, IReadOnlyDictionary<string, AxTableField> storedFields);
    }

    public sealed class IndexFieldRules : IIndexFieldRules
    {
        public IReadOnlyList<VirtualIndexField> FindVirtualFields(IEnumerable<AxTableIndex> indexes, IReadOnlyDictionary<string, AxTableField> fields)
        {
            var found = new List<VirtualIndexField>();
            if (indexes == null || fields == null) return found;
            foreach (var index in indexes)
            {
                if (index?.Fields == null) continue;
                foreach (var indexField in index.Fields)
                {
                    string name = indexField?.DataField ?? indexField?.Name;
                    if (!string.IsNullOrWhiteSpace(name) && fields.TryGetValue(name, out var field) && field != null && field.SaveContents == NoYes.No)
                        found.Add(new VirtualIndexField(index.Name, field.Name));
                }
            }
            return found;
        }

        public IReadOnlyList<ValidationIssue> Check(
            IEnumerable<AxTableIndex> indexes, IReadOnlyDictionary<string, AxTableField> fields,
            IEnumerable<AxTableIndex> storedIndexes, IReadOnlyDictionary<string, AxTableField> storedFields)
        {
            var existing = new HashSet<string>(FindVirtualFields(storedIndexes, storedFields).Select(Key), StringComparer.OrdinalIgnoreCase);
            return FindVirtualFields(indexes, fields)
                .Where(v => !existing.Contains(Key(v)))
                .Select(v => new ValidationIssue("Indexes[" + v.Index + "].Fields",
                    "Index '" + v.Index + "' can't contain field '" + v.Field + "': its SaveContents is No, so it has no database column "
                    + "(the compiler reports IndexCannotContainVirtualField). Take the field out of the index, or set SaveContents Yes on the field."))
                .ToList();
        }

        private static string Key(VirtualIndexField v) => v.Index + "/" + v.Field;
    }
}
