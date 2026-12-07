using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Complete reflection-based metadata schema engine over <c>Microsoft.Dynamics.AX.Metadata.dll</c>
    /// and <c>Microsoft.Dynamics.AX.Metadata.Core.dll</c> with <c>$defs</c> + <c>oneOf</c> and ZERO depth truncation.
    /// </summary>
    public sealed class MetadataSchemaProvider : IMetadataSchemaProvider
    {
        // Conceptual polymorphic base classes in MetaModel whose CLR IsAbstract flag is false only for XML serialization,
        // so callers must still supply "$type" (or a registered ergonomic discriminator such as AxFormControl.Type).
        private static readonly HashSet<string> ConceptualPolymorphicBases = new HashSet<string>(StringComparer.Ordinal)
        {
            "AxFormControl",
            "AxFormControlWithChildren",
            "AxFormContainerControl",
            "AxFormContainerControlWithDataSource",
            "AxFormControlExtensionComponent",
            "AxSecurityPolicyConstrainedEntity",
            "AxDataEntityViewField",
            "AxDataEntityViewUnmappedField",
            "AxAggregateDataEntityField",
            "AxAggregateDataEntityUnMappedField",
            "AxDataEntityViewRelationConstraint",
            "AxDataEntityViewRelationConstraintBase",
            "AxAggregateDataEntityRelationConstraint",
            "AxViewRelationConstraint",
            "AxViewFieldComputed",
            "AxQuerySimpleDataSource",
            "AxDimensionHierarchyBase",
            "AxHavingPredicateBase",
            "AxDataEntityViewKeyBase",
            "AxDataEntityViewReference",
            "AxDataEntityViewRelationBase",
            "AxAggregateCalculatedMeasureBaseTemplate",
            "AxReportDesign",
            "AxReportDataRegion",
            "AxReportChart",
            "AxReportData",
            "AxReportDataItem",
            "AxReportFieldGroup",
            "AxReportGrouping",
            "AxReportItem",
            "AxReportParameterBase",
            "AxReportParameterDefault",
            "AxReportParameterValue",
            "AxReportDrillthroughActionBase",
            "AxReportTemplate",
            "AxReportTemplateItem",
            "AxReportStyleTemplate",
            "AxReportChartStyleTemplate",
            "AxReportDataSetFieldGroupBase",
            "AxCompilerType",
            "AxConflict",
            "AxYoursElementConflict",
            "AxPropertyChangedBase",
            "AxDataEntityViewBase",
        };

        private static readonly string[] CanonicalNamespaces =
        {
            "Microsoft.Dynamics.AX.Metadata.MetaModel",
            "Microsoft.Dynamics.AX.Metadata.MetaModel.Extensions",
            "Microsoft.Dynamics.AX.Metadata.Core.MetaModel",
        };

        private static readonly string[] BaseCreateKeys =
        {
            "objectType", "objectName", "modelName", "typedMetadata", "properties",
            "declaration", "methods", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension"
        };

        private static readonly string[] BaseUpdateKeys =
        {
            "objectType", "objectName", "modelName", "typedMetadata", "properties",
            "declaration", "methods", "removeMethodNames", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension"
        };

        // Legacy incremental keys currently accepted per objectType during Phase 3 migration when no handler overrides them.
        private static readonly IReadOnlyDictionary<string, string[]> BuiltInCreateIncrementalKeys =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["AxTable"] = new[] { "fields", "indexes", "fieldGroups", "relations" },
                ["AxTableExtension"] = new[] { "fields", "indexes", "fieldGroups", "relations" },
                ["AxEnum"] = new[] { "enumValues" },
                ["AxEnumExtension"] = new[] { "enumValues" },
                ["AxForm"] = new[] { "dataSources", "controls", "parts", "nodeMethods" },
                ["AxFormExtension"] = new[] { "dataSources", "controls", "controlModifications" },
                ["AxQuery"] = new[] { "dataSources" },
                ["AxQuerySimple"] = new[] { "dataSources" },
                ["AxSecurityPrivilege"] = new[] { "entryPoints", "dataEntityPermissions" },
                ["AxSecurityDuty"] = new[] { "privileges" },
                ["AxSecurityDutyExtension"] = new[] { "privileges" },
                ["AxSecurityRole"] = new[] { "duties", "privileges" },
                ["AxSecurityRoleExtension"] = new[] { "duties", "privileges" },
                ["AxDataEntityViewExtension"] = new[] { "entityFields", "skipStagingTable" },
                ["AxMenu"] = new[] { "menuElements" },
                ["AxMenuExtension"] = new[] { "menuElements" },
            };

        private static readonly IReadOnlyDictionary<string, string[]> BuiltInUpdateIncrementalKeys =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["AxTable"] = new[] { "fields", "updateFields", "removeFields", "indexes", "removeIndexes", "fieldGroups", "removeFieldGroups", "relations", "removeRelations" },
                ["AxTableExtension"] = new[] { "fields", "updateFields", "removeFields", "indexes", "removeIndexes", "fieldGroups", "removeFieldGroups", "relations", "removeRelations" },
                ["AxEnum"] = new[] { "enumValues" },
                ["AxEnumExtension"] = new[] { "enumValues" },
                ["AxForm"] = new[] { "dataSources", "updateDataSources", "removeDataSources", "controls", "updateControls", "removeControls", "parts", "removeParts", "nodeMethods", "removeNodeMethods" },
                ["AxFormExtension"] = new[] { "dataSources", "controls", "updateControls", "removeControls", "controlModifications", "removeControlModifications" },
                ["AxQuery"] = new[] { "dataSources" },
                ["AxQuerySimple"] = new[] { "dataSources" },
                ["AxSecurityPrivilege"] = new[] { "entryPoints", "dataEntityPermissions", "removeSecurityItems" },
                ["AxSecurityDuty"] = new[] { "privileges", "removeSecurityItems" },
                ["AxSecurityDutyExtension"] = new[] { "privileges", "removeSecurityItems" },
                ["AxSecurityRole"] = new[] { "duties", "privileges", "removeSecurityItems" },
                ["AxSecurityRoleExtension"] = new[] { "duties", "privileges", "removeSecurityItems" },
                ["AxDataEntityViewExtension"] = new[] { "entityFields", "skipStagingTable" },
                ["AxMenu"] = new[] { "menuElements" },
                ["AxMenuExtension"] = new[] { "menuElements" },
            };

        private readonly IElementTypeRegistry _registry;
        private readonly ExtensionModificationCatalog _extensionCatalog;
        private readonly Dictionary<string, Type> _typesByLookupName;
        private readonly Type[] _canonicalClasses;
        private readonly IReadOnlyDictionary<string, Type> _formControlClasses;
        private readonly IReadOnlyDictionary<string, Type> _edtTypeClasses;
        private readonly ConcurrentDictionary<Type, TypeDefinitionSchema> _typeDefinitions = new ConcurrentDictionary<Type, TypeDefinitionSchema>();
        private readonly ConcurrentDictionary<Type, TypeSchemaDocument> _typeDocuments = new ConcurrentDictionary<Type, TypeSchemaDocument>();
        private readonly ConcurrentDictionary<string, WriteContractSchema> _writeContracts = new ConcurrentDictionary<string, WriteContractSchema>(StringComparer.OrdinalIgnoreCase);

        public MetadataSchemaProvider(
            IElementTypeRegistry registry = null,
            ExtensionModificationCatalog extensionCatalog = null)
        {
            _registry = registry ?? new ElementTypeRegistry();
            _extensionCatalog = extensionCatalog ?? new ExtensionModificationCatalog();

            var metadataAsm = typeof(AxTable).Assembly;
            var coreAsm = typeof(NoYes).Assembly;
            var allTypes = SafeGetTypes(metadataAsm).Concat(SafeGetTypes(coreAsm))
                .Where(t => t != null && t.IsPublic && t.IsClass)
                .ToArray();

            _canonicalClasses = allTypes
                .Where(t => CanonicalNamespaces.Contains(t.Namespace, StringComparer.Ordinal))
                .ToArray();

            _typesByLookupName = BuildTypeLookup(allTypes, _canonicalClasses);
            _formControlClasses = BuildFormControlMap(_canonicalClasses);
            _edtTypeClasses = BuildEdtTypeMap(_canonicalClasses);
        }

        public IReadOnlyDictionary<string, Type> FormControlClasses => _formControlClasses;

        public Type ResolveMetadataType(string objectTypeOrClrName)
        {
            if (string.IsNullOrWhiteSpace(objectTypeOrClrName)) return null;
            string key = objectTypeOrClrName.Trim();

            if (_registry.TryGet(key, out var handler) && handler.ClrType != null && key.Equals(handler.ObjectType, StringComparison.OrdinalIgnoreCase))
                return handler.ClrType;

            if (_typesByLookupName.TryGetValue(key, out Type found))
                return found;

            if (_registry.TryGetProviderMapping(key, out var mapping))
                return mapping.ElementClrType;

            return null;
        }

        public TypeSchemaDocument GetTypeSchema(string objectTypeOrClrName)
        {
            Type clrType = ResolveMetadataType(objectTypeOrClrName);
            if (clrType == null)
                throw new ArgumentException("Unknown or unsupported metadata type '" + objectTypeOrClrName + "'.", nameof(objectTypeOrClrName));
            return GetTypeSchema(clrType);
        }

        public TypeSchemaDocument GetTypeSchema(Type clrType)
        {
            if (clrType == null) throw new ArgumentNullException(nameof(clrType));
            return _typeDocuments.GetOrAdd(clrType, BuildTypeSchemaDocument);
        }

        public string SerializeTypeSchema(string objectTypeOrClrName)
        {
            var doc = GetTypeSchema(objectTypeOrClrName);
            var serializer = new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue,
                RecursionLimit = 256
            };
            return serializer.Serialize(doc.ToJsonObject());
        }

        public TypeDefinitionSchema GetTypeDefinition(Type clrType)
        {
            if (clrType == null) throw new ArgumentNullException(nameof(clrType));
            return _typeDefinitions.GetOrAdd(clrType, BuildSingleTypeDefinition);
        }

        public WriteContractSchema GetWriteContract(string objectType)
        {
            if (string.IsNullOrWhiteSpace(objectType))
                throw new ArgumentNullException(nameof(objectType));

            return _writeContracts.GetOrAdd(objectType.Trim(), BuildWriteContract);
        }

        public Type ResolveConcreteType(Type declaredBaseType, IReadOnlyDictionary<string, object> node, out string error)
        {
            error = null;
            if (declaredBaseType == null)
            {
                error = "Target metadata type is unknown.";
                return null;
            }

            string explicitType = ReadStringIgnoreCase(node, "$type") ?? ReadStringIgnoreCase(node, "__type");
            if (!string.IsNullOrWhiteSpace(explicitType))
            {
                string trimmed = explicitType.Trim();
                Type resolved = ResolveMetadataType(trimmed);
                if (resolved == null || !declaredBaseType.IsAssignableFrom(resolved))
                {
                    error = "\"$type\": \"" + trimmed + "\" is not a valid " + declaredBaseType.Name
                        + ". Allowed concrete types: " + string.Join(", ", ListAllowedConcreteNames(declaredBaseType)) + ".";
                    return null;
                }
                if (resolved.IsAbstract)
                {
                    error = "\"$type\": \"" + trimmed + "\" is abstract. Allowed concrete types: "
                        + string.Join(", ", ListAllowedConcreteNames(resolved)) + ".";
                    return null;
                }
                return resolved;
            }

            // Ergonomic discriminator 1: AxFormControl "Type" (e.g. "Grid", "String", "Custom").
            if (typeof(AxFormControl).IsAssignableFrom(declaredBaseType))
            {
                string controlType = ReadStringIgnoreCase(node, "Type");
                if (!string.IsNullOrWhiteSpace(controlType))
                {
                    if (_formControlClasses.TryGetValue(controlType.Trim(), out Type ctlClass)
                        && declaredBaseType.IsAssignableFrom(ctlClass))
                    {
                        return ctlClass;
                    }
                    error = "Form control Type '" + controlType + "' is not valid for " + declaredBaseType.Name
                        + ". Allowed Type values: " + string.Join(", ", _formControlClasses.Keys) + ".";
                    return null;
                }
            }

            // Ergonomic discriminator 2: AxEdt "EdtType" (e.g. "String", "Enum", "Real", "UtcDateTime").
            if (typeof(AxEdt).IsAssignableFrom(declaredBaseType) && declaredBaseType == typeof(AxEdt))
            {
                string edtType = ReadStringIgnoreCase(node, "EdtType");
                if (!string.IsNullOrWhiteSpace(edtType))
                {
                    if (_edtTypeClasses.TryGetValue(edtType.Trim(), out Type edtClass))
                        return edtClass;
                    error = "EdtType '" + edtType + "' is not valid. Allowed EdtType values: "
                        + string.Join(", ", _edtTypeClasses.Keys) + ".";
                    return null;
                }
            }

            if (RequiresExplicitDiscriminator(declaredBaseType))
            {
                string hint = typeof(AxFormControl).IsAssignableFrom(declaredBaseType)
                    ? " (or \"Type\": one of " + string.Join(", ", _formControlClasses.Keys) + ")"
                    : declaredBaseType == typeof(AxEdt)
                        ? " (or \"EdtType\": one of " + string.Join(", ", _edtTypeClasses.Keys) + ")"
                        : "";
                error = declaredBaseType.Name + " requires \"$type\"" + hint
                    + " specifying a concrete type: one of " + string.Join(", ", ListAllowedConcreteNames(declaredBaseType)) + ".";
                return null;
            }

            return declaredBaseType;
        }

        // ── Internal Schema Construction (Worklist / Zero Depth Truncation) ──

        private TypeSchemaDocument BuildTypeSchemaDocument(Type rootType)
        {
            var rootDef = GetTypeDefinition(rootType);
            var defs = new SortedDictionary<string, TypeDefinitionSchema>(StringComparer.Ordinal);
            var visited = new HashSet<Type>();
            var queue = new Queue<Type>();

            visited.Add(rootType);
            queue.Enqueue(rootType);

            while (queue.Count > 0)
            {
                Type current = queue.Dequeue();
                TypeDefinitionSchema def = GetTypeDefinition(current);
                defs[def.DefKey] = def;

                foreach (var sub in def.OneOf)
                {
                    if (visited.Add(sub.ClrType))
                        queue.Enqueue(sub.ClrType);
                }

                foreach (var prop in def.Properties.Values)
                {
                    if ((prop.Kind == PropertySchemaKind.Object || prop.Kind == PropertySchemaKind.Polymorphic)
                        && prop.TargetClrType != null
                        && visited.Add(prop.TargetClrType))
                    {
                        queue.Enqueue(prop.TargetClrType);
                    }
                    else if (prop.Kind == PropertySchemaKind.Array
                        && (prop.ArrayItemKind == PropertySchemaKind.Object || prop.ArrayItemKind == PropertySchemaKind.Polymorphic)
                        && prop.ArrayItemClrType != null
                        && visited.Add(prop.ArrayItemClrType))
                    {
                        queue.Enqueue(prop.ArrayItemClrType);
                    }
                }
            }

            return new TypeSchemaDocument(
                rootType.Name,
                rootDef,
                new ReadOnlyDictionary<string, TypeDefinitionSchema>(defs));
        }

        private TypeDefinitionSchema BuildSingleTypeDefinition(Type clrType)
        {
            string defKey = ComputeDefKey(clrType);
            var concreteSubs = GetConcreteSubclasses(clrType);
            bool isPolymorphic = clrType.IsAbstract || concreteSubs.Count > 0;

            // Instantiate locally per BuildSingleTypeDefinition call so mutable CLR instances are never shared across threads.
            object defaultInstance = CreateFreshDefaultInstance(clrType);
            var propsDict = new Dictionary<string, PropertySchemaMetadata>(StringComparer.OrdinalIgnoreCase);

            foreach (PropertyInfo prop in GetMostDerivedPublicProperties(clrType))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    continue;
                if (prop.Name == "Owner")
                    continue;
                // Skip MetaElementNode.Parent back-pointers while keeping real string Parent properties on extension items!
                if (prop.Name == "Parent" && typeof(IMetaElementNode).IsAssignableFrom(prop.PropertyType))
                    continue;

                var meta = BuildPropertyMetadata(prop, defaultInstance);
                if (meta != null)
                    propsDict[meta.Name] = meta;
            }

            var oneOf = new List<PolymorphicSubtypeOption>();
            var ergonomic = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            if (isPolymorphic)
            {
                // Include the base class itself in oneOf when it is a valid concrete runtime option (e.g. AxFormControl for Custom controls,
                // AxTableRelation, AxQuerySimpleEmbeddedDataSource, AxQuerySimpleDataSourceField).
                if (!clrType.IsAbstract && (!ConceptualPolymorphicBases.Contains(clrType.Name) || clrType == typeof(AxFormControl)))
                {
                    oneOf.Add(new PolymorphicSubtypeOption(clrType.Name, clrType, "#/$defs/" + defKey));
                }

                foreach (Type sub in concreteSubs)
                {
                    if (ConceptualPolymorphicBases.Contains(sub.Name) && sub != typeof(AxFormControl))
                        continue;
                    string subKey = ComputeDefKey(sub);
                    oneOf.Add(new PolymorphicSubtypeOption(sub.Name, sub, "#/$defs/" + subKey));
                }

                if (typeof(AxFormControl).IsAssignableFrom(clrType))
                {
                    var typeMap = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in _formControlClasses)
                    {
                        if (clrType.IsAssignableFrom(kv.Value))
                            typeMap[kv.Key] = kv.Value.Name;
                    }
                    if (typeMap.Count > 0)
                        ergonomic["Type"] = new ReadOnlyDictionary<string, string>(typeMap);
                }
                else if (clrType == typeof(AxEdt))
                {
                    var edtMap = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in _edtTypeClasses)
                        edtMap[kv.Key] = kv.Value.Name;
                    ergonomic["EdtType"] = new ReadOnlyDictionary<string, string>(edtMap);
                }
            }

            var orderedProps = propsDict
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            return new TypeDefinitionSchema(
                defKey,
                clrType,
                clrType.IsAbstract,
                isPolymorphic,
                new ReadOnlyDictionary<string, PropertySchemaMetadata>(orderedProps),
                new ReadOnlyCollection<PolymorphicSubtypeOption>(oneOf),
                new ReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>(ergonomic));
        }

        private PropertySchemaMetadata BuildPropertyMetadata(PropertyInfo prop, object defaultOwnerInstance)
        {
            Type rawType = prop.PropertyType;
            Type underlying = Nullable.GetUnderlyingType(rawType) ?? rawType;
            bool canWrite = prop.CanWrite && prop.GetSetMethod(nonPublic: false) != null;

            bool hasAxCollection = Attribute.IsDefined(prop, typeof(AxCollectionPropertyAttribute), inherit: true);
            bool hasAxProperty = !hasAxCollection && Attribute.IsDefined(prop, typeof(AxPropertyAttribute), inherit: true);
            string description = (Attribute.GetCustomAttribute(prop, typeof(DescriptionAttribute), inherit: true) as DescriptionAttribute)?.Description;

            object rawDefault = null;
            if (defaultOwnerInstance != null)
            {
                try { rawDefault = prop.GetValue(defaultOwnerInstance); }
                catch { rawDefault = null; }
            }

            // CDataString wraps a plain string via implicit conversion and .Value.
            if (underlying == typeof(CDataString))
            {
                string cdDefault = rawDefault is CDataString cds ? cds.Value : null;
                return new PropertySchemaMetadata(
                    prop.Name, prop, rawType, PropertySchemaKind.Scalar, "string",
                    underlying, null, null, null, null, null,
                    canWrite, false, false, null, cdDefault,
                    hasAxProperty, hasAxCollection, description);
            }

            if (underlying.IsEnum)
            {
                var names = new ReadOnlyCollection<string>(Enum.GetNames(underlying));
                string enumDefault = rawDefault?.ToString();
                return new PropertySchemaMetadata(
                    prop.Name, prop, rawType, PropertySchemaKind.Enum, null,
                    underlying, null, null, null, null, null,
                    canWrite, false, false, names, enumDefault,
                    hasAxProperty, hasAxCollection, description);
            }

            string scalarName = TryMapScalarTypeName(underlying);
            if (scalarName != null)
            {
                object normDefault = NormalizeDefaultScalar(rawDefault);
                return new PropertySchemaMetadata(
                    prop.Name, prop, rawType, PropertySchemaKind.Scalar, scalarName,
                    underlying, null, null, null, null, null,
                    canWrite, false, false, null, normDefault,
                    hasAxProperty, hasAxCollection, description);
            }

            if (underlying != typeof(string)
                && underlying != typeof(AccessGrant)
                && typeof(IEnumerable).IsAssignableFrom(underlying))
            {
                Type itemType = ResolveCollectionItemType(underlying) ?? typeof(object);
                Type itemUnderlying = Nullable.GetUnderlyingType(itemType) ?? itemType;
                bool canPopulate = !canWrite && HasSingleArgAddMethod(underlying);

                PropertySchemaKind itemKind;
                string itemScalar = null;
                string itemRef = null;
                IReadOnlyList<string> itemEnumValues = null;

                if (itemUnderlying == typeof(CDataString))
                {
                    itemKind = PropertySchemaKind.Scalar;
                    itemScalar = "string";
                }
                else if (itemUnderlying.IsEnum)
                {
                    itemKind = PropertySchemaKind.Enum;
                    itemEnumValues = new ReadOnlyCollection<string>(Enum.GetNames(itemUnderlying));
                }
                else if (TryMapScalarTypeName(itemUnderlying) is string sName)
                {
                    itemKind = PropertySchemaKind.Scalar;
                    itemScalar = sName;
                }
                else
                {
                    bool itemPoly = itemUnderlying.IsAbstract || GetConcreteSubclasses(itemUnderlying).Count > 0;
                    itemKind = itemPoly ? PropertySchemaKind.Polymorphic : PropertySchemaKind.Object;
                    if (itemUnderlying != typeof(object))
                        itemRef = "#/$defs/" + ComputeDefKey(itemUnderlying);
                }

                return new PropertySchemaMetadata(
                    prop.Name, prop, rawType, PropertySchemaKind.Array, null,
                    underlying, null, itemKind, itemScalar, itemUnderlying, itemRef,
                    canWrite, canPopulate, false, itemEnumValues, null,
                    hasAxProperty, hasAxCollection, description);
            }

            bool isTargetPolymorphic = underlying.IsAbstract || GetConcreteSubclasses(underlying).Count > 0;
            bool isPopulatableObject = !canWrite && rawDefault != null && !underlying.IsValueType;
            string refPath = underlying == typeof(object) ? null : "#/$defs/" + ComputeDefKey(underlying);

            return new PropertySchemaMetadata(
                prop.Name, prop, rawType,
                isTargetPolymorphic ? PropertySchemaKind.Polymorphic : PropertySchemaKind.Object,
                null, underlying, refPath, null, null, null, null,
                canWrite, false, isPopulatableObject, null, null,
                hasAxProperty, hasAxCollection, description);
        }

        private WriteContractSchema BuildWriteContract(string objectType)
        {
            Type clrType = ResolveMetadataType(objectType);
            if (clrType == null)
                throw new ArgumentException("Unknown or unsupported objectType '" + objectType + "'.", nameof(objectType));

            _registry.TryGet(objectType, out var handler);
            _registry.TryGetProviderMapping(objectType, out var mapping);

            bool isExtension = handler?.BaseObjectType != null || (mapping?.IsExtension ?? objectType.EndsWith("Extension", StringComparison.Ordinal));
            string baseObjectType = handler?.BaseObjectType ?? mapping?.BaseObjectType;

            var createKeys = new HashSet<string>(BaseCreateKeys, StringComparer.OrdinalIgnoreCase);
            var updateKeys = new HashSet<string>(BaseUpdateKeys, StringComparer.OrdinalIgnoreCase);

            if (handler != null)
            {
                foreach (string k in handler.SupportedCreateKeys) createKeys.Add(k);
                foreach (string k in handler.SupportedUpdateKeys) updateKeys.Add(k);
            }
            else
            {
                if (BuiltInCreateIncrementalKeys.TryGetValue(objectType, out var extraCreate))
                    foreach (string k in extraCreate) createKeys.Add(k);
                if (BuiltInUpdateIncrementalKeys.TryGetValue(objectType, out var extraUpdate))
                    foreach (string k in extraUpdate) updateKeys.Add(k);
                if (string.Equals(objectType, "AxCompositeDataEntityView", StringComparison.OrdinalIgnoreCase))
                {
                    createKeys.Add("rootDataEntities");
                    updateKeys.Add("rootDataEntities");
                }
            }

            var requestOnlyProps = new List<string>();
            if (clrType == typeof(AxEdt) || typeof(AxEdt).IsAssignableFrom(clrType))
                requestOnlyProps.Add("EdtType");
            if (clrType == typeof(AxLabelFile))
            {
                requestOnlyProps.Add("Language");
                requestOnlyProps.Add("Languages");
            }
            if (clrType == typeof(AxClass))
            {
                requestOnlyProps.Add("Template");
                requestOnlyProps.Add("ClassKind");
            }
            if (clrType == typeof(AxQuery) || typeof(AxQuery).IsAssignableFrom(clrType))
                requestOnlyProps.Add("QueryType");
            if (clrType == typeof(AxResource))
                requestOnlyProps.Add("Template");

            var aliases = new Dictionary<string, PropertySchemaMetadata>(StringComparer.OrdinalIgnoreCase);
            if (clrType == typeof(AxForm))
            {
                // On AxForm, top-level properties bag routes Design scalar/enum properties (and Label -> Design.Caption).
                var designDef = GetTypeDefinition(typeof(AxFormDesign));
                foreach (var kv in designDef.Properties)
                {
                    if (kv.Value.CanWrite && (kv.Value.Kind == PropertySchemaKind.Scalar || kv.Value.Kind == PropertySchemaKind.Enum)
                        && !string.Equals(kv.Key, "Name", StringComparison.OrdinalIgnoreCase))
                    {
                        aliases[kv.Key] = kv.Value;
                    }
                }
                if (designDef.TryGetProperty("Caption", out var captionProp))
                    aliases["Label"] = captionProp;
            }
            else if (clrType == typeof(AxEdt))
            {
                // When objectType is abstract "AxEdt", properties bag may specify concrete subtype scalar/enum properties (StringSize, EnumType, NoOfDecimals, ...).
                foreach (Type sub in GetConcreteSubclasses(typeof(AxEdt)))
                {
                    var subDef = GetTypeDefinition(sub);
                    foreach (var kv in subDef.Properties)
                    {
                        if (kv.Value.CanWrite && (kv.Value.Kind == PropertySchemaKind.Scalar || kv.Value.Kind == PropertySchemaKind.Enum)
                            && !aliases.ContainsKey(kv.Key))
                        {
                            aliases[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            else if (clrType == typeof(AxQuery))
            {
                foreach (Type sub in GetConcreteSubclasses(typeof(AxQuery)))
                {
                    var subDef = GetTypeDefinition(sub);
                    foreach (var kv in subDef.Properties)
                    {
                        if (kv.Value.CanWrite && (kv.Value.Kind == PropertySchemaKind.Scalar || kv.Value.Kind == PropertySchemaKind.Enum)
                            && !aliases.ContainsKey(kv.Key))
                        {
                            aliases[kv.Key] = kv.Value;
                        }
                    }
                }
            }

            IReadOnlyCollection<string> allowedMods = handler != null && handler.AllowedPropertyModifications.Count > 0
                ? handler.AllowedPropertyModifications
                : isExtension
                    ? _extensionCatalog.GetAllowedRootModifications(clrType.Name)
                    : Array.Empty<string>();

            TypeSchemaDocument typedMetadataSchema = GetTypeSchema(clrType);
            TypeSchemaDocument baseTypeSchema = null;
            if (isExtension && !string.IsNullOrWhiteSpace(baseObjectType))
            {
                Type baseClr = ResolveMetadataType(baseObjectType);
                if (baseClr != null)
                    baseTypeSchema = GetTypeSchema(baseClr);
            }

            return new WriteContractSchema(
                objectType,
                isExtension,
                baseObjectType,
                new ReadOnlyCollection<string>(createKeys.OrderBy(k => k, StringComparer.Ordinal).ToList()),
                new ReadOnlyCollection<string>(updateKeys.OrderBy(k => k, StringComparer.Ordinal).ToList()),
                new ReadOnlyCollection<string>(requestOnlyProps),
                new ReadOnlyDictionary<string, PropertySchemaMetadata>(aliases),
                allowedMods,
                typedMetadataSchema,
                baseTypeSchema);
        }

        // ── Reflection Helpers ──

        internal static bool RequiresExplicitDiscriminator(Type baseType) =>
            baseType.IsAbstract || ConceptualPolymorphicBases.Contains(baseType.Name);

        internal IReadOnlyList<string> ListAllowedConcreteNames(Type baseType)
        {
            var names = new List<string>();
            if (!baseType.IsAbstract && (!ConceptualPolymorphicBases.Contains(baseType.Name) || baseType == typeof(AxFormControl)))
                names.Add(baseType.Name);

            foreach (Type sub in GetConcreteSubclasses(baseType))
            {
                if (ConceptualPolymorphicBases.Contains(sub.Name) && sub != typeof(AxFormControl))
                    continue;
                names.Add(sub.Name);
            }
            return names;
        }

        internal IReadOnlyList<Type> GetConcreteSubclasses(Type baseType)
        {
            if (baseType == null || baseType.IsSealed || baseType.IsValueType || baseType == typeof(string) || baseType == typeof(object))
                return Array.Empty<Type>();

            return _canonicalClasses
                .Where(t => !t.IsAbstract && t != baseType && baseType.IsAssignableFrom(t))
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .ToArray();
        }

        internal static IEnumerable<PropertyInfo> GetMostDerivedPublicProperties(Type type)
        {
            var byName = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                if (!byName.TryGetValue(prop.Name, out var existing)
                    || InheritanceDepth(prop.DeclaringType) > InheritanceDepth(existing.DeclaringType))
                {
                    byName[prop.Name] = prop;
                }
            }
            return byName.Values;
        }

        private static int InheritanceDepth(Type type)
        {
            int depth = 0;
            for (Type cur = type; cur != null; cur = cur.BaseType)
                depth++;
            return depth;
        }

        private static object CreateFreshDefaultInstance(Type type)
        {
            if (type == null || type.IsAbstract || type.IsInterface || type.GetConstructor(Type.EmptyTypes) == null)
                return null;
            try { return Activator.CreateInstance(type); }
            catch { return null; }
        }

        private static string ComputeDefKey(Type type) =>
            CanonicalNamespaces.Contains(type.Namespace, StringComparer.Ordinal)
                ? type.Name
                : (type.FullName ?? type.Name).Replace('.', '_').Replace('+', '_');

        private static string TryMapScalarTypeName(Type underlying)
        {
            if (underlying == typeof(string)) return "string";
            if (underlying == typeof(bool)) return "boolean";
            if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) || underlying == typeof(byte))
                return "integer";
            if (underlying == typeof(float) || underlying == typeof(double) || underlying == typeof(decimal))
                return "number";
            if (underlying == typeof(DateTime)) return "datetime";
            if (underlying == typeof(Guid)) return "guid";
            return null;
        }

        private static object NormalizeDefaultScalar(object raw)
        {
            if (raw == null) return null;
            if (raw is string s) return s.Length == 0 ? null : s;
            if (raw is DateTime dt) return dt == default ? null : dt.ToString("O");
            if (raw is Guid g) return g == Guid.Empty ? null : g.ToString("D");
            return raw;
        }

        internal static Type ResolveCollectionItemType(Type enumerableType)
        {
            foreach (var m in enumerableType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "Add" || m.IsGenericMethod) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType != typeof(object))
                    return ps[0].ParameterType;
            }

            if (enumerableType.IsArray)
                return enumerableType.GetElementType();

            if (enumerableType.IsGenericType)
            {
                var args = enumerableType.GetGenericArguments();
                if (args.Length == 1) return args[0];
            }

            Type ienum = enumerableType.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return ienum?.GetGenericArguments()[0];
        }

        internal static bool HasSingleArgAddMethod(Type collectionType) =>
            collectionType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Any(m => m.Name == "Add" && !m.IsGenericMethod && m.GetParameters().Length == 1);

        private static Dictionary<string, Type> BuildTypeLookup(Type[] allTypes, Type[] canonicalClasses)
        {
            var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (Type t in canonicalClasses)
            {
                map[t.Name] = t;
                if (t.FullName != null) map[t.FullName] = t;
            }
            foreach (Type t in allTypes)
            {
                if (t.FullName != null && !map.ContainsKey(t.FullName))
                    map[t.FullName] = t;
                if (!map.ContainsKey(t.Name))
                    map[t.Name] = t;
            }
            return map;
        }

        private static IReadOnlyDictionary<string, Type> BuildFormControlMap(Type[] canonicalClasses)
        {
            var byType = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (Type t in canonicalClasses)
            {
                if (t.IsAbstract || !typeof(AxFormControl).IsAssignableFrom(t) || t.GetConstructor(Type.EmptyTypes) == null)
                    continue;
                string controlType;
                try { controlType = ((AxFormControl)Activator.CreateInstance(t)).Type.ToString(); }
                catch { continue; }
                if (!byType.TryGetValue(controlType, out Type existing) || t.Name.Length < existing.Name.Length)
                    byType[controlType] = t;
            }
            return new ReadOnlyDictionary<string, Type>(
                byType.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase));
        }

        private static IReadOnlyDictionary<string, Type> BuildEdtTypeMap(Type[] canonicalClasses)
        {
            var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (Type t in canonicalClasses)
            {
                if (t.IsAbstract || !typeof(AxEdt).IsAssignableFrom(t)) continue;
                string suffix = t.Name.Substring("AxEdt".Length);
                map[suffix] = t;
                map[t.Name] = t;
            }
            if (map.TryGetValue("UtcDateTime", out Type utc)) map["DateTime"] = utc;
            if (map.TryGetValue("Int", out Type i32)) map["Integer"] = i32;
            if (map.TryGetValue("Int64", out Type i64)) map["Integer64"] = i64;
            return new ReadOnlyDictionary<string, Type>(map);
        }

        private static string ReadStringIgnoreCase(IReadOnlyDictionary<string, object> node, string key)
        {
            if (node == null) return null;
            if (node.TryGetValue(key, out object direct)) return Convert.ToString(direct);
            foreach (var kv in node)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return Convert.ToString(kv.Value);
            }
            return null;
        }

        private static Type[] SafeGetTypes(Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null).ToArray(); }
        }
    }
}
