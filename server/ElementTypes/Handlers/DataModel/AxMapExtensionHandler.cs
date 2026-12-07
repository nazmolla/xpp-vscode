using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// Extension rule set for <see cref="AxMapExtension"/> validating <c>&lt;BaseMap&gt;.&lt;Suffix&gt;</c> naming,
    /// base <see cref="AxMap"/> existence, and any exposed extension members across base map + map extensions + table extensions.
    /// </summary>
    public sealed class MapExtensionRuleSet : IExtensionRuleSet<AxMapExtension, AxMap>
    {
        private readonly ExtensionModificationCatalog _catalog;

        public MapExtensionRuleSet(ExtensionModificationCatalog catalog = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxMapExtension";
        public string BaseObjectType => "AxMap";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxMapExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxMapExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxMapExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxMapExtension name must be '<BaseMap>.<Suffix>' (e.g. 'CustVendTable.MyExtension')."));
                return issues;
            }

            AxMap baseMap = provider?.Maps?.Read(baseName);
            if (baseMap == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxMap '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseMap, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxMapExtension candidate, AxMap baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            var effectiveMapFieldKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mf in baseElement.Fields ?? Enumerable.Empty<AxMapBaseField>())
            {
                if (mf != null && !string.IsNullOrEmpty(mf.Name))
                    effectiveMapFieldKinds[mf.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(mf);
            }

            if (provider.MapExtensions != null)
            {
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.MapExtensions.GetPrimaryKeys(), baseElement.Name))
                {
                    if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var other = provider.MapExtensions.Read(extKey);
                    if (other?.GetType().GetProperty("Fields")?.GetValue(other) is IEnumerable<AxMapBaseField> otherFields)
                    {
                        foreach (var of in otherFields)
                        {
                            if (of != null && !string.IsNullOrEmpty(of.Name))
                                effectiveMapFieldKinds[of.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(of);
                        }
                    }
                }
            }

            if (candidate.GetType().GetProperty("Fields")?.GetValue(candidate) is IEnumerable<AxMapBaseField> candFields)
            {
                foreach (var cf in candFields)
                {
                    if (cf == null || string.IsNullOrEmpty(cf.Name)) continue;
                    if (effectiveMapFieldKinds.ContainsKey(cf.Name))
                        issues.Add(new ValidationIssue("Fields[" + cf.Name + "]", "Map field '" + cf.Name + "' already exists on map '" + baseElement.Name + "' or another extension."));
                    else
                        effectiveMapFieldKinds[cf.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(cf);
                }
            }

            if (candidate.GetType().GetProperty("Mappings")?.GetValue(candidate) is IEnumerable<AxTableMapping> candMappings)
            {
                foreach (var mp in candMappings)
                {
                    if (mp == null) continue;
                    string mPath = "Mappings[" + mp.Name + "]";
                    if (string.IsNullOrWhiteSpace(mp.MappingTable) || !DataModelReferenceLookup.TableLikeExists(provider, mp.MappingTable))
                    {
                        issues.Add(new ValidationIssue(mPath + ".MappingTable", "MappingTable '" + mp.MappingTable + "' not found."));
                        continue;
                    }
                    foreach (var conn in mp.Connections ?? Enumerable.Empty<AxTableMappingConnection>())
                    {
                        if (conn == null) continue;
                        if (string.IsNullOrWhiteSpace(conn.MapField) || !effectiveMapFieldKinds.TryGetValue(conn.MapField, out string mapKind))
                        {
                            issues.Add(new ValidationIssue(mPath + ".Connections", "MapField '" + conn.MapField + "' not found on '" + baseElement.Name + "' or its extensions."));
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(conn.MapFieldTo))
                        {
                            if (!DataModelReferenceLookup.TableOrViewHasField(provider, mp.MappingTable, conn.MapFieldTo, out string targetKind))
                                issues.Add(new ValidationIssue(mPath + ".Connections", "MapFieldTo '" + conn.MapFieldTo + "' not found on '" + mp.MappingTable + "' or its extensions."));
                            else if (!string.IsNullOrEmpty(mapKind) && !string.IsNullOrEmpty(targetKind) && !string.Equals(mapKind, targetKind, StringComparison.OrdinalIgnoreCase))
                                issues.Add(new ValidationIssue(mPath + ".Connections", "Incompatible field base types between '" + conn.MapField + "' (" + mapKind + ") and '" + mp.MappingTable + "." + conn.MapFieldTo + "' (" + targetKind + ")."));
                        }
                    }
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxMapExtension"/> (<c>IMetadataProvider.MapExtensions</c>).
    /// </summary>
    public sealed class AxMapExtensionHandler : ElementHandler<AxMapExtension>
    {
        public AxMapExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog extensionCatalog = null,
            MapIncrementalPatcher patcher = null,
            MapExtensionRuleSet ruleSet = null,
            IElementTemplate<AxMapExtension> template = null)
            : base(
                "AxMapExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxMapExtension>("AxMapExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new MapIncrementalPatcher(providerAccessor, graphMapper, isExtension: true),
                extensionRules: ruleSet ?? new MapExtensionRuleSet(extensionCatalog))
        {
        }
    }
}
