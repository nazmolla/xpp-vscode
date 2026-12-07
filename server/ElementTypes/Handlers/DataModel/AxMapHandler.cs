using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxMap"/> (<c>IMetadataProvider.Maps</c>).
    /// </summary>
    public sealed class AxMapHandler : ElementHandler<AxMap>
    {
        public AxMapHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            MapIncrementalPatcher patcher = null,
            IElementTemplate<AxMap> template = null)
            : base(
                "AxMap",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxMap>("AxMap"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new MapIncrementalPatcher(providerAccessor, graphMapper, isExtension: false))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxMap candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            var mapFieldsByName = new Dictionary<string, AxMapBaseField>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Fields != null)
            {
                foreach (var f in candidate.Fields)
                {
                    if (f == null || string.IsNullOrWhiteSpace(f.Name)) continue;
                    mapFieldsByName[f.Name] = f;

                    string fPath = "Fields[" + f.Name + "]";
                    string fKind = DataModelReferenceLookup.GetMapFieldBaseKind(f);

                    if (!string.IsNullOrWhiteSpace(f.ExtendedDataType))
                    {
                        string edtKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, f.ExtendedDataType, out _);
                        if (edtKind == null)
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + f.ExtendedDataType + "' not found."));
                        else if (!string.Equals(edtKind, fKind, StringComparison.OrdinalIgnoreCase))
                            issues.Add(new ValidationIssue(fPath + ".ExtendedDataType", "EDT '" + f.ExtendedDataType + "' (" + edtKind + ") does not match map field base type '" + fKind + "'."));
                    }

                    if (f is AxMapFieldEnum ef && !string.IsNullOrWhiteSpace(ef.EnumType) && !DataModelReferenceLookup.EnumExists(provider, ef.EnumType))
                        issues.Add(new ValidationIssue(fPath + ".EnumType", "Enum '" + ef.EnumType + "' not found."));

                    if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, f.ConfigurationKey))
                        issues.Add(new ValidationIssue(fPath + ".ConfigurationKey", "ConfigurationKey '" + f.ConfigurationKey + "' not found."));
                }
            }

            if (candidate.Mappings != null)
            {
                foreach (var mp in candidate.Mappings)
                {
                    if (mp == null) continue;
                    string mPath = "Mappings[" + mp.Name + "]";
                    if (string.IsNullOrWhiteSpace(mp.MappingTable) || !DataModelReferenceLookup.TableLikeExists(provider, mp.MappingTable))
                    {
                        issues.Add(new ValidationIssue(mPath + ".MappingTable", "MappingTable '" + mp.MappingTable + "' not found."));
                        continue;
                    }

                    if (mp.Connections == null) continue;
                    foreach (var conn in mp.Connections)
                    {
                        if (conn == null) continue;
                        if (string.IsNullOrWhiteSpace(conn.MapField) || !mapFieldsByName.TryGetValue(conn.MapField, out var mf))
                        {
                            issues.Add(new ValidationIssue(mPath + ".Connections", "MapField '" + conn.MapField + "' does not exist on map '" + candidate.Name + "'."));
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(conn.MapFieldTo))
                            continue;

                        if (!DataModelReferenceLookup.TableOrViewHasField(provider, mp.MappingTable, conn.MapFieldTo, out string targetKind))
                        {
                            issues.Add(new ValidationIssue(mPath + ".Connections", "MapFieldTo '" + conn.MapFieldTo + "' not found on '" + mp.MappingTable + "' or its extensions."));
                            continue;
                        }

                        string mapKind = DataModelReferenceLookup.GetMapFieldBaseKind(mf);
                        if (!string.IsNullOrEmpty(mapKind) && !string.IsNullOrEmpty(targetKind)
                            && !string.Equals(mapKind, targetKind, StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(new ValidationIssue(
                                mPath + ".Connections",
                                "MapField '" + conn.MapField + "' (" + mapKind + ") and '" + mp.MappingTable + "." + conn.MapFieldTo + "' (" + targetKind + ") have incompatible base types."));
                        }
                    }
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxMap element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Fields = (element.Fields ?? Enumerable.Empty<AxMapBaseField>())
                .Where(f => f != null)
                .Select(f => new FieldDto
                {
                    Name = f.Name,
                    FieldType = DataModelReferenceLookup.GetMapFieldBaseKind(f),
                    ExtendedDataType = f.ExtendedDataType,
                    EnumType = (f as AxMapFieldEnum)?.EnumType,
                    Label = f.Label,
                    HelpText = f.HelpText
                })
                .ToList();
        }
    }
}
