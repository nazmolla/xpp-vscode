using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>Rules on how data entity fields map data-source fields.</summary>
    public interface IEntityFieldMappingRules
    {
        /// <summary>Warnings for the new fields that map a data-source field another entity field already maps.</summary>
        List<string> DuplicateMappingWarnings(
            IEnumerable<AxDataEntityViewMappedField> newFields,
            IEnumerable<KeyValuePair<AxDataEntityViewMappedField, string>> otherFields);
    }

    /// <summary>A data-source field mapped twice (survey of PackagesLocalDirectory 10.0.2790.108).</summary>
    public sealed class EntityFieldMappingRules : IEntityFieldMappingRules
    {
        /// <summary>
        /// Warnings for the <paramref name="newFields"/> that map a data-source field another entity field already maps.
        /// Standard entities rarely do it (105 of 5,887 entities, 3 of 1,099 entity-extension fields), so it is reported, not refused.
        /// </summary>
        public List<string> DuplicateMappingWarnings(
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
    }
}
