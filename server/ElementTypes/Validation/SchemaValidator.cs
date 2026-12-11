using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Strict pre-save JSON contract, <c>properties</c> dictionary, and <c>typedMetadata</c> graph validator.
    /// Zero mutable <c>static</c> state; zero depth truncation (reference-cycle guarded on JSON nodes).
    /// </summary>
    public sealed class SchemaValidator : ISchemaValidator
    {
        private readonly IMetadataSchemaProvider _schemaProvider;
        private readonly IRequestKeyUsage _keyUsage;

        public SchemaValidator(IMetadataSchemaProvider schemaProvider, IRequestKeyUsage keyUsage)
        {
            _schemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
            _keyUsage = keyUsage ?? throw new ArgumentNullException(nameof(keyUsage));
        }

        public bool IgnoredKeysAreErrors => _keyUsage.IgnoredKeysAreErrors;

        public string IgnoredKeysReport(IReadOnlyDictionary<string, object> request, bool isCreate)
        {
            string report = _keyUsage.Report(_keyUsage.FindIgnored(request, isCreate));
            return report.Length == 0 ? null : report;
        }

        public SchemaValidationResult ValidateRequest(string objectType, string rawJson, bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (string.IsNullOrWhiteSpace(objectType))
            {
                issues.Add(new ValidationIssue("objectType", "objectType is required."));
                return new SchemaValidationResult(issues);
            }

            if (string.IsNullOrWhiteSpace(rawJson))
                return SchemaValidationResult.Valid;

            object parsed;
            try
            {
                var serializer = new JavaScriptSerializer
                {
                    MaxJsonLength = int.MaxValue,
                    RecursionLimit = 256
                };
                parsed = serializer.DeserializeObject(rawJson);
            }
            catch (Exception ex)
            {
                issues.Add(new ValidationIssue("$", "Invalid JSON payload: " + ex.Message, "object"));
                return new SchemaValidationResult(issues);
            }

            if (!(parsed is Dictionary<string, object> dict))
            {
                issues.Add(new ValidationIssue("$", "Request payload must be a JSON object.", "object"));
                return new SchemaValidationResult(issues);
            }

            return ValidateRequestDictionary(objectType, dict, isCreate);
        }

        public SchemaValidationResult ValidateRequestDictionary(
            string objectType,
            IReadOnlyDictionary<string, object> request,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (string.IsNullOrWhiteSpace(objectType))
            {
                issues.Add(new ValidationIssue("objectType", "objectType is required."));
                return new SchemaValidationResult(issues);
            }

            WriteContractSchema contract;
            try
            {
                contract = _schemaProvider.GetWriteContract(objectType);
            }
            catch (ArgumentException ex)
            {
                issues.Add(new ValidationIssue("objectType", ex.Message));
                return new SchemaValidationResult(issues);
            }

            if (request == null || request.Count == 0)
                return SchemaValidationResult.Valid;

            var allowedTopKeys = new HashSet<string>(
                isCreate ? contract.AllowedCreateKeys : contract.AllowedUpdateKeys,
                StringComparer.OrdinalIgnoreCase);

            foreach (var kv in request)
            {
                if (!allowedTopKeys.Contains(kv.Key))
                {
                    string hint = "";
                    if (string.Equals(kv.Key, "controlModifications", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "removeControlModifications", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(objectType, "AxForm", StringComparison.OrdinalIgnoreCase))
                            hint = " On AxForm, modify controls directly via 'updateControls' (controlModifications and removeControlModifications are only for form extensions).";
                    }
                    issues.Add(new ValidationIssue(
                        kv.Key,
                        "Unsupported top-level parameter '" + kv.Key + "' for " + (isCreate ? "create_object" : "update_object")
                        + " on " + objectType + "." + hint,
                        allowedValues: allowedTopKeys.OrderBy(k => k, StringComparer.Ordinal).ToList()));
                }
            }

            // Validate properties dictionary if present.
            if (TryGetKeyIgnoreCase(request, "properties", out object propsRaw) && propsRaw != null)
            {
                if (propsRaw is Dictionary<string, object> propsObjDict)
                {
                    var stringProps = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in propsObjDict)
                    {
                        if (kv.Value is IDictionary || (kv.Value is IEnumerable && !(kv.Value is string)))
                        {
                            issues.Add(new ValidationIssue(
                                "properties." + kv.Key,
                                "Scalar 'properties' entry must be a primitive or string value, not a nested object/array.",
                                "string"));
                            continue;
                        }
                        stringProps[kv.Key] = kv.Value?.ToString();
                    }
                    ValidatePropertiesInternal(contract, stringProps, issues);
                }
                else if (propsRaw is IReadOnlyDictionary<string, string> strDict)
                {
                    ValidatePropertiesInternal(contract, strDict, issues);
                }
                else
                {
                    issues.Add(new ValidationIssue("properties", "'properties' must be a JSON object of key/value pairs.", "object"));
                }
            }

            // Validate typedMetadata if present.
            if (TryGetKeyIgnoreCase(request, "typedMetadata", out object tmRaw) && tmRaw != null)
            {
                if (tmRaw is string tmJson)
                {
                    if (!string.IsNullOrWhiteSpace(tmJson))
                    {
                        var tmRes = ValidateTypedMetadata(objectType, tmJson);
                        issues.AddRange(tmRes.Issues);
                    }
                }
                else if (ToDictionary(tmRaw) is IReadOnlyDictionary<string, object> tmDict)
                {
                    ValidateObjectGraphNode(
                        contract.TypedMetadataSchema.ClrType,
                        tmDict,
                        "typedMetadata",
                        issues,
                        new HashSet<object>(ReferenceEqualityComparer.Instance),
                        isFormRoot: contract.TypedMetadataSchema.ClrType == typeof(AxForm),
                        isQueryRoot: contract.TypedMetadataSchema.ClrType == typeof(AxQuerySimple));
                }
                else
                {
                    issues.Add(new ValidationIssue("typedMetadata", "'typedMetadata' must be a JSON object.", "object"));
                }
            }

            return new SchemaValidationResult(issues);
        }

        public SchemaValidationResult ValidatePropertiesBag(
            string objectType,
            IReadOnlyDictionary<string, string> properties)
        {
            var issues = new List<ValidationIssue>();
            if (string.IsNullOrWhiteSpace(objectType))
            {
                issues.Add(new ValidationIssue("objectType", "objectType is required."));
                return new SchemaValidationResult(issues);
            }

            WriteContractSchema contract;
            try { contract = _schemaProvider.GetWriteContract(objectType); }
            catch (ArgumentException ex)
            {
                issues.Add(new ValidationIssue("objectType", ex.Message));
                return new SchemaValidationResult(issues);
            }

            if (properties != null && properties.Count > 0)
                ValidatePropertiesInternal(contract, properties, issues);

            return new SchemaValidationResult(issues);
        }

        public SchemaValidationResult ValidateTypedMetadata(
            string objectTypeOrClrName,
            string typedMetadataJson)
        {
            var issues = new List<ValidationIssue>();
            Type rootType = _schemaProvider.ResolveMetadataType(objectTypeOrClrName);
            if (rootType == null)
            {
                issues.Add(new ValidationIssue("objectType", "Unknown or unsupported metadata type '" + objectTypeOrClrName + "'."));
                return new SchemaValidationResult(issues);
            }

            if (string.IsNullOrWhiteSpace(typedMetadataJson))
                return SchemaValidationResult.Valid;

            object parsed;
            try
            {
                var serializer = new JavaScriptSerializer
                {
                    MaxJsonLength = int.MaxValue,
                    RecursionLimit = 256
                };
                parsed = serializer.DeserializeObject(typedMetadataJson);
            }
            catch (Exception ex)
            {
                issues.Add(new ValidationIssue("typedMetadata", "Invalid JSON in typedMetadata: " + ex.Message, "object"));
                return new SchemaValidationResult(issues);
            }

            if (!(ToDictionary(parsed) is IReadOnlyDictionary<string, object> rootDict))
            {
                issues.Add(new ValidationIssue("typedMetadata", "typedMetadata must deserialize to a JSON object.", "object"));
                return new SchemaValidationResult(issues);
            }

            return ValidateTypedMetadataNode(rootType, rootDict);
        }

        public SchemaValidationResult ValidateTypedMetadataNode(
            Type rootType,
            IReadOnlyDictionary<string, object> node)
        {
            if (rootType == null) throw new ArgumentNullException(nameof(rootType));
            if (node == null) return SchemaValidationResult.Valid;

            var issues = new List<ValidationIssue>();
            ValidateObjectGraphNode(
                rootType,
                node,
                "typedMetadata",
                issues,
                new HashSet<object>(ReferenceEqualityComparer.Instance),
                isFormRoot: rootType == typeof(AxForm),
                isQueryRoot: rootType == typeof(AxQuerySimple));
            return new SchemaValidationResult(issues);
        }

        // ── Properties Bag Validation ──

        private void ValidatePropertiesInternal(
            WriteContractSchema contract,
            IReadOnlyDictionary<string, string> properties,
            List<ValidationIssue> issues)
        {
            var requestOnly = new HashSet<string>(contract.RequestOnlyPropertyKeys, StringComparer.OrdinalIgnoreCase);

            if (contract.IsExtension)
            {
                ValidateExtensionPropertiesBag(contract, properties, requestOnly, issues);
                return;
            }

            // If objectType is AxEdt and EdtType is provided, validate EdtType value and narrow to that concrete EDT subtype!
            Type effectiveType = contract.TypedMetadataSchema.ClrType;
            if (effectiveType == typeof(AxEdt) && TryGetStringIgnoreCase(properties, "EdtType", out string edtKind)
                && !string.IsNullOrWhiteSpace(edtKind))
            {
                var nodeProbe = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["EdtType"] = edtKind };
                Type resolvedEdt = _schemaProvider.ResolveConcreteType(typeof(AxEdt), nodeProbe, out string edtErr);
                if (resolvedEdt == null)
                {
                    issues.Add(new ValidationIssue("properties.EdtType", edtErr, "string"));
                    return;
                }
                effectiveType = resolvedEdt;
            }

            TypeDefinitionSchema rootDef = _schemaProvider.GetTypeDefinition(effectiveType);

            foreach (var kv in properties)
            {
                string propPath = "properties." + kv.Key;
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    issues.Add(new ValidationIssue("properties", "Property key cannot be empty."));
                    continue;
                }

                if (requestOnly.Contains(kv.Key))
                    continue;

                PropertySchemaMetadata propMeta = null;
                if (!rootDef.TryGetProperty(kv.Key, out propMeta)
                    && !contract.AliasedScalarProperties.TryGetValue(kv.Key, out propMeta))
                {
                    issues.Add(new ValidationIssue(
                        propPath,
                        "Unknown property '" + kv.Key + "' on " + effectiveType.Name + ".",
                        allowedValues: SuggestValidScalarProperties(rootDef, contract.AliasedScalarProperties)));
                    continue;
                }

                if (!propMeta.CanWrite)
                {
                    issues.Add(new ValidationIssue(
                        propPath,
                        "Property '" + propMeta.Name + "' on " + effectiveType.Name + " is read-only and cannot be set."));
                    continue;
                }

                if (propMeta.Kind != PropertySchemaKind.Scalar && propMeta.Kind != PropertySchemaKind.Enum)
                {
                    issues.Add(new ValidationIssue(
                        propPath,
                        "Property '" + propMeta.Name + "' on " + effectiveType.Name + " is a complex " + propMeta.Kind.ToString().ToLowerInvariant()
                        + " (" + propMeta.ClrType.Name + "); pass it in 'typedMetadata' rather than scalar 'properties'.",
                        propMeta.ClrType.Name));
                    continue;
                }

                ValidateScalarOrEnumValue(kv.Value, propMeta, propPath, issues, allowEmptyNullable: true);
            }
        }

        private void ValidateExtensionPropertiesBag(
            WriteContractSchema contract,
            IReadOnlyDictionary<string, string> properties,
            HashSet<string> requestOnly,
            List<ValidationIssue> issues)
        {
            var allowedMods = new HashSet<string>(contract.AllowedExtensionModifications, StringComparer.OrdinalIgnoreCase);
            TypeDefinitionSchema baseDef = contract.BaseTypeSchema?.Root;

            foreach (var kv in properties)
            {
                string propPath = "properties." + kv.Key;
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    issues.Add(new ValidationIssue("properties", "Property key cannot be empty."));
                    continue;
                }

                if (requestOnly.Contains(kv.Key))
                    continue;

                if (allowedMods.Count == 0)
                {
                    issues.Add(new ValidationIssue(
                        propPath,
                        contract.ObjectType + " does not support root property modifications."));
                    continue;
                }

                if (!allowedMods.Contains(kv.Key))
                {
                    issues.Add(new ValidationIssue(
                        propPath,
                        "Property '" + kv.Key + "' cannot be modified by " + contract.ObjectType + ".",
                        allowedValues: allowedMods.OrderBy(m => m, StringComparer.Ordinal).ToList()));
                    continue;
                }

                // Also validate value parseability against the base type's property (or concrete EDT subtype property such as StringSize)!
                PropertySchemaMetadata baseProp = FindBasePropertyMetadata(contract, baseDef, kv.Key);
                if (baseProp != null && (baseProp.Kind == PropertySchemaKind.Scalar || baseProp.Kind == PropertySchemaKind.Enum))
                {
                    ValidateScalarOrEnumValue(kv.Value, baseProp, propPath, issues, allowEmptyNullable: true);
                }
            }
        }

        private PropertySchemaMetadata FindBasePropertyMetadata(
            WriteContractSchema contract,
            TypeDefinitionSchema baseDef,
            string propName)
        {
            if (baseDef != null && baseDef.TryGetProperty(propName, out var direct))
                return direct;

            if (contract.BaseTypeSchema != null)
            {
                if (contract.BaseTypeSchema.ClrType == typeof(AxForm))
                {
                    var designDef = _schemaProvider.GetTypeDefinition(typeof(AxFormDesign));
                    if (designDef.TryGetProperty(propName, out var dp))
                        return dp;
                }
                foreach (var subOpt in contract.BaseTypeSchema.Root.OneOf)
                {
                    var subDef = _schemaProvider.GetTypeDefinition(subOpt.ClrType);
                    if (subDef.TryGetProperty(propName, out var sp))
                        return sp;
                }
            }
            return null;
        }

        // ── Recursive Zero-Truncation typedMetadata Graph Validation ──

        private void ValidateObjectGraphNode(
            Type declaredType,
            IReadOnlyDictionary<string, object> node,
            string path,
            List<ValidationIssue> issues,
            HashSet<object> activeStack,
            bool isFormRoot = false,
            bool isQueryRoot = false,
            bool isQueryDataSource = false)
        {
            if (declaredType == null || node == null) return;
            if (!activeStack.Add(node)) return; // Guard against cyclic JSON object references without any depth limit!

            try
            {
                Type concreteType = _schemaProvider.ResolveConcreteType(declaredType, node, out string resolveError);
                if (concreteType == null)
                {
                    var baseDef = _schemaProvider.GetTypeDefinition(declaredType);
                    issues.Add(new ValidationIssue(
                        path,
                        resolveError,
                        declaredType.Name,
                        baseDef.OneOf.Select(o => o.TypeName).ToList()));
                    return;
                }

                TypeDefinitionSchema def = _schemaProvider.GetTypeDefinition(concreteType);
                bool isFormControl = typeof(AxFormControl).IsAssignableFrom(concreteType);

                foreach (var kv in node)
                {
                    string key = kv.Key;
                    if (string.Equals(key, "$type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(key, "__type", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Ergonomic discriminator keys consumed during concrete type resolution:
                    if (isFormControl && string.Equals(key, "Type", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Value != null && !(kv.Value is string))
                            issues.Add(new ValidationIssue(path + "." + key, "Form control 'Type' must be a string.", "string"));
                        continue;
                    }
                    if (declaredType == typeof(AxEdt) && string.Equals(key, "EdtType", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // AxQuerySimple embedded data sources accept "ChildDataSources" as an alias for nested "DataSources".
                    string lookupKey = isQueryDataSource && string.Equals(key, "ChildDataSources", StringComparison.OrdinalIgnoreCase)
                        ? "DataSources"
                        : key;

                    string childPath = path + "." + key;

                    if (!def.TryGetProperty(lookupKey, out PropertySchemaMetadata propMeta))
                    {
                        issues.Add(new ValidationIssue(
                            childPath,
                            "Unknown property '" + key + "' (not a property of " + concreteType.Name + ").",
                            allowedValues: ListWritableAndPopulatableProperties(def)));
                        continue;
                    }

                    // AxForm.Design.Name is always normalized to "FormDesign" by the platform; allow string values without error.
                    if (concreteType == typeof(AxFormDesign) && string.Equals(propMeta.Name, "Name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Value != null && !(kv.Value is string))
                            issues.Add(new ValidationIssue(childPath, "Property 'Name' on AxFormDesign must be a string.", "string"));
                        continue;
                    }

                    if (!propMeta.AcceptsJsonInput)
                    {
                        issues.Add(new ValidationIssue(
                            childPath,
                            "Property '" + propMeta.Name + "' on " + concreteType.Name + " is read-only and cannot be written."));
                        continue;
                    }

                    ValidatePropertyNodeValue(concreteType, propMeta, kv.Value, childPath, issues, activeStack, isFormRoot, isQueryRoot);
                }
            }
            finally
            {
                activeStack.Remove(node);
            }
        }

        private void ValidatePropertyNodeValue(
            Type ownerType,
            PropertySchemaMetadata propMeta,
            object rawValue,
            string path,
            List<ValidationIssue> issues,
            HashSet<object> activeStack,
            bool isFormRoot,
            bool isQueryRoot)
        {
            if (rawValue == null)
            {
                // Null is allowed for reference types and Nullable<T>, rejected for non-nullable value types!
                if (propMeta.ClrType.IsValueType && Nullable.GetUnderlyingType(propMeta.ClrType) == null)
                {
                    issues.Add(new ValidationIssue(
                        path,
                        "Property '" + propMeta.Name + "' on " + ownerType.Name + " is a non-nullable " + propMeta.ClrType.Name + " and cannot be null.",
                        propMeta.ClrType.Name,
                        propMeta.EnumValues));
                }
                return;
            }

            switch (propMeta.Kind)
            {
                case PropertySchemaKind.Scalar:
                case PropertySchemaKind.Enum:
                    ValidateScalarOrEnumValue(rawValue, propMeta, path, issues, allowEmptyNullable: false);
                    break;

                case PropertySchemaKind.Object:
                case PropertySchemaKind.Polymorphic:
                    if (ToDictionary(rawValue) is IReadOnlyDictionary<string, object> childDict)
                    {
                        ValidateObjectGraphNode(
                            propMeta.TargetClrType,
                            childDict,
                            path,
                            issues,
                            activeStack);
                    }
                    else
                    {
                        issues.Add(new ValidationIssue(
                            path,
                            "Property '" + propMeta.Name + "' on " + ownerType.Name + " expects a JSON object (" + propMeta.TargetClrType?.Name + "), got " + DescribeJsonRuntimeKind(rawValue) + ".",
                            propMeta.TargetClrType?.Name ?? "object"));
                    }
                    break;

                case PropertySchemaKind.Array:
                    if (!TryToObjectList(rawValue, out var items))
                    {
                        issues.Add(new ValidationIssue(
                            path,
                            "Property '" + propMeta.Name + "' on " + ownerType.Name + " expects a JSON array, got " + DescribeJsonRuntimeKind(rawValue) + ".",
                            "array"));
                        return;
                    }

                    bool itemsAreQueryDs = (isQueryRoot && string.Equals(propMeta.Name, "DataSources", StringComparison.OrdinalIgnoreCase))
                        || (typeof(AxQuerySimpleDataSource).IsAssignableFrom(ownerType) && string.Equals(propMeta.Name, "DataSources", StringComparison.OrdinalIgnoreCase));

                    for (int i = 0; i < items.Count; i++)
                    {
                        object entry = items[i];
                        string itemPath = path + "[" + i + "]";
                        if (entry == null)
                        {
                            issues.Add(new ValidationIssue(itemPath, "Collection item cannot be null."));
                            continue;
                        }

                        if (propMeta.ArrayItemKind == PropertySchemaKind.Scalar || propMeta.ArrayItemKind == PropertySchemaKind.Enum)
                        {
                            ValidateArrayPrimitiveItem(entry, propMeta, itemPath, issues);
                        }
                        else if (ToDictionary(entry) is IReadOnlyDictionary<string, object> itemDict)
                        {
                            ValidateObjectGraphNode(
                                propMeta.ArrayItemClrType,
                                itemDict,
                                itemPath,
                                issues,
                                activeStack,
                                isQueryDataSource: itemsAreQueryDs);
                        }
                        else
                        {
                            issues.Add(new ValidationIssue(
                                itemPath,
                                "Array item in '" + propMeta.Name + "' must be a JSON object (" + propMeta.ArrayItemClrType?.Name + "), got " + DescribeJsonRuntimeKind(entry) + ".",
                                propMeta.ArrayItemClrType?.Name ?? "object"));
                        }
                    }
                    break;
            }
        }

        private static void ValidateScalarOrEnumValue(
            object rawValue,
            PropertySchemaMetadata propMeta,
            string path,
            List<ValidationIssue> issues,
            bool allowEmptyNullable)
        {
            if (rawValue is IDictionary || (rawValue is IEnumerable && !(rawValue is string)))
            {
                issues.Add(new ValidationIssue(
                    path,
                    "Expected " + (propMeta.ScalarType ?? propMeta.ClrType.Name) + " value, got " + DescribeJsonRuntimeKind(rawValue) + ".",
                    propMeta.ScalarType ?? propMeta.ClrType.Name,
                    propMeta.EnumValues));
                return;
            }

            Type targetType = Nullable.GetUnderlyingType(propMeta.ClrType) ?? propMeta.ClrType;
            bool isNullable = Nullable.GetUnderlyingType(propMeta.ClrType) != null || !propMeta.ClrType.IsValueType;

            if (rawValue == null)
            {
                if (!isNullable)
                    issues.Add(new ValidationIssue(path, "Value cannot be null.", propMeta.ScalarType ?? targetType.Name, propMeta.EnumValues));
                return;
            }

            if (allowEmptyNullable && isNullable && rawValue is string emptyStr && emptyStr.Length == 0 && targetType != typeof(string) && targetType != typeof(CDataString))
                return;

            if (!MetadataGraphMapper.TryConvertScalarOrEnum(rawValue, targetType, out _, out string convError))
            {
                issues.Add(new ValidationIssue(
                    path,
                    convError,
                    propMeta.ScalarType ?? targetType.Name,
                    propMeta.EnumValues));
            }
        }

        private static void ValidateArrayPrimitiveItem(
            object entry,
            PropertySchemaMetadata propMeta,
            string itemPath,
            List<ValidationIssue> issues)
        {
            Type itemType = propMeta.ArrayItemClrType ?? typeof(object);
            if (!MetadataGraphMapper.TryConvertScalarOrEnum(entry, itemType, out _, out string convError))
            {
                issues.Add(new ValidationIssue(
                    itemPath,
                    convError,
                    propMeta.ArrayItemScalarType ?? itemType.Name,
                    propMeta.EnumValues));
            }
        }

        // ── Utility Helpers ──

        private static IReadOnlyList<string> SuggestValidScalarProperties(
            TypeDefinitionSchema rootDef,
            IReadOnlyDictionary<string, PropertySchemaMetadata> aliases)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in rootDef.Properties.Values)
            {
                if (p.CanWrite && (p.Kind == PropertySchemaKind.Scalar || p.Kind == PropertySchemaKind.Enum))
                    names.Add(p.Name);
            }
            if (aliases != null)
            {
                foreach (string k in aliases.Keys)
                    names.Add(k);
            }
            return names.OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        private static IReadOnlyList<string> ListWritableAndPopulatableProperties(TypeDefinitionSchema def) =>
            def.Properties.Values
                .Where(p => p.AcceptsJsonInput)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

        internal static IReadOnlyDictionary<string, object> ToDictionary(object value)
        {
            if (value is IReadOnlyDictionary<string, object> ro) return ro;
            if (value is Dictionary<string, object> d) return d;
            if (value is IDictionary legacy)
            {
                var copy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (DictionaryEntry de in legacy)
                    if (de.Key != null) copy[Convert.ToString(de.Key, CultureInfo.InvariantCulture)] = de.Value;
                return copy;
            }
            return null;
        }

        internal static bool TryToObjectList(object value, out IReadOnlyList<object> items)
        {
            items = null;
            if (value == null || value is string || value is IDictionary)
                return false;
            if (value is IReadOnlyList<object> roList)
            {
                items = roList;
                return true;
            }
            if (value is IEnumerable enumerable)
            {
                var list = new List<object>();
                foreach (object item in enumerable)
                    list.Add(item);
                items = list;
                return true;
            }
            return false;
        }

        private static bool TryGetKeyIgnoreCase(IReadOnlyDictionary<string, object> dict, string key, out object value)
        {
            value = null;
            if (dict == null) return false;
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

        private static bool TryGetStringIgnoreCase(IReadOnlyDictionary<string, string> dict, string key, out string value)
        {
            value = null;
            if (dict == null) return false;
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

        private static string DescribeJsonRuntimeKind(object value)
        {
            if (value == null) return "null";
            if (value is string) return "string";
            if (value is bool) return "boolean";
            if (value is IDictionary) return "object";
            if (value is IEnumerable) return "array";
            return value.GetType().Name;
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
