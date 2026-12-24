using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;

namespace XppVsCode.Server.ElementTypes.Handlers
{
    /// <summary>
    /// Pure constructor-DI composition factory creating all 31 Data Model (16) and User Interface (15)
    /// <see cref="IElementHandler"/> instances with shared stateless schema/graph/validator collaborators.
    /// </summary>
    public static class DataModelAndUiHandlers
    {
        public static IReadOnlyList<IElementHandler> CreateAll(
            Func<IMetadataProvider> providerAccessor,
            ElementRuleServices rules,
            IMetadataSchemaProvider schemaProvider = null,
            ISchemaValidator schemaValidator = null,
            IMetadataGraphMapper graphMapper = null,
            IPlatformValidatorRunner validatorRunner = null,
            ExtensionModificationCatalog extensionCatalog = null,
            IRemovedFieldsStore removedFieldsStore = null,
            Action<string, string> onCompanionElementCreated = null)
        {
            if (providerAccessor == null)
                throw new ArgumentNullException(nameof(providerAccessor));
            if (rules == null)
                throw new ArgumentNullException(nameof(rules));

            var catalog = extensionCatalog ?? new ExtensionModificationCatalog();
            DeferredRegistryAdapter deferredRegistry = null;
            IMetadataSchemaProvider schema = schemaProvider;
            if (schema == null)
            {
                deferredRegistry = new DeferredRegistryAdapter();
                schema = new MetadataSchemaProvider(deferredRegistry, catalog);
            }
            var validator = schemaValidator ?? new SchemaValidator(schema, new RequestKeyUsage(XppVsCode.Server.Tools.McpToolRegistry.LoadDefinitions, ignoredKeysAreErrors: true));
            var mapper = graphMapper ?? new MetadataGraphMapper(schema);
            var runner = validatorRunner ?? new PlatformValidatorRunner(new PlatformDiagnosticPolicy(rules.ClassHierarchy, rules.TableMethods), deferredRegistry);
            var removedStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();

            var all = new List<IElementHandler>(31);
            all.AddRange(CreateDataModelHandlers(providerAccessor, validator, mapper, runner, rules, catalog, removedStore, onCompanionElementCreated));
            all.AddRange(CreateUserInterfaceHandlers(providerAccessor, schema, validator, mapper, runner, rules, catalog));

            var readOnlyAll = new ReadOnlyCollection<IElementHandler>(all);
            deferredRegistry?.Bind(new ElementTypeRegistry(readOnlyAll));
            return readOnlyAll;
        }

        private sealed class DeferredRegistryAdapter : IElementTypeRegistry
        {
            private volatile IElementTypeRegistry _inner = new ElementTypeRegistry();

            public void Bind(IElementTypeRegistry bound) => _inner = bound ?? throw new ArgumentNullException(nameof(bound));

            public IReadOnlyCollection<string> InfrastructureProviderProperties => _inner.InfrastructureProviderProperties;
            public IReadOnlyCollection<ProviderPropertyMapping> AuthorableProviderMappings => _inner.AuthorableProviderMappings;
            public IElementHandler Get(string objectType) => _inner.Get(objectType);
            public bool TryGet(string objectType, out IElementHandler handler) => _inner.TryGet(objectType, out handler);
            public IReadOnlyCollection<IElementHandler> All() => _inner.All();
            public ProviderPropertyMapping GetProviderMapping(string objectTypeOrClrName) => _inner.GetProviderMapping(objectTypeOrClrName);
            public bool TryGetProviderMapping(string objectTypeOrClrName, out ProviderPropertyMapping mapping) => _inner.TryGetProviderMapping(objectTypeOrClrName, out mapping);
            public object GetSubProvider(IMetadataProvider provider, string objectTypeOrClrName) => _inner.GetSubProvider(provider, objectTypeOrClrName);
            public IReadOnlyList<string> VerifyPlatformCoverage(IMetadataProvider provider = null, bool throwOnMissing = false) => _inner.VerifyPlatformCoverage(provider, throwOnMissing);
        }

        /// <summary>Creates the 16 Data Model handlers (9 root + 7 extension types).</summary>
        public static IReadOnlyList<IElementHandler> CreateDataModelHandlers(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ElementRuleServices rules,
            ExtensionModificationCatalog extensionCatalog = null,
            IRemovedFieldsStore removedFieldsStore = null,
            Action<string, string> onCompanionElementCreated = null)
        {
            if (providerAccessor == null) throw new ArgumentNullException(nameof(providerAccessor));
            if (schemaValidator == null) throw new ArgumentNullException(nameof(schemaValidator));
            if (graphMapper == null) throw new ArgumentNullException(nameof(graphMapper));
            if (validatorRunner == null) throw new ArgumentNullException(nameof(validatorRunner));
            if (rules == null) throw new ArgumentNullException(nameof(rules));

            var catalog = extensionCatalog ?? new ExtensionModificationCatalog();
            var removedStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();

            return new ReadOnlyCollection<IElementHandler>(new IElementHandler[]
            {
                // 1-2. Tables & TableExtensions
                new AxTableHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.TableMethods, rules.IndexFields, removedStore),
                new AxTableExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.TableMethods, rules.IndexFields, catalog, removedStore),

                // 3-4. EDTs (all 10 concrete subtypes) & EdtExtensions
                new AxEdtHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.ReadOutput),
                new AxEdtExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),

                // 5-6. Enums & EnumExtensions
                new AxEnumHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxEnumExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),

                // 7-8. Views & ViewExtensions
                new AxViewHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.ReadOutput, rules.ReadShapes, rules.QueryJoins, rules.ComputedFields),
                new AxViewExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.ComputedFields, rules.ReadOutput, rules.ReadShapes, catalog),

                // 9-10. Maps & MapExtensions
                new AxMapHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxMapExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),

                // 11-12. Queries (Simple & Composite) & QuerySimpleExtensions
                new AxQueryHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.ReadOutput, rules.ReadShapes, rules.QueryJoins),
                new AxQuerySimpleExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),

                // 13-14. DataEntityViews & DataEntityViewExtensions
                new AxDataEntityViewHandler(
                    providerAccessor,
                    schemaValidator,
                    graphMapper,
                    validatorRunner,
                    rules.DataEntityPublicNames,
                    rules.StagingTableBuilder,
                    rules.EntityFieldMapping,
                    rules.ReadOutput,
                    rules.ReadShapes,
                    rules.QueryJoins,
                    rules.ComputedFields,
                    onCompanionElementCreated: onCompanionElementCreated),
                new AxDataEntityViewExtensionHandler(
                    providerAccessor,
                    schemaValidator,
                    graphMapper,
                    validatorRunner,
                    rules.EntityFieldMapping,
                    rules.ReadOutput,
                    rules.ReadShapes,
                    rules.ComputedFields,
                    rules.StagingTableBuilder,
                    catalog,
                    onCompanionElementCreated: onCompanionElementCreated),

                // 15. CompositeDataEntityViews
                new AxCompositeDataEntityViewHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),

                // 16. TableCollections
                new AxTableCollectionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.ReadOutput),
            });
        }

        /// <summary>Creates the 15 User Interface handlers (10 root + 5 extension types).</summary>
        public static IReadOnlyList<IElementHandler> CreateUserInterfaceHandlers(
            Func<IMetadataProvider> providerAccessor,
            IMetadataSchemaProvider schemaProvider,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ElementRuleServices rules,
            ExtensionModificationCatalog extensionCatalog = null)
        {
            if (providerAccessor == null) throw new ArgumentNullException(nameof(providerAccessor));
            if (rules == null) throw new ArgumentNullException(nameof(rules));
            if (schemaProvider == null) throw new ArgumentNullException(nameof(schemaProvider));
            if (schemaValidator == null) throw new ArgumentNullException(nameof(schemaValidator));
            if (graphMapper == null) throw new ArgumentNullException(nameof(graphMapper));
            if (validatorRunner == null) throw new ArgumentNullException(nameof(validatorRunner));

            var catalog = extensionCatalog ?? new ExtensionModificationCatalog();
            var formSupport = new FormAuthoringSupport(schemaProvider, graphMapper, rules.FormFields);

            return new ReadOnlyCollection<IElementHandler>(new IElementHandler[]
            {
                // 17-18. Forms & FormExtensions
                new AxFormHandler(providerAccessor, schemaProvider, schemaValidator, graphMapper, validatorRunner, formSupport, patternApplier: rules.FormPatternApplier, readOutput: rules.ReadOutput),
                new AxFormExtensionHandler(providerAccessor, schemaProvider, schemaValidator, graphMapper, validatorRunner, rules.ReadOutput, catalog, formSupport),

                // 19-22. FormParts, InfoParts, PartCues, PartCueGroups
                new AxFormPartHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxInfoPartHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxPartCueHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxPartCueGroupHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),

                // 23-24. Menus & MenuExtensions
                new AxMenuHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
                new AxMenuExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, catalog),

                // 25-27. MenuItemDisplay, MenuItemAction, MenuItemOutput
                new AxMenuItemDisplayHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, rules.ClassHierarchy),
                new AxMenuItemActionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, rules.ClassHierarchy),
                new AxMenuItemOutputHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, rules.ClassHierarchy),

                // 28-30. MenuItemDisplayExtension, MenuItemActionExtension, MenuItemOutputExtension
                new AxMenuItemDisplayExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, catalog),
                new AxMenuItemActionExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, catalog),
                new AxMenuItemOutputExtensionHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner, rules.MenuItemLicenses, catalog),

                // 31. Tiles
                new AxTileHandler(providerAccessor, schemaValidator, graphMapper, validatorRunner),
            });
        }
    }
}
