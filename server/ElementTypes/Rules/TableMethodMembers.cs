using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Members of a table's field groups that are not fields: display and edit methods, which standard field groups list
    /// next to fields. Read through the metadata API.
    /// </summary>
    public interface ITableMethodMembers
    {
        /// <summary>
        /// Whether <paramref name="member"/> is a method of the table: on <paramref name="unsavedTable"/> (the candidate being
        /// saved, when given), the stored table, its base tables (Extends), or a Chain of Command class
        /// [ExtensionOf(tableStr(table))].
        /// </summary>
        bool IsTableMethod(IMetadataProvider provider, string tableName, string member, AxTable unsavedTable = null);
    }

    public sealed class TableMethodMembers : ITableMethodMembers
    {
        private readonly IChainOfCommandClasses _extensionClasses;

        public TableMethodMembers(IChainOfCommandClasses extensionClasses)
        {
            _extensionClasses = extensionClasses ?? throw new ArgumentNullException(nameof(extensionClasses));
        }

        public bool IsTableMethod(IMetadataProvider provider, string tableName, string member, AxTable unsavedTable = null)
        {
            if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(member)) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tables = new List<string>();
            for (string name = tableName; !string.IsNullOrWhiteSpace(name) && seen.Add(name);)
            {
                tables.Add(name);
                AxTable table = unsavedTable != null && string.Equals(unsavedTable.Name, name, StringComparison.OrdinalIgnoreCase)
                    ? unsavedTable
                    : Read(provider, name);
                if (table == null) break;
                if (HasMethod(table.Methods, member)) return true;
                name = table.Extends;
            }
            return tables.Any(t => _extensionClasses.ExtensionClassesOf(provider, t, "tableStr").Any(c => HasMethod(c.Methods, member)));
        }

        private static AxTable Read(IMetadataProvider provider, string name)
        {
            try { return provider?.Tables?.Read(name); } catch { return null; }
        }

        private static bool HasMethod(IEnumerable<AxMethod> methods, string member) =>
            methods != null && methods.Any(m => m != null && string.Equals(m.Name, member, StringComparison.OrdinalIgnoreCase));
    }
}
