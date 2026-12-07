using System;
using System.Collections.Generic;
using System.Reflection;

namespace XppVsCode.Server.ElementTypes
{
    public enum PropertySchemaKind
    {
        Scalar,
        Enum,
        Object,
        Array,
        Polymorphic
    }

    /// <summary>
    /// Complete reflection metadata for a single property on an <c>Ax*</c> CLR class.
    /// Distinguishes writable properties (<see cref="CanWrite"/>), read-only populatable collections
    /// (<see cref="IsReadOnlyPopulatableCollection"/>), read-only pre-initialized sub-objects
    /// (<see cref="IsReadOnlyPopulatableObject"/>), and non-writable read-only scalars (<see cref="IsReadOnlyScalar"/>).
    /// </summary>
    public sealed class PropertySchemaMetadata
    {
        public PropertySchemaMetadata(
            string name,
            PropertyInfo propertyInfo,
            Type clrType,
            PropertySchemaKind kind,
            string scalarType,
            Type targetClrType,
            string refPath,
            PropertySchemaKind? arrayItemKind,
            string arrayItemScalarType,
            Type arrayItemClrType,
            string arrayItemRefPath,
            bool canWrite,
            bool isReadOnlyPopulatableCollection,
            bool isReadOnlyPopulatableObject,
            IReadOnlyList<string> enumValues,
            object defaultValue,
            bool hasAxPropertyAttribute,
            bool hasAxCollectionPropertyAttribute,
            string description)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            PropertyInfo = propertyInfo ?? throw new ArgumentNullException(nameof(propertyInfo));
            ClrType = clrType ?? throw new ArgumentNullException(nameof(clrType));
            Kind = kind;
            ScalarType = scalarType;
            TargetClrType = targetClrType;
            RefPath = refPath;
            ArrayItemKind = arrayItemKind;
            ArrayItemScalarType = arrayItemScalarType;
            ArrayItemClrType = arrayItemClrType;
            ArrayItemRefPath = arrayItemRefPath;
            CanWrite = canWrite;
            IsReadOnlyPopulatableCollection = isReadOnlyPopulatableCollection;
            IsReadOnlyPopulatableObject = isReadOnlyPopulatableObject;
            EnumValues = enumValues;
            DefaultValue = defaultValue;
            HasAxPropertyAttribute = hasAxPropertyAttribute;
            HasAxCollectionPropertyAttribute = hasAxCollectionPropertyAttribute;
            Description = description;
        }

        public string Name { get; }
        public PropertyInfo PropertyInfo { get; }
        public Type ClrType { get; }
        public PropertySchemaKind Kind { get; }
        public string ScalarType { get; }
        public Type TargetClrType { get; }
        public string RefPath { get; }

        public PropertySchemaKind? ArrayItemKind { get; }
        public string ArrayItemScalarType { get; }
        public Type ArrayItemClrType { get; }
        public string ArrayItemRefPath { get; }

        public bool CanWrite { get; }
        public bool IsReadOnlyPopulatableCollection { get; }
        public bool IsReadOnlyPopulatableObject { get; }
        public bool IsReadOnlyScalar => !CanWrite && (Kind == PropertySchemaKind.Scalar || Kind == PropertySchemaKind.Enum);
        public bool AcceptsJsonInput => CanWrite || IsReadOnlyPopulatableCollection || IsReadOnlyPopulatableObject;

        public IReadOnlyList<string> EnumValues { get; }
        public object DefaultValue { get; }
        public bool HasAxPropertyAttribute { get; }
        public bool HasAxCollectionPropertyAttribute { get; }
        public string Description { get; }

        public Dictionary<string, object> ToJsonObject()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);

            if (!CanWrite)
                dict["canWrite"] = false;
            if (IsReadOnlyPopulatableCollection)
                dict["populatableCollection"] = true;
            if (IsReadOnlyPopulatableObject)
                dict["populatableObject"] = true;

            if (Kind == PropertySchemaKind.Array)
            {
                var item = new Dictionary<string, object>(StringComparer.Ordinal);
                if (ArrayItemRefPath != null)
                    item["$ref"] = ArrayItemRefPath;
                else
                    item["type"] = ArrayItemScalarType ?? ArrayItemClrType?.Name ?? "Object";

                if (ArrayItemKind == PropertySchemaKind.Enum && EnumValues != null && EnumValues.Count > 0)
                    item["enumValues"] = EnumValues;
                dict["items"] = item;
            }
            else if (RefPath != null)
            {
                dict["$ref"] = RefPath;
            }
            else if (ScalarType != null)
            {
                dict["type"] = ScalarType;
            }
            else if (TargetClrType != null)
            {
                dict["type"] = TargetClrType.Name;
            }

            if (Kind == PropertySchemaKind.Enum && EnumValues != null && EnumValues.Count > 0)
                dict["enumValues"] = EnumValues;

            if (HasNonTrivialDefault(DefaultValue, Kind, EnumValues))
                dict["default"] = DefaultValue;

            if (!string.IsNullOrEmpty(Description))
                dict["description"] = Description;

            return dict;
        }

        internal static bool HasNonTrivialDefault(object defaultValue, PropertySchemaKind kind, IReadOnlyList<string> enumValues)
        {
            if (defaultValue == null)
                return false;
            if (kind == PropertySchemaKind.Enum && enumValues != null && enumValues.Count > 0)
                return !string.Equals(defaultValue.ToString(), enumValues[0], StringComparison.Ordinal);
            if (defaultValue is bool b)
                return b;
            if (defaultValue is int i)
                return i != 0;
            if (defaultValue is long l)
                return l != 0L;
            if (defaultValue is short s)
                return s != 0;
            if (defaultValue is byte by)
                return by != 0;
            if (defaultValue is double d)
                return d != 0.0;
            if (defaultValue is float f)
                return f != 0f;
            if (defaultValue is decimal dec)
                return dec != 0m;
            if (defaultValue is string str)
                return str.Length > 0;
            return true;
        }
    }

    /// <summary>
    /// One branch in a polymorphic <c>oneOf</c> list, requiring <c>"$type"</c> (or a registered ergonomic discriminator).
    /// </summary>
    public sealed class PolymorphicSubtypeOption
    {
        public PolymorphicSubtypeOption(string typeName, Type clrType, string refPath)
        {
            TypeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
            ClrType = clrType ?? throw new ArgumentNullException(nameof(clrType));
            RefPath = refPath ?? throw new ArgumentNullException(nameof(refPath));
        }

        public string TypeName { get; }
        public Type ClrType { get; }
        public string RefPath { get; }

        public Dictionary<string, object> ToJsonObject() => new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["type"] = TypeName,
            ["$ref"] = RefPath
        };
    }

    /// <summary>
    /// Reusable named schema definition inside <c>$defs</c> for a CLR metadata class (concrete or polymorphic base).
    /// </summary>
    public sealed class TypeDefinitionSchema
    {
        public TypeDefinitionSchema(
            string defKey,
            Type clrType,
            bool isAbstract,
            bool isPolymorphic,
            IReadOnlyDictionary<string, PropertySchemaMetadata> properties,
            IReadOnlyList<PolymorphicSubtypeOption> oneOf,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ergonomicDiscriminators)
        {
            DefKey = defKey ?? throw new ArgumentNullException(nameof(defKey));
            ClrType = clrType ?? throw new ArgumentNullException(nameof(clrType));
            IsAbstract = isAbstract;
            IsPolymorphic = isPolymorphic;
            Properties = properties ?? throw new ArgumentNullException(nameof(properties));
            OneOf = oneOf ?? new PolymorphicSubtypeOption[0];
            ErgonomicDiscriminators = ergonomicDiscriminators
                ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        }

        public string DefKey { get; }
        public Type ClrType { get; }
        public bool IsAbstract { get; }
        public bool IsPolymorphic { get; }
        public IReadOnlyDictionary<string, PropertySchemaMetadata> Properties { get; }
        public IReadOnlyList<PolymorphicSubtypeOption> OneOf { get; }
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ErgonomicDiscriminators { get; }

        public bool TryGetProperty(string name, out PropertySchemaMetadata prop)
        {
            prop = null;
            return !string.IsNullOrWhiteSpace(name) && Properties.TryGetValue(name, out prop);
        }

        public Dictionary<string, object> ToJsonObject()
        {
            var propsJson = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var kv in Properties)
                propsJson[kv.Key] = kv.Value.ToJsonObject();

            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = ClrType.Name,
                ["properties"] = propsJson
            };

            if (IsAbstract)
                dict["isAbstract"] = true;

            if (IsPolymorphic)
            {
                dict["kind"] = "polymorphic";
                dict["discriminator"] = "$type";
                var oneOfList = new List<object>(OneOf.Count);
                foreach (var opt in OneOf)
                    oneOfList.Add(opt.ToJsonObject());
                dict["oneOf"] = oneOfList;

                if (ErgonomicDiscriminators.Count > 0)
                {
                    var ergoJson = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var kv in ErgonomicDiscriminators)
                        ergoJson[kv.Key] = kv.Value;
                    dict["ergonomicDiscriminators"] = ergoJson;
                }
            }

            return dict;
        }
    }

    /// <summary>
    /// Complete, zero-truncation schema document with root <see cref="TypeDefinitionSchema"/> and transitive <c>$defs</c>.
    /// Ready to serialize for <c>xpp_get_object_type_schema</c> and directly consumed by <see cref="ISchemaValidator"/>.
    /// </summary>
    public sealed class TypeSchemaDocument
    {
        private static readonly HashSet<string> InternalAstPropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CompilerMetadata",
            "Conflicts",
            "SourceCode",
            "UnparsableSource",
            "ExposedImage"
        };

        private static readonly HashSet<string> InternalAstRootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AxCompilerMetadata",
            "AxPropertyCollection",
            "AxConflict",
            "AxChangedElementNotFoundConflict",
            "AxDuplicateElementConflict",
            "AxParentNotFoundConflict",
            "AxPropertyConflict",
            "AxSourcePropertyConflict",
            "AxYoursElementConflict"
        };

        public TypeSchemaDocument(
            string requestedType,
            TypeDefinitionSchema root,
            IReadOnlyDictionary<string, TypeDefinitionSchema> defs)
        {
            RequestedType = requestedType ?? throw new ArgumentNullException(nameof(requestedType));
            Root = root ?? throw new ArgumentNullException(nameof(root));
            Defs = defs ?? throw new ArgumentNullException(nameof(defs));
        }

        public string RequestedType { get; }
        public Type ClrType => Root.ClrType;
        public TypeDefinitionSchema Root { get; }
        public IReadOnlyDictionary<string, TypeDefinitionSchema> Defs { get; }

        public Dictionary<string, object> ToJsonObject()
        {
            bool requestedInternalAstRoot = InternalAstRootNames.Contains(Root.ClrType.Name)
                || InternalAstRootNames.Contains(RequestedType);

            // Walk only authorable reachable $defs (excluding internal compiler AST / conflict / GDI subtrees unless explicitly requested as root).
            var reachableDefs = new SortedSet<string>(StringComparer.Ordinal);
            var queue = new Queue<TypeDefinitionSchema>();
            reachableDefs.Add(Root.DefKey);
            queue.Enqueue(Root);

            while (queue.Count > 0)
            {
                var def = queue.Dequeue();
                foreach (var opt in def.OneOf)
                {
                    string key = StripDefPrefix(opt.RefPath);
                    if (key != null && Defs.TryGetValue(key, out var subDef) && reachableDefs.Add(key))
                        queue.Enqueue(subDef);
                }

                foreach (var prop in def.Properties.Values)
                {
                    if (!prop.AcceptsJsonInput)
                        continue;
                    if (!requestedInternalAstRoot && InternalAstPropertyNames.Contains(prop.Name))
                        continue;

                    foreach (string refPath in new[] { prop.RefPath, prop.ArrayItemRefPath })
                    {
                        string key = StripDefPrefix(refPath);
                        if (key != null && Defs.TryGetValue(key, out var targetDef) && reachableDefs.Add(key))
                            queue.Enqueue(targetDef);
                    }
                }
            }

            // Include ancestor definitions already present in Defs so subclasses in $defs can reference base properties via 'extends' without repeating 50+ base control properties 38 times.
            foreach (string existingKey in new List<string>(reachableDefs))
            {
                if (!Defs.TryGetValue(existingKey, out var def)) continue;
                for (Type cur = def.ClrType.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    if (Defs.ContainsKey(cur.Name))
                        reachableDefs.Add(cur.Name);
                }
            }

            var enumDefs = new SortedDictionary<string, object>(StringComparer.Ordinal);
            var rootJson = BuildCompactTypeJson(Root, isRootNode: true, reachableDefs, requestedInternalAstRoot, enumDefs);
            rootJson["$ref"] = "#/$defs/" + Root.DefKey;

            var defsJson = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string defKey in reachableDefs)
            {
                if (!Defs.TryGetValue(defKey, out var def)) continue;
                defsJson[defKey] = BuildCompactTypeJson(def, isRootNode: false, reachableDefs, requestedInternalAstRoot, enumDefs);
            }
            foreach (var enumKv in enumDefs)
            {
                if (!defsJson.ContainsKey(enumKv.Key))
                    defsJson[enumKv.Key] = enumKv.Value;
            }

            rootJson["$defs"] = defsJson;
            return rootJson;
        }

        private Dictionary<string, object> BuildCompactTypeJson(
            TypeDefinitionSchema def,
            bool isRootNode,
            ISet<string> reachableDefs,
            bool includeInternalAstProps,
            IDictionary<string, object> enumDefs)
        {
            TypeDefinitionSchema ancestorDef = null;
            if (!isRootNode)
            {
                for (Type cur = def.ClrType.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    if (reachableDefs.Contains(cur.Name) && Defs.TryGetValue(cur.Name, out var foundAnc))
                    {
                        ancestorDef = foundAnc;
                        break;
                    }
                }
            }

            var propsJson = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var kv in def.Properties)
            {
                var p = kv.Value;
                if (!p.AcceptsJsonInput)
                    continue;
                if (!includeInternalAstProps && InternalAstPropertyNames.Contains(p.Name))
                    continue;
                if (ancestorDef != null && ancestorDef.TryGetProperty(kv.Key, out _))
                    continue;

                propsJson[kv.Key] = BuildCompactPropertyJson(p, enumDefs);
            }

            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = def.ClrType.Name,
                ["properties"] = propsJson
            };

            if (ancestorDef != null)
                dict["extends"] = "#/$defs/" + ancestorDef.DefKey;

            if (def.IsAbstract)
                dict["isAbstract"] = true;

            if (def.IsPolymorphic)
            {
                dict["kind"] = "polymorphic";
                dict["discriminator"] = "$type";
                var oneOfList = new List<object>(def.OneOf.Count);
                foreach (var opt in def.OneOf)
                    oneOfList.Add(opt.ToJsonObject());
                dict["oneOf"] = oneOfList;

                if (def.ErgonomicDiscriminators.Count > 0)
                {
                    var ergoJson = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var kv in def.ErgonomicDiscriminators)
                        ergoJson[kv.Key] = kv.Value;
                    dict["ergonomicDiscriminators"] = ergoJson;
                }
            }

            return dict;
        }

        private static object BuildCompactPropertyJson(PropertySchemaMetadata p, IDictionary<string, object> enumDefs)
        {
            bool hasDesc = !string.IsNullOrEmpty(p.Description);

            if (p.Kind == PropertySchemaKind.Enum && p.TargetClrType != null && p.EnumValues != null && p.EnumValues.Count > 0)
            {
                string enumKey = p.TargetClrType.Name;
                string enumRef = "#/$defs/" + enumKey;
                if (!enumDefs.ContainsKey(enumKey))
                {
                    enumDefs[enumKey] = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["kind"] = "enum",
                        ["enumValues"] = p.EnumValues
                    };
                }
                if (!hasDesc)
                    return enumRef;
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$ref"] = enumRef,
                    ["description"] = p.Description
                };
            }

            if (p.Kind == PropertySchemaKind.Array)
            {
                string itemTarget;
                if (p.ArrayItemRefPath != null)
                {
                    itemTarget = p.ArrayItemRefPath;
                }
                else if (p.ArrayItemKind == PropertySchemaKind.Enum && p.ArrayItemClrType != null && p.EnumValues != null && p.EnumValues.Count > 0)
                {
                    string enumKey = p.ArrayItemClrType.Name;
                    itemTarget = "#/$defs/" + enumKey;
                    if (!enumDefs.ContainsKey(enumKey))
                    {
                        enumDefs[enumKey] = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["kind"] = "enum",
                            ["enumValues"] = p.EnumValues
                        };
                    }
                }
                else
                {
                    itemTarget = p.ArrayItemScalarType ?? p.ArrayItemClrType?.Name ?? "string";
                }

                var arrDict = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["items"] = itemTarget
                };
                if (hasDesc)
                    arrDict["description"] = p.Description;
                return arrDict;
            }

            if (p.RefPath != null)
            {
                if (!hasDesc)
                    return p.RefPath;
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$ref"] = p.RefPath,
                    ["description"] = p.Description
                };
            }

            string scalar = p.ScalarType ?? p.TargetClrType?.Name ?? "string";
            if (!hasDesc)
                return scalar;
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = scalar,
                ["description"] = p.Description
            };
        }

        private static string StripDefPrefix(string refPath) =>
            !string.IsNullOrEmpty(refPath) && refPath.StartsWith("#/$defs/", StringComparison.Ordinal)
                ? refPath.Substring("#/$defs/".Length)
                : null;
    }

    /// <summary>
    /// Full write contract for an authorable <c>objectType</c>: allowed top-level tool keys for create/update,
    /// scalar <c>properties</c> dictionary rules (including aliases and extension modifications), and root <c>typedMetadata</c> schema.
    /// </summary>
    public sealed class WriteContractSchema
    {
        public WriteContractSchema(
            string objectType,
            bool isExtension,
            string baseObjectType,
            IReadOnlyCollection<string> allowedCreateKeys,
            IReadOnlyCollection<string> allowedUpdateKeys,
            IReadOnlyCollection<string> requestOnlyPropertyKeys,
            IReadOnlyDictionary<string, PropertySchemaMetadata> aliasedScalarProperties,
            IReadOnlyCollection<string> allowedExtensionModifications,
            TypeSchemaDocument typedMetadataSchema,
            TypeSchemaDocument baseTypeSchemaOrNull)
        {
            ObjectType = objectType ?? throw new ArgumentNullException(nameof(objectType));
            IsExtension = isExtension;
            BaseObjectType = baseObjectType;
            AllowedCreateKeys = allowedCreateKeys ?? throw new ArgumentNullException(nameof(allowedCreateKeys));
            AllowedUpdateKeys = allowedUpdateKeys ?? throw new ArgumentNullException(nameof(allowedUpdateKeys));
            RequestOnlyPropertyKeys = requestOnlyPropertyKeys ?? new string[0];
            AliasedScalarProperties = aliasedScalarProperties
                ?? new Dictionary<string, PropertySchemaMetadata>(StringComparer.OrdinalIgnoreCase);
            AllowedExtensionModifications = allowedExtensionModifications ?? new string[0];
            TypedMetadataSchema = typedMetadataSchema ?? throw new ArgumentNullException(nameof(typedMetadataSchema));
            BaseTypeSchema = baseTypeSchemaOrNull;
        }

        public string ObjectType { get; }
        public bool IsExtension { get; }
        public string BaseObjectType { get; }
        public IReadOnlyCollection<string> AllowedCreateKeys { get; }
        public IReadOnlyCollection<string> AllowedUpdateKeys { get; }
        public IReadOnlyCollection<string> RequestOnlyPropertyKeys { get; }
        public IReadOnlyDictionary<string, PropertySchemaMetadata> AliasedScalarProperties { get; }
        public IReadOnlyCollection<string> AllowedExtensionModifications { get; }
        public TypeSchemaDocument TypedMetadataSchema { get; }
        public TypeSchemaDocument BaseTypeSchema { get; }

        public Dictionary<string, object> ToJsonObject()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["objectType"] = ObjectType,
                ["isExtension"] = IsExtension,
                ["allowedCreateKeys"] = AllowedCreateKeys,
                ["allowedUpdateKeys"] = AllowedUpdateKeys,
                ["requestOnlyPropertyKeys"] = RequestOnlyPropertyKeys,
                ["typedMetadata"] = TypedMetadataSchema.ToJsonObject()
            };
            if (BaseObjectType != null)
                dict["baseObjectType"] = BaseObjectType;
            if (AllowedExtensionModifications.Count > 0)
                dict["allowedPropertyModifications"] = AllowedExtensionModifications;
            if (AliasedScalarProperties.Count > 0)
            {
                var aliases = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in AliasedScalarProperties)
                    aliases[kv.Key] = kv.Value.ToJsonObject();
                dict["propertyAliases"] = aliases;
            }
            return dict;
        }
    }

    /// <summary>
    /// Reflection-based metadata schema engine with <c>$defs</c> and <c>oneOf</c> support and zero depth truncation.
    /// </summary>
    public interface IMetadataSchemaProvider
    {
        Type ResolveMetadataType(string objectTypeOrClrName);

        TypeSchemaDocument GetTypeSchema(string objectTypeOrClrName);

        TypeSchemaDocument GetTypeSchema(Type clrType);

        string SerializeTypeSchema(string objectTypeOrClrName);

        WriteContractSchema GetWriteContract(string objectType);

        TypeDefinitionSchema GetTypeDefinition(Type clrType);

        IReadOnlyDictionary<string, Type> FormControlClasses { get; }

        Type ResolveConcreteType(Type declaredBaseType, IReadOnlyDictionary<string, object> node, out string error);
    }
}
