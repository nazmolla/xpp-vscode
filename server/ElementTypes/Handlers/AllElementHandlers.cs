using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.CodeAndResources;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;
using XppVsCode.Server.ElementTypes.Handlers.Workflow;
using XppVsCode.Server.Ownership;
using XppVsCode.Server.Tools;

namespace XppVsCode.Server.ElementTypes.Handlers
{
    /// <summary>
    /// Complete constructor-DI composition root for all 78 authorable D365FO metadata element handlers
    /// (60 root + 18 extension types) sharing one stateless schema/graph/validator pipeline.
    /// </summary>
    public sealed class ElementTypeSystem
    {
        public ElementTypeSystem(
            ElementTypeRegistry registry,
            IMetadataSchemaProvider schemaProvider,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog modificationCatalog,
            IRequestKeyUsage requestKeyUsage,
            ElementRuleServices rules)
        {
            RequestKeyUsage = requestKeyUsage ?? throw new ArgumentNullException(nameof(requestKeyUsage));
            Rules = rules ?? throw new ArgumentNullException(nameof(rules));
            Registry = registry ?? throw new ArgumentNullException(nameof(registry));
            SchemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
            SchemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
            GraphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            ValidatorRunner = validatorRunner ?? throw new ArgumentNullException(nameof(validatorRunner));
            ModificationCatalog = modificationCatalog ?? throw new ArgumentNullException(nameof(modificationCatalog));
        }

        public ElementTypeRegistry Registry { get; }
        public IMetadataSchemaProvider SchemaProvider { get; }
        public ISchemaValidator SchemaValidator { get; }
        public IMetadataGraphMapper GraphMapper { get; }
        public IPlatformValidatorRunner ValidatorRunner { get; }
        public ExtensionModificationCatalog ModificationCatalog { get; }

        /// <summary>Which request keys the handlers read; the bridge server tracks each write request with it.</summary>
        public IRequestKeyUsage RequestKeyUsage { get; }

        public ElementRuleServices Rules { get; }

        public void InvalidateCache() => ValidatorRunner.InvalidateCache();
    }

    /// <summary>
    /// Reusable composition helper wiring the 31 Data Model + UI handlers and 47 Domain handlers (78 total)
    /// with one shared <see cref="ExtensionModificationCatalog"/>, <see cref="IMetadataSchemaProvider"/>,
    /// <see cref="ISchemaValidator"/>, <see cref="IMetadataGraphMapper"/>, and <see cref="IPlatformValidatorRunner"/>.
    /// </summary>
    public static class AllElementHandlers
    {
        public static ElementTypeSystem Compose(
            Func<IMetadataProvider> providerAccessor,
            ICodeExtensionValidator codeExtensionValidator = null,
            Func<string> customMetadataFolderAccessor = null,
            Func<IReadOnlyList<string>> assemblySearchDirsAccessor = null,
            IRemovedFieldsStore removedFieldsStore = null,
            Action<string, string> onCompanionElementCreated = null,
            Func<IReadOnlyList<string>> allowedSourceRootsAccessor = null,
            ISecurityGrantPolicy grantPolicy = null,
            IQueryJoinRules queryJoins = null,
            IFormFieldRules formFields = null,
            IFormPatternApplier formPatternApplier = null,
            Func<string> toolDefinitionsAccessor = null)
        {
            if (providerAccessor == null)
                throw new ArgumentNullException(nameof(providerAccessor));

            var classHierarchy = new ClassHierarchy();
            var extensionClasses = new ChainOfCommandClasses();
            var tableMethods = new TableMethodMembers(extensionClasses);
            var readOutput = new ReadOutputWriter();
            var workflowClasses = new WorkflowClassRules(classHierarchy);
            var rules = new ElementRuleServices(
                classHierarchy,
                grantPolicy ?? new SecurityGrantPolicy(),
                readOutput,
                new DataModelReadShapes(readOutput),
                new DataEntityPublicNames(),
                new DataEntityStagingTableBuilder(),
                new EntityFieldMappingRules(),
                new MenuItemLicenseRules(),
                workflowClasses,
                new WorkflowDocumentRules(classHierarchy),
                new WorkflowOutcomeRules(workflowClasses),
                queryJoins ?? new QueryJoinRules(),
                formFields ?? new FormFieldRules(),
                tableMethods,
                new ComputedFieldRules(extensionClasses),
                new IndexFieldRules(),
                formPatternApplier);

            var catalog = new ExtensionModificationCatalog();
            var deferredRegistry = new DeferredElementTypeRegistry();
            var schemaProvider = new MetadataSchemaProvider(deferredRegistry, catalog);
            var requestKeyUsage = new RequestKeyUsage(toolDefinitionsAccessor ?? McpToolRegistry.LoadDefinitions, ignoredKeysAreErrors: true);
            var schemaValidator = new SchemaValidator(schemaProvider, requestKeyUsage);
            var graphMapper = new MetadataGraphMapper(schemaProvider);
            var validatorRunner = new PlatformValidatorRunner(new PlatformDiagnosticPolicy(classHierarchy, tableMethods), deferredRegistry);
            var removedStore = removedFieldsStore ?? new LocalAppDataRemovedFieldsStore();

            var handlers = new List<IElementHandler>(78);
            handlers.AddRange(DataModelAndUiHandlers.CreateDataModelHandlers(
                providerAccessor,
                schemaValidator,
                graphMapper,
                validatorRunner,
                rules,
                catalog,
                removedStore,
                onCompanionElementCreated));
            handlers.AddRange(DataModelAndUiHandlers.CreateUserInterfaceHandlers(
                providerAccessor,
                schemaProvider,
                schemaValidator,
                graphMapper,
                validatorRunner,
                rules,
                catalog));
            handlers.AddRange(DomainElementHandlers.CreateAll(
                providerAccessor,
                schemaValidator,
                graphMapper,
                validatorRunner,
                rules,
                catalog,
                codeExtensionValidator,
                customMetadataFolderAccessor,
                assemblySearchDirsAccessor,
                onCompanionElementCreated,
                allowedSourceRootsAccessor));

            var registry = new ElementTypeRegistry(new ReadOnlyCollection<IElementHandler>(handlers));
            deferredRegistry.Bind(registry);

            return new ElementTypeSystem(
                registry,
                schemaProvider,
                schemaValidator,
                graphMapper,
                validatorRunner,
                catalog,
                requestKeyUsage,
                rules);
        }

        public static ElementTypeRegistry CreateRegistry(
            Func<IMetadataProvider> providerAccessor = null,
            ICodeExtensionValidator codeExtensionValidator = null,
            Func<string> customMetadataFolderAccessor = null,
            Func<IReadOnlyList<string>> assemblySearchDirsAccessor = null,
            IRemovedFieldsStore removedFieldsStore = null,
            Action<string, string> onCompanionElementCreated = null,
            Func<IReadOnlyList<string>> allowedSourceRootsAccessor = null)
        {
            return Compose(
                providerAccessor ?? (() => null),
                codeExtensionValidator,
                customMetadataFolderAccessor,
                assemblySearchDirsAccessor,
                removedFieldsStore,
                onCompanionElementCreated,
                allowedSourceRootsAccessor).Registry;
        }

        private sealed class DeferredElementTypeRegistry : IElementTypeRegistry
        {
            private volatile IElementTypeRegistry _inner = new ElementTypeRegistry();

            public void Bind(IElementTypeRegistry bound) =>
                _inner = bound ?? throw new ArgumentNullException(nameof(bound));

            public IReadOnlyCollection<string> InfrastructureProviderProperties => _inner.InfrastructureProviderProperties;
            public IReadOnlyCollection<ProviderPropertyMapping> AuthorableProviderMappings => _inner.AuthorableProviderMappings;
            public IElementHandler Get(string objectType) => _inner.Get(objectType);
            public bool TryGet(string objectType, out IElementHandler handler) => _inner.TryGet(objectType, out handler);
            public IReadOnlyCollection<IElementHandler> All() => _inner.All();
            public ProviderPropertyMapping GetProviderMapping(string objectTypeOrClrName) => _inner.GetProviderMapping(objectTypeOrClrName);
            public bool TryGetProviderMapping(string objectTypeOrClrName, out ProviderPropertyMapping mapping) => _inner.TryGetProviderMapping(objectTypeOrClrName, out mapping);
            public object GetSubProvider(IMetadataProvider provider, string objectTypeOrClrName) => _inner.GetSubProvider(provider, objectTypeOrClrName);
            public IReadOnlyList<string> VerifyPlatformCoverage(IMetadataProvider provider = null, bool throwOnMissing = false) =>
                _inner.VerifyPlatformCoverage(provider, throwOnMissing);
        }
    }
}
