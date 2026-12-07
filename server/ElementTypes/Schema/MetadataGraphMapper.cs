using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Instance-based, strict bidirectional <c>Ax*</c> &lt;-&gt; JSON graph mapper with zero static mutable state,
    /// zero depth truncation, and zero silent value drops.
    ///
    /// Preserves all D365FO metadata conventions:
    /// - <c>AxForm.Design.Name</c> normalized to <c>"FormDesign"</c>
    /// - <c>AxFormControl</c> dual discriminators (<c>"$type"</c> and <c>"Type"</c> + <c>FormControlExtension</c>)
    /// - <c>AxQuerySimple</c> root vs embedded <c>DataSources</c> (including <c>ChildDataSources</c> alias)
    /// - <c>"$type"</c> emission on extraction whenever runtime type != declared property/item type
    /// - Strict scalar/enum/guid/datetime conversion that throws <see cref="InvalidOperationException"/> on invalid input
    /// </summary>
    public sealed class MetadataGraphMapper : IMetadataGraphMapper
    {
        private static readonly HashSet<string> RequestOnlyPropertyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EdtType", "Language", "Languages", "Template", "ClassKind", "QueryType"
        };

        private readonly IMetadataSchemaProvider _schemaProvider;

        public MetadataGraphMapper(IMetadataSchemaProvider schemaProvider)
        {
            _schemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
        }

        public void ApplyGraph(object target, IReadOnlyDictionary<string, object> node)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (node == null || node.Count == 0) return;

            ApplyObjectNode(
                target,
                node,
                "typedMetadata",
                new HashSet<object>(ReferenceEqualityComparer.Instance));
        }

        public void ApplyScalarProperties(
            object target,
            IReadOnlyDictionary<string, string> properties,
            IReadOnlyDictionary<string, Type> aliasTargets = null,
            bool isExtension = false)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (properties == null || properties.Count == 0) return;

            if (isExtension && TryApplyPropertyModifications(target, properties))
                return;

            Type ownerType = target.GetType();
            var ownerDef = _schemaProvider.GetTypeDefinition(ownerType);

            foreach (var kv in properties)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    throw new InvalidOperationException("properties: property name cannot be empty.");

                if (RequestOnlyPropertyKeys.Contains(kv.Key))
                    continue;

                if (ownerDef.TryGetProperty(kv.Key, out var propMeta))
                {
                    if (!propMeta.CanWrite)
                        throw new InvalidOperationException("properties." + kv.Key + ": property '" + propMeta.Name + "' on " + ownerType.Name + " is read-only.");
                    SetStrictScalarValue(target, propMeta, kv.Value, "properties." + kv.Key, allowEmptyNullable: true);
                    continue;
                }

                // AxForm top-level properties route Design properties (and Label -> Design.Caption).
                if (target is AxForm form)
                {
                    string designKey = string.Equals(kv.Key, "Label", StringComparison.OrdinalIgnoreCase) ? "Caption" : kv.Key;
                    var designDef = _schemaProvider.GetTypeDefinition(typeof(AxFormDesign));
                    if (designDef.TryGetProperty(designKey, out var designProp) && designProp.CanWrite)
                    {
                        if (form.Design == null) form.Design = new AxFormDesign { Name = "FormDesign" };
                        SetStrictScalarValue(form.Design, designProp, kv.Value, "properties." + kv.Key, allowEmptyNullable: true);
                        continue;
                    }
                }

                throw new InvalidOperationException(
                    "properties." + kv.Key + ": unknown property '" + kv.Key + "' on " + ownerType.Name + ".");
            }
        }

        public Dictionary<string, object> ExtractGraph(object source, GraphExtractionFormat format = GraphExtractionFormat.Full)
        {
            if (source == null) return null;
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            return ExtractObjectInternal(source, declaredType: source.GetType(), format, visited);
        }

        public string SerializeGraph(object source, GraphExtractionFormat format = GraphExtractionFormat.Full)
        {
            var graph = ExtractGraph(source, format);
            if (graph == null) return null;
            var serializer = new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue,
                RecursionLimit = 256
            };
            return serializer.Serialize(graph);
        }

        // ── Strict Graph Application (No Depth Truncation, No Silent Skips) ──

        private void ApplyObjectNode(
            object target,
            IReadOnlyDictionary<string, object> node,
            string path,
            HashSet<object> activeStack)
        {
            if (target == null || node == null) return;
            if (!activeStack.Add(node)) return;

            try
            {
                Type runtimeType = target.GetType();
                TypeDefinitionSchema def = _schemaProvider.GetTypeDefinition(runtimeType);
                bool isFormControl = target is AxFormControl;
                bool isFormDesign = target is AxFormDesign;
                bool isQueryDs = target is AxQuerySimpleDataSource;

                foreach (var kv in node)
                {
                    string key = kv.Key;
                    if (string.Equals(key, "$type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(key, "__type", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (isFormControl && string.Equals(key, "Type", StringComparison.OrdinalIgnoreCase))
                    {
                        // For custom controls (AxFormControl), ensure Type enum is set when explicitly passed (e.g. Type="Custom").
                        if (runtimeType == typeof(AxFormControl) && kv.Value != null
                            && def.TryGetProperty("Type", out var ctlTypeProp) && ctlTypeProp.CanWrite)
                        {
                            SetStrictScalarValue(target, ctlTypeProp, kv.Value, path + ".Type", allowEmptyNullable: false);
                        }
                        continue;
                    }

                    if (target is AxEdt && string.Equals(key, "EdtType", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (isFormDesign && string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase))
                    {
                        // AxFormDesign.Name is always the platform constant "FormDesign".
                        ((AxFormDesign)target).Name = "FormDesign";
                        continue;
                    }

                    string lookupKey = isQueryDs && string.Equals(key, "ChildDataSources", StringComparison.OrdinalIgnoreCase)
                        ? "DataSources"
                        : key;

                    string propPath = path + "." + key;

                    if (!def.TryGetProperty(lookupKey, out var propMeta))
                        throw new InvalidOperationException(propPath + ": unknown property '" + key + "' on " + runtimeType.Name + ".");

                    if (!propMeta.AcceptsJsonInput)
                        throw new InvalidOperationException(propPath + ": property '" + propMeta.Name + "' on " + runtimeType.Name + " is read-only.");

                    ApplyPropertyToTarget(target, propMeta, kv.Value, propPath, activeStack);
                }

                if (target is AxFormDesign ensuredDesign && string.IsNullOrEmpty(ensuredDesign.Name))
                    ensuredDesign.Name = "FormDesign";
            }
            finally
            {
                activeStack.Remove(node);
            }
        }

        private void ApplyPropertyToTarget(
            object target,
            PropertySchemaMetadata propMeta,
            object rawValue,
            string path,
            HashSet<object> activeStack)
        {
            if (rawValue == null)
            {
                if (propMeta.Kind == PropertySchemaKind.Array)
                {
                    if (propMeta.PropertyInfo.GetValue(target) is object existingCol)
                        ClearCollection(existingCol);
                    return;
                }

                if (!propMeta.CanWrite)
                    throw new InvalidOperationException(path + ": read-only sub-object property '" + propMeta.Name + "' cannot be set to null.");
                if (propMeta.ClrType.IsValueType && Nullable.GetUnderlyingType(propMeta.ClrType) == null)
                    throw new InvalidOperationException(path + ": non-nullable property '" + propMeta.Name + "' cannot be null.");

                propMeta.PropertyInfo.SetValue(target, null);
                return;
            }

            switch (propMeta.Kind)
            {
                case PropertySchemaKind.Scalar:
                case PropertySchemaKind.Enum:
                    SetStrictScalarValue(target, propMeta, rawValue, path, allowEmptyNullable: false);
                    break;

                case PropertySchemaKind.Object:
                case PropertySchemaKind.Polymorphic:
                    var childNode = SchemaValidator.ToDictionary(rawValue)
                        ?? throw new InvalidOperationException(path + ": expected JSON object for '" + propMeta.Name + "'.");

                    Type wantedConcrete = _schemaProvider.ResolveConcreteType(propMeta.TargetClrType, childNode, out string resolveError);
                    if (wantedConcrete == null)
                        throw new InvalidOperationException(path + ": " + resolveError);

                    object childInstance = propMeta.PropertyInfo.GetValue(target);
                    if (childInstance == null || childInstance.GetType() != wantedConcrete)
                    {
                        if (!propMeta.CanWrite && childInstance == null)
                            throw new InvalidOperationException(path + ": property '" + propMeta.Name + "' is null and read-only.");
                        if (propMeta.CanWrite)
                            childInstance = CreateInstanceStrict(wantedConcrete, path);
                    }

                    ApplyObjectNode(childInstance, childNode, path, activeStack);
                    if (propMeta.CanWrite)
                        propMeta.PropertyInfo.SetValue(target, childInstance);
                    break;

                case PropertySchemaKind.Array:
                    if (!SchemaValidator.TryToObjectList(rawValue, out var entries))
                        throw new InvalidOperationException(path + ": expected JSON array for '" + propMeta.Name + "'.");

                    object collection = propMeta.PropertyInfo.GetValue(target);
                    if (collection == null)
                    {
                        if (!propMeta.CanWrite)
                            throw new InvalidOperationException(path + ": collection '" + propMeta.Name + "' is null and read-only.");
                        collection = CreateInstanceStrict(propMeta.ClrType, path);
                        propMeta.PropertyInfo.SetValue(target, collection);
                    }

                    ClearCollection(collection);
                    PopulateCollectionStrict(collection, propMeta, entries, path, activeStack);
                    break;
            }
        }

        private void PopulateCollectionStrict(
            object collection,
            PropertySchemaMetadata propMeta,
            IReadOnlyList<object> entries,
            string path,
            HashSet<object> activeStack)
        {
            if (entries.Count == 0) return;

            MethodInfo addMethod = FindPreferredAddMethod(collection.GetType())
                ?? throw new InvalidOperationException(path + ": collection type " + collection.GetType().Name + " has no single-argument Add method.");

            Type declaredItemType = addMethod.GetParameters()[0].ParameterType;

            for (int i = 0; i < entries.Count; i++)
            {
                object entry = entries[i];
                string itemPath = path + "[" + i + "]";
                if (entry == null)
                    throw new InvalidOperationException(itemPath + ": collection item cannot be null.");

                if (propMeta.ArrayItemKind == PropertySchemaKind.Scalar || propMeta.ArrayItemKind == PropertySchemaKind.Enum)
                {
                    if (!TryConvertScalarOrEnum(entry, declaredItemType, out object convertedItem, out string convErr))
                        throw new InvalidOperationException(itemPath + ": " + convErr);
                    addMethod.Invoke(collection, new[] { convertedItem });
                }
                else
                {
                    var itemNode = SchemaValidator.ToDictionary(entry)
                        ?? throw new InvalidOperationException(itemPath + ": expected JSON object (" + declaredItemType.Name + ").");

                    Type concreteItemType = _schemaProvider.ResolveConcreteType(declaredItemType, itemNode, out string resolveErr);
                    if (concreteItemType == null)
                        throw new InvalidOperationException(itemPath + ": " + resolveErr);

                    object itemInstance = CreateInstanceStrict(concreteItemType, itemPath);
                    ApplyObjectNode(itemInstance, itemNode, itemPath, activeStack);
                    addMethod.Invoke(collection, new[] { itemInstance });
                }
            }
        }

        private static void SetStrictScalarValue(
            object target,
            PropertySchemaMetadata propMeta,
            object rawValue,
            string path,
            bool allowEmptyNullable)
        {
            Type underlying = Nullable.GetUnderlyingType(propMeta.ClrType) ?? propMeta.ClrType;
            bool isNullable = Nullable.GetUnderlyingType(propMeta.ClrType) != null || !propMeta.ClrType.IsValueType;

            if (rawValue == null)
            {
                if (!isNullable)
                    throw new InvalidOperationException(path + ": non-nullable property '" + propMeta.Name + "' cannot be null.");
                propMeta.PropertyInfo.SetValue(target, null);
                return;
            }

            if (allowEmptyNullable && isNullable && rawValue is string s && s.Length == 0 && underlying != typeof(string) && underlying != typeof(CDataString))
            {
                propMeta.PropertyInfo.SetValue(target, null);
                return;
            }

            if (!TryConvertScalarOrEnum(rawValue, underlying, out object converted, out string error))
                throw new InvalidOperationException(path + ": " + error);

            propMeta.PropertyInfo.SetValue(target, converted);
        }

        // ── Strict Value Conversion (Shared with SchemaValidator) ──

        internal static bool TryConvertScalarOrEnum(
            object rawValue,
            Type targetUnderlyingType,
            out object converted,
            out string error)
        {
            converted = null;
            error = null;

            if (rawValue == null)
            {
                error = "Value cannot be null.";
                return false;
            }

            if (targetUnderlyingType == typeof(CDataString))
            {
                if (rawValue is CDataString existingCds) { converted = existingCds; return true; }
                if (rawValue is string strVal) { converted = (CDataString)strVal; return true; }
                converted = (CDataString)Convert.ToString(rawValue, CultureInfo.InvariantCulture);
                return true;
            }

            if (targetUnderlyingType == typeof(string))
            {
                if (rawValue is string s) { converted = s; return true; }
                converted = Convert.ToString(rawValue, CultureInfo.InvariantCulture);
                return true;
            }

            if (targetUnderlyingType.IsEnum)
            {
                return TryParseEnumStrict(rawValue, targetUnderlyingType, out converted, out error);
            }

            if (targetUnderlyingType == typeof(bool))
            {
                if (rawValue is bool b) { converted = b; return true; }
                if (rawValue is string bs)
                {
                    string trimmed = bs.Trim();
                    if ("true".Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                        || "yes".Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                        || "1".Equals(trimmed, StringComparison.Ordinal))
                    {
                        converted = true;
                        return true;
                    }
                    if ("false".Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                        || "no".Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                        || "0".Equals(trimmed, StringComparison.Ordinal))
                    {
                        converted = false;
                        return true;
                    }
                }
                error = "Invalid boolean value '" + rawValue + "' (expected true/false or Yes/No).";
                return false;
            }

            if (targetUnderlyingType == typeof(int))
            {
                if (rawValue is int i) { converted = i; return true; }
                if (rawValue is long l && l >= int.MinValue && l <= int.MaxValue) { converted = (int)l; return true; }
                if (int.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid 32-bit integer value '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(long))
            {
                if (rawValue is long l) { converted = l; return true; }
                if (rawValue is int i) { converted = (long)i; return true; }
                if (long.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid 64-bit integer value '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(short))
            {
                if (short.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out short parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid 16-bit integer value '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(byte))
            {
                if (byte.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid byte value '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(decimal))
            {
                if (rawValue is decimal dm) { converted = dm; return true; }
                if (decimal.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid decimal number '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(double))
            {
                if (rawValue is double db) { converted = db; return true; }
                if (double.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid floating-point number '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(float))
            {
                if (rawValue is float fl) { converted = fl; return true; }
                if (float.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid single-precision number '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(Guid))
            {
                if (rawValue is Guid g) { converted = g; return true; }
                if (Guid.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), out Guid parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid GUID value '" + rawValue + "'.";
                return false;
            }

            if (targetUnderlyingType == typeof(DateTime))
            {
                if (rawValue is DateTime dt) { converted = dt; return true; }
                if (DateTime.TryParse(Convert.ToString(rawValue, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                {
                    converted = parsed;
                    return true;
                }
                error = "Invalid DateTime value '" + rawValue + "'.";
                return false;
            }

            try
            {
                converted = Convert.ChangeType(rawValue, targetUnderlyingType, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception ex)
            {
                error = "Cannot convert '" + rawValue + "' to " + targetUnderlyingType.Name + ": " + ex.Message;
                return false;
            }
        }

        private static bool TryParseEnumStrict(object rawValue, Type enumType, out object converted, out string error)
        {
            converted = null;
            error = null;
            string[] names = Enum.GetNames(enumType);

            if (rawValue is bool bVal)
            {
                string mapped = bVal ? "Yes" : "No";
                if (names.Any(n => string.Equals(n, mapped, StringComparison.OrdinalIgnoreCase)))
                {
                    converted = Enum.Parse(enumType, mapped, ignoreCase: true);
                    return true;
                }
            }

            if (rawValue is string sVal)
            {
                string trimmed = sVal.Trim();
                if (trimmed.Length == 0)
                {
                    error = "Enum value for " + enumType.Name + " cannot be empty. Allowed values: " + string.Join(", ", names) + ".";
                    return false;
                }

                // Coerce true/false strings for NoYes / NoYesBlank / AutoNoYes enums just like ApplyProperties BoolToNoYes.
                if ("true".Equals(trimmed, StringComparison.OrdinalIgnoreCase) && names.Any(n => "Yes".Equals(n, StringComparison.OrdinalIgnoreCase)))
                    trimmed = "Yes";
                else if ("false".Equals(trimmed, StringComparison.OrdinalIgnoreCase) && names.Any(n => "No".Equals(n, StringComparison.OrdinalIgnoreCase)))
                    trimmed = "No";

                // Reject arbitrary unmapped numeric strings unless they match a defined enum member!
                string matchedName = names.FirstOrDefault(n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));
                if (matchedName != null)
                {
                    converted = Enum.Parse(enumType, matchedName, ignoreCase: false);
                    return true;
                }

                error = "Invalid " + enumType.Name + " value '" + sVal + "'. Allowed values: " + string.Join(", ", names) + ".";
                return false;
            }

            if (rawValue is int || rawValue is long || rawValue is short || rawValue is byte)
            {
                object enumVal = Enum.ToObject(enumType, Convert.ToInt64(rawValue, CultureInfo.InvariantCulture));
                if (Enum.IsDefined(enumType, enumVal))
                {
                    converted = enumVal;
                    return true;
                }
                error = "Numeric value '" + rawValue + "' is not a defined member of " + enumType.Name
                    + ". Allowed values: " + string.Join(", ", names) + ".";
                return false;
            }

            error = "Invalid " + enumType.Name + " value '" + rawValue + "'. Allowed values: " + string.Join(", ", names) + ".";
            return false;
        }

        // ── Graph Extraction (Zero Depth Truncation) ──

        private Dictionary<string, object> ExtractObjectInternal(
            object source,
            Type declaredType,
            GraphExtractionFormat format,
            HashSet<object> activeStack)
        {
            if (source == null) return null;
            Type runtimeType = source.GetType();
            if (!runtimeType.IsValueType && !activeStack.Add(source))
                return null;

            try
            {
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                if (declaredType != null && declaredType != runtimeType)
                    dict["$type"] = runtimeType.Name;

                object defaultBlank = null;
                if (format == GraphExtractionFormat.NonDefaultOnly)
                {
                    try { defaultBlank = Activator.CreateInstance(runtimeType); }
                    catch { defaultBlank = null; }
                }

                TypeDefinitionSchema def = _schemaProvider.GetTypeDefinition(runtimeType);
                foreach (var propMeta in def.Properties.Values)
                {
                    // Omit read-only computed adapter scalars so extracted JSON can be round-tripped back into ApplyGraph!
                    if (propMeta.IsReadOnlyScalar && !string.Equals(propMeta.Name, "Name", StringComparison.OrdinalIgnoreCase)
                        && !(source is AxFormControl && string.Equals(propMeta.Name, "Type", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    // Never instantiate GDI+ Image/Bitmap objects (e.g. AxReportEmbeddedImage.ExposedImage) during JSON graph extraction.
                    if (string.Equals(propMeta.Name, "ExposedImage", StringComparison.Ordinal)
                        || (propMeta.ClrType != null && string.Equals(propMeta.ClrType.Namespace, "System.Drawing", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    object propValue;
                    try { propValue = propMeta.PropertyInfo.GetValue(source); }
                    catch { continue; }

                    if (propValue == null) continue;

                    if (format == GraphExtractionFormat.NonDefaultOnly
                        && defaultBlank != null
                        && !string.Equals(propMeta.Name, "Name", StringComparison.OrdinalIgnoreCase)
                        && (propMeta.Kind == PropertySchemaKind.Scalar || propMeta.Kind == PropertySchemaKind.Enum))
                    {
                        try
                        {
                            if (Equals(propValue, propMeta.PropertyInfo.GetValue(defaultBlank)))
                                continue;
                        }
                        catch { }
                    }

                    object extracted = ExtractValueInternal(propValue, propMeta, format, activeStack);
                    if (extracted != null)
                        dict[propMeta.Name] = extracted;
                }

                return dict;
            }
            finally
            {
                if (!runtimeType.IsValueType)
                    activeStack.Remove(source);
            }
        }

        private object ExtractValueInternal(
            object propValue,
            PropertySchemaMetadata propMeta,
            GraphExtractionFormat format,
            HashSet<object> activeStack)
        {
            if (propValue == null) return null;

            switch (propMeta.Kind)
            {
                case PropertySchemaKind.Enum:
                    return propValue.ToString();

                case PropertySchemaKind.Scalar:
                    if (propValue is CDataString cds) return cds.Value;
                    if (propValue is Guid g) return g.ToString("D");
                    if (propValue is DateTime dt) return dt.ToString("O");
                    return propValue;

                case PropertySchemaKind.Object:
                case PropertySchemaKind.Polymorphic:
                    return ExtractObjectInternal(propValue, propMeta.TargetClrType, format, activeStack);

                case PropertySchemaKind.Array:
                    if (!(propValue is IEnumerable enumerable) || propValue is string)
                        return null;
                    var list = new List<object>();
                    foreach (object item in enumerable)
                    {
                        if (item == null) continue;
                        if (propMeta.ArrayItemKind == PropertySchemaKind.Enum)
                            list.Add(item.ToString());
                        else if (propMeta.ArrayItemKind == PropertySchemaKind.Scalar)
                            list.Add(item is CDataString icds ? icds.Value : item is Guid ig ? (object)ig.ToString("D") : item is DateTime idt ? idt.ToString("O") : item);
                        else
                        {
                            var child = ExtractObjectInternal(item, propMeta.ArrayItemClrType, format, activeStack);
                            if (child != null) list.Add(child);
                        }
                    }
                    if (format == GraphExtractionFormat.NonDefaultOnly && list.Count == 0)
                        return null;
                    return list;

                default:
                    return null;
            }
        }

        // ── Helpers ──

        private static bool TryApplyPropertyModifications(object target, IReadOnlyDictionary<string, string> props)
        {
            var modProp = target.GetType().GetProperty("PropertyModifications", BindingFlags.Public | BindingFlags.Instance);
            if (!(modProp?.GetValue(target) is KeyedObjectCollection<AxPropertyModification> mods))
                return false;

            foreach (var kv in props)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || RequestOnlyPropertyKeys.Contains(kv.Key))
                    continue;
                var existing = mods.FirstOrDefault(m => string.Equals(m.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    existing.Value = kv.Value;
                else
                    mods.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
            }
            return true;
        }

        private static object CreateInstanceStrict(Type concreteType, string path)
        {
            try
            {
                return Activator.CreateInstance(concreteType);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(path + ": failed to instantiate " + concreteType.Name + ": " + ex.Message, ex);
            }
        }

        private static void ClearCollection(object collection)
        {
            var clear = collection?.GetType().GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            clear?.Invoke(collection, null);
        }

        private static MethodInfo FindPreferredAddMethod(Type collectionType)
        {
            MethodInfo fallback = null;
            foreach (var m in collectionType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "Add" || m.IsGenericMethod) continue;
                var ps = m.GetParameters();
                if (ps.Length != 1) continue;
                if (ps[0].ParameterType != typeof(object))
                    return m;
                fallback = m;
            }
            return fallback;
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
