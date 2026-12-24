using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using XppVsCode.Server.Conformance;
using XppVsCode.Server.Conformance.Rules;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.ElementTypes.Handlers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;
using XppVsCode.Server.Host;
using XppVsCode.Server.MetaModel;
using XppVsCode.Server.Ownership;
using XppVsCode.Server.Tools;

namespace XppVsCode.Server
{
    internal static class Program
    {
        public static readonly string Version = ReadVersion();

        private static string ReadVersion()
        {
            var info = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus > 0 ? info.Substring(0, plus) : info;
            }
            var v = typeof(Program).Assembly.GetName().Version;
            return v != null ? v.ToString(3) : "0.1.0";
        }

        private static int Main(string[] args)
        {
            if (args.Length > 0 && (args[0] == "--sql-check" || args[0] == "--restore-xref"))
                return SqlSetup.Run(args);

            DynamicsConfigurationReader.ConfigFileOverride = ArgValue(args, "--config");
            var config = DynamicsConfigurationReader.ReadActiveConfiguration();
            if (string.IsNullOrEmpty(config.FrameworkDirectory) || !config.HasReference)
            {
                Log.Write("No usable D365FO configuration (" + (config.ConfigurationFilePath ?? "none found") + ").");
                return 1;
            }

            string bin = Path.Combine(config.FrameworkDirectory, "bin");
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string path = Path.Combine(bin, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };

            string project = ArgValue(args, "--project");
            string projectState = ArgValue(args, "--project-state");
            string[] workspaces = ArgValues(args, "--workspace");
            // Set by the extension for Copilot's MCP server only: its tool calls feed the Copilot Activity view.
            ActivityLog.Enabled = Array.Exists(args, a => a.Equals("--activity-log", StringComparison.OrdinalIgnoreCase));
            // --read-only: hosts for people who explore and explain (functional consultants) start the server without any changes.
            bool readOnly = Array.Exists(args, a => a.Equals("--read-only", StringComparison.OrdinalIgnoreCase));
            Log.Write("xpp-vscode server " + Version + " | config " + config.ConfigurationFilePath + " | project " + (project ?? "none") + (readOnly ? " | read-only" : ""));
            Run(config, project, projectState, workspaces, Array.Exists(args, a => a.Equals("--allow-data", StringComparison.OrdinalIgnoreCase)), ArgValue(args, "--rules"),
                string.Equals(ArgValue(args, "--tool-list"), "full", StringComparison.OrdinalIgnoreCase), readOnly);
            return 0;
        }

        // Kept separate so D365FO types are only resolved after AssemblyResolve is registered.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(DynamicsMetadataConfig config, string projectFile, string projectStateFile, string[] workspaceFolders, bool allowData, string rulesFile, bool fullToolList,
            bool readOnly)
        {
            IChangePolicy changes = readOnly ? (IChangePolicy)new ReadOnlyMode() : new ChangesAllowed();
            CallerKind callerKind = ActivityLog.Enabled ? CallerKind.Agent : CallerKind.ExtensionUi;
            var host = new MetadataHost(config);
            var catalog = new ModelCatalog(host);
            var readers = new MetadataReaders(host);
            var labels = new LabelStore(config, catalog);
            var grantPolicy = new SecurityGrantPolicy();
            var queryJoins = new QueryJoinRules();
            var formFields = new FormFieldRules();
            var bridge = new MetaModelBridge(host, labels, grantPolicy, queryJoins, formFields, projectFile, projectStateFile, workspaceFolders, catalog, readers);
            var modelProfiles = new ModelProfileService(bridge, readers);
            var ownershipClassifier = new OwnershipClassifier(bridge, modelProfiles);
            var ownershipPolicy = new OwnershipPolicy(callerKind, ownershipClassifier, modelProfiles);
            var codeExtValidator = new CodeExtensionValidator(bridge, ownershipPolicy);

            var elementSystem = AllElementHandlers.Compose(
                providerAccessor: () => ((IMetadataCore)bridge).MetadataProvider,
                codeExtensionValidator: codeExtValidator,
                customMetadataFolderAccessor: () => config.CustomMetadataFolder,
                assemblySearchDirsAccessor: () =>
                {
                    var dirs = new System.Collections.Generic.List<string>();
                    if (!string.IsNullOrWhiteSpace(config.FrameworkDirectory))
                        dirs.Add(Path.Combine(config.FrameworkDirectory, "bin"));
                    if (!string.IsNullOrWhiteSpace(config.CustomMetadataFolder))
                        dirs.Add(config.CustomMetadataFolder);
                    return dirs;
                },
                onCompanionElementCreated: bridge.RecordCompanionCreated,
                allowedSourceRootsAccessor: () =>
                {
                    var roots = new System.Collections.Generic.List<string>();
                    if (!string.IsNullOrWhiteSpace(config.CustomMetadataFolder))
                        roots.Add(config.CustomMetadataFolder);
                    if (workspaceFolders != null)
                        roots.AddRange(workspaceFolders);
                    return roots;
                },
                grantPolicy: grantPolicy,
                queryJoins: queryJoins,
                formFields: formFields,
                formPatternApplier: bridge);

            elementSystem.Registry.VerifyPlatformCoverage(provider: null, throwOnMissing: true);

            var schemaProvider = elementSystem.SchemaProvider;
            bridge.ConfigurePhase2Services(
                modelProfiles,
                ownershipClassifier,
                ownershipPolicy,
                codeExtValidator,
                schemaProvider,
                elementSystem.Registry,
                elementSystem.GraphMapper,
                elementSystem.ValidatorRunner);

            var relations = new TableRelationsService(bridge, readers, catalog);
            var ruleServices = elementSystem.Rules;
            var platformChanges = new Analysis.PlatformChangeCatalog();
            var conformance = new ModelConformanceChecker(
                elementSystem.Registry,
                new IConformanceRule[]
                {
                    new SaveRulesConformanceRule(),
                    new PrivilegeGrantConformanceRule(ruleServices.GrantPolicy),
                    new MenuItemLicenseConformanceRule(ruleServices.MenuItemLicenses),
                    new WorkflowOutcomeConformanceRule(ruleServices.WorkflowOutcomes),
                    new ExtensibleEnumConformanceRule(),
                    new EventSubscriptionConformanceRule(),
                    new AssemblyReferenceConformanceRule(),
                    new DataEntityStagingConformanceRule(ruleServices.StagingTableBuilder),
                    new ServiceGroupConformanceRule(),
                    new IndexFieldConformanceRule(ruleServices.IndexFields),
                    new PlatformChangeConformanceRule(platformChanges),
                },
                bridge,
                bridge,
                ActivityLog.Enabled ? bridge : null);
            // The agent tools' metadata services: everything through the metadata API, readable from any thread.
            var xref = new XRefQuery(catalog);
            var sources = new SourceStore(catalog, readers);
            var codeSearch = new CodeSearch(sources);
            new SourceIndexWarmer(sources, CodeSearch.CodeTypes).StartAfterFirstLoad(host);
            var security = new SecurityAnalysis(readers, catalog);
            var examples = new CodeExamples(xref, codeSearch, readers, catalog);
            var messages = new MessageTrace(xref, codeSearch, readers, catalog);
            var services = new BridgeServices
            {
                Objects = bridge,
                Discovery = bridge,
                Designer = bridge,
                Projects = bridge,
                Builds = new BuildService(bridge, readers, catalog, new CompilerOptions()),
                Policy = bridge,
                Models = new ModelService(bridge, modelProfiles),
                Labels = new LabelService(bridge, labels),
                Packages = new ProjectPackageService(bridge, readers),
                TaskRecordings = new TaskRecordingImportService(bridge, bridge, bridge, new Host.TaskRecording.TaskRecordingFileReader(),
                    new Host.TaskRecording.TaskRecorderCodeGenerator(() => string.IsNullOrWhiteSpace(config.FrameworkDirectory) ? null : Path.Combine(config.FrameworkDirectory, "bin")),
                    new PackageReferenceCheck(bridge)),
                Relations = relations,
                DataShape = new TableDataShapeService(bridge),
                DataLineage = new DataLineageService(bridge, labels, relations, security, readers, catalog),
                Performance = new PerformanceAnalysisService(bridge),
                Compatibility = new ExtensionCompatibilityService(bridge, bridge, readers, catalog),
                Reports = bridge,
                AgentWrites = ActivityLog.Enabled ? bridge : null,
                // The extension's own processes (--allow-data) and the agent's server (--activity-log: Claude's plugin lets the
                // user list and revert an agent's checkpoint from the chat) read and revert checkpoints.
                Checkpoints = allowData || ActivityLog.Enabled ? bridge : null,
                ModelProfiles = modelProfiles,
                OwnershipClassifier = ownershipClassifier,
                OwnershipPolicy = ownershipPolicy,
                CodeExtensionValidator = codeExtValidator,
                SchemaProvider = schemaProvider,
                RequestKeyUsage = elementSystem.RequestKeyUsage,
                Conformance = conformance,
                Changes = changes,
            };
            var bridgeServer = new MetaModelBridgeServer(services);
            var client = new BridgeClient(bridgeServer);
            // Tool search by default: tools/list has names and summaries, xpp_get_tool_schema the full definitions.
            var router = new ToolRouter(client, new ModelObjectLister(catalog, readers), xref, codeSearch, examples, security, messages,
                new ElementSnapshots(readers, catalog), catalog, fullToolList ? (IToolListFormat)new FullToolList() : new CompactToolList(), changes,
                new PlatformChangeReport(platformChanges, xref, codeSearch));
            var codeIntel = new CodeIntel(xref, client, new ExtensionIndex(xref, sources, catalog), examples, messages, codeSearch, security, catalog);
            router.VerifyCreateObjectEnumCoverage(elementSystem.Registry);
            router.AddXRefActions(bridgeServer.Actions);
            new McpStdioServer(router, client, codeIntel, Version, changes, allowData ? new DataQueryService() : null, rulesFile).Run();
        }

        private static string ArgValue(string[] args, string name)
        {
            int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static string[] ArgValues(string[] args, string name)
        {
            var values = new System.Collections.Generic.List<string>();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args[i + 1]))
                    values.Add(args[i + 1]);
            return values.ToArray();
        }
    }
}
