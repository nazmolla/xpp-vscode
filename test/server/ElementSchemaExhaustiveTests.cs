using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.ElementTypes.Templates;
using Xunit;

namespace XppVsCode.Server.Tests
{
    /// <summary>
    /// Tier 1 Exhaustive Schema, Round-Trip, Negative Mutation, Template, and In-Memory Validator Suite
    /// (Design #19 §4.5 Tier 1).
    ///
    /// Runs 100% in memory against reflected D365FO metadata assemblies (zero disk writes).
    /// </summary>
    public class ElementSchemaExhaustiveTests
    {
        private static readonly string[] CanonicalAxNamespaces =
        {
            "Microsoft.Dynamics.AX.Metadata.MetaModel",
            "Microsoft.Dynamics.AX.Metadata.MetaModel.Extensions",
            "Microsoft.Dynamics.AX.Metadata.Core.MetaModel",
        };

        private static readonly Lazy<SharedFixture> Shared = new Lazy<SharedFixture>(() => new SharedFixture());

        private sealed class SharedFixture
        {
            public SharedFixture()
            {
                EnsureAssemblyResolverRegistered();

                EmptyRegistry = new ElementTypeRegistry();
                SchemaProvider = new MetadataSchemaProvider(EmptyRegistry);
                Validator = new SchemaValidator(SchemaProvider, new RequestKeyUsage(() => "{\"tools\":[]}"));
                GraphMapper = new MetadataGraphMapper(SchemaProvider);
                PlatformValidators = new PlatformValidatorRunner(new PlatformDiagnosticPolicy(new ClassHierarchy(), new TableMethodMembers(new ChainOfCommandClasses())), EmptyRegistry);

                MetadataAssembly = typeof(AxTable).Assembly;
                CoreAssembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "Microsoft.Dynamics.AX.Metadata.Core", StringComparison.Ordinal))
                    ?? Assembly.Load("Microsoft.Dynamics.AX.Metadata.Core");

                MetaModelPublicClasses = SafeGetTypes(MetadataAssembly)
                    .Where(t => t != null && t.IsPublic && t.IsClass
                        && string.Equals(t.Namespace, "Microsoft.Dynamics.AX.Metadata.MetaModel", StringComparison.Ordinal))
                    .OrderBy(t => t.Name, StringComparer.Ordinal)
                    .ToArray();

                AllCanonicalAxClasses = SafeGetTypes(MetadataAssembly)
                    .Concat(SafeGetTypes(CoreAssembly))
                    .Where(t => t != null && t.IsPublic && t.IsClass
                        && !typeof(Attribute).IsAssignableFrom(t)
                        && !typeof(Exception).IsAssignableFrom(t)
                        && t.Name.StartsWith("Ax", StringComparison.Ordinal)
                        && CanonicalAxNamespaces.Contains(t.Namespace, StringComparer.Ordinal))
                    .OrderBy(t => t.FullName, StringComparer.Ordinal)
                    .ToArray();

                ConcreteCanonicalAxClasses = AllCanonicalAxClasses
                    .Where(t => !t.IsAbstract)
                    .ToArray();

                InstantiableConcreteAxClasses = ConcreteCanonicalAxClasses
                    .Where(t => t.GetConstructor(Type.EmptyTypes) != null)
                    .ToArray();

                AllPublicMetadataEnums = SafeGetTypes(MetadataAssembly)
                    .Concat(SafeGetTypes(CoreAssembly))
                    .Where(t => t != null && t.IsPublic && t.IsEnum)
                    .OrderBy(t => t.FullName, StringComparer.Ordinal)
                    .ToArray();
            }

            public ElementTypeRegistry EmptyRegistry { get; }
            public MetadataSchemaProvider SchemaProvider { get; }
            public SchemaValidator Validator { get; }
            public MetadataGraphMapper GraphMapper { get; }
            public PlatformValidatorRunner PlatformValidators { get; }
            public Assembly MetadataAssembly { get; }
            public Assembly CoreAssembly { get; }
            public Type[] MetaModelPublicClasses { get; }
            public Type[] AllCanonicalAxClasses { get; }
            public Type[] ConcreteCanonicalAxClasses { get; }
            public Type[] InstantiableConcreteAxClasses { get; }
            public Type[] AllPublicMetadataEnums { get; }
        }

        private static void EnsureAssemblyResolverRegistered()
        {
            D365Assemblies.Register();
        }

        private static Type[] SafeGetTypes(Assembly asm)
        {
            try
            {
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null).ToArray();
            }
        }

        // ========================================================================================================
        // 1. 100% IMetadataProvider Classification & ElementTypeRegistry Coverage Tests
        // ========================================================================================================

        [Fact]
        public void MetadataProvider_ClassifiesAll84PropertiesInto6InfrastructureAnd78Authorable()
        {
            var fx = Shared.Value;
            var providerProps = typeof(IMetadataProvider)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToArray();

            bool hasLegacyPages = typeof(IMetadataProvider).GetProperty("Pages", BindingFlags.Public | BindingFlags.Instance) != null;
            bool hasSkillExtensions = typeof(IMetadataProvider).GetProperty("SkillExtensions", BindingFlags.Public | BindingFlags.Instance) != null;
            int expectedInfra = hasLegacyPages ? 7 : 6;
            int expectedExtensions = hasSkillExtensions ? 18 : 17;
            int expectedAuthorable = 60 + expectedExtensions;

            Assert.Equal(expectedInfra + expectedAuthorable, providerProps.Length);

            var infra = fx.EmptyRegistry.InfrastructureProviderProperties;
            Assert.Equal(expectedInfra, infra.Count);
            var expectedInfraNames = hasLegacyPages
                ? new[] { "IgnoreLists", "Item", "ModelManifest", "Pages", "RuleSets", "TypeForwarderLists", "Updates" }
                : new[] { "IgnoreLists", "Item", "ModelManifest", "RuleSets", "TypeForwarderLists", "Updates" };
            Assert.Equal(
                expectedInfraNames,
                infra.OrderBy(x => x, StringComparer.Ordinal).ToArray());

            var authorable = fx.EmptyRegistry.AuthorableProviderMappings;
            Assert.Equal(expectedAuthorable, authorable.Count);

            var rootMappings = authorable.Where(m => !m.IsExtension).ToArray();
            var extMappings = authorable.Where(m => m.IsExtension).ToArray();
            Assert.Equal(60, rootMappings.Length);
            Assert.Equal(expectedExtensions, extMappings.Length);

            var classifiedNames = new HashSet<string>(infra, StringComparer.Ordinal);
            foreach (var mapping in authorable)
            {
                Assert.True(
                    classifiedNames.Add(mapping.ProviderPropertyName),
                    "Duplicate provider property classification: " + mapping.ProviderPropertyName);
            }

            Assert.Equal(providerProps.Length, classifiedNames.Count);
            Assert.Equal(
                providerProps.Select(p => p.Name).ToArray(),
                classifiedNames.OrderBy(n => n, StringComparer.Ordinal).ToArray());

            foreach (var mapping in authorable)
            {
                Assert.NotNull(mapping.ProviderProperty);
                Assert.NotNull(mapping.ElementClrType);
                Assert.True(fx.EmptyRegistry.TryGetProviderMapping(mapping.ProviderPropertyName, out var byProp));
                Assert.Same(mapping, byProp);

                Assert.True(fx.EmptyRegistry.TryGetProviderMapping(mapping.CanonicalObjectType, out var byCanonical));
                Assert.Same(mapping, byCanonical);

                Assert.True(fx.EmptyRegistry.TryGetProviderMapping(mapping.ElementClrType.FullName, out var byFull));
                Assert.Same(mapping, byFull);

                if (mapping.IsExtension)
                {
                    Assert.False(string.IsNullOrWhiteSpace(mapping.BaseObjectType));
                    Assert.True(
                        fx.EmptyRegistry.TryGetProviderMapping(mapping.BaseObjectType, out _),
                        "Extension " + mapping.CanonicalObjectType + " base type '" + mapping.BaseObjectType + "' must map to a known root provider.");
                }
                else
                {
                    Assert.Null(mapping.BaseObjectType);
                }

                foreach (Type sub in mapping.ConcreteSubtypes)
                {
                    Assert.True(fx.EmptyRegistry.TryGetProviderMapping(sub.Name, out var bySub));
                    Assert.Same(mapping, bySub);
                }
            }

            var edtMapping = fx.EmptyRegistry.GetProviderMapping("AxEdt");
            Assert.NotNull(edtMapping);
            Assert.Equal(10, edtMapping.ConcreteSubtypes.Count);

            var queryMapping = fx.EmptyRegistry.GetProviderMapping("AxQuery");
            Assert.NotNull(queryMapping);
            Assert.Equal(2, queryMapping.ConcreteSubtypes.Count);

            var queryExtMapping = fx.EmptyRegistry.GetProviderMapping("AxQuerySimpleExtension");
            Assert.NotNull(queryExtMapping);
            Assert.True(queryExtMapping.IsExtension);
            Assert.Equal("AxQuery", queryExtMapping.BaseObjectType);
        }

        [Fact]
        public void ElementTypeRegistry_VerifyPlatformCoverage_DetectsMissingAndPassesWhenAll78Registered()
        {
            var fx = Shared.Value;
            int expectedAuthorable = fx.EmptyRegistry.AuthorableProviderMappings.Count;
            Assert.InRange(expectedAuthorable, 77, 78);

            var missingWhenEmpty = fx.EmptyRegistry.VerifyPlatformCoverage(provider: null, throwOnMissing: false);
            Assert.Equal(expectedAuthorable, missingWhenEmpty.Count);
            Assert.DoesNotContain(missingWhenEmpty, m => m.StartsWith("UncategorizedProviderProperty:", StringComparison.Ordinal));
            Assert.Throws<InvalidOperationException>(() => fx.EmptyRegistry.VerifyPlatformCoverage(provider: null, throwOnMissing: true));

            var handlers = fx.EmptyRegistry.AuthorableProviderMappings
                .Select(m => (IElementHandler)new StubElementHandler(m.CanonicalObjectType, m.ElementClrType, m.BaseObjectType))
                .ToList();

            var fullRegistry = new ElementTypeRegistry(handlers);
            Assert.Equal(expectedAuthorable, fullRegistry.All().Count);

            var missingWhenFull = fullRegistry.VerifyPlatformCoverage(provider: null, throwOnMissing: true);
            Assert.Empty(missingWhenFull);

            Assert.NotNull(fullRegistry.Get("AxEdtString"));
            Assert.Equal("AxEdt", fullRegistry.Get("AxEdtString").ObjectType);
            Assert.NotNull(fullRegistry.Get("AxQuerySimple"));
            Assert.Equal("AxQuery", fullRegistry.Get("AxQuerySimple").ObjectType);
            Assert.NotNull(fullRegistry.Get("AxQueryComposite"));
            Assert.Equal("AxQuery", fullRegistry.Get("AxQueryComposite").ObjectType);
        }

        [Fact]
        public void AllElementHandlers_CreateRegistry_RegistersAll78RealHandlersAndMatchesToolsJson()
        {
            EnsureAssemblyResolverRegistered();

            var system = XppVsCode.Server.ElementTypes.Handlers.AllElementHandlers.Compose(() => null);
            var registry = system.Registry;

            Assert.Equal(registry.AuthorableProviderMappings.Count, registry.All().Count);
            Assert.InRange(registry.All().Count, 77, 78);
            var missing = registry.VerifyPlatformCoverage(provider: null, throwOnMissing: true);
            Assert.Empty(missing);

            // Also verify Tools.json xpp_create_object.inputSchema.properties.objectType.enum lists all canonical authorable types.
            var router = new XppVsCode.Server.Tools.ToolRouter(new XppVsCode.Server.Tools.BridgeClient(null));
            router.VerifyCreateObjectEnumCoverage(registry);
        }

        // ========================================================================================================
        // 2. Exhaustive 545-Class, 16-Hierarchy & 282-Enum Schema Completeness Tests
        // ========================================================================================================

        [Fact]
        public void MetaModelSurface_MatchesExactClassAndEnumCounts_WithZeroNullOrTruncatedSchemaRefs()
        {
            var fx = Shared.Value;
            bool hasSkillExtensions = typeof(IMetadataProvider).GetProperty("SkillExtensions", BindingFlags.Public | BindingFlags.Instance) != null;

            int metaConcrete = fx.MetaModelPublicClasses.Count(t => !t.IsAbstract);
            int metaAbstract = fx.MetaModelPublicClasses.Count(t => t.IsAbstract);
            Assert.Equal(metaConcrete + metaAbstract, fx.MetaModelPublicClasses.Length);
            if (hasSkillExtensions)
            {
                Assert.Equal(545, fx.MetaModelPublicClasses.Length);
                Assert.Equal(525, metaConcrete);
                Assert.Equal(20, metaAbstract);
                Assert.Equal(522, fx.ConcreteCanonicalAxClasses.Length);
                Assert.Equal(540, fx.AllCanonicalAxClasses.Length);
                Assert.Equal(282, fx.AllPublicMetadataEnums.Length);
            }
            else
            {
                Assert.True(fx.MetaModelPublicClasses.Length >= 540);
                Assert.True(fx.ConcreteCanonicalAxClasses.Length >= 515);
                Assert.True(fx.AllPublicMetadataEnums.Length >= 280);
            }

            // Only 2 internal/adapter concrete Ax* classes lack a parameterless constructor.
            var withoutDefaultCtor = fx.ConcreteCanonicalAxClasses
                .Where(t => t.GetConstructor(Type.EmptyTypes) == null)
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(new[] { "AxMethodsContainer", "AxTableExpansionField" }, withoutDefaultCtor);

            // Build WriteContractSchema + TypeSchemaDocument + serialized JSON for all 78 authorable types.
            foreach (var mapping in fx.EmptyRegistry.AuthorableProviderMappings)
            {
                var contract = fx.SchemaProvider.GetWriteContract(mapping.CanonicalObjectType);
                Assert.NotNull(contract);
                Assert.Equal(mapping.IsExtension, contract.IsExtension);
                Assert.NotEmpty(contract.AllowedCreateKeys);
                Assert.NotEmpty(contract.AllowedUpdateKeys);

                string json = fx.SchemaProvider.SerializeTypeSchema(mapping.CanonicalObjectType);
                Assert.False(string.IsNullOrWhiteSpace(json));
                AssertSchemaDocumentIntegrity(contract.TypedMetadataSchema);
            }

            // Build TypeSchemaDocument directly for every canonical Ax* class (all ~543 concrete + abstract classes).
            foreach (Type axType in fx.AllCanonicalAxClasses)
            {
                var doc = fx.SchemaProvider.GetTypeSchema(axType);
                Assert.NotNull(doc);
                Assert.Equal(axType, doc.ClrType);
                AssertSchemaDocumentIntegrity(doc);
            }

            // Explicitly verify recursive self-referential cycles resolve via $defs/$ref with zero truncation.
            var formSchema = fx.SchemaProvider.GetTypeSchema("AxForm");
            Assert.True(formSchema.Defs.TryGetValue("AxFormGroupControl", out var groupDef));
            Assert.Equal("#/$defs/AxFormControl", groupDef.Properties["Controls"].ArrayItemRefPath);
            Assert.Contains(formSchema.Defs["AxFormControl"].OneOf, o => o.TypeName == "AxFormGroupControl" && o.RefPath == "#/$defs/AxFormGroupControl");

            var menuSchema = fx.SchemaProvider.GetTypeSchema("AxMenu");
            Assert.True(menuSchema.Defs.TryGetValue("AxMenuElementSubMenu", out var subMenuDef));
            Assert.Equal("#/$defs/AxMenuElement", subMenuDef.Properties["Elements"].ArrayItemRefPath);
            Assert.Contains(menuSchema.Defs["AxMenuElement"].OneOf, o => o.TypeName == "AxMenuElementSubMenu" && o.RefPath == "#/$defs/AxMenuElementSubMenu");

            var querySchema = fx.SchemaProvider.GetTypeSchema("AxQuerySimple");
            Assert.True(querySchema.Defs.TryGetValue("AxQuerySimpleEmbeddedDataSource", out var embeddedDsDef));
            Assert.Equal("#/$defs/AxQuerySimpleEmbeddedDataSource", embeddedDsDef.Properties["DataSources"].ArrayItemRefPath);

            var policySchema = fx.SchemaProvider.GetTypeSchema("AxSecurityPolicy");
            Assert.Equal("#/$defs/AxSecurityPolicyConstrainedEntity", policySchema.Root.Properties["ConstrainedTables"].ArrayItemRefPath);
            Assert.True(policySchema.Defs.TryGetValue("AxSecurityPolicyConstrainedTable", out var constrainedTableDef));
            Assert.Equal("#/$defs/AxSecurityPolicyConstrainedEntity", constrainedTableDef.Properties["ConstrainedTables"].ArrayItemRefPath);
        }

        [Theory]
        [InlineData("AxFormControl", 41, 38, "AxFormStringControl", "DataField")]
        [InlineData("AxDataEntityViewBaseField", 25, 21, "AxDataEntityViewMappedField", "DataField")]
        [InlineData("AxEdt", 10, 10, "AxEdtString", "StringSize")]
        [InlineData("AxTableField", 10, 10, "AxTableFieldString", "StringSize")]
        [InlineData("AxMapBaseField", 10, 10, "AxMapFieldString", "StringSize")]
        [InlineData("AxViewField", 9, 8, "AxViewFieldBound", "DataField")]
        [InlineData("AxAggregateMetabase", 9, 8, "AxMeasure", "Field")]
        [InlineData("AxDataEntity", 7, 6, "AxTable", "TableGroup")]
        [InlineData("AxMenuElement", 5, 5, "AxMenuElementMenuItem", "MenuItemName")]
        [InlineData("AxTableRelationConstraint", 5, 5, "AxTableRelationConstraintField", "RelatedField")]
        [InlineData("AxWorkflowProvider", 4, 4, "AxWorkflowHierarchyAssignmentProvider", "ProviderClass")]
        [InlineData("AxFormDataSource", 3, 3, "AxFormDataSourceReferenced", "JoinRelation")]
        [InlineData("AxMenuItem", 3, 3, "AxMenuItemDisplay", "FormViewOption")]
        [InlineData("AxMenuItemExtension", 3, 3, "AxMenuItemDisplayExtension", "PropertyModifications")]
        [InlineData("AxQuery", 2, 2, "AxQueryComposite", "Query")]
        [InlineData("AxSecurityPolicyConstrainedEntity", 2, 2, "AxSecurityPolicyConstrainedTable", "TableRelation")]
        public void PolymorphicHierarchies_IncludeAllConcreteSubtypesInOneOfAndDefsWithSubtypePropertiesIntact(
            string baseTypeName,
            int expectedClrConcreteCount,
            int expectedLeafOneOfCount,
            string sampleSubtypeName,
            string sampleSubtypeProperty)
        {
            var fx = Shared.Value;
            var doc = fx.SchemaProvider.GetTypeSchema(baseTypeName);
            Assert.NotNull(doc);
            Assert.True(doc.Root.IsPolymorphic, baseTypeName + " should be marked polymorphic.");

            Type baseClr = doc.ClrType;
            int actualClrConcreteCount = fx.ConcreteCanonicalAxClasses.Count(t =>
                baseClr.IsAssignableFrom(t) && (t != baseClr || baseClr == typeof(AxFormControl)));
            Assert.Equal(expectedClrConcreteCount, actualClrConcreteCount);
            Assert.Equal(expectedLeafOneOfCount, doc.Root.OneOf.Count);

            if (baseTypeName == "AxFormControl")
                Assert.True(doc.Root.ErgonomicDiscriminators.ContainsKey("Type"));

            if (baseTypeName == "AxEdt")
                Assert.True(doc.Root.ErgonomicDiscriminators.ContainsKey("EdtType"));

            foreach (var opt in doc.Root.OneOf)
            {
                Assert.False(opt.ClrType.IsAbstract, opt.TypeName + " in oneOf must be concrete.");
                Assert.StartsWith("#/$defs/", opt.RefPath, StringComparison.Ordinal);
                string defKey = opt.RefPath.Substring("#/$defs/".Length);
                Assert.True(doc.Defs.TryGetValue(defKey, out var subDef), "Missing $defs entry for " + opt.TypeName);
                Assert.Equal(opt.ClrType, subDef.ClrType);

                // Every writable declared public property on the subtype must exist in its schema definition!
                foreach (var prop in opt.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (!prop.CanRead || !prop.CanWrite || prop.GetSetMethod(nonPublic: false) == null || prop.GetIndexParameters().Length > 0)
                        continue;
                    if (prop.Name == "Owner")
                        continue;
                    Assert.True(
                        subDef.TryGetProperty(prop.Name, out var propSchema),
                        opt.TypeName + " is missing declared writable property '" + prop.Name + "' in its $defs schema.");
                    Assert.True(propSchema.CanWrite);
                }
            }

            Assert.Contains(doc.Root.OneOf, o => o.TypeName == sampleSubtypeName);
            Assert.True(doc.Defs.TryGetValue(sampleSubtypeName, out var sampleDef));
            Assert.True(
                sampleDef.TryGetProperty(sampleSubtypeProperty, out _),
                sampleSubtypeName + " must expose subtype-specific property '" + sampleSubtypeProperty + "'.");
        }

        [Fact]
        public void AllConcreteAxClasses_MapEveryWritableAndReadOnlyPropertyAndExact282EnumValues()
        {
            var fx = Shared.Value;
            int totalWritableProperties = 0;
            int totalReadOnlyScalarProperties = 0;
            var observedEnums = new HashSet<Type>();

            foreach (Type concreteType in fx.ConcreteCanonicalAxClasses)
            {
                var def = fx.SchemaProvider.GetTypeDefinition(concreteType);
                Assert.NotNull(def);

                foreach (PropertyInfo prop in GetMostDerivedReflectableProperties(concreteType))
                {
                    Assert.True(
                        def.TryGetProperty(prop.Name, out var propMeta),
                        concreteType.Name + "." + prop.Name + " missing from TypeDefinitionSchema.");

                    bool expectedWritable = prop.CanWrite && prop.GetSetMethod(nonPublic: false) != null;
                    Assert.Equal(expectedWritable, propMeta.CanWrite);

                    if (expectedWritable)
                        totalWritableProperties++;

                    Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (underlying.IsEnum)
                    {
                        observedEnums.Add(underlying);
                        Assert.Equal(PropertySchemaKind.Enum, propMeta.Kind);
                        Assert.Equal(Enum.GetNames(underlying), propMeta.EnumValues.ToArray());
                    }

                    if (!expectedWritable && (propMeta.Kind == PropertySchemaKind.Scalar || propMeta.Kind == PropertySchemaKind.Enum))
                    {
                        totalReadOnlyScalarProperties++;
                        Assert.True(propMeta.IsReadOnlyScalar, concreteType.Name + "." + prop.Name + " must be marked IsReadOnlyScalar.");
                        Assert.False(propMeta.AcceptsJsonInput, concreteType.Name + "." + prop.Name + " must not accept JSON writes.");
                    }
                }
            }

            Assert.True(totalWritableProperties >= 4000, "Expected 4,000+ writable properties across concrete Ax* classes, got " + totalWritableProperties);
            Assert.True(totalReadOnlyScalarProperties > 0, "Expected read-only scalar/enum properties to be detected.");

            // Explicitly verify every one of the 282 public metadata enums rejects invalid strings and accepts all Enum.GetNames members.
            foreach (Type enumType in fx.AllPublicMetadataEnums)
            {
                string[] names = Enum.GetNames(enumType);
                Assert.NotEmpty(names);
                foreach (string memberName in names)
                {
                    Assert.True(
                        MetadataGraphMapper.TryConvertScalarOrEnum(memberName, enumType, out object parsed, out string err),
                        enumType.FullName + "." + memberName + " failed strict conversion: " + err);
                    Assert.Equal(Enum.Parse(enumType, memberName, ignoreCase: false), parsed);
                }

                Assert.False(
                    MetadataGraphMapper.TryConvertScalarOrEnum("__NotAnEnumValue__", enumType, out _, out string badErr));
                Assert.Contains(enumType.Name, badErr, StringComparison.Ordinal);
                Assert.Contains(names[0], badErr, StringComparison.Ordinal);
            }
        }

        // ========================================================================================================
        // 3. Combinatorial Positive Synthesis & Lossless Round-Trip Across All ~525 Concrete Ax* Classes
        // ========================================================================================================

        public static IEnumerable<object[]> AllInstantiableConcreteAxClassNames()
        {
            var fx = Shared.Value;
            foreach (Type t in fx.InstantiableConcreteAxClasses)
                yield return new object[] { t.FullName };
        }

        [Theory]
        [MemberData(nameof(AllInstantiableConcreteAxClassNames))]
        public void ConcreteAxClass_AutoSynthesizedPayload_ValidatesAndRoundTripsLosslessly(string clrFullName)
        {
            var fx = Shared.Value;
            Type clrType = fx.SchemaProvider.ResolveMetadataType(clrFullName);
            Assert.NotNull(clrType);

            var def = fx.SchemaProvider.GetTypeDefinition(clrType);

            // Conceptual polymorphic base classes in MetaModel (whose CLR IsAbstract is false only for XML serialization)
            // intentionally require a concrete leaf "$type" discriminator rather than direct base instantiation.
            if (IsConceptualPolymorphicBaseOnly(def, clrType))
            {
                var unDiscriminated = new Dictionary<string, object>(StringComparer.Ordinal);
                var unDiscRes = fx.Validator.ValidateTypedMetadataNode(clrType, unDiscriminated);
                Assert.False(unDiscRes.IsValid, clrType.Name + " is a conceptual polymorphic base and must require $type.");

                if (def.OneOf.Count > 0)
                {
                    Type leafType = def.OneOf[0].ClrType;
                    var leafDef = fx.SchemaProvider.GetTypeDefinition(leafType);
                    var leafPayload = SynthesizePositivePayload(fx.SchemaProvider, leafDef, Activator.CreateInstance(leafType), includeOneLevelCollections: false);
                    leafPayload["$type"] = leafType.Name;

                    var leafVal = fx.Validator.ValidateTypedMetadataNode(clrType, leafPayload);
                    Assert.True(leafVal.IsValid, clrType.Name + " rejected valid leaf subtype " + leafType.Name + ": " + leafVal.FormatSummary());
                    Assert.Equal(leafType, fx.SchemaProvider.ResolveConcreteType(clrType, leafPayload, out _));
                }
                return;
            }

            object blankForSynthesis = Activator.CreateInstance(clrType);
            var payload = SynthesizePositivePayload(fx.SchemaProvider, def, blankForSynthesis, includeOneLevelCollections: true);
            if (MetadataSchemaProvider.RequiresExplicitDiscriminator(clrType))
                payload["$type"] = clrType.Name;

            // 1. Validate both object dictionary and serialized JSON via SchemaValidator.
            var nodeValidation = fx.Validator.ValidateTypedMetadataNode(clrType, payload);
            Assert.True(
                nodeValidation.IsValid,
                clrType.Name + " positive synthesized node failed SchemaValidator: " + nodeValidation.FormatSummary());

            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
            string json = serializer.Serialize(payload);
            var jsonValidation = fx.Validator.ValidateTypedMetadata(clrType.FullName, json);
            Assert.True(
                jsonValidation.IsValid,
                clrType.Name + " serialized positive JSON failed SchemaValidator: " + jsonValidation.FormatSummary());

            // 2. Apply onto a fresh CLR instance and extract back via MetadataGraphMapper.
            object instance = Activator.CreateInstance(clrType);
            fx.GraphMapper.ApplyGraph(instance, payload);

            var extracted = fx.GraphMapper.ExtractGraph(instance, GraphExtractionFormat.Full);
            Assert.NotNull(extracted);

            // 3. Verify every synthesized scalar, enum, and 1-level collection item round-tripped without silent drops!
            AssertSynthesizedPropertiesRoundTripped(clrType, def, instance, payload, extracted);
        }

        // ========================================================================================================
        // 4. Combinatorial Strict Negative Mutation Tests (Thousands of Cases)
        // ========================================================================================================

        public static IEnumerable<object[]> All78AuthorableObjectTypes()
        {
            var fx = Shared.Value;
            foreach (var mapping in fx.EmptyRegistry.AuthorableProviderMappings)
                yield return new object[] { mapping.CanonicalObjectType };
        }

        [Theory]
        [MemberData(nameof(All78AuthorableObjectTypes))]
        public void NegativeMutations_PerAuthorableObjectType_RejectUnknownTopLevelAndRootKeys(string objectType)
        {
            var fx = Shared.Value;

            // (f) Unknown top-level request key on create & update.
            string badTopJson = "{\"objectType\":\"" + objectType + "\",\"objectName\":\"XvsNegTest\",\"bogusParam\":123}";
            var createTopRes = fx.Validator.ValidateRequest(objectType, badTopJson, isCreate: true);
            Assert.False(createTopRes.IsValid);
            Assert.Contains("bogusParam", createTopRes.FormatSummary(), StringComparison.Ordinal);
            Assert.Contains(objectType, createTopRes.FormatSummary(), StringComparison.Ordinal);

            var updateTopRes = fx.Validator.ValidateRequest(objectType, badTopJson, isCreate: false);
            Assert.False(updateTopRes.IsValid);
            Assert.Contains("bogusParam", updateTopRes.FormatSummary(), StringComparison.Ordinal);

            // (a) Unknown property key in properties bag.
            var badProps = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["__UnknownBogusProp__"] = "SomeValue"
            };
            var propsRes = fx.Validator.ValidatePropertiesBag(objectType, badProps);
            Assert.False(propsRes.IsValid);
            Assert.Contains("__UnknownBogusProp__", propsRes.FormatSummary(), StringComparison.Ordinal);

            // (a) Unknown property key in typedMetadata root (supplying valid discriminator when root is abstract).
            Type clrType = fx.SchemaProvider.ResolveMetadataType(objectType);
            var rootDef = fx.SchemaProvider.GetTypeDefinition(clrType);
            var badTypedNode = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["__UnknownTypedKey__"] = "BadValue"
            };
            Type expectedTargetType = clrType;
            if (clrType.IsAbstract && rootDef.OneOf.Count > 0)
            {
                expectedTargetType = rootDef.OneOf[0].ClrType;
                badTypedNode["$type"] = expectedTargetType.Name;
            }

            var typedRes = fx.Validator.ValidateTypedMetadataNode(clrType, badTypedNode);
            Assert.False(typedRes.IsValid);
            string summary = typedRes.FormatSummary();
            Assert.Contains("__UnknownTypedKey__", summary, StringComparison.Ordinal);
            Assert.Contains(expectedTargetType.Name, summary, StringComparison.Ordinal);
        }

        [Fact]
        public void NegativeMutations_UnknownKeysAtArbitraryNestedDepth_AreRejectedWithoutDepthCutoff()
        {
            var fx = Shared.Value;
            int nestedMutationCount = 0;

            // Sweep every leaf concrete Ax* class that has child object or object-collection properties and inject an unknown key inside the child.
            foreach (Type concreteType in fx.InstantiableConcreteAxClasses)
            {
                var def = fx.SchemaProvider.GetTypeDefinition(concreteType);
                if (IsConceptualPolymorphicBaseOnly(def, concreteType))
                    continue;

                foreach (var prop in def.Properties.Values)
                {
                    if (!prop.AcceptsJsonInput) continue;

                    if (prop.Kind == PropertySchemaKind.Object || prop.Kind == PropertySchemaKind.Polymorphic)
                    {
                        Type childType = PickInstantiableType(fx.SchemaProvider, prop.TargetClrType);
                        if (childType == null) continue;

                        var childNode = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["__NestedBogusKey__"] = "123"
                        };
                        if (prop.Kind == PropertySchemaKind.Polymorphic || childType != prop.TargetClrType || MetadataSchemaProvider.RequiresExplicitDiscriminator(childType))
                            childNode["$type"] = childType.Name;

                        var rootNode = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            [prop.Name] = childNode
                        };
                        if (MetadataSchemaProvider.RequiresExplicitDiscriminator(concreteType))
                            rootNode["$type"] = concreteType.Name;

                        var res = fx.Validator.ValidateTypedMetadataNode(concreteType, rootNode);
                        Assert.False(res.IsValid, concreteType.Name + "." + prop.Name + " failed to reject nested unknown key.");
                        Assert.Contains("__NestedBogusKey__", res.FormatSummary(), StringComparison.Ordinal);
                        Assert.Contains(childType.Name, res.FormatSummary(), StringComparison.Ordinal);
                        nestedMutationCount++;
                        break;
                    }

                    if (prop.Kind == PropertySchemaKind.Array
                        && (prop.ArrayItemKind == PropertySchemaKind.Object || prop.ArrayItemKind == PropertySchemaKind.Polymorphic))
                    {
                        Type itemType = PickInstantiableType(fx.SchemaProvider, prop.ArrayItemClrType);
                        if (itemType == null) continue;

                        var itemNode = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["__NestedItemBogusKey__"] = "123"
                        };
                        if (prop.ArrayItemKind == PropertySchemaKind.Polymorphic || itemType != prop.ArrayItemClrType || MetadataSchemaProvider.RequiresExplicitDiscriminator(itemType))
                            itemNode["$type"] = itemType.Name;

                        var rootNode = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            [prop.Name] = new List<object> { itemNode }
                        };
                        if (MetadataSchemaProvider.RequiresExplicitDiscriminator(concreteType))
                            rootNode["$type"] = concreteType.Name;

                        var res = fx.Validator.ValidateTypedMetadataNode(concreteType, rootNode);
                        Assert.False(res.IsValid, concreteType.Name + "." + prop.Name + "[0] failed to reject nested unknown key.");
                        Assert.Contains("__NestedItemBogusKey__", res.FormatSummary(), StringComparison.Ordinal);
                        Assert.Contains(itemType.Name, res.FormatSummary(), StringComparison.Ordinal);
                        nestedMutationCount++;
                        break;
                    }
                }
            }

            Assert.True(nestedMutationCount >= 200, "Expected 200+ nested unknown-key mutations, ran " + nestedMutationCount);

            // Also verify depth 16 (> old depth 8 and depth 12 cutoffs!) rejects unknown keys cleanly.
            Dictionary<string, object> currentGroup = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["$type"] = "AxFormGroupControl",
                ["Name"] = "GroupDepth16",
                ["__DeepUnknownAtDepth16__"] = "boom"
            };
            for (int depth = 15; depth >= 1; depth--)
            {
                currentGroup = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$type"] = "AxFormGroupControl",
                    ["Name"] = "GroupDepth" + depth,
                    ["Controls"] = new List<object> { currentGroup }
                };
            }
            var deepForm = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Design"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["Controls"] = new List<object> { currentGroup }
                }
            };

            var deepResult = fx.Validator.ValidateTypedMetadataNode(typeof(AxForm), deepForm);
            Assert.False(deepResult.IsValid);
            Assert.Contains("__DeepUnknownAtDepth16__", deepResult.FormatSummary(), StringComparison.Ordinal);
            Assert.Contains("AxFormGroupControl", deepResult.FormatSummary(), StringComparison.Ordinal);
        }

        [Fact]
        public void NegativeMutations_InvalidEnumStringsInPropertiesAndTypedMetadata_RejectAndListValidEnumValues()
        {
            var fx = Shared.Value;
            int mutatedEnumProps = 0;

            // Mutate every writable enum property across all leaf instantiable concrete Ax* classes (~1,500+ cases).
            foreach (Type concreteType in fx.InstantiableConcreteAxClasses)
            {
                var def = fx.SchemaProvider.GetTypeDefinition(concreteType);
                if (IsConceptualPolymorphicBaseOnly(def, concreteType))
                    continue;

                foreach (var prop in def.Properties.Values)
                {
                    if (!prop.CanWrite || prop.Kind != PropertySchemaKind.Enum || prop.EnumValues == null || prop.EnumValues.Count == 0)
                        continue;

                    if (typeof(AxFormControl).IsAssignableFrom(concreteType) && string.Equals(prop.Name, "Type", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var badNode = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [prop.Name] = "__NotAnEnumValue__"
                    };
                    if (MetadataSchemaProvider.RequiresExplicitDiscriminator(concreteType))
                        badNode["$type"] = concreteType.Name;

                    var res = fx.Validator.ValidateTypedMetadataNode(concreteType, badNode);
                    Assert.False(res.IsValid, concreteType.Name + "." + prop.Name + " accepted invalid enum string.");
                    Assert.Single(res.Issues);
                    Assert.Equal(prop.EnumValues, res.Issues[0].AllowedValues);
                    Assert.Contains(prop.EnumValues[0], res.FormatSummary(), StringComparison.Ordinal);

                    object fresh = Activator.CreateInstance(concreteType);
                    Assert.Throws<InvalidOperationException>(() => fx.GraphMapper.ApplyGraph(fresh, badNode));
                    mutatedEnumProps++;
                }
            }

            Assert.True(mutatedEnumProps >= 1000, "Expected 1,000+ invalid-enum mutations across concrete Ax* classes, ran " + mutatedEnumProps);

            // Also verify invalid enum strings in top-level properties bag across root & aliased & extension properties.
            var badTableProps = fx.Validator.ValidatePropertiesBag("AxTable", new Dictionary<string, string>
            {
                ["TableGroup"] = "__NotAnEnumValue__"
            });
            Assert.False(badTableProps.IsValid);
            Assert.Contains("Main", badTableProps.FormatSummary(), StringComparison.Ordinal);

            var badFormAliasProps = fx.Validator.ValidatePropertiesBag("AxForm", new Dictionary<string, string>
            {
                ["Style"] = "__NotAFormStyle__"
            });
            Assert.False(badFormAliasProps.IsValid);
            Assert.Contains("SimpleList", badFormAliasProps.FormatSummary(), StringComparison.Ordinal);

            var badTableExtModProps = fx.Validator.ValidatePropertiesBag("AxTableExtension", new Dictionary<string, string>
            {
                ["TableGroup"] = "__NotATableGroup__"
            });
            Assert.False(badTableExtModProps.IsValid);
            Assert.Contains("TableGroup", badTableExtModProps.FormatSummary(), StringComparison.Ordinal);
        }

        [Fact]
        public void NegativeMutations_WrongPrimitiveTypesAndNullNonNullableScalars_AreRejected()
        {
            var fx = Shared.Value;
            int wrongPrimitiveMutations = 0;

            foreach (Type concreteType in fx.InstantiableConcreteAxClasses)
            {
                var def = fx.SchemaProvider.GetTypeDefinition(concreteType);
                if (IsConceptualPolymorphicBaseOnly(def, concreteType))
                    continue;

                foreach (var prop in def.Properties.Values)
                {
                    if (!prop.CanWrite || prop.Kind != PropertySchemaKind.Scalar)
                        continue;
                    if (concreteType == typeof(AxFormDesign) && string.Equals(prop.Name, "Name", StringComparison.OrdinalIgnoreCase))
                        continue;

                    object invalidScalar = null;
                    bool mapperAlsoThrows = true;
                    switch (prop.ScalarType)
                    {
                        case "integer":
                        case "number":
                            invalidScalar = "abc_not_a_number";
                            break;
                        case "boolean":
                            invalidScalar = "not_a_boolean";
                            break;
                        case "guid":
                            invalidScalar = "not-a-valid-guid";
                            break;
                        case "datetime":
                            invalidScalar = "not-a-valid-datetime";
                            break;
                        case "string":
                            // Passing a JSON array where a scalar string is expected must be rejected by SchemaValidator.
                            invalidScalar = new List<object> { "unexpected_array" };
                            mapperAlsoThrows = false;
                            break;
                    }

                    if (invalidScalar == null) continue;

                    var badNode = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [prop.Name] = invalidScalar
                    };
                    if (MetadataSchemaProvider.RequiresExplicitDiscriminator(concreteType))
                        badNode["$type"] = concreteType.Name;

                    var res = fx.Validator.ValidateTypedMetadataNode(concreteType, badNode);
                    Assert.False(res.IsValid, concreteType.Name + "." + prop.Name + " (" + prop.ScalarType + ") accepted invalid value.");

                    if (mapperAlsoThrows)
                    {
                        object fresh = Activator.CreateInstance(concreteType);
                        Assert.Throws<InvalidOperationException>(() => fx.GraphMapper.ApplyGraph(fresh, badNode));
                    }
                    wrongPrimitiveMutations++;
                }
            }

            Assert.True(wrongPrimitiveMutations >= 1500, "Expected 1,500+ wrong-primitive mutations, ran " + wrongPrimitiveMutations);

            // Explicit properties-bag wrong primitive checks (e.g. non-numeric "abc" for Int32 StringSize on AxEdtString / AxEdt).
            var badEdtProps = fx.Validator.ValidatePropertiesBag("AxEdt", new Dictionary<string, string>
            {
                ["EdtType"] = "String",
                ["StringSize"] = "abc"
            });
            Assert.False(badEdtProps.IsValid);
            Assert.Contains("StringSize", badEdtProps.FormatSummary(), StringComparison.Ordinal);

            // Null assigned to non-nullable value type (Int32 StringSize on AxTableFieldString).
            var nullIntRes = fx.Validator.ValidateTypedMetadata(
                "AxTableFieldString",
                "{\"Name\":\"Field1\",\"StringSize\":null}");
            Assert.False(nullIntRes.IsValid);
            Assert.Contains("StringSize", nullIntRes.FormatSummary(), StringComparison.Ordinal);
        }

        [Fact]
        public void NegativeMutations_ReadOnlyScalarPropertiesAndDisallowedExtensionModifications_AreRejected()
        {
            var fx = Shared.Value;
            int readOnlyMutations = 0;

            foreach (Type concreteType in fx.InstantiableConcreteAxClasses)
            {
                var def = fx.SchemaProvider.GetTypeDefinition(concreteType);
                foreach (var prop in def.Properties.Values)
                {
                    if (!prop.IsReadOnlyScalar)
                        continue;
                    if (typeof(AxFormControl).IsAssignableFrom(concreteType) && string.Equals(prop.Name, "Type", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var badNode = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [prop.Name] = prop.Kind == PropertySchemaKind.Enum && prop.EnumValues?.Count > 0
                            ? (object)prop.EnumValues[0]
                            : "AttemptedWriteToReadOnly"
                    };

                    var res = fx.Validator.ValidateTypedMetadataNode(concreteType, badNode);
                    Assert.False(res.IsValid, concreteType.Name + "." + prop.Name + " allowed write to read-only scalar.");
                    Assert.Contains("read-only", res.FormatSummary(), StringComparison.OrdinalIgnoreCase);

                    object fresh = Activator.CreateInstance(concreteType);
                    Assert.Throws<InvalidOperationException>(() => fx.GraphMapper.ApplyGraph(fresh, badNode));
                    readOnlyMutations++;
                }
            }

            Assert.True(readOnlyMutations > 0);

            // Explicit check on AxEnum.HelpText (read-only adapter scalar) in both properties bag and typedMetadata.
            var enumPropsRes = fx.Validator.ValidatePropertiesBag("AxEnum", new Dictionary<string, string>
            {
                ["HelpText"] = "@SYS123"
            });
            Assert.False(enumPropsRes.IsValid);
            Assert.Contains("HelpText", enumPropsRes.FormatSummary(), StringComparison.Ordinal);
            Assert.Contains("read-only", enumPropsRes.FormatSummary(), StringComparison.OrdinalIgnoreCase);

            var enumTypedRes = fx.Validator.ValidateTypedMetadata("AxEnum", "{\"Name\":\"XvsEnum\",\"HelpText\":\"@SYS123\"}");
            Assert.False(enumTypedRes.IsValid);
            Assert.Contains("HelpText", enumTypedRes.FormatSummary(), StringComparison.Ordinal);

            // Disallowed root property modifications on all 18 extension types.
            foreach (var extMapping in fx.EmptyRegistry.AuthorableProviderMappings.Where(m => m.IsExtension))
            {
                var extRes = fx.Validator.ValidatePropertiesBag(extMapping.CanonicalObjectType, new Dictionary<string, string>
                {
                    ["__DisallowedBaseModification__"] = "Val"
                });
                Assert.False(extRes.IsValid, extMapping.CanonicalObjectType + " accepted disallowed property modification.");
            }
        }

        [Fact]
        public void NegativeMutations_MissingOrInvalidPolymorphicDiscriminator_RejectsAndListsConcreteSubtypes()
        {
            var fx = Shared.Value;

            // Nested polymorphic collection items missing "$type" across representative root types.
            var nestedCases = new[]
            {
                Tuple.Create("AxSecurityPolicy", "{\"ConstrainedTables\":[{\"Name\":\"CT1\"}]}", "AxSecurityPolicyConstrainedTable"),
                Tuple.Create("AxDataEntityView", "{\"Fields\":[{\"Name\":\"F1\"}]}", "AxDataEntityViewMappedField"),
                Tuple.Create("AxTable", "{\"Fields\":[{\"Name\":\"F1\"}]}", "AxTableFieldString"),
                Tuple.Create("AxView", "{\"Fields\":[{\"Name\":\"F1\"}]}", "AxViewFieldBound"),
                Tuple.Create("AxMap", "{\"Fields\":[{\"Name\":\"F1\"}]}", "AxMapFieldString"),
                Tuple.Create("AxMenu", "{\"Elements\":[{\"Name\":\"M1\"}]}", "AxMenuElementMenuItem"),
                Tuple.Create("AxMenuExtension", "{\"Elements\":[{\"Name\":\"E1\",\"MenuElement\":{\"Name\":\"M1\"}}]}", "AxMenuElementMenuItem"),
                Tuple.Create("AxForm", "{\"Design\":{\"Controls\":[{\"Name\":\"Ctl1\"}]}}", "AxFormStringControl"),
                Tuple.Create("AxTableRelation", "{\"Constraints\":[{\"Name\":\"C1\"}]}", "AxTableRelationConstraintField"),
            };

            foreach (var tc in nestedCases)
            {
                var res = fx.Validator.ValidateTypedMetadata(tc.Item1, tc.Item2);
                Assert.False(res.IsValid, tc.Item1 + " accepted abstract collection item without $type: " + tc.Item2);
                string summary = res.FormatSummary();
                Assert.Contains("$type", summary, StringComparison.Ordinal);
                Assert.Contains(tc.Item3, summary, StringComparison.Ordinal);
                Assert.NotEmpty(res.Issues[0].AllowedValues);
                Assert.Contains(tc.Item3, res.Issues[0].AllowedValues);
            }

            // Direct validation across all 16 polymorphic base classes when "$type" is omitted, abstract, or wrong hierarchy.
            string[] all16Bases =
            {
                "AxFormControl", "AxDataEntityViewBaseField", "AxEdt", "AxTableField",
                "AxMapBaseField", "AxViewField", "AxAggregateMetabase", "AxDataEntity",
                "AxMenuElement", "AxTableRelationConstraint", "AxWorkflowProvider", "AxFormDataSource",
                "AxMenuItem", "AxMenuItemExtension", "AxQuery", "AxSecurityPolicyConstrainedEntity"
            };

            foreach (string baseName in all16Bases)
            {
                Type baseType = fx.SchemaProvider.ResolveMetadataType(baseName);
                var baseDef = fx.SchemaProvider.GetTypeDefinition(baseType);

                var missingTypeRes = fx.Validator.ValidateTypedMetadataNode(
                    baseType,
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["Name"] = "Item1" });
                Assert.False(missingTypeRes.IsValid, baseName + " accepted node missing $type.");
                Assert.Contains("$type", missingTypeRes.FormatSummary(), StringComparison.Ordinal);
                Assert.Contains(baseDef.OneOf[0].TypeName, missingTypeRes.Issues[0].AllowedValues);

                var wrongTypeRes = fx.Validator.ValidateTypedMetadataNode(
                    baseType,
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["$type"] = "AxLicenseCode", ["Name"] = "Item1" });
                Assert.False(wrongTypeRes.IsValid, baseName + " accepted unrelated $type AxLicenseCode.");
                Assert.Contains(baseDef.OneOf[0].TypeName, wrongTypeRes.FormatSummary(), StringComparison.Ordinal);

                if (baseType.IsAbstract)
                {
                    var abstractTypeRes = fx.Validator.ValidateTypedMetadataNode(
                        baseType,
                        new Dictionary<string, object>(StringComparer.Ordinal) { ["$type"] = baseName, ["Name"] = "Item1" });
                    Assert.False(abstractTypeRes.IsValid, baseName + " accepted abstract $type '" + baseName + "'.");
                }
            }

            // Helpful cross-type top-level hint check (#19): controlModifications on AxForm directs caller to updateControls.
            var formCtlModRes = fx.Validator.ValidateRequest(
                "AxForm",
                "{\"objectType\":\"AxForm\",\"objectName\":\"XvsForm\",\"controlModifications\":[]}",
                isCreate: false);
            Assert.False(formCtlModRes.IsValid);
            Assert.Contains("updateControls", formCtlModRes.FormatSummary(), StringComparison.Ordinal);
        }

        // ========================================================================================================
        // 5. VsTemplateDefaults Exhaustive Instantiation Tests (All 78 Authorable Types + All Variants)
        // ========================================================================================================

        [Theory]
        [MemberData(nameof(All78AuthorableObjectTypes))]
        public void VsTemplateDefaults_InstantiatesEveryAuthorableTypeWithValidNameAndSchemaValidGraph(string objectType)
        {
            var fx = Shared.Value;
            var mapping = fx.EmptyRegistry.GetProviderMapping(objectType);
            Assert.NotNull(mapping);

            string sampleName = mapping.IsExtension ? "CustTable.XvsExt" : "XvsSampleElement";
            object created = VsTemplateDefaults.CreateDefault(objectType, sampleName);
            Assert.NotNull(created);
            Assert.True(
                mapping.ElementClrType.IsAssignableFrom(created.GetType()),
                objectType + " created " + created.GetType().Name + " not assignable to " + mapping.ElementClrType.Name);

            string actualName = ReadPropertyString(created, "Name");
            Assert.False(string.IsNullOrWhiteSpace(actualName));
            if (objectType == "AxLabelFile")
                Assert.Equal(sampleName + "_en-US", actualName);
            else
                Assert.Equal(sampleName, actualName);

            // Adapter IElementTemplate<object> produces equivalent valid instance.
            var template = VsTemplateDefaults.ForType<object>(objectType);
            object viaAdapter = template.CreateNew(sampleName);
            Assert.NotNull(viaAdapter);
            Assert.Equal(created.GetType(), viaAdapter.GetType());

            // Default template instance extracts cleanly and writable graph passes SchemaValidator!
            var graph = fx.GraphMapper.ExtractGraph(created, GraphExtractionFormat.Full);
            StripNonWritableAdapterKeys(fx.SchemaProvider, created.GetType(), graph);
            var validation = fx.Validator.ValidateTypedMetadataNode(created.GetType(), graph);
            Assert.True(
                validation.IsValid,
                objectType + " default template instance failed SchemaValidator: " + validation.FormatSummary());
        }

        [Fact]
        public void VsTemplateDefaults_SpecializedVariants_MatchVisualStudioItemCreationWizardDefaults()
        {
            // Class variants: Class, Interface, RunnableClass, TestClass.
            var plainClass = VsTemplateDefaults.CreateClass("XvsMyClass");
            Assert.False(plainClass.IsInterface);
            Assert.Contains("internal final class XvsMyClass", plainClass.Declaration, StringComparison.Ordinal);
            Assert.Empty(ReadCollectionItems(plainClass, "Methods"));

            var iface = (AxClass)VsTemplateDefaults.CreateDefault("AxClass", "XvsIMyContract", new Dictionary<string, string> { ["Template"] = "Interface" });
            Assert.True(iface.IsInterface);
            Assert.Contains("interface XvsIMyContract", iface.Declaration, StringComparison.Ordinal);

            var runnable = (AxClass)VsTemplateDefaults.CreateDefault("AxClass", "XvsJob", new Dictionary<string, string> { ["Template"] = "RunnableClass" });
            var runnableMethods = ReadCollectionItems(runnable, "Methods");
            Assert.Single(runnableMethods);
            Assert.Equal("main", ReadPropertyString(runnableMethods[0], "Name"));

            var testCls = (AxClass)VsTemplateDefaults.CreateDefault("AxClass", "XvsSuiteTest", new Dictionary<string, string> { ["ClassKind"] = "TestClass" });
            Assert.Contains("extends SysTestCase", testCls.Declaration, StringComparison.Ordinal);
            Assert.Equal(
                new[] { "MyTest", "setup", "tearDown", "setupTestCase", "teardownTestCase" },
                ReadCollectionItems(testCls, "Methods").Select(m => ReadPropertyString(m, "Name")).ToArray());

            // Table, View, DataEntityView, AggregateDataEntity: 5 Auto* field groups + AutoIdentification.AutoPopulate == Yes.
            var table = VsTemplateDefaults.CreateTable("XvsTable", includeZeroDeleteMethod: true);
            Assert.Equal("Yes", ReadPropertyString(table, "AllowRowVersionChangeTracking"));
            AssertHasFiveStandardFieldGroups(ReadCollectionItems(table, "FieldGroups"));
            Assert.Contains(ReadCollectionItems(table, "Methods"), m => ReadPropertyString(m, "Name") == "shouldThrowExceptionOnZeroDelete");

            var view = VsTemplateDefaults.CreateView("XvsView");
            Assert.Equal("Metadata", view.ViewMetadata.Name);
            AssertHasFiveStandardFieldGroups(ReadCollectionItems(view, "FieldGroups"));

            var entity = VsTemplateDefaults.CreateDataEntityView("XvsEntity");
            Assert.Equal("Metadata", entity.ViewMetadata.Name);
            Assert.Contains(ReadCollectionItems(entity.ViewMetadata, "Methods"), m => ReadPropertyString(m, "Name") == "classDeclaration");
            AssertHasFiveStandardFieldGroups(ReadCollectionItems(entity, "FieldGroups"));

            var compositeEntity = VsTemplateDefaults.CreateCompositeDataEntityView("XvsCompositeEntity");
            Assert.Contains("[CompositeDataEntityView]", compositeEntity.Declaration, StringComparison.Ordinal);

            var aggEntity = VsTemplateDefaults.CreateAggregateDataEntity("XvsAggEntity");
            Assert.Equal("DataSource", aggEntity.AggregateViewDataSource.Name);
            Assert.Equal("Yes", ReadPropertyString(aggEntity, "IsReadOnly"));
            AssertHasFiveStandardFieldGroups(ReadCollectionItems(aggEntity, "FieldGroups"));

            // Queries: Simple & Composite.
            var qSimple = (AxQuerySimple)VsTemplateDefaults.CreateDefault("AxQuery", "XvsQuerySimple");
            Assert.Contains(ReadCollectionItems(qSimple, "Methods"), m => ReadPropertyString(m, "Name") == "classDeclaration");
            var qComposite = (AxQueryComposite)VsTemplateDefaults.CreateDefault("AxQuery", "XvsQueryComp", new Dictionary<string, string> { ["QueryType"] = "Composite" });
            Assert.Contains(ReadCollectionItems(qComposite, "Methods"), m => ReadPropertyString(m, "Name") == "classDeclaration");

            // All 10 EDT subtypes + EdtTime.Extends == "TimeOfDay".
            var expectedEdts = new Dictionary<string, Type>(StringComparer.Ordinal)
            {
                ["String"] = typeof(AxEdtString),
                ["Int"] = typeof(AxEdtInt),
                ["Int64"] = typeof(AxEdtInt64),
                ["Real"] = typeof(AxEdtReal),
                ["Enum"] = typeof(AxEdtEnum),
                ["Date"] = typeof(AxEdtDate),
                ["UtcDateTime"] = typeof(AxEdtUtcDateTime),
                ["Time"] = typeof(AxEdtTime),
                ["Guid"] = typeof(AxEdtGuid),
                ["Container"] = typeof(AxEdtContainer),
            };
            foreach (var kv in expectedEdts)
            {
                object edt = VsTemplateDefaults.CreateDefault("AxEdt", "XvsEdt_" + kv.Key, new Dictionary<string, string> { ["EdtType"] = kv.Key });
                Assert.IsType(kv.Value, edt);
                Assert.Equal("XvsEdt_" + kv.Key, ReadPropertyString(edt, "Name"));
            }
            var edtTime = VsTemplateDefaults.CreateEdtTime("XvsTimeEdt");
            Assert.Equal("TimeOfDay", edtTime.Extends);

            // Enum, Form, WorkflowApproval (4 outcomes), AggregateMeasurement, Report, ReportLayoutTemplate, PCFControl Resource, LabelFile.
            var axEnum = VsTemplateDefaults.CreateEnum("XvsStatus");
            Assert.Equal("No", ReadPropertyString(axEnum, "UseEnumValue"));
            Assert.True(axEnum.IsExtensible);

            var axForm = VsTemplateDefaults.CreateForm("XvsForm");
            Assert.NotNull(axForm.Design);
            Assert.Equal("FormDesign", axForm.Design.Name);
            Assert.Contains(ReadCollectionItems(axForm, "Methods"), m => ReadPropertyString(m, "Name") == "classDeclaration");

            var approval = VsTemplateDefaults.CreateWorkflowApproval("XvsApproval");
            Assert.Equal("Approve", approval.Approve?.Name);
            Assert.Equal("Complete", ReadPropertyString(approval.Approve, "Type"));
            Assert.Equal("Deny", approval.Deny?.Name);
            Assert.Equal("Deny", ReadPropertyString(approval.Deny, "Type"));
            Assert.Equal("Reject", approval.Reject?.Name);
            Assert.Equal("Return", ReadPropertyString(approval.Reject, "Type"));
            Assert.Equal("RequestChange", approval.RequestChange?.Name);
            Assert.Equal("RequestChange", ReadPropertyString(approval.RequestChange, "Type"));

            var measurement = VsTemplateDefaults.CreateAggregateMeasurement("XvsMeasurement");
            var measureGroups = ReadCollectionItems(measurement, "MeasureGroups");
            Assert.Single(measureGroups);
            Assert.Equal("MeasureGroup1", ReadPropertyString(measureGroups[0], "Name"));

            var report = VsTemplateDefaults.CreateReport("XvsReport");
            Assert.Equal("Parameters", report.DefaultParameterGroup?.Name);

            var layout = VsTemplateDefaults.CreateReportLayoutTemplate("XvsLayout");
            Assert.Equal("Black", layout.BodySectionStyle?.BorderColor?.Default);
            Assert.Equal("14pt", layout.HeaderTemplate?.ReportTitle?.Style?.Font?.FontSize);
            Assert.Equal("UserId", layout.FooterTemplate?.UserId?.Name);

            var pcfResource = VsTemplateDefaults.CreateResource("XvsPcf", new Dictionary<string, string> { ["Template"] = "PCFControlResource" });
            Assert.Equal("PCFControl", ReadPropertyString(pcfResource, "TypeOfResource"));

            var labelFile = VsTemplateDefaults.CreateLabelFile("XvsLabels", "fr-FR");
            Assert.Equal("XvsLabels_fr-FR", labelFile.Name);
            Assert.Equal("XvsLabels", labelFile.LabelFileId);
            Assert.Equal("fr-FR", labelFile.Language);
            Assert.Equal("XvsLabels.fr-FR.label.txt", labelFile.LabelContentFileName);
        }

        // ========================================================================================================
        // 6. In-Memory Overlay Provider & PlatformValidatorRunner Pre-Save Gate Tests (Zero Disk Writes)
        // ========================================================================================================

        [Fact]
        public void InMemoryOverlayAndPlatformValidatorRunner_ValidateUnsavedCandidatesWithoutTouchingInnerProvider()
        {
            var fx = Shared.Value;
            Assert.InRange(fx.PlatformValidators.DiscoveredValidatorTypes.Count, 60, 65);

            var fakeStore = new InMemoryFakeProviderHarness(fx.EmptyRegistry);
            IMetadataProvider baseProvider = fakeStore.Provider;

            // Seed a non-extensible base enum in memory; inner write counter stays 0 during overlay & validation.
            var lockedEnum = VsTemplateDefaults.CreateEnum("XvsLockedBaseEnum");
            lockedEnum.IsExtensible = false;
            fakeStore.Seed("AxEnum", "XvsLockedBaseEnum", lockedEnum);

            var candidateTable = VsTemplateDefaults.CreateTable("XvsUnsavedTable");
            var modelInfo = new ModelInfo { Name = "testcust", Module = "testcust" };
            IMetadataProvider overlaid = new InMemoryOverlayMetadataProvider(
                baseProvider,
                new[] { new OverlayEntry("AxTable", "XvsUnsavedTable", candidateTable, modelInfo) },
                fx.EmptyRegistry).AsProvider();

            Assert.False(baseProvider.Tables.Exists("XvsUnsavedTable"));
            Assert.True(overlaid.Tables.Exists("XvsUnsavedTable"));
            Assert.NotNull(overlaid.Tables.Read("XvsUnsavedTable"));
            Assert.Contains("XvsUnsavedTable", overlaid.Tables.GetPrimaryKeys());
            Assert.Contains("XvsUnsavedTable", overlaid.Tables.ListObjects("testcust"));
            Assert.Contains("XvsUnsavedTable", overlaid.Tables.ListObjectsForModel("testcust"));
            Assert.Equal(0, fakeStore.DiskWriteCallCount);

            // PlatformValidatorRunner catches invalid PrimaryIndex referencing a nonexistent index BEFORE any save!
            var invalidTable = VsTemplateDefaults.CreateTable("XvsInvalidTable");
            invalidTable.PrimaryIndex = "NonExistentIdx";
            var invalidValidation = fx.PlatformValidators.ValidateCandidate(
                baseProvider,
                "AxTable",
                "XvsInvalidTable",
                invalidTable,
                existingOrNull: null,
                targetModel: modelInfo);

            Assert.False(invalidValidation.IsValid, "PlatformValidatorRunner must flag nonexistent PrimaryIndex on unsaved AxTable.");
            Assert.Equal(0, fakeStore.DiskWriteCallCount);

            // Baseline subtraction: if existingOrNull already had the exact same error, unrelated edits are not blocked by pre-existing debt.
            var unchangedCopy = VsTemplateDefaults.CreateTable("XvsInvalidTable");
            unchangedCopy.PrimaryIndex = "NonExistentIdx";
            var diffedValidation = fx.PlatformValidators.ValidateCandidate(
                baseProvider,
                "AxTable",
                "XvsInvalidTable",
                unchangedCopy,
                existingOrNull: invalidTable,
                targetModel: modelInfo);
            Assert.True(diffedValidation.IsValid, "Baseline error subtraction must suppress pre-existing identical diagnostics.");

            // Atomic ElementHandler<AxTable> pre-save gate: zero disk writes on schema or validator failure; 1 write on valid create.
            Type handlerType = typeof(ElementHandler<>).MakeGenericType(typeof(AxTable));
            var tableHandler = (IElementHandler)Activator.CreateInstance(
                handlerType,
                new object[]
                {
                    "AxTable",
                    new Func<IMetadataProvider>(() => baseProvider),
                    VsTemplateDefaults.ForType<AxTable>("AxTable"),
                    fx.Validator,
                    fx.GraphMapper,
                    fx.PlatformValidators,
                    null,
                    null,
                    null
                });

            var saveInfo = new ModelSaveInfo { Id = 1, Layer = 14 };
            var badSchemaCreate = tableHandler.Create(new ElementWriteInput(
                "AxTable",
                "XvsAtomicBadSchema",
                rawJson: "{\"objectType\":\"AxTable\",\"objectName\":\"XvsAtomicBadSchema\",\"bogusKey\":1}",
                saveInfo: saveInfo,
                targetModel: modelInfo));
            Assert.False(badSchemaCreate.Success);
            Assert.Equal(0, fakeStore.DiskWriteCallCount);

            var badValidatorCreate = tableHandler.Create(new ElementWriteInput(
                "AxTable",
                "XvsAtomicBadValidator",
                rawJson: "{\"objectType\":\"AxTable\",\"objectName\":\"XvsAtomicBadValidator\",\"properties\":{\"PrimaryIndex\":\"MissingIdx\"}}",
                saveInfo: saveInfo,
                targetModel: modelInfo,
                properties: new Dictionary<string, string> { ["PrimaryIndex"] = "MissingIdx" }));
            Assert.False(badValidatorCreate.Success);
            Assert.Contains("Platform validation failed", badValidatorCreate.Message, StringComparison.Ordinal);
            Assert.Equal(0, fakeStore.DiskWriteCallCount);

            // Seed standard ModuleAxapta enum with General member in memory so Microsoft's real AxTableValidator resolves AxTable.Modules cleanly.
            var moduleEnum = VsTemplateDefaults.CreateEnum("ModuleAxapta");
            fx.GraphMapper.ApplyGraph(moduleEnum, new Dictionary<string, object>
            {
                ["EnumValues"] = new List<object>
                {
                    new Dictionary<string, object> { ["Name"] = "General" }
                }
            });
            fakeStore.Seed("AxEnum", "ModuleAxapta", moduleEnum);
            var goodCreate = tableHandler.Create(new ElementWriteInput(
                "AxTable",
                "XvsAtomicValidTable",
                rawJson: "{\"objectType\":\"AxTable\",\"objectName\":\"XvsAtomicValidTable\"}",
                saveInfo: saveInfo,
                targetModel: modelInfo));
            Assert.True(goodCreate.Success, goodCreate.Message);
            Assert.Equal(1, fakeStore.DiskWriteCallCount);
        }

        // ========================================================================================================
        // Internal Synthesis, Verification & In-Memory Fake Provider Helpers
        // ========================================================================================================

        private static void AssertSchemaDocumentIntegrity(TypeSchemaDocument doc)
        {
            Assert.NotNull(doc.Root);
            Assert.NotEmpty(doc.Defs);
            Assert.True(doc.Defs.ContainsKey(doc.Root.DefKey), "Root def '" + doc.Root.DefKey + "' missing from $defs.");

            foreach (var def in doc.Defs.Values)
            {
                Assert.NotNull(def);
                foreach (var opt in def.OneOf)
                {
                    AssertRefResolves(doc, opt.RefPath, def.DefKey + ".oneOf[" + opt.TypeName + "]");
                }

                foreach (var prop in def.Properties.Values)
                {
                    Assert.NotNull(prop);
                    if (prop.RefPath != null)
                        AssertRefResolves(doc, prop.RefPath, def.DefKey + "." + prop.Name);
                    if (prop.ArrayItemRefPath != null)
                        AssertRefResolves(doc, prop.ArrayItemRefPath, def.DefKey + "." + prop.Name + "[]");
                }
            }

            var jsonObj = doc.ToJsonObject();
            Assert.NotNull(jsonObj);
            Assert.True(jsonObj.ContainsKey("$defs"));
        }

        private static void AssertRefResolves(TypeSchemaDocument doc, string refPath, string context)
        {
            Assert.StartsWith("#/$defs/", refPath, StringComparison.Ordinal);
            string key = refPath.Substring("#/$defs/".Length);
            Assert.True(doc.Defs.ContainsKey(key), context + " references missing $defs key '" + key + "'.");
            Assert.NotNull(doc.Defs[key]);
        }

        private static IEnumerable<PropertyInfo> GetMostDerivedReflectableProperties(Type clrType)
        {
            var byName = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    continue;
                if (prop.Name == "Owner")
                    continue;
                if (prop.Name == "Parent" && prop.PropertyType != typeof(string) && !prop.PropertyType.IsValueType)
                    continue;

                if (!byName.TryGetValue(prop.Name, out var existing)
                    || GetInheritanceDepth(prop.DeclaringType) > GetInheritanceDepth(existing.DeclaringType))
                {
                    byName[prop.Name] = prop;
                }
            }
            return byName.Values;
        }

        private static int GetInheritanceDepth(Type t)
        {
            int d = 0;
            for (Type cur = t; cur != null; cur = cur.BaseType) d++;
            return d;
        }

        private static bool IsConceptualPolymorphicBaseOnly(TypeDefinitionSchema def, Type clrType) =>
            def.IsPolymorphic && !def.OneOf.Any(o => o.ClrType == clrType);

        private static bool CanPopulateCollectionProperty(PropertySchemaMetadata prop, object defaultOwner)
        {
            if (prop.ClrType.Name.StartsWith("IAxODataCollection", StringComparison.Ordinal))
                return false;

            object existingCol = null;
            if (defaultOwner != null)
            {
                try { existingCol = prop.PropertyInfo.GetValue(defaultOwner); } catch { }
            }

            if (existingCol != null)
            {
                Type liveColType = existingCol.GetType();
                if (!MetadataSchemaProvider.HasSingleArgAddMethod(liveColType))
                    return false;
                if (existingCol is IList nonGenericList && nonGenericList.IsReadOnly)
                    return false;
                var isRoProp = liveColType.GetProperty("IsReadOnly", BindingFlags.Public | BindingFlags.Instance)
                    ?? liveColType.GetInterfaces()
                        .Select(i => i.GetProperty("IsReadOnly", BindingFlags.Public | BindingFlags.Instance))
                        .FirstOrDefault(p => p != null);
                if (isRoProp?.PropertyType == typeof(bool))
                {
                    try
                    {
                        if ((bool)isRoProp.GetValue(existingCol))
                            return false;
                    }
                    catch { }
                }
                return true;
            }

            if (!prop.CanWrite)
                return false;
            if (prop.ClrType.IsInterface || prop.ClrType.IsAbstract || prop.ClrType.GetConstructor(Type.EmptyTypes) == null)
                return false;
            return MetadataSchemaProvider.HasSingleArgAddMethod(prop.ClrType);
        }

        private static void StripNonWritableAdapterKeys(
            MetadataSchemaProvider schemaProvider,
            Type runtimeType,
            Dictionary<string, object> node)
        {
            if (runtimeType == null || node == null) return;
            var def = schemaProvider.GetTypeDefinition(runtimeType);
            foreach (string key in node.Keys.ToList())
            {
                if (string.Equals(key, "$type", StringComparison.OrdinalIgnoreCase)) continue;
                if (def.TryGetProperty(key, out var prop) && !prop.AcceptsJsonInput)
                    node.Remove(key);
            }
        }

        private static Dictionary<string, object> SynthesizePositivePayload(
            MetadataSchemaProvider schemaProvider,
            TypeDefinitionSchema def,
            object defaultInstance,
            bool includeOneLevelCollections)
        {
            var payload = new Dictionary<string, object>(StringComparer.Ordinal);

            // AxMenuExtensionElement.Name delegates directly to MenuElement.Name; ensure MenuElement is populated first!
            if (def.ClrType == typeof(AxMenuExtensionElement))
            {
                payload["MenuElement"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$type"] = "AxMenuElementMenuItem",
                    ["Name"] = "XvsChild_1"
                };
            }

            foreach (var prop in def.Properties.Values)
            {
                if (!prop.AcceptsJsonInput || payload.ContainsKey(prop.Name))
                    continue;

                // Skip ergonomic/special discriminator properties handled separately.
                if (typeof(AxFormControl).IsAssignableFrom(def.ClrType) && string.Equals(prop.Name, "Type", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (prop.Kind == PropertySchemaKind.Scalar && prop.CanWrite)
                {
                    payload[prop.Name] = SynthesizeScalarValue(def.ClrType, prop, defaultInstance);
                }
                else if (prop.Kind == PropertySchemaKind.Enum && prop.CanWrite && prop.EnumValues != null && prop.EnumValues.Count > 0)
                {
                    payload[prop.Name] = PickNonDefaultEnumName(prop);
                }
                else if (includeOneLevelCollections && prop.Kind == PropertySchemaKind.Array && prop.ArrayItemClrType != null)
                {
                    if (!CanPopulateCollectionProperty(prop, defaultInstance))
                        continue;

                    if (prop.ArrayItemKind == PropertySchemaKind.Scalar)
                    {
                        payload[prop.Name] = new List<object>
                        {
                            SynthesizePrimitiveByScalarName(prop.ArrayItemScalarType, prop.ArrayItemClrType, "XvsItem_1")
                        };
                    }
                    else if (prop.ArrayItemKind == PropertySchemaKind.Enum && prop.EnumValues != null && prop.EnumValues.Count > 0)
                    {
                        payload[prop.Name] = new List<object> { PickNonDefaultEnumName(prop) };
                    }
                    else if (prop.ArrayItemKind == PropertySchemaKind.Object || prop.ArrayItemKind == PropertySchemaKind.Polymorphic)
                    {
                        Type concreteItemType = PickInstantiableType(schemaProvider, prop.ArrayItemClrType);
                        if (concreteItemType != null)
                        {
                            object childBlank = Activator.CreateInstance(concreteItemType);
                            var childDef = schemaProvider.GetTypeDefinition(concreteItemType);
                            var childNode = SynthesizePositivePayload(schemaProvider, childDef, childBlank, includeOneLevelCollections: false);
                            if (childDef.TryGetProperty("Name", out var nameProp) && nameProp.CanWrite && nameProp.Kind == PropertySchemaKind.Scalar)
                                childNode["Name"] = concreteItemType == typeof(AxFormDesign) ? "FormDesign" : "XvsChild_1";
                            if (prop.ArrayItemKind == PropertySchemaKind.Polymorphic || concreteItemType != prop.ArrayItemClrType || MetadataSchemaProvider.RequiresExplicitDiscriminator(concreteItemType))
                                childNode["$type"] = concreteItemType.Name;

                            payload[prop.Name] = new List<object> { childNode };
                        }
                    }
                }
            }

            return payload;
        }

        private static string PickNonDefaultEnumName(PropertySchemaMetadata prop)
        {
            string defaultStr = Convert.ToString(prop.DefaultValue, CultureInfo.InvariantCulture);
            foreach (string candidate in prop.EnumValues)
            {
                if (!string.Equals(candidate, defaultStr, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
            return prop.EnumValues[0];
        }

        private static object SynthesizeScalarValue(Type ownerType, PropertySchemaMetadata prop, object defaultInstance)
        {
            if (ownerType == typeof(AxFormDesign) && string.Equals(prop.Name, "Name", StringComparison.OrdinalIgnoreCase))
                return "FormDesign";

            Type underlying = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            object curDefault = null;
            if (defaultInstance != null)
            {
                try { curDefault = prop.PropertyInfo.GetValue(defaultInstance); } catch { }
            }

            if (underlying == typeof(bool))
            {
                bool defBool = curDefault is bool b && b;
                return !defBool;
            }

            return SynthesizePrimitiveByScalarName(prop.ScalarType, underlying, "Xvs_" + prop.Name);
        }

        private static object SynthesizePrimitiveByScalarName(string scalarType, Type underlying, string seed)
        {
            switch (scalarType)
            {
                case "string":
                    return seed;
                case "boolean":
                    return true;
                case "integer":
                    if (underlying == typeof(byte)) return (byte)7;
                    if (underlying == typeof(short)) return (short)17;
                    if (underlying == typeof(long)) return 42L;
                    return 42;
                case "number":
                    if (underlying == typeof(float)) return 3.5f;
                    if (underlying == typeof(double)) return 7.25d;
                    return 12.5m;
                case "guid":
                    return "11111111-2222-3333-4444-555555555555";
                case "datetime":
                    return new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc).ToString("O");
                default:
                    return seed;
            }
        }

        private static Type PickInstantiableType(MetadataSchemaProvider schemaProvider, Type targetOrBaseType)
        {
            if (targetOrBaseType == null || targetOrBaseType == typeof(object))
                return null;

            var def = schemaProvider.GetTypeDefinition(targetOrBaseType);
            if (def.IsPolymorphic && def.OneOf.Count > 0)
            {
                foreach (var opt in def.OneOf)
                {
                    if (!opt.ClrType.IsAbstract && opt.ClrType.GetConstructor(Type.EmptyTypes) != null)
                        return opt.ClrType;
                }
            }

            if (!targetOrBaseType.IsAbstract && targetOrBaseType.GetConstructor(Type.EmptyTypes) != null)
                return targetOrBaseType;

            return null;
        }

        private static void AssertSynthesizedPropertiesRoundTripped(
            Type ownerType,
            TypeDefinitionSchema def,
            object liveInstance,
            Dictionary<string, object> sentPayload,
            Dictionary<string, object> extractedPayload)
        {
            foreach (var kv in sentPayload)
            {
                if (string.Equals(kv.Key, "$type", StringComparison.OrdinalIgnoreCase))
                    continue;

                Assert.True(def.TryGetProperty(kv.Key, out var propMeta));

                // Compare extracted JSON against actual post-apply CLR getter value (handles coupled properties where
                // setting a later property on the same class legitimately updates a shared backing field, while still
                // catching ANY silent drop in ApplyGraph or ExtractGraph!).
                object liveValue = propMeta.PropertyInfo.GetValue(liveInstance);
                if (liveValue == null)
                    continue;

                Assert.True(
                    extractedPayload.TryGetValue(propMeta.Name, out object extractedVal),
                    ownerType.Name + "." + propMeta.Name + " was non-null on CLR instance but omitted by ExtractGraph.");

                if (propMeta.Kind == PropertySchemaKind.Array)
                {
                    var sentList = Assert.IsAssignableFrom<IList>(kv.Value);
                    var gotList = Assert.IsAssignableFrom<IList>(extractedVal);
                    int liveCount = ((IEnumerable)liveValue).Cast<object>().Count();
                    Assert.Equal(liveCount, gotList.Count);
                    if (propMeta.CanWrite)
                        Assert.Equal(sentList.Count, gotList.Count);

                    if (gotList.Count > 0 && sentList.Count > 0 && sentList[0] is Dictionary<string, object> sentChild)
                    {
                        var gotChild = Assert.IsType<Dictionary<string, object>>(gotList[0]);
                        if (sentChild.TryGetValue("$type", out object expectedSub)
                            && !string.Equals(Convert.ToString(expectedSub), propMeta.ArrayItemClrType?.Name, StringComparison.Ordinal))
                        {
                            Assert.True(
                                gotChild.TryGetValue("$type", out object actualSub),
                                ownerType.Name + "." + propMeta.Name + "[0] lost polymorphic $type discriminator on ExtractGraph.");
                            Assert.Equal(Convert.ToString(expectedSub), Convert.ToString(actualSub));
                        }
                    }
                }
                else if (propMeta.Kind == PropertySchemaKind.Object || propMeta.Kind == PropertySchemaKind.Polymorphic)
                {
                    var gotObj = Assert.IsType<Dictionary<string, object>>(extractedVal);
                    if (kv.Value is Dictionary<string, object> sentObj
                        && sentObj.TryGetValue("$type", out object expectedType)
                        && !string.Equals(Convert.ToString(expectedType), propMeta.TargetClrType?.Name, StringComparison.Ordinal))
                    {
                        Assert.True(gotObj.TryGetValue("$type", out object actualType));
                        Assert.Equal(Convert.ToString(expectedType), Convert.ToString(actualType));
                    }
                }
                else if (propMeta.Kind == PropertySchemaKind.Enum)
                {
                    // Multiple enum names can share an underlying integer value (aliases); compare via Enum.Parse!
                    Type enumType = Nullable.GetUnderlyingType(propMeta.ClrType) ?? propMeta.ClrType;
                    object liveEnum = Enum.Parse(enumType, liveValue.ToString(), ignoreCase: true);
                    object gotEnum = Enum.Parse(enumType, Convert.ToString(extractedVal), ignoreCase: true);
                    Assert.Equal(liveEnum, gotEnum);
                }
                else if (propMeta.ScalarType == "number" || propMeta.ScalarType == "integer")
                {
                    decimal expectedNum = Convert.ToDecimal(liveValue, CultureInfo.InvariantCulture);
                    decimal actualNum = Convert.ToDecimal(extractedVal, CultureInfo.InvariantCulture);
                    Assert.Equal(expectedNum, actualNum);
                }
                else
                {
                    string expectedStr = FormatLiveScalar(liveValue);
                    string actualStr = Convert.ToString(extractedVal, CultureInfo.InvariantCulture);
                    Assert.Equal(expectedStr, actualStr);
                }
            }
        }

        private static string FormatLiveScalar(object liveValue)
        {
            if (liveValue is Guid g) return g.ToString("D");
            if (liveValue is DateTime dt) return dt.ToString("O");
            var valProp = liveValue.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            if (valProp != null && liveValue.GetType().Name == "CDataString")
                return Convert.ToString(valProp.GetValue(liveValue), CultureInfo.InvariantCulture);
            return Convert.ToString(liveValue, CultureInfo.InvariantCulture);
        }

        private static string ReadPropertyString(object target, string propertyName)
        {
            if (target == null) return null;
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            return prop?.GetValue(target)?.ToString();
        }

        private static List<object> ReadCollectionItems(object target, string propertyName)
        {
            if (target == null) return new List<object>();
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (!(prop?.GetValue(target) is IEnumerable enumerable))
                return new List<object>();
            return enumerable.Cast<object>().ToList();
        }

        private static void AssertHasFiveStandardFieldGroups(IReadOnlyList<object> items)
        {
            var names = items.Select(i => ReadPropertyString(i, "Name")).ToArray();
            Assert.Equal(
                new[] { "AutoReport", "AutoLookup", "AutoIdentification", "AutoSummary", "AutoBrowse" },
                names);

            object autoId = items.Single(i => ReadPropertyString(i, "Name") == "AutoIdentification");
            Assert.Equal("Yes", ReadPropertyString(autoId, "AutoPopulate"));
        }

        private sealed class StubElementHandler : IElementHandler
        {
            private static readonly string[] EmptyKeys = new string[0];
            private static readonly IReadOnlyDictionary<string, Type> EmptyAliases =
                new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

            public StubElementHandler(string objectType, Type clrType, string baseObjectType)
            {
                ObjectType = objectType;
                ClrType = clrType;
                BaseObjectType = baseObjectType;
            }

            public string ObjectType { get; }
            public Type ClrType { get; }
            public string BaseObjectType { get; }
            public IReadOnlyCollection<string> SupportedCreateKeys => EmptyKeys;
            public IReadOnlyCollection<string> SupportedUpdateKeys => EmptyKeys;
            public IReadOnlyDictionary<string, Type> PropertyAliasTargets => EmptyAliases;
            public IReadOnlyCollection<string> AllowedPropertyModifications => EmptyKeys;

            public XppVsCode.Server.MetaModel.MetaModelResult Create(ElementWriteInput input) =>
                new XppVsCode.Server.MetaModel.MetaModelResult { Success = true };
            public XppVsCode.Server.MetaModel.MetaModelResult Update(ElementWriteInput input) =>
                new XppVsCode.Server.MetaModel.MetaModelResult { Success = true };
            public XppVsCode.Server.MetaModel.ReadObjectResult Read(string objectName) =>
                new XppVsCode.Server.MetaModel.ReadObjectResult { Success = true, ObjectType = ObjectType, ObjectName = objectName };
            public IReadOnlyList<string> NamesInModel(string modelName) => EmptyKeys;
            public object ReadStoredCopy(string objectName) => null;
            public StoredElementCheck CheckStored(object element, bool includePlatform) => throw new NotSupportedException();
            public void SaveStored(object element, ModelSaveInfo saveInfo) => throw new NotSupportedException();
        }

        /// <summary>
        /// Pure in-memory <see cref="RealProxy"/> implementation of <see cref="IMetadataProvider"/> and all 84 sub-providers
        /// for fast Tier 1 validator and overlay testing without touching disk.
        /// </summary>
        private sealed class InMemoryFakeProviderHarness
        {
            private readonly IElementTypeRegistry _registry;
            private readonly Dictionary<string, Dictionary<string, object>> _objectsByProp =
                new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, object> _subProviders =
                new Dictionary<string, object>(StringComparer.Ordinal);

            public InMemoryFakeProviderHarness(IElementTypeRegistry registry)
            {
                _registry = registry;
                Provider = (IMetadataProvider)new RootProxy(this).GetTransparentProxy();
            }

            public IMetadataProvider Provider { get; }
            public int DiskWriteCallCount { get; private set; }

            public void Seed(string objectType, string name, object instance)
            {
                var mapping = _registry.GetProviderMapping(objectType);
                if (!_objectsByProp.TryGetValue(mapping.ProviderPropertyName, out var map))
                {
                    map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    _objectsByProp[mapping.ProviderPropertyName] = map;
                }
                map[name] = instance;
            }

            private object GetOrCreateSubProvider(PropertyInfo prop)
            {
                if (!_subProviders.TryGetValue(prop.Name, out object sub))
                {
                    if (!_objectsByProp.TryGetValue(prop.Name, out var store))
                    {
                        store = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        _objectsByProp[prop.Name] = store;
                    }
                    sub = new SubProxy(this, prop.PropertyType, store).GetTransparentProxy();
                    _subProviders[prop.Name] = sub;
                }
                return sub;
            }

            private sealed class RootProxy : RealProxy
            {
                private readonly InMemoryFakeProviderHarness _owner;

                public RootProxy(InMemoryFakeProviderHarness owner) : base(typeof(IMetadataProvider))
                {
                    _owner = owner;
                }

                public override IMessage Invoke(IMessage msg)
                {
                    var mcm = (IMethodCallMessage)msg;
                    var method = (MethodInfo)mcm.MethodBase;
                    object[] args = mcm.Args;

                    if (method.Name == "get_Item" && args.Length == 1 && args[0] is Type elemType)
                    {
                        if (_owner._registry.TryGetProviderMapping(elemType.Name, out var mapping))
                        {
                            object sub = _owner.GetOrCreateSubProvider(mapping.ProviderProperty);
                            return new ReturnMessage(sub, null, 0, mcm.LogicalCallContext, mcm);
                        }
                        return new ReturnMessage(null, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    if (method.Name.StartsWith("get_", StringComparison.Ordinal) && args.Length == 0)
                    {
                        string propName = method.Name.Substring(4);
                        var prop = typeof(IMetadataProvider).GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                        if (prop != null && prop.PropertyType.IsInterface)
                        {
                            object sub = _owner.GetOrCreateSubProvider(prop);
                            return new ReturnMessage(sub, null, 0, mcm.LogicalCallContext, mcm);
                        }
                        return new ReturnMessage(null, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    if (method.Name == "GetEnumerator")
                    {
                        var empty = Enumerable.Empty<IMetadataObjectProvider>().GetEnumerator();
                        return new ReturnMessage(empty, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    if (method.Name == "Dispose")
                        return new ReturnMessage(null, null, 0, mcm.LogicalCallContext, mcm);

                    return new ReturnMessage(GetDefaultValue(method.ReturnType), null, 0, mcm.LogicalCallContext, mcm);
                }
            }

            private sealed class SubProxy : RealProxy
            {
                private readonly InMemoryFakeProviderHarness _owner;
                private readonly Dictionary<string, object> _store;

                public SubProxy(InMemoryFakeProviderHarness owner, Type ifaceType, Dictionary<string, object> store)
                    : base(ifaceType)
                {
                    _owner = owner;
                    _store = store;
                }

                public override IMessage Invoke(IMessage msg)
                {
                    var mcm = (IMethodCallMessage)msg;
                    var method = (MethodInfo)mcm.MethodBase;
                    object[] args = mcm.Args;

                    switch (method.Name)
                    {
                        case "Create":
                        case "Update":
                        case "Delete":
                            _owner.DiskWriteCallCount++;
                            return new ReturnMessage(null, null, 0, mcm.LogicalCallContext, mcm);

                        case "Exists" when args.Length == 1 && args[0] is string name:
                            return new ReturnMessage(_store.ContainsKey(name), null, 0, mcm.LogicalCallContext, mcm);

                        case "Read" when args.Length >= 1 && args[0] is string readName:
                            _store.TryGetValue(readName, out object found);
                            return new ReturnMessage(found, args, args.Length, mcm.LogicalCallContext, mcm);

                        case "GetPrimaryKeys":
                        case "GetPrimaryKeysFilteredByType":
                        case "ListObjects":
                        case "ListObjectsForModel":
                            return new ReturnMessage(_store.Keys.ToList(), null, 0, mcm.LogicalCallContext, mcm);

                        case "GetPrimaryKeysWithModelInfo":
                            return new ReturnMessage(new List<Tuple<string, ModelInfoCollection>>(), null, 0, mcm.LogicalCallContext, mcm);

                        case "GetModelInfo":
                            return new ReturnMessage(new ModelInfoCollection(), null, 0, mcm.LogicalCallContext, mcm);
                    }

                    return new ReturnMessage(GetDefaultValue(method.ReturnType), null, 0, mcm.LogicalCallContext, mcm);
                }
            }

            private static object GetDefaultValue(Type t) =>
                t == null || t == typeof(void) || !t.IsValueType ? null : Activator.CreateInstance(t);
        }
    }

    public class ComputedFieldRulesTests
    {
        private static ComputedFieldFindings Check(string source, bool isEntity = true, string method = "col") =>
            new ComputedFieldRules(new ChainOfCommandClasses()).CheckComputedColumn(null, new ComputedColumnReference
            {
                IsEntity = isEntity,
                ElementName = "XvsCfCmpEntity",
                FieldName = "Col",
                Path = "Fields[Col].ComputedFieldMethod",
                Method = method,
                ElementMethods = new[] { new AxMethod { Name = "col", Source = source } },
            });

        [Fact]
        public void StaticStrMethodWithoutParametersPasses()
        {
            var f = Check("private static str col()\n{\n    return '1';\n}");
            Assert.Empty(f.Errors);
            Assert.Empty(f.Warnings);
        }

        [Theory]
        [InlineData("private str col()\n{\n    return '1';\n}", "must be static")]
        [InlineData("private static int col()\n{\n    return 1;\n}", "must return str")]
        public void InstanceOrNonStrMethodIsRefusedWithAnExample(string source, string expected)
        {
            var f = Check(source);
            var error = Assert.Single(f.Errors);
            Assert.Contains(expected, error.Format());
            Assert.Contains("private static str col()", error.Format());
        }

        [Fact]
        public void MissingMethodIsRefused()
        {
            var f = Check("private static str col()\n{\n    return '1';\n}", method: "other");
            Assert.Contains("does not exist", Assert.Single(f.Errors).Format());
            Assert.Contains("isComputedField false", Check("", method: "").Errors.Single().Format());
        }

        [Fact]
        public void ParametersWarnOnEntitiesButOneIsFineOnViews()
        {
            const string oneParameter = "public static str col(int _branch)\n{\n    return '1';\n}";
            Assert.Single(Check(oneParameter).Warnings);
            Assert.Empty(Check(oneParameter, isEntity: false).Warnings);
            Assert.Single(Check("public static str col(int _a, int _b)\n{\n    return '1';\n}", isEntity: false).Warnings);
        }
    }
}
