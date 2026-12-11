using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class MapPatch
    {
        public List<TableFieldPatchEntry> AddFields { get; } = new List<TableFieldPatchEntry>();
        public List<TableFieldPatchEntry> UpdateFields { get; } = new List<TableFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
        public List<TableMappingPatchEntry> Mappings { get; } = new List<TableMappingPatchEntry>();
        public List<string> RemoveMappings { get; } = new List<string>();
    }

    /// <summary>
    /// Shared SOLID incremental patcher for <see cref="AxMap"/> (all 10 <see cref="AxMapBaseField"/> subtypes +
    /// <see cref="AxTableMapping"/> <c>MappingTable</c> &amp; <c>Connections</c>) and <see cref="AxMapExtension"/>.
    /// </summary>
    public sealed class MapIncrementalPatcher
        : IIncrementalPatcher<AxMap, MapPatch>,
          IIncrementalPatcher<AxMapExtension, MapPatch>
    {
        private static readonly string[] CreateKeyList = { "fields", "mappings" };
        private static readonly string[] UpdateKeyList = { "fields", "updateFields", "removeFields", "mappings", "removeMappings" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly bool _isExtension;

        public MapIncrementalPatcher(
            Func<IMetadataProvider> providerAccessor,
            IMetadataGraphMapper graphMapper,
            bool isExtension = false)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _isExtension = isExtension;

            SupportedCreateKeys = new ReadOnlyCollection<string>(CreateKeyList);
            SupportedUpdateKeys = new ReadOnlyCollection<string>(UpdateKeyList);
            SupportedKeys = new ReadOnlyCollection<string>(UpdateKeyList);
        }

        public IReadOnlyCollection<string> SupportedCreateKeys { get; }
        public IReadOnlyCollection<string> SupportedUpdateKeys { get; }
        public IReadOnlyCollection<string> SupportedKeys { get; }

        public PatchPlan<MapPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxMap current, bool isCreate) =>
            BindAndValidateCore(
                rawRequest,
                isExtension: false,
                isCreate: isCreate,
                baseMapName: current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "",
                ownFields: current?.Fields,
                ownMappings: current?.Mappings,
                extensionTargetOrNull: null);

        public PatchPlan<MapPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxMapExtension current, bool isCreate)
        {
            string extName = current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "";
            DataModelReferenceLookup.TrySplitExtensionName(extName, out string baseMap, out _);
            var reflFields = current?.GetType().GetProperty("Fields")?.GetValue(current) as KeyedObjectCollection<AxMapBaseField>;
            var reflMappings = current?.GetType().GetProperty("Mappings")?.GetValue(current) as KeyedObjectCollection<AxTableMapping>;
            return BindAndValidateCore(
                rawRequest,
                isExtension: true,
                isCreate: isCreate,
                baseMapName: baseMap ?? extName,
                ownFields: reflFields,
                ownMappings: reflMappings,
                extensionTargetOrNull: current);
        }

        public IReadOnlyList<string> Apply(AxMap target, MapPatch patch) =>
            ApplyCore(target.Fields, target.Mappings, patch);

        public IReadOnlyList<string> Apply(AxMapExtension target, MapPatch patch)
        {
            var reflFields = target?.GetType().GetProperty("Fields")?.GetValue(target) as KeyedObjectCollection<AxMapBaseField>;
            var reflMappings = target?.GetType().GetProperty("Mappings")?.GetValue(target) as KeyedObjectCollection<AxTableMapping>;
            return ApplyCore(reflFields, reflMappings, patch);
        }

        public IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            AxMap target,
            bool isCreate,
            out IReadOnlyList<string> reportLines)
        {
            var plan = BindAndValidate(rawRequest, target, isCreate);
            if (!plan.IsValid)
            {
                reportLines = Array.Empty<string>();
                return plan.Errors;
            }
            reportLines = Apply(target, plan.Patch);
            return Array.Empty<ValidationIssue>();
        }

        public IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            AxMapExtension target,
            bool isCreate,
            out IReadOnlyList<string> reportLines)
        {
            var plan = BindAndValidate(rawRequest, target, isCreate);
            if (!plan.IsValid)
            {
                reportLines = Array.Empty<string>();
                return plan.Errors;
            }
            reportLines = Apply(target, plan.Patch);
            return Array.Empty<ValidationIssue>();
        }

        private PatchPlan<MapPatch> BindAndValidateCore(
            IReadOnlyDictionary<string, object> rawRequest,
            bool isExtension,
            bool isCreate,
            string baseMapName,
            KeyedObjectCollection<AxMapBaseField> ownFields,
            KeyedObjectCollection<AxTableMapping> ownMappings,
            AxMapExtension extensionTargetOrNull)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new MapPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<MapPatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            ParseRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);
            ParseRemovals(rawRequest, "removeMappings", patch.RemoveMappings, errors);
            ParseMapFields(rawRequest, "fields", patch.AddFields, provider, errors);
            if (!isCreate)
                ParseMapFields(rawRequest, "updateFields", patch.UpdateFields, provider, errors);
            ParseMappings(rawRequest, patch.Mappings, errors);

            if (errors.Count > 0)
                return new PatchPlan<MapPatch>(patch, errors, warnings);

            // Build effective map fields (base map + MapExtensions + this request's fields) for connection & base-type checks!
            var effectiveMapFieldKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (provider?.Maps != null && !string.IsNullOrWhiteSpace(baseMapName))
            {
                var baseMap = provider.Maps.Read(baseMapName);
                if (baseMap?.Fields != null)
                {
                    foreach (var mf in baseMap.Fields)
                        if (mf != null && !string.IsNullOrEmpty(mf.Name))
                            effectiveMapFieldKinds[mf.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(mf);
                }
                if (provider.MapExtensions != null)
                {
                    foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.MapExtensions.GetPrimaryKeys(), baseMapName))
                    {
                        var otherExt = provider.MapExtensions.Read(extKey);
                        if (otherExt?.GetType().GetProperty("Fields")?.GetValue(otherExt) is IEnumerable<AxMapBaseField> extFields)
                        {
                            foreach (var ef in extFields)
                                if (ef != null && !string.IsNullOrEmpty(ef.Name))
                                    effectiveMapFieldKinds[ef.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(ef);
                        }
                    }
                }
            }
            if (ownFields != null)
            {
                foreach (var f in ownFields)
                    if (f != null && !string.IsNullOrEmpty(f.Name))
                        effectiveMapFieldKinds[f.Name] = DataModelReferenceLookup.GetMapFieldBaseKind(f);
            }

            var ownByName = (ownFields ?? Enumerable.Empty<AxMapBaseField>())
                .Where(f => f != null && !string.IsNullOrEmpty(f.Name))
                .ToDictionary(f => f.Name, f => f, StringComparer.OrdinalIgnoreCase);

            var removingSet = new HashSet<string>(patch.RemoveFields, StringComparer.OrdinalIgnoreCase);
            foreach (string rf in removingSet)
            {
                if (!ownByName.ContainsKey(rf))
                    errors.Add(new ValidationIssue("removeFields", "Map field '" + rf + "' not found on this object."));
                else
                    effectiveMapFieldKinds.Remove(rf);
            }

            for (int i = 0; i < patch.AddFields.Count; i++)
            {
                var af = patch.AddFields[i];
                string fPath = "fields[" + i + "]";
                if (effectiveMapFieldKinds.ContainsKey(af.Name) && !removingSet.Contains(af.Name))
                {
                    errors.Add(new ValidationIssue(fPath + ".name", "Map field '" + af.Name + "' already exists on '" + baseMapName + "'."));
                    continue;
                }
                ValidateMapFieldRefs(af, af.BaseKind, fPath, provider, errors);
                effectiveMapFieldKinds[af.Name] = af.BaseKind;
            }

            for (int i = 0; i < patch.UpdateFields.Count; i++)
            {
                var uf = patch.UpdateFields[i];
                string uPath = "updateFields[" + i + "]";
                if (!ownByName.TryGetValue(uf.Name, out var existing))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Map field '" + uf.Name + "' not found on this object."));
                    continue;
                }
                string currentKind = DataModelReferenceLookup.GetMapFieldBaseKind(existing);
                if (uf.ExplicitFieldType && !string.Equals(uf.BaseKind, currentKind, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(uPath + ".fieldType", "Map field '" + uf.Name + "' base type cannot change ('" + currentKind + "' -> '" + uf.BaseKind + "')."));
                    continue;
                }
                ValidateMapFieldRefs(uf, currentKind, uPath, provider, errors);
            }

            // Validate every mapping against MappingTable (+ TableExtensions / ViewExtensions) and MapField base types!
            for (int i = 0; i < patch.Mappings.Count; i++)
            {
                var mp = patch.Mappings[i];
                string mPath = "mappings[" + i + "]";
                if (provider != null && !DataModelReferenceLookup.TableLikeExists(provider, mp.MappingTable))
                {
                    errors.Add(new ValidationIssue(mPath + ".mappingTable", "MappingTable '" + mp.MappingTable + "' not found."));
                    continue;
                }

                foreach (var conn in mp.Connections)
                {
                    if (!effectiveMapFieldKinds.TryGetValue(conn.Key, out string mapFieldKind))
                    {
                        errors.Add(new ValidationIssue(mPath + ".connections", "MapField '" + conn.Key + "' not found on map '" + baseMapName + "'."));
                        continue;
                    }
                    if (provider != null && !DataModelReferenceLookup.TableOrViewHasField(provider, mp.MappingTable, conn.Value, out string targetFieldKind))
                    {
                        errors.Add(new ValidationIssue(mPath + ".connections", "MapFieldTo '" + conn.Value + "' not found on '" + mp.MappingTable + "' or its extensions."));
                        continue;
                    }
                    if (!string.IsNullOrEmpty(mapFieldKind) && provider != null
                        && DataModelReferenceLookup.TableOrViewHasField(provider, mp.MappingTable, conn.Value, out string resolvedTargetKind)
                        && !string.IsNullOrEmpty(resolvedTargetKind)
                        && !string.Equals(mapFieldKind, resolvedTargetKind, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new ValidationIssue(
                            mPath + ".connections",
                            "Incompatible field base types in mapping '" + mp.MappingTable + "': MapField '" + conn.Key + "' (" + mapFieldKind
                            + ") cannot map to '" + conn.Value + "' (" + resolvedTargetKind + ")."));
                    }
                }
            }

            // Platform check: in D365FO 10.0.2790.108, AxMapExtension does not expose Fields or Mappings collections on the CLR class;
            // table-to-map extensions are authored via AxTableExtension.Mappings.
            if (isExtension && (patch.AddFields.Count > 0 || patch.Mappings.Count > 0 || patch.RemoveFields.Count > 0 || patch.RemoveMappings.Count > 0))
            {
                bool supportsFields = extensionTargetOrNull?.GetType().GetProperty("Fields") != null;
                bool supportsMappings = extensionTargetOrNull?.GetType().GetProperty("Mappings") != null;
                if ((patch.AddFields.Count > 0 || patch.RemoveFields.Count > 0) && !supportsFields)
                {
                    errors.Add(new ValidationIssue(
                        "fields",
                        "A map extension cannot add fields: AxMapExtension (10.0.2790.108) holds no fields or mappings, and no standard map extension exists. For new map fields create your own AxMap; to map a table to an existing map, add the mapping with an AxTableExtension 'mappings' on that table."));
                }
                if ((patch.Mappings.Count > 0 || patch.RemoveMappings.Count > 0) && !supportsMappings)
                {
                    errors.Add(new ValidationIssue(
                        "mappings",
                        "A map extension cannot add mappings: AxMapExtension (10.0.2790.108) holds no fields or mappings, and no standard map extension exists. Add the table-to-map mapping with an AxTableExtension 'mappings' on the table instead, or create your own AxMap."));
                }
            }

            return new PatchPlan<MapPatch>(patch, errors, warnings);
        }

        private IReadOnlyList<string> ApplyCore(
            KeyedObjectCollection<AxMapBaseField> fields,
            KeyedObjectCollection<AxTableMapping> mappings,
            MapPatch patch)
        {
            var report = new List<string>();

            if (mappings != null)
            {
                foreach (string rm in patch.RemoveMappings)
                {
                    var hit = mappings.FirstOrDefault(m => string.Equals(m.Name, rm, StringComparison.OrdinalIgnoreCase)
                                                        || string.Equals(m.MappingTable, rm, StringComparison.OrdinalIgnoreCase));
                    if (hit != null && mappings.Remove(hit.Name))
                        report.Add("Mapping removed: " + hit.Name);
                }
            }

            if (fields != null)
            {
                foreach (string rf in patch.RemoveFields)
                {
                    var hit = fields.FirstOrDefault(f => string.Equals(f.Name, rf, StringComparison.OrdinalIgnoreCase));
                    if (hit != null && fields.Remove(hit.Name))
                        report.Add("Map field removed: " + hit.Name);
                }

                foreach (var uf in patch.UpdateFields)
                {
                    var existing = fields.FirstOrDefault(f => string.Equals(f.Name, uf.Name, StringComparison.OrdinalIgnoreCase));
                    if (existing == null) continue;
                    ApplyMapFieldValues(existing, uf);
                    report.Add("Map field updated: " + existing.Name);
                }

                foreach (var af in patch.AddFields)
                {
                    var axField = DataModelReferenceLookup.InstantiateMapField(af.BaseKind, af.Name);
                    ApplyMapFieldValues(axField, af);
                    fields.Add(axField);
                    report.Add("Map field added: " + axField.Name + " (" + af.BaseKind + ")");
                }
            }

            if (mappings != null)
            {
                foreach (var mp in patch.Mappings)
                {
                    string keyName = !string.IsNullOrWhiteSpace(mp.Name) ? mp.Name : mp.MappingTable;
                    var prev = mappings.FirstOrDefault(m => string.Equals(m.Name, keyName, StringComparison.OrdinalIgnoreCase));
                    if (prev != null) mappings.Remove(prev.Name);

                    var axMap = new AxTableMapping { Name = keyName, MappingTable = mp.MappingTable };
                    foreach (var conn in mp.Connections)
                        axMap.Connections.Add(new AxTableMappingConnection { MapField = conn.Key, MapFieldTo = conn.Value });
                    mappings.Add(axMap);
                    report.Add((prev != null ? "Mapping replaced: " : "Mapping added: ") + keyName);
                }
            }

            return report;
        }

        private void ApplyMapFieldValues(AxMapBaseField target, TableFieldPatchEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.ExtendedDataType))
                target.ExtendedDataType = entry.ExtendedDataType;
            if (target is AxMapFieldEnum ef && !string.IsNullOrEmpty(entry.EnumType))
                ef.EnumType = entry.EnumType;
            if (entry.Label != null) target.Label = entry.Label;
            if (entry.HelpText != null) target.HelpText = entry.HelpText;
            if (entry.Properties != null && entry.Properties.Count > 0)
                _graphMapper.ApplyScalarProperties(target, entry.Properties);
        }

        private static void ValidateMapFieldRefs(
            TableFieldPatchEntry entry,
            string effectiveKind,
            string path,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            if (!string.IsNullOrWhiteSpace(entry.ExtendedDataType) && provider != null)
            {
                string edtKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, entry.ExtendedDataType, out _);
                if (edtKind == null)
                    errors.Add(new ValidationIssue(path + ".extendedDataType", "EDT '" + entry.ExtendedDataType + "' not found."));
                else if (!string.Equals(edtKind, effectiveKind, StringComparison.OrdinalIgnoreCase))
                    errors.Add(new ValidationIssue(path + ".extendedDataType", "EDT '" + entry.ExtendedDataType + "' (" + edtKind + ") does not match map field base type '" + effectiveKind + "'."));
            }

            if (!string.IsNullOrWhiteSpace(entry.EnumType))
            {
                if (!string.Equals(effectiveKind, "Enum", StringComparison.OrdinalIgnoreCase))
                    errors.Add(new ValidationIssue(path + ".enumType", "enumType can only be set on Enum map fields."));
                else if (provider != null && !DataModelReferenceLookup.EnumExists(provider, entry.EnumType))
                    errors.Add(new ValidationIssue(path + ".enumType", "Enum '" + entry.EnumType + "' not found."));
            }
        }

        private static void ParseMapFields(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<TableFieldPatchEntry> target,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Map field 'name' is required."));
                    continue;
                }

                string rawType = PatchJsonReader.ReadString(d, "fieldType", "FieldType", "$type")?.Trim();
                string edt = PatchJsonReader.ReadString(d, "extendedDataType", "ExtendedDataType")?.Trim();
                string enumType = PatchJsonReader.ReadString(d, "enumType", "EnumType")?.Trim();
                bool explicitType = !string.IsNullOrWhiteSpace(rawType);

                string kind;
                if (explicitType)
                {
                    kind = DataModelReferenceLookup.NormalizeFieldBaseKind(rawType);
                    if (kind == null)
                    {
                        errors.Add(new ValidationIssue(
                            itemPath + ".fieldType",
                            "Unknown map fieldType '" + rawType + "'.",
                            allowedValues: new[] { "String", "Int", "Int64", "Real", "Enum", "Date", "UtcDateTime", "Time", "Guid", "Container" }));
                        continue;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(edt) && provider != null)
                    kind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, edt, out _) ?? "String";
                else if (!string.IsNullOrWhiteSpace(enumType))
                    kind = "Enum";
                else
                    kind = "String";

                target.Add(new TableFieldPatchEntry
                {
                    Name = name,
                    BaseKind = kind,
                    ExplicitFieldType = explicitType,
                    ExtendedDataType = edt,
                    EnumType = enumType,
                    Label = PatchJsonReader.ReadString(d, "label", "Label"),
                    HelpText = PatchJsonReader.ReadString(d, "helpText", "HelpText"),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                });
            }
        }

        private static void ParseMappings(
            IReadOnlyDictionary<string, object> req,
            List<TableMappingPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "mappings", "mappings", errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = "mappings[" + i + "]";
                string mappingTable = PatchJsonReader.ReadString(d, "mappingTable", "MappingTable", "table", "Table")?.Trim();
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? mappingTable;
                if (string.IsNullOrWhiteSpace(mappingTable))
                {
                    errors.Add(new ValidationIssue(itemPath + ".mappingTable", "Mapping 'mappingTable' is required."));
                    continue;
                }

                var entry = new TableMappingPatchEntry { Name = name, MappingTable = mappingTable };
                var cObjs = PatchJsonReader.ReadObjectArray(d, "connections", itemPath + ".connections", errors);
                if (cObjs != null)
                {
                    for (int cIdx = 0; cIdx < cObjs.Count; cIdx++)
                    {
                        var cd = cObjs[cIdx];
                        string mf = PatchJsonReader.ReadString(cd, "mapField", "MapField")?.Trim();
                        string mft = PatchJsonReader.ReadString(cd, "mapFieldTo", "MapFieldTo")?.Trim();
                        if (string.IsNullOrWhiteSpace(mf) || string.IsNullOrWhiteSpace(mft))
                        {
                            errors.Add(new ValidationIssue(itemPath + ".connections[" + cIdx + "]", "Both 'mapField' and 'mapFieldTo' are required."));
                            continue;
                        }
                        entry.Connections.Add(new KeyValuePair<string, string>(mf, mft));
                    }
                }
                target.Add(entry);
            }
        }

        private static void ParseRemovals(IReadOnlyDictionary<string, object> req, string key, List<string> target, List<ValidationIssue> errors)
        {
            var arr = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (arr == null) return;
            foreach (string s in arr)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    target.Add(s.Trim());
            }
        }
    }
}
