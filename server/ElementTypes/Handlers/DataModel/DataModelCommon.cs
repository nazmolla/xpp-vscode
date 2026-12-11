using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using Microsoft.Dynamics.AX.Metadata.Storage.DiskProvider;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// Tracks removed table and table-extension fields across updates and re-creations so a field is never re-added
    /// with an incompatible SQL column base type (matching Visual Studio / DB sync rules).
    /// </summary>
    public interface IRemovedFieldsStore
    {
        string GetPreviousBaseType(string baseTableName, string fieldName);

        void RememberRemovedFields(string baseTableName, IEnumerable<AxTableField> removedFields);
    }

    /// <summary>
    /// Instance-scoped store backed by <c>%LOCALAPPDATA%\XppVsCode\removed-fields.json</c> with zero static mutable state.
    /// </summary>
    public sealed class LocalAppDataRemovedFieldsStore : IRemovedFieldsStore
    {
        private readonly string _filePath;
        private readonly object _sync = new object();

        public LocalAppDataRemovedFieldsStore(string filePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode", "removed-fields.json")
                : filePath;
        }

        public string GetPreviousBaseType(string baseTableName, string fieldName)
        {
            if (string.IsNullOrWhiteSpace(baseTableName) || string.IsNullOrWhiteSpace(fieldName))
                return null;

            lock (_sync)
            {
                var map = LoadMapUnsafe();
                return map.TryGetValue(baseTableName.Trim() + "/" + fieldName.Trim(), out string prev) ? prev : null;
            }
        }

        public void RememberRemovedFields(string baseTableName, IEnumerable<AxTableField> removedFields)
        {
            if (string.IsNullOrWhiteSpace(baseTableName) || removedFields == null)
                return;

            var items = removedFields.Where(f => f != null && !string.IsNullOrWhiteSpace(f.Name)).ToList();
            if (items.Count == 0)
                return;

            lock (_sync)
            {
                var map = LoadMapUnsafe();
                foreach (var f in items)
                    map[baseTableName.Trim() + "/" + f.Name.Trim()] = DataModelReferenceLookup.GetTableFieldBaseKind(f);

                try
                {
                    string dir = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(_filePath, new JavaScriptSerializer().Serialize(map));
                }
                catch
                {
                    // Best-effort persistence when disk is read-only in isolated test harnesses.
                }
            }
        }

        private Dictionary<string, string> LoadMapUnsafe()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var raw = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(_filePath));
                    if (raw != null)
                        return new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
            }
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Strict, zero-static-state JSON reader helpers for binding incremental patch payloads from <c>ElementWriteInput.ParsedRequest</c>.
    /// </summary>
    internal static class PatchJsonReader
    {
        public static bool HasKey(IReadOnlyDictionary<string, object> dict, string key) =>
            TryGetRaw(dict, key, out _);

        public static bool TryGetRaw(IReadOnlyDictionary<string, object> dict, string key, out object value)
        {
            value = null;
            if (dict == null || string.IsNullOrEmpty(key)) return false;
            (dict as KeyUsageDictionary)?.RecordLookup(key);
            if (dict.TryGetValue(key, out value)) return true;
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        public static string ReadString(IReadOnlyDictionary<string, object> dict, params string[] keys)
        {
            if (dict == null || keys == null) return null;
            foreach (string key in keys)
            {
                if (TryGetRaw(dict, key, out object raw) && raw != null)
                    return Convert.ToString(raw, CultureInfo.InvariantCulture);
            }
            return null;
        }

        public static bool? ReadOptionalBool(
            IReadOnlyDictionary<string, object> dict,
            string key,
            string path,
            List<ValidationIssue> issues)
        {
            if (!TryGetRaw(dict, key, out object raw) || raw == null)
                return null;
            if (raw is bool b) return b;
            string s = Convert.ToString(raw, CultureInfo.InvariantCulture).Trim();
            if ("true".Equals(s, StringComparison.OrdinalIgnoreCase)
                || "yes".Equals(s, StringComparison.OrdinalIgnoreCase)
                || "1".Equals(s, StringComparison.Ordinal))
                return true;
            if ("false".Equals(s, StringComparison.OrdinalIgnoreCase)
                || "no".Equals(s, StringComparison.OrdinalIgnoreCase)
                || "0".Equals(s, StringComparison.Ordinal))
                return false;

            issues?.Add(new ValidationIssue(path + "." + key, "Invalid boolean value '" + raw + "'.", "boolean"));
            return null;
        }

        public static int? ReadOptionalInt(
            IReadOnlyDictionary<string, object> dict,
            string key,
            string path,
            List<ValidationIssue> issues)
        {
            if (!TryGetRaw(dict, key, out object raw) || raw == null)
                return null;
            if (raw is int i) return i;
            if (raw is long l && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return parsed;

            issues?.Add(new ValidationIssue(path + "." + key, "Invalid integer value '" + raw + "'.", "integer"));
            return null;
        }

        public static IReadOnlyDictionary<string, object> AsDictionary(object raw)
        {
            if (raw is IReadOnlyDictionary<string, object> ro) return ro;
            if (raw is Dictionary<string, object> d) return d;
            if (raw is IDictionary legacy)
            {
                var copy = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry de in legacy)
                {
                    if (de.Key != null)
                        copy[Convert.ToString(de.Key, CultureInfo.InvariantCulture)] = de.Value;
                }
                return copy;
            }
            return null;
        }

        public static Dictionary<string, string> ReadStringDictionary(
            IReadOnlyDictionary<string, object> parent,
            string key,
            string path,
            List<ValidationIssue> issues)
        {
            if (!TryGetRaw(parent, key, out object raw) || raw == null)
                return null;
            (raw as KeyUsageDictionary)?.MarkEnumerated();

            if (raw is Dictionary<string, string> strDict)
                return new Dictionary<string, string>(strDict, StringComparer.OrdinalIgnoreCase);

            var objDict = AsDictionary(raw);
            if (objDict == null)
            {
                issues?.Add(new ValidationIssue(path + "." + key, "Expected a JSON object of string key/value pairs.", "object"));
                return null;
            }

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in objDict)
            {
                if (kv.Value is IDictionary || (kv.Value is IEnumerable && !(kv.Value is string)))
                {
                    issues?.Add(new ValidationIssue(path + "." + key + "." + kv.Key, "Expected scalar string/primitive value.", "string"));
                    continue;
                }
                result[kv.Key] = kv.Value == null ? null : Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
            }
            return result;
        }

        public static List<string> ReadStringArray(
            IReadOnlyDictionary<string, object> parent,
            string key,
            string path,
            List<ValidationIssue> issues)
        {
            if (!TryGetRaw(parent, key, out object raw) || raw == null)
                return null;

            if (raw is string || raw is IDictionary || !(raw is IEnumerable seq))
            {
                issues?.Add(new ValidationIssue(path, "Expected JSON array of strings.", "array"));
                return null;
            }

            var list = new List<string>();
            int idx = 0;
            foreach (object item in seq)
            {
                if (item == null || item is IDictionary || (item is IEnumerable && !(item is string)))
                {
                    issues?.Add(new ValidationIssue(path + "[" + idx + "]", "Expected non-null string item.", "string"));
                }
                else
                {
                    list.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
                }
                idx++;
            }
            return list;
        }

        public static List<IReadOnlyDictionary<string, object>> ReadObjectArray(
            IReadOnlyDictionary<string, object> parent,
            string key,
            string path,
            List<ValidationIssue> issues)
        {
            if (!TryGetRaw(parent, key, out object raw) || raw == null)
                return null;

            if (raw is string || raw is IDictionary || !(raw is IEnumerable seq))
            {
                issues?.Add(new ValidationIssue(path, "Expected JSON array of objects.", "array"));
                return null;
            }

            var list = new List<IReadOnlyDictionary<string, object>>();
            int idx = 0;
            foreach (object item in seq)
            {
                var dict = AsDictionary(item);
                if (dict == null)
                {
                    issues?.Add(new ValidationIssue(path + "[" + idx + "]", "Expected JSON object.", "object"));
                }
                else
                {
                    list.Add(dict);
                }
                idx++;
            }
            return list;
        }

        public static IReadOnlyDictionary<string, object> ParseTypedMetadataFromInput(ElementWriteInput input)
        {
            if (input == null) return null;
            if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson))
            {
                try
                {
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
                    return AsDictionary(serializer.DeserializeObject(input.TypedMetadataJson));
                }
                catch
                {
                    return null;
                }
            }
            if (TryGetRaw(input.ParsedRequest, "typedMetadata", out object rawTm))
            {
                if (rawTm is string s && !string.IsNullOrWhiteSpace(s))
                {
                    try
                    {
                        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
                        return AsDictionary(serializer.DeserializeObject(s));
                    }
                    catch
                    {
                        return null;
                    }
                }
                return AsDictionary(rawTm);
            }
            return null;
        }
    }

    /// <summary>
    /// Transitive resolution result for <c>entity -&gt; view -&gt; table (+ extensions)</c> field chains.
    /// </summary>
    internal sealed class SourceFieldResolution
    {
        public bool Found { get; set; }
        public string SourceKind { get; set; }
        public AxTableField UnderlyingTableField { get; set; }
        public string BaseDataKind { get; set; }
        public string ResolutionPath { get; set; }
    }

    /// <summary>
    /// Shared cross-element lookup, transitive field resolution, base-type comparison, and DTO extraction helpers
    /// across DataModel and UserInterface handlers (pure static functions taking <see cref="IMetadataProvider"/> — zero mutable state).
    /// </summary>
    internal static class DataModelReferenceLookup
    {
        private static readonly object KernelProviderLock = new object();
        private static volatile IMetadataProvider _kernelStaticProvider;

        /// <summary>
        /// Lazily initializes a read-only static kernel <see cref="IMetadataProvider"/> (<c>IncludeStatic = true</c>)
        /// ONLY after the primary disk provider has already loaded, providing built-in kernel types such as
        /// <c>NoYes</c>, <c>TimeOfDay</c>, <c>RecId</c>, <c>DataAreaId</c>, <c>Common</c>, and <c>UserInfo</c>
        /// even when the host disk provider was configured with <c>IncludeStatic = false</c>.
        /// </summary>
        private static IMetadataProvider GetKernelFallbackProvider()
        {
            if (_kernelStaticProvider != null)
                return _kernelStaticProvider;

            lock (KernelProviderLock)
            {
                if (_kernelStaticProvider == null)
                {
                    try
                    {
                        var cfg = new DiskProviderConfiguration
                        {
                            MetadataPath = AppDomain.CurrentDomain.BaseDirectory,
                            ReadOnly = true,
                            IncludeStatic = true
                        };
                        _kernelStaticProvider = new MetadataProviderFactory().CreateDiskProvider(cfg);
                    }
                    catch
                    {
                        _kernelStaticProvider = null;
                    }
                }
                return _kernelStaticProvider;
            }
        }

        public static AxEnum ReadEnum(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return null;
            string n = name.Trim();
            return provider.Enums?.Read(n) ?? GetKernelFallbackProvider()?.Enums?.Read(n);
        }

        public static bool EnumExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return (provider.Enums?.Exists(n) == true) || (GetKernelFallbackProvider()?.Enums?.Exists(n) == true);
        }

        public static AxEdt ReadEdt(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return null;
            string n = name.Trim();
            return provider.Edts?.Read(n) ?? GetKernelFallbackProvider()?.Edts?.Read(n);
        }

        public static bool EdtExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return (provider.Edts?.Exists(n) == true) || (GetKernelFallbackProvider()?.Edts?.Exists(n) == true);
        }

        public static AxTable ReadTable(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return null;
            string n = name.Trim();
            return provider.Tables?.Read(n) ?? GetKernelFallbackProvider()?.Tables?.Read(n);
        }

        public static bool TableExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return (provider.Tables?.Exists(n) == true) || (GetKernelFallbackProvider()?.Tables?.Exists(n) == true);
        }

        public static bool ClassExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return (provider.Classes?.Exists(n) == true) || (GetKernelFallbackProvider()?.Classes?.Exists(n) == true);
        }
        private static readonly Dictionary<string, string> KernelSystemFieldBaseKinds =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RecId"] = "Int64",
                ["TableId"] = "Int",
                ["DataAreaId"] = "String",
                ["Partition"] = "Int64",
                ["RecVersion"] = "Int",
                ["CreatedBy"] = "String",
                ["CreatedDateTime"] = "UtcDateTime",
                ["CreatedTransactionId"] = "Int64",
                ["ModifiedBy"] = "String",
                ["ModifiedDateTime"] = "UtcDateTime",
                ["ModifiedTransactionId"] = "Int64",
                ["ValidFrom"] = "UtcDateTime",
                ["ValidTo"] = "UtcDateTime",
            };

        public static bool IsSystemField(string fieldName, out string baseKind)
        {
            baseKind = null;
            return !string.IsNullOrWhiteSpace(fieldName)
                && KernelSystemFieldBaseKinds.TryGetValue(fieldName.Trim(), out baseKind);
        }

        public static bool TrySplitExtensionName(string extensionName, out string baseName, out string suffix)
        {
            baseName = null;
            suffix = null;
            if (string.IsNullOrWhiteSpace(extensionName))
                return false;

            string trimmed = extensionName.Trim();
            int dot = trimmed.IndexOf('.');
            if (dot <= 0 || dot >= trimmed.Length - 1)
                return false;

            baseName = trimmed.Substring(0, dot).Trim();
            suffix = trimmed.Substring(dot + 1).Trim();
            return baseName.Length > 0 && suffix.Length > 0 && suffix.IndexOf("..", StringComparison.Ordinal) < 0;
        }

        public static IEnumerable<string> GetExtensionKeys(IEnumerable<string> primaryKeys, string baseName)
        {
            if (primaryKeys == null || string.IsNullOrWhiteSpace(baseName))
                yield break;

            string prefix = baseName.Trim() + ".";
            foreach (string key in primaryKeys)
            {
                if (key != null && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    yield return key;
            }
        }

        public static bool TableLikeExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return TableExists(provider, n)
                || provider.Views.Exists(n)
                || provider.Maps.Exists(n)
                || provider.DataEntityViews.Exists(n);
        }

        public static bool QuerySourceExists(IMetadataProvider provider, string name) =>
            TableLikeExists(provider, name)
            || (provider != null && !string.IsNullOrWhiteSpace(name) && provider.Queries.Exists(name.Trim()));

        public static bool DisplayOrAnyMenuItemExists(IMetadataProvider provider, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            return provider.MenuItemDisplays.Exists(n)
                || provider.MenuItemOutputs.Exists(n)
                || provider.MenuItemActions.Exists(n);
        }

        public static bool MenuItemExistsForType(IMetadataProvider provider, MenuItemType type, string name)
        {
            if (provider == null || string.IsNullOrWhiteSpace(name)) return false;
            string n = name.Trim();
            switch (type)
            {
                case MenuItemType.Action: return provider.MenuItemActions.Exists(n);
                case MenuItemType.Output: return provider.MenuItemOutputs.Exists(n);
                default: return provider.MenuItemDisplays.Exists(n);
            }
        }

        public static bool ConfigurationKeyExists(IMetadataProvider provider, string configKey)
        {
            if (string.IsNullOrWhiteSpace(configKey)) return true;
            return provider?.ConfigurationKeys != null && provider.ConfigurationKeys.Exists(configKey.Trim());
        }

        public static string NormalizeFieldBaseKind(string rawKind)
        {
            if (string.IsNullOrWhiteSpace(rawKind))
                return "String";

            string k = rawKind.Trim();
            if (k.StartsWith("AxTableField", StringComparison.OrdinalIgnoreCase))
                k = k.Substring("AxTableField".Length);
            else if (k.StartsWith("AxMapField", StringComparison.OrdinalIgnoreCase))
                k = k.Substring("AxMapField".Length);
            else if (k.StartsWith("AxEdt", StringComparison.OrdinalIgnoreCase))
                k = k.Substring("AxEdt".Length);
            else if (k.StartsWith("AxViewFieldComputed", StringComparison.OrdinalIgnoreCase))
                k = k.Substring("AxViewFieldComputed".Length);
            else if (k.StartsWith("AxDataEntityViewUnmappedField", StringComparison.OrdinalIgnoreCase))
                k = k.Substring("AxDataEntityViewUnmappedField".Length);

            switch (k.ToLowerInvariant())
            {
                case "string":
                case "str":
                    return "String";
                case "int":
                case "integer":
                case "int32":
                    return "Int";
                case "int64":
                case "integer64":
                    return "Int64";
                case "real":
                case "decimal":
                    return "Real";
                case "enum":
                    return "Enum";
                case "date":
                    return "Date";
                case "datetime":
                case "utcdatetime":
                    return "UtcDateTime";
                case "time":
                    return "Time";
                case "guid":
                    return "Guid";
                case "container":
                    return "Container";
                default:
                    return null;
            }
        }

        public static string GetTableFieldBaseKind(AxTableField field) =>
            field == null ? null : NormalizeFieldBaseKind(field.GetType().Name);

        public static string GetMapFieldBaseKind(AxMapBaseField field) =>
            field == null ? null : NormalizeFieldBaseKind(field.GetType().Name);

        public static string GetEdtBaseKind(AxEdt edt) =>
            edt == null ? null : NormalizeFieldBaseKind(edt.GetType().Name);

        public static string ResolveEdtBaseKind(IMetadataProvider provider, string edtName, out AxEdt edt)
        {
            edt = null;
            if (provider == null || string.IsNullOrWhiteSpace(edtName))
                return null;
            edt = ReadEdt(provider, edtName);
            return GetEdtBaseKind(edt);
        }

        public static AxTableField InstantiateTableField(string normalizedKind, string name)
        {
            AxTableField field;
            switch (normalizedKind)
            {
                case "Int": field = new AxTableFieldInt(); break;
                case "Int64": field = new AxTableFieldInt64(); break;
                case "Real": field = new AxTableFieldReal(); break;
                case "Enum": field = new AxTableFieldEnum(); break;
                case "Date": field = new AxTableFieldDate(); break;
                case "UtcDateTime": field = new AxTableFieldUtcDateTime(); break;
                case "Time": field = new AxTableFieldTime(); break;
                case "Guid": field = new AxTableFieldGuid(); break;
                case "Container": field = new AxTableFieldContainer(); break;
                default: field = new AxTableFieldString(); break;
            }
            field.Name = name;
            return field;
        }

        public static AxMapBaseField InstantiateMapField(string normalizedKind, string name)
        {
            AxMapBaseField field;
            switch (normalizedKind)
            {
                case "Int": field = new AxMapFieldInt(); break;
                case "Int64": field = new AxMapFieldInt64(); break;
                case "Real": field = new AxMapFieldReal(); break;
                case "Enum": field = new AxMapFieldEnum(); break;
                case "Date": field = new AxMapFieldDate(); break;
                case "UtcDateTime": field = new AxMapFieldUtcDateTime(); break;
                case "Time": field = new AxMapFieldTime(); break;
                case "Guid": field = new AxMapFieldGuid(); break;
                case "Container": field = new AxMapFieldContainer(); break;
                default: field = new AxMapFieldString(); break;
            }
            field.Name = name;
            return field;
        }

        /// <summary>
        /// Collects all effective fields on a table across its <c>Extends</c> inheritance chain and all <c>TableExtensions</c>.
        /// </summary>
        public static Dictionary<string, AxTableField> GetEffectiveTableFields(
            IMetadataProvider provider,
            string tableName,
            AxTable unsavedTable = null,
            AxTableExtension unsavedExtension = null)
        {
            if (provider == null || string.IsNullOrWhiteSpace(tableName))
                return null;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fields = new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);

            string curName = tableName.Trim();
            while (!string.IsNullOrWhiteSpace(curName) && visited.Add(curName) && visited.Count <= 12)
            {
                AxTable tbl = unsavedTable != null && string.Equals(unsavedTable.Name, curName, StringComparison.OrdinalIgnoreCase)
                    ? unsavedTable
                    : ReadTable(provider, curName);
                if (tbl == null)
                {
                    if (visited.Count == 1)
                        return null;
                    break;
                }

                if (tbl.Fields != null)
                {
                    foreach (var f in tbl.Fields)
                    {
                        if (f != null && !string.IsNullOrEmpty(f.Name) && !fields.ContainsKey(f.Name))
                            fields[f.Name] = f;
                    }
                }

                if (provider.TableExtensions != null)
                {
                    foreach (string extKey in GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), curName))
                    {
                        AxTableExtension ext = unsavedExtension != null && string.Equals(unsavedExtension.Name, extKey, StringComparison.OrdinalIgnoreCase)
                            ? unsavedExtension
                            : provider.TableExtensions.Read(extKey);
                        if (ext?.Fields == null) continue;
                        foreach (var f in ext.Fields)
                        {
                            if (f != null && !string.IsNullOrEmpty(f.Name) && !fields.ContainsKey(f.Name))
                                fields[f.Name] = f;
                        }
                    }
                }

                if (unsavedExtension != null
                    && TrySplitExtensionName(unsavedExtension.Name, out string extBase, out _)
                    && string.Equals(extBase, curName, StringComparison.OrdinalIgnoreCase)
                    && unsavedExtension.Fields != null)
                {
                    foreach (var f in unsavedExtension.Fields)
                    {
                        if (f != null && !string.IsNullOrEmpty(f.Name))
                            fields[f.Name] = f;
                    }
                }

                curName = tbl.Extends;
            }

            return fields;
        }

        public static bool TableOrViewHasField(
            IMetadataProvider provider,
            string sourceName,
            string fieldName,
            out string resolvedBaseKind,
            AxTable unsavedTable = null,
            AxTableExtension unsavedTableExt = null)
        {
            resolvedBaseKind = null;
            if (string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(fieldName))
                return false;

            if (IsSystemField(fieldName, out resolvedBaseKind))
                return true;

            var tableFields = GetEffectiveTableFields(provider, sourceName, unsavedTable, unsavedTableExt);
            if (tableFields != null)
            {
                if (tableFields.TryGetValue(fieldName.Trim(), out var tf))
                {
                    resolvedBaseKind = GetTableFieldBaseKind(tf);
                    return true;
                }
                return false;
            }

            var res = ResolveSourceField(provider, sourceName, fieldName, 0);
            if (res.Found)
            {
                resolvedBaseKind = res.BaseDataKind;
                return true;
            }

            if (provider?.Maps != null && provider.Maps.Exists(sourceName.Trim()))
            {
                var map = provider.Maps.Read(sourceName.Trim());
                var mf = map?.Fields?.FirstOrDefault(f => string.Equals(f.Name, fieldName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (mf != null)
                {
                    resolvedBaseKind = GetMapFieldBaseKind(mf);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Resolves a field on a table, view, map, or data entity (including <c>TableExtensions</c>, <c>ViewExtensions</c>,
        /// and <c>DataEntityViewExtensions</c>), following mapped/bound chains down to the underlying <see cref="AxTableField"/>.
        /// </summary>
        public static SourceFieldResolution ResolveSourceField(
            IMetadataProvider provider,
            string sourceName,
            string fieldName,
            int depth = 0)
        {
            var result = new SourceFieldResolution { ResolutionPath = (sourceName ?? "") + "." + (fieldName ?? "") };
            if (provider == null || depth > 10 || string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(fieldName))
                return result;

            string src = sourceName.Trim();
            string fld = fieldName.Trim();

            if (IsSystemField(fld, out string sysKind) && TableLikeExists(provider, src))
            {
                result.Found = true;
                result.SourceKind = provider.Tables.Exists(src) ? "table" : provider.Views.Exists(src) ? "view" : provider.DataEntityViews.Exists(src) ? "entity" : "map";
                result.BaseDataKind = sysKind;
                return result;
            }

            var tableFields = GetEffectiveTableFields(provider, src);
            if (tableFields != null)
            {
                result.SourceKind = "table";
                if (tableFields.TryGetValue(fld, out var tf))
                {
                    result.Found = true;
                    result.UnderlyingTableField = tf;
                    result.BaseDataKind = GetTableFieldBaseKind(tf);
                }
                return result;
            }

            if (provider.DataEntityViews != null && provider.DataEntityViews.Exists(src))
            {
                result.SourceKind = "entity";
                var entity = provider.DataEntityViews.Read(src);
                if (entity == null) return result;

                var dsMap = CollectQueryDataSourcesMap(entity.ViewMetadata?.DataSources);
                object matchedField = FindByName(entity.Fields, fld);

                if (provider.DataEntityViewExtensions != null)
                {
                    foreach (string extKey in GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), src))
                    {
                        var ext = provider.DataEntityViewExtensions.Read(extKey);
                        if (ext == null) continue;
                        MergeExtensionDataSources(ext.DataSources, dsMap);
                        if (matchedField == null)
                            matchedField = FindByName(ext.Fields, fld);
                    }
                }

                if (matchedField == null)
                    return result;

                result.Found = true;
                if (matchedField is AxDataEntityViewMappedField mapped
                    && !string.IsNullOrWhiteSpace(mapped.DataSource)
                    && !string.IsNullOrWhiteSpace(mapped.DataField)
                    && dsMap.TryGetValue(mapped.DataSource, out string innerTable))
                {
                    var next = ResolveSourceField(provider, innerTable, mapped.DataField, depth + 1);
                    result.UnderlyingTableField = next.UnderlyingTableField;
                    result.BaseDataKind = next.BaseDataKind;
                    result.ResolutionPath += " -> " + next.ResolutionPath;
                }
                else
                {
                    result.BaseDataKind = NormalizeFieldBaseKind(matchedField.GetType().Name);
                }
                return result;
            }

            if (provider.Views != null && provider.Views.Exists(src))
            {
                result.SourceKind = "view";
                var view = provider.Views.Read(src);
                if (view == null) return result;

                var dsMap = CollectQueryDataSourcesMap(view.ViewMetadata?.DataSources);
                if (!string.IsNullOrWhiteSpace(view.Query) && provider.Queries != null)
                {
                    foreach (var kv in CollectQueryElementDataSourcesMap(provider, view.Query))
                        if (!dsMap.ContainsKey(kv.Key)) dsMap[kv.Key] = kv.Value;
                }

                object matchedField = FindByName(view.Fields, fld);
                if (provider.ViewExtensions != null)
                {
                    foreach (string extKey in GetExtensionKeys(provider.ViewExtensions.GetPrimaryKeys(), src))
                    {
                        var ext = provider.ViewExtensions.Read(extKey);
                        if (ext == null) continue;
                        MergeExtensionDataSources(ext.DataSources, dsMap);
                        if (matchedField == null)
                            matchedField = FindByName(ext.Fields, fld);
                    }
                }

                if (matchedField == null)
                    return result;

                result.Found = true;
                if (matchedField is AxViewFieldBound bound
                    && !string.IsNullOrWhiteSpace(bound.DataSource)
                    && !string.IsNullOrWhiteSpace(bound.DataField)
                    && dsMap.TryGetValue(bound.DataSource, out string innerTable))
                {
                    var next = ResolveSourceField(provider, innerTable, bound.DataField, depth + 1);
                    result.UnderlyingTableField = next.UnderlyingTableField;
                    result.BaseDataKind = next.BaseDataKind;
                    result.ResolutionPath += " -> " + next.ResolutionPath;
                }
                else if (matchedField is AxViewFieldComputed computed)
                {
                    result.BaseDataKind = NormalizeFieldBaseKind(computed.GetType().Name)
                        ?? (!string.IsNullOrWhiteSpace(computed.ExtendedDataType) ? ResolveEdtBaseKind(provider, computed.ExtendedDataType, out _) : "String");
                }
                return result;
            }

            if (provider.Maps != null && provider.Maps.Exists(src))
            {
                result.SourceKind = "map";
                var map = provider.Maps.Read(src);
                var mf = map?.Fields?.FirstOrDefault(f => string.Equals(f.Name, fld, StringComparison.OrdinalIgnoreCase));
                if (mf != null)
                {
                    result.Found = true;
                    result.BaseDataKind = GetMapFieldBaseKind(mf);
                }
                return result;
            }

            return result;
        }

        public static Dictionary<string, string> CollectQueryDataSourcesMap(IEnumerable dataSources)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Walk(dataSources);
            return map;

            void Walk(IEnumerable list)
            {
                if (list == null) return;
                foreach (object item in list)
                {
                    if (item == null) continue;
                    object ds = item.GetType().GetProperty("DataSource")?.GetValue(item) ?? item;
                    string dsName = ds.GetType().GetProperty("Name")?.GetValue(ds) as string;
                    string dsTable = ds.GetType().GetProperty("Table")?.GetValue(ds) as string;
                    if (!string.IsNullOrWhiteSpace(dsName) && !string.IsNullOrWhiteSpace(dsTable))
                        map[dsName] = dsTable;

                    if (ds.GetType().GetProperty("DataSources")?.GetValue(ds) is IEnumerable children)
                        Walk(children);
                }
            }
        }

        public static void MergeExtensionDataSources(IEnumerable<AxQueryExtensionEmbeddedDataSource> extDataSources, Dictionary<string, string> target)
        {
            if (extDataSources == null || target == null) return;
            foreach (var eds in extDataSources)
            {
                if (eds?.DataSource == null) continue;
                foreach (var kv in CollectQueryDataSourcesMap(new[] { eds.DataSource }))
                    target[kv.Key] = kv.Value;
            }
        }

        public static Dictionary<string, string> CollectQueryElementDataSourcesMap(IMetadataProvider provider, string queryName, int depth = 0)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (provider?.Queries == null || string.IsNullOrWhiteSpace(queryName) || depth > 6)
                return map;

            var qry = provider.Queries.Read(queryName.Trim());
            if (qry is AxQuerySimple simple)
            {
                foreach (var kv in CollectQueryDataSourcesMap(simple.DataSources))
                    map[kv.Key] = kv.Value;

                if (provider.QuerySimpleExtensions != null)
                {
                    foreach (string extKey in GetExtensionKeys(provider.QuerySimpleExtensions.GetPrimaryKeys(), simple.Name))
                    {
                        var ext = provider.QuerySimpleExtensions.Read(extKey);
                        if (ext == null) continue;
                        foreach (var kv in CollectQueryDataSourcesMap(ext.RootDataSources))
                            map[kv.Key] = kv.Value;
                        MergeExtensionDataSources(ext.DataSources, map);
                    }
                }
            }
            else if (qry is AxQueryComposite composite && !string.IsNullOrWhiteSpace(composite.Query))
            {
                return CollectQueryElementDataSourcesMap(provider, composite.Query, depth + 1);
            }

            return map;
        }

        public static object FindByName(IEnumerable items, string name)
        {
            if (items == null || string.IsNullOrWhiteSpace(name)) return null;
            foreach (object item in items)
            {
                if (item == null) continue;
                string itemName = item.GetType().GetProperty("Name")?.GetValue(item) as string;
                if (string.Equals(itemName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return item;
            }
            return null;
        }

        // ── Shared Read DTO Extraction ──

        public static List<FieldDto> ExtractTableFields(IEnumerable<AxTableField> fields)
        {
            var list = new List<FieldDto>();
            if (fields == null) return list;
            foreach (var f in fields)
            {
                if (f == null) continue;
                var dto = new FieldDto
                {
                    Name = f.Name,
                    FieldType = GetTableFieldBaseKind(f),
                    Label = f.Label,
                    HelpText = f.HelpText,
                    ExtendedDataType = f.GetType().GetProperty("ExtendedDataType")?.GetValue(f) as string
                };
                if (f is AxTableFieldEnum ef)
                    dto.EnumType = ef.EnumType;
                list.Add(dto);
            }
            return list;
        }

        public static List<IndexDto> ExtractTableIndexes(IEnumerable<AxTableIndex> indexes)
        {
            var list = new List<IndexDto>();
            if (indexes == null) return list;
            foreach (var idx in indexes)
            {
                if (idx == null) continue;
                var dto = new IndexDto
                {
                    Name = idx.Name,
                    AllowDuplicates = idx.AllowDuplicates == NoYes.Yes,
                    AllowDuplicatesSpecified = true,
                    AlternateKey = idx.AlternateKey == NoYes.Yes
                };
                if (idx.Fields != null)
                {
                    foreach (var f in idx.Fields)
                        if (f != null) dto.Fields.Add(f.DataField ?? f.Name);
                }
                list.Add(dto);
            }
            return list;
        }

        public static List<FieldGroupDto> ExtractTableFieldGroups(IEnumerable<AxTableFieldGroup> groups)
        {
            var list = new List<FieldGroupDto>();
            if (groups == null) return list;
            foreach (var g in groups)
            {
                if (g == null) continue;
                var dto = new FieldGroupDto { Name = g.Name, Label = g.Label };
                if (g.Fields != null)
                {
                    foreach (var f in g.Fields)
                        if (f != null) dto.Fields.Add(f.DataField ?? f.Name);
                }
                list.Add(dto);
            }
            return list;
        }

        public static List<RelationDto> ExtractTableRelations(IEnumerable<AxTableRelation> relations)
        {
            var list = new List<RelationDto>();
            if (relations == null) return list;
            foreach (var rel in relations)
            {
                if (rel == null) continue;
                var dto = new RelationDto
                {
                    Name = rel.Name,
                    RelatedTable = rel.RelatedTable,
                    Cardinality = rel.Cardinality.ToString(),
                    RelatedTableCardinality = rel.RelatedTableCardinality.ToString(),
                    RelationshipType = rel.RelationshipType.ToString(),
                    OnDelete = rel.OnDelete.ToString(),
                    Kind = rel is AxTableRelationForeignKey ? "ForeignKey" : null,
                    Index = (rel as AxTableRelationForeignKey)?.Index
                };
                if (rel.Constraints != null)
                {
                    foreach (var c in rel.Constraints.OfType<AxTableRelationConstraintField>())
                        dto.Constraints.Add(new RelationConstraintDto { Field = c.Field, RelatedField = c.RelatedField });
                }
                list.Add(dto);
            }
            return list;
        }

        public static Dictionary<string, string> ExtractPropertyModifications(IEnumerable<AxPropertyModification> mods)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mods == null) return dict;
            foreach (var m in mods)
            {
                if (m != null && !string.IsNullOrEmpty(m.Name))
                    dict[m.Name] = m.Value;
            }
            return dict;
        }

        public static List<QueryDataSourceDto> ExtractQueryDataSources(AxQuerySimple query)
        {
            var list = new List<QueryDataSourceDto>();
            if (query?.DataSources == null) return list;
            foreach (var ds in query.DataSources)
            {
                if (ds != null)
                    list.Add(ExtractSingleQueryDataSource(ds, parentName: null));
            }
            return list;
        }

        private static QueryDataSourceDto ExtractSingleQueryDataSource(AxQuerySimpleDataSource ds, string parentName)
        {
            var dto = new QueryDataSourceDto
            {
                Name = ds.Name,
                Table = ds.Table,
                ParentDataSource = parentName,
                DynamicFields = ds.DynamicFields == QueryFieldListDynamic.Yes,
                FirstOnly = ds.FirstOnly == NoYes.Yes
            };

            if (ds is AxQuerySimpleEmbeddedDataSource embedded)
            {
                dto.JoinMode = embedded.JoinMode.ToString();
                dto.Relations = embedded.UseRelations == NoYes.Yes;
            }

            if (ds.Fields != null && ds.Fields.Count > 0)
                dto.Fields = ds.Fields.Where(f => f != null && !string.IsNullOrEmpty(f.Field ?? f.Name)).Select(f => f.Field ?? f.Name).ToList();

            if (ds.Ranges != null)
            {
                foreach (var r in ds.Ranges)
                {
                    if (r == null) continue;
                    dto.Ranges.Add(new QueryRangeDto { Name = r.Name, Field = r.Field, Value = r.Value });
                }
            }

            if (ds.DataSources != null)
            {
                foreach (var child in ds.DataSources)
                {
                    if (child != null)
                        dto.ChildDataSources.Add(ExtractSingleQueryDataSource(child, ds.Name));
                }
            }

            return dto;
        }
    }
}
