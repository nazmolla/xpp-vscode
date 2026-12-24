using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using XppVsCode.Server.ElementTypes;
using XppVsCode.Server.Ownership;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>
    /// Routes JSON requests from the tool router to the metadata services (<see cref="BridgeServices"/>), one at a time.
    /// </summary>
    public sealed class MetaModelBridgeServer
    {
        private readonly IObjectStore _objects;
        private readonly IMetadataDiscovery _discovery;
        private readonly IElementDesigner _designer;
        private readonly IProjectService _projects;
        private readonly IBuildService _builds;
        private readonly IModelService _models;
        private readonly ILabelService _labels;
        private readonly IProjectPackageService _packages;
        private readonly ITaskRecordingImport _taskRecordings;
        private readonly ITableRelations _relations;
        private readonly ITableDataShape _dataShape;
        private readonly IDataLineage _dataLineage;
        private readonly IPerformanceAnalysis _performance;
        private readonly IExtensionCompatibility _compatibility;
        private readonly IReportDesigns _reports;
        private readonly object _gate = new object();

        private static readonly string BridgeLogPath =
            Path.Combine(Path.GetTempPath(), "XppVsCodeBridge.log");

        private static void BridgeLog(string msg)
        {
            try
            {
                File.AppendAllText(BridgeLogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }

        public MetaModelBridgeServer(BridgeServices services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            _objects = services.Objects ?? throw new ArgumentNullException(nameof(services.Objects));
            _discovery = services.Discovery ?? throw new ArgumentNullException(nameof(services.Discovery));
            _designer = services.Designer ?? throw new ArgumentNullException(nameof(services.Designer));
            _projects = services.Projects ?? throw new ArgumentNullException(nameof(services.Projects));
            _builds = services.Builds ?? throw new ArgumentNullException(nameof(services.Builds));
            _models = services.Models ?? throw new ArgumentNullException(nameof(services.Models));
            _labels = services.Labels ?? throw new ArgumentNullException(nameof(services.Labels));
            _packages = services.Packages ?? throw new ArgumentNullException(nameof(services.Packages));
            _taskRecordings = services.TaskRecordings ?? throw new ArgumentNullException(nameof(services.TaskRecordings));
            _relations = services.Relations ?? throw new ArgumentNullException(nameof(services.Relations));
            _dataShape = services.DataShape ?? throw new ArgumentNullException(nameof(services.DataShape));
            _dataLineage = services.DataLineage ?? throw new ArgumentNullException(nameof(services.DataLineage));
            _performance = services.Performance ?? throw new ArgumentNullException(nameof(services.Performance));
            _compatibility = services.Compatibility ?? throw new ArgumentNullException(nameof(services.Compatibility));
            _reports = services.Reports ?? throw new ArgumentNullException(nameof(services.Reports));
            _policy = services.Policy ?? throw new ArgumentNullException(nameof(services.Policy));
            _agentWrites = services.AgentWrites;
            _checkpoints = services.Checkpoints;
            _modelProfiles = services.ModelProfiles;
            _ownershipClassifier = services.OwnershipClassifier;
            _ownershipPolicy = services.OwnershipPolicy;
            _codeExtensionValidator = services.CodeExtensionValidator;
            _schemaProvider = services.SchemaProvider;
            _requestKeyUsage = services.RequestKeyUsage;
            _conformance = services.Conformance;
            _changes = services.Changes ?? new Host.ChangesAllowed();
            RegisterActions();
        }

        private readonly Host.IChangePolicy _changes;

        private readonly XppVsCode.Server.Conformance.IModelConformanceChecker _conformance;

        private readonly IWritePolicy _policy;
        private readonly IAgentSession _agentWrites;
        private readonly IAgentSession _checkpoints;
        private readonly IModelProfileService _modelProfiles;
        private readonly IOwnershipClassifier _ownershipClassifier;
        private readonly IOwnershipPolicy _ownershipPolicy;
        private readonly ICodeExtensionValidator _codeExtensionValidator;
        private readonly IMetadataSchemaProvider _schemaProvider;
        private readonly ElementTypes.IRequestKeyUsage _requestKeyUsage;

        /// <summary>Every action the bridge serves. Other components add theirs (the cross-reference queries, see ToolRouter).</summary>
        public BridgeActionRegistry Actions { get; } = new BridgeActionRegistry();

        private string CanonicalizeObjectTarget(string objectType, string objectName)
        {
            if (!string.Equals(objectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(objectName))
            {
                return objectName;
            }

            if (_objects is MetaModelBridge bridge)
                return bridge.CanonicalizeObjectName(objectType, objectName);

            string trimmed = objectName.Trim();
            var list = _discovery?.ListObjects(null, "AxLabelFile", trimmed + "_", 50);
            if (list?.Objects != null && list.Objects.Count > 0)
                return MetaModelBridge.ResolveBareLabelFileName(trimmed, list.Objects.Select(o => o.ObjectName));
            return trimmed;
        }

        private string CheckCrossModelLabelOwnership(string body, string rawLabelFile, out string approvedCrossModelNote)
        {
            approvedCrossModelNote = null;
            if (_ownershipPolicy == null || string.IsNullOrWhiteSpace(rawLabelFile))
                return null;

            string canonicalLabelObj = CanonicalizeObjectTarget("AxLabelFile", rawLabelFile.Trim());
            var decision = OwnershipDecisionInput.Parse(
                Str(body, "ownershipChoice"),
                Str(body, "ownershipReason"),
                Flag(body, "confirmSameModelExtension"));
            var eval = _ownershipPolicy.EvaluateDirectEditAttempt("AxLabelFile", canonicalLabelObj, activeTargetModelName: null, decision);
            var ownershipCase = eval?.Classification?.Case;
            if (ownershipCase != OwnershipCase.SamePackageOtherCustomModel
                && ownershipCase != OwnershipCase.ReferencedCustomPackage
                && ownershipCase != OwnershipCase.UnreferencedCustomPackage)
            {
                return null;
            }

            if (!eval.Allowed)
                return eval.Message ?? "Ownership policy refused modifying this label file.";

            string ownerModel = eval.EffectiveTargetModelName ?? eval.Classification?.OwnerModelName;
            approvedCrossModelNote = "Target model: " + ownerModel
                + (!string.IsNullOrWhiteSpace(decision.Reason) ? " (" + decision.Reason.Trim() + ")." : ".")
                + (!string.IsNullOrEmpty(eval.FriendPackageNote) ? " " + eval.FriendPackageNote : "");
            return null;
        }

        private string WriteDenial(string action, WriteKind write, string body, out string approvedCrossModelNote)
        {
            approvedCrossModelNote = null;
            bool checkOnly = Flag(body, "checkOnly");
            string objectType = Str(body, "objectType"), objectName = CanonicalizeObjectTarget(objectType, Str(body, "objectName"));
            string denial = write == WriteKind.Edit && !checkOnly
                ? _policy.EditDenial(objectType, objectName)
                : write == WriteKind.Create || write == WriteKind.Copy ? _policy.TargetModelDenial(Str(body, "modelName")) : null;
            if (denial != null)
                return denial;

            if (write == WriteKind.Edit && !checkOnly && _ownershipPolicy != null
                && !string.Equals(action, "delete_object", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(objectType) && !string.IsNullOrEmpty(objectName))
            {
                var decision = OwnershipDecisionInput.Parse(
                    Str(body, "ownershipChoice"),
                    Str(body, "ownershipReason"),
                    Flag(body, "confirmSameModelExtension"));
                var eval = _ownershipPolicy.EvaluateDirectEditAttempt(objectType, objectName, activeTargetModelName: null, decision);
                if (!eval.Allowed)
                    return eval.Message ?? "Ownership policy refused modifying this element.";
                if (eval.Classification != null
                    && (eval.Classification.Case == OwnershipCase.SamePackageOtherCustomModel
                        || eval.Classification.Case == OwnershipCase.ReferencedCustomPackage
                        || eval.Classification.Case == OwnershipCase.UnreferencedCustomPackage))
                {
                    string ownerModel = eval.EffectiveTargetModelName ?? eval.Classification.OwnerModelName;
                    approvedCrossModelNote = "Target model: " + ownerModel
                        + (!string.IsNullOrWhiteSpace(decision.Reason) ? " (" + decision.Reason.Trim() + ")." : ".")
                        + (!string.IsNullOrEmpty(eval.FriendPackageNote) ? " " + eval.FriendPackageNote : "");
                }
            }

            if (_agentWrites == null || checkOnly || !(write == WriteKind.Edit || write == WriteKind.Create))
                return null;
            denial = _agentWrites.AgentScopeDenial(objectType, objectName);
            if (denial == null)
                _agentWrites.BeforeAgentWrite(objectType, objectName);
            return denial;
        }

        public string Dispatch(string action, string body)
        {
            BridgeAction registered = Actions.Find(action);
            if (registered != null && !registered.UsesMetadata)
                return Run(registered, action, body);
            // The metadata provider is not thread-safe.
            lock (_gate)
                return Run(registered, action, body);
        }

        private string Run(BridgeAction registered, string action, string body)
        {
            try
            {
                if (registered == null)
                    return "{\"success\":false,\"message\":\"Unknown action: " + EscapeJson(action ?? "") + "\"}";
                string refused = registered.Changes ? _changes.ChangeDenial(action) : null;
                if (refused != null)
                    return SerializeResult(new MetaModelResult { Success = false, Message = refused });
                string denial = WriteDenial(action, registered.Write, body, out string approvedCrossModelNote);
                if (denial != null)
                    return SerializeResult(new MetaModelResult { Success = false, Message = denial });
                string response = registered.Handler(body);
                if (!string.IsNullOrEmpty(approvedCrossModelNote)
                    && !string.IsNullOrEmpty(response)
                    && response.IndexOf("Target model: ", StringComparison.Ordinal) < 0)
                {
                    response = AppendNoteToSuccessJson(response, approvedCrossModelNote);
                }
                return response;
            }
            catch (Exception ex)
            {
                BridgeLog("Dispatch " + action + " failed: " + ex);
                return "{\"success\":false,\"message\":\"" + EscapeJson(MetaModelBridge.Cause(ex)) + "\"}";
            }
        }

        private static string AppendNoteToSuccessJson(string responseJson, string note)
        {
            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                if (serializer.DeserializeObject(responseJson) is Dictionary<string, object> dict
                    && dict.TryGetValue("success", out object ok) && ok is bool okFlag && okFlag)
                {
                    string existing = dict.TryGetValue("message", out object m) ? m as string : null;
                    dict["message"] = string.IsNullOrEmpty(existing) ? note : existing + "\n" + note;
                    return serializer.Serialize(dict);
                }
            }
            catch { }
            return responseJson;
        }

        private static string Str(string body, string key) => ExtractJsonString(body, key);

        /// <summary>A string member read with a full JSON parser (long texts such as RDL, with every escape).</summary>
        private static string FullString(string body, string key)
        {
            var values = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(body ?? "{}");
            return values != null && values.TryGetValue(key, out object value) ? value as string : null;
        }
        private static string[] Strings(string body, string key) => ExtractJsonStringArray(body, key);
        private static bool Flag(string body, string key) => "true".Equals(ExtractJsonString(body, key), StringComparison.OrdinalIgnoreCase);
        private static bool IsProjectScope(string body) => string.Equals(ExtractJsonString(body, "scope"), "project", StringComparison.OrdinalIgnoreCase);
        private static int Int(string body, string key, int fallback) => int.TryParse(ExtractJsonString(body, key), out int value) ? value : fallback;
        private const string NotAvailable = "{\"success\":false,\"message\":\"Not available in this process.\"}";

        private void RegisterActions()
        {
            var a = Actions;
            // Elements
            a.Add("create_object", WriteKind.Create, HandleCreateObject);
            a.Add("read_object", HandleReadObject);
            a.Add("read_object_by_path", HandleReadObjectByPath);
            a.Add("update_object", WriteKind.Edit, HandleUpdateObject);
            a.Add("delete_object", WriteKind.Edit, b => _objects.DeleteObjectJson(Str(b, "objectType"), Str(b, "objectName"), Flag(b, "checkOnly")));
            a.Add("duplicate_object", WriteKind.Copy, b => _objects.DuplicateObjectJson(Str(b, "objectType"), Str(b, "objectName"), Str(b, "newName"), Str(b, "modelName")));
            a.Add("validate_object", HandleValidateObject);

            // Discovery
            a.Add("find_object", HandleFindObject);
            a.Add("list_objects", HandleListObjects);
            a.Add("find_references", HandleFindReferences);
            a.Add("get_model_info", HandleGetModelInfo);
            a.Add("list_models", HandleListModels);
            a.Add("get_environment", HandleGetEnvironment);
            a.Add("get_object_type_schema", HandleGetObjectTypeSchema, usesMetadata: false);
            a.Add("get_form_layout", HandleGetFormLayout);
            a.Add("type_members", b => _discovery.TypeMembersJson(Str(b, "objectType"), Str(b, "objectName")));
            a.Add("dump_element", b => _discovery.DumpElementJson(Str(b, "objectType"), Str(b, "objectName")));
            a.Add("complete_source", b => _discovery.CompleteSourceJson(Str(b, "objectType"), Str(b, "objectName")));

            // Labels
            a.Add("read_label", HandleReadLabel);
            a.AddChange("create_label", HandleCreateLabel);
            a.Add("label_file_entries", b => _labels.LabelFileEntriesJson(Str(b, "labelFile"), Str(b, "search"), Strings(b, "languages")?.ToList(), Int(b, "limit", 500)));
            a.AddChange("save_label", HandleSaveLabel);
            a.AddChange("delete_label", HandleDeleteLabel);

            // Project
            a.AddChange("add_to_project", HandleAddToProject);
            a.Add("list_project_items", HandleListProjectItems);
            a.AddChange("remove_from_project", b => _projects.RemoveFromProjectJson(Str(b, "objectType"), Str(b, "objectName")));
            a.Add("select_project", b => string.IsNullOrWhiteSpace(Str(b, "projectFile"))
                ? _projects.ListProjectsJson(Str(b, "searchFolder"))
                : _projects.SelectProjectJson(Str(b, "projectFile")));
            // References to C# projects and assemblies: a .rnrproj item and an AxReference in the project's model (modelName).
            a.Add("project_references", b => _projects.ProjectReferencesJson());
            a.Add("add_reference", WriteKind.Create, b => _projects.AddReferenceJson(Str(b, "modelName"), Str(b, "assemblyPath"), Str(b, "projectPath")));
            a.Add("remove_reference", WriteKind.Create, b => _projects.RemoveReferenceJson(Str(b, "modelName"), Str(b, "name"), Str(b, "assemblyName")));

            // Tables
            a.Add("table_erd", b => _relations.TableErdJson(XppVsCode.Server.Tools.JsonHelpers.ExtractJsonStringArray(b, "tables")));
            a.Add("incoming_relations", b => _relations.IncomingRelationsJson(Str(b, "table"), Flag(b, "force")));
            a.Add("table_data_shape", b => _dataShape.TableDataShapeJson(Str(b, "table")));
            a.Add("describe_data_model", b => _dataLineage.DescribeDataModelJson(Str(b, "objectType"), Str(b, "objectName"), Str(b, "language"), Int(b, "maxRelations", 40)));
            a.Add("generate_data_dictionary", b => _dataLineage.GenerateDataDictionaryJson(
                Strings(b, "tables"), Strings(b, "entities"), Str(b, "modelName"), Str(b, "language"), Str(b, "format"),
                !"false".Equals(Str(b, "includeEnums"), StringComparison.OrdinalIgnoreCase),
                !"false".Equals(Str(b, "includeRelations"), StringComparison.OrdinalIgnoreCase)));
            a.Add("plan_fabric_link", b => _dataLineage.PlanFabricLinkJson(
                Strings(b, "tables"), Strings(b, "entities"), Strings(b, "forms"), Strings(b, "measurements"), Strings(b, "models"),
                Str(b, "target"), !"false".Equals(Str(b, "includeViews"), StringComparison.OrdinalIgnoreCase)));
            a.Add("assess_bi_migration", b => _dataLineage.AssessBiMigrationJson(
                Strings(b, "models"), Strings(b, "entities"), Strings(b, "measurements"), Str(b, "format")));
            a.Add("generate_semantic_model", b => _dataLineage.GenerateSemanticModelJson(
                Str(b, "modelName"), Strings(b, "tables"), Strings(b, "entities"), Strings(b, "measurements"),
                Str(b, "language"), !"false".Equals(Str(b, "includeEnumTables"), StringComparison.OrdinalIgnoreCase), Str(b, "mode")));
            a.Add("draft_bi_security", b => _dataLineage.DraftBiSecurityJson(
                Strings(b, "roles"), Strings(b, "tables"), Strings(b, "entities"), Str(b, "target"), Str(b, "language"), Str(b, "mode")));

            // Build, best practice, packages
            a.AddChange("build", b => _builds.BuildJson(Str(b, "modelName"), IsProjectScope(b), Flag(b, "syncDatabase"),
                FindTopLevelKey(b, "todos") < 0 || Flag(b, "todos")));
            a.Add("best_practice", b => _builds.BestPracticeJson(Str(b, "modelName"), IsProjectScope(b)));
            a.AddChange("create_package", b => _builds.PackageJson(XppVsCode.Server.Tools.JsonHelpers.ExtractJsonStringArray(b, "modelNames"), Str(b, "version")));
            a.AddChange("sync_tables", b => _builds.SyncTablesJson(XppVsCode.Server.Tools.JsonHelpers.ExtractJsonStringArray(b, "tables")));

            // Analysis
            a.Add("analyze_performance", b => _performance.AnalyzePerformanceJson(Str(b, "objectType"), Str(b, "objectName")));
            a.Add("extension_compatibility", b => _compatibility.ExtensionCompatibilityJson(Str(b, "modelName")));
            a.Add("wrapper_drift", b => _compatibility.WrapperDriftJson(Str(b, "modelName"), Str(b, "previousFolder")));
            a.Add("extension_collisions", b => _compatibility.ExtensionCollisionsJson(Str(b, "modelName")));
            // Model conformance: the check reads; the fixes change elements of modelName, which must be a custom model (each
            // element is checked again by the write policy and the agent's scope before it is saved).
            a.Add("check_conformance", b => _conformance?.CheckJson(b) ?? NotAvailable);
            a.Add("fix_conformance", WriteKind.Create, b => _conformance?.FixJson(b) ?? NotAvailable);

            // Reports: designs, precision design text (RDL) and the local preview
            a.Add("report_info", b => _reports.ReportInfoJson(Str(b, "reportName")));
            a.Add("get_report_design", b => _reports.GetReportDesignJson(Str(b, "reportName"), Str(b, "designName")));
            // objectType AxReport / objectName = the report, so the write policy checks the report belongs to a custom model.
            a.Add("set_report_design", WriteKind.Edit, b => !string.Equals(Str(b, "objectType"), "AxReport", StringComparison.Ordinal)
                ? SerializeResult(new MetaModelResult { Success = false, Message = "set_report_design needs objectType AxReport and objectName (the report)." })
                : _reports.SetReportDesignJson(Str(b, "objectName"), Str(b, "designName"), FullString(b, "rdl")));
            a.Add("render_report", b => _reports.RenderReportJson(b));
            a.Add("create_precision_design", WriteKind.Edit, b => !string.Equals(Str(b, "objectType"), "AxReport", StringComparison.Ordinal)
                ? SerializeResult(new MetaModelResult { Success = false, Message = "create_precision_design needs objectType AxReport and objectName (the report)." })
                : _reports.CreatePrecisionDesignJson(Str(b, "objectName"), Str(b, "designName"), Str(b, "newDesignName")));
            a.Add("add_report_data_region", WriteKind.Edit, b => !string.Equals(Str(b, "objectType"), "AxReport", StringComparison.Ordinal)
                ? SerializeResult(new MetaModelResult { Success = false, Message = "add_report_data_region needs objectType AxReport and objectName (the report)." })
                : _reports.AddReportDataRegionJson(Str(b, "objectName"), Str(b, "designName"), Str(b, "dataSet"), Str(b, "layout"), Str(b, "title")));
            a.Add("report_datasource_schema", b => _reports.ReportDataSourceSchemaJson(Str(b, "dataSourceType"), Str(b, "source")));
            a.Add("set_report_dataset_query", WriteKind.Edit, b => !string.Equals(Str(b, "objectType"), "AxReport", StringComparison.Ordinal)
                ? SerializeResult(new MetaModelResult { Success = false, Message = "set_report_dataset_query needs objectType AxReport and objectName (the report)." })
                : _reports.SetReportDataSetQueryJson(Str(b, "objectName"), Str(b, "dataSet"), Str(b, "dataSourceType"), Str(b, "source"), Strings(b, "fields")));

            // The agent's checkpoints
            a.Add("checkpoint_entries", b => _checkpoints == null ? NotAvailable : _checkpoints.CheckpointEntriesJson(Str(b, "id")));
            a.AddChange("revert_checkpoint", b => _checkpoints == null ? NotAvailable : _checkpoints.RevertCheckpointJson(Str(b, "id")));

            // Element designer
            a.Add("get_form_tree", b => _designer.GetFormTreeJson(Str(b, "formName")));
            a.Add("get_table_fields", b => _designer.GetTableFieldsJson(Str(b, "tableName")));
            a.Add("get_element_tree", b => _designer.GetElementTreeJson(Str(b, "objectType"), Str(b, "objectName")));
            a.Add("get_element_properties", b => _designer.GetElementPropertiesJson(Str(b, "objectType"), Str(b, "objectName"), Strings(b, "path")));
            a.Add("set_element_property", WriteKind.Edit, b => _designer.SetElementPropertyJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "property"), Str(b, "value")));
            a.Add("get_node_types", b => _designer.GetNodeTypesJson(Str(b, "objectType"), Str(b, "objectName"), Strings(b, "path")));
            a.Add("add_element_node", WriteKind.Edit, b => _designer.AddElementNodeJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "typeName"), Str(b, "name"), ExtractJsonObject(b, "properties")));
            a.Add("delete_element_node", WriteKind.Edit, b => _designer.DeleteElementNodeJson(Str(b, "objectType"), Str(b, "objectName"), Strings(b, "path")));
            a.Add("rename_element_node", WriteKind.Edit, b => _designer.RenameElementNodeJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "newName")));
            a.Add("duplicate_element_node", WriteKind.Edit, b => _designer.DuplicateElementNodeJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "newName")));
            a.Add("move_element_node", WriteKind.Edit, b => _designer.MoveElementNodeJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Int(b, "offset", 0)));
            a.Add("replace_references", WriteKind.Edit, b => _designer.ReplaceReferencesJson(Str(b, "objectType"), Str(b, "objectName"),
                Str(b, "targetType"), Str(b, "table"), Str(b, "oldName"), Str(b, "newName")));
            a.Add("drop_on_node", WriteKind.Edit, b => _designer.DropOnNodeJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Flag(b, "onBaseNode"), Str(b, "sourceType"), Str(b, "sourceName"), Strings(b, "sourcePath")));
            a.Add("drop_on_property", WriteKind.Edit, b => _designer.DropOnPropertyJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "property"), Str(b, "sourceType"), Str(b, "sourceName")));
            a.Add("get_element_method", b => _designer.GetElementMethodJson(Str(b, "objectType"), Str(b, "objectName"), Strings(b, "path")));
            a.Add("set_element_method", WriteKind.Edit, b => _designer.SetElementMethodJson(Str(b, "objectType"), Str(b, "objectName"),
                Strings(b, "path"), Str(b, "originalName"), Str(b, "source")));
            a.Add("get_overrides", b => _designer.GetOverridesJson(Str(b, "objectType"), Str(b, "objectName"), Strings(b, "path")));
            // Form patterns as templates: the required controls, property values and field bindings (checkOnly = preview).
            a.Add("list_form_patterns", b => _designer.ListFormPatternsJson());
            a.Add("apply_form_pattern", WriteKind.Edit, b => !string.Equals(Str(b, "objectType"), "AxForm", StringComparison.Ordinal)
                ? SerializeResult(new MetaModelResult { Success = false, Message = "apply_form_pattern needs objectType AxForm and objectName (the form)." })
                : _designer.ApplyFormPatternJson(b));

            // Models
            a.Add("get_model", b => _models.GetModelJson(Str(b, "name")));
            a.AddChange("create_model", b => _models.CreateModelJson(Str(b, "name"), Str(b, "displayName"), Str(b, "publisher"),
                Str(b, "layer"), Str(b, "description"), Strings(b, "references"),
                FindTopLevelKey(b, "internalsVisibleTo") >= 0 ? (Strings(b, "internalsVisibleTo") ?? new string[0]) : null));
            a.AddChange("update_model", b => _models.UpdateModelJson(Str(b, "name"), Str(b, "displayName"), Str(b, "publisher"),
                Str(b, "description"),
                FindTopLevelKey(b, "references") >= 0 ? (Strings(b, "references") ?? new string[0]) : null,
                FindTopLevelKey(b, "internalsVisibleTo") >= 0 ? (Strings(b, "internalsVisibleTo") ?? new string[0]) : null));
            a.Add("list_packages", b => _models.ListPackagesJson());

            // Ownership & model architectural profiles
            a.Add("classify_ownership", HandleClassifyOwnership);
            a.Add("get_model_profile", HandleGetModelProfile);

            // Project packages (.axpp)
            a.Add("export_project", b => _packages.ExportProjectJson(Str(b, "projectFile"), Str(b, "outputFile")));
            a.Add("inspect_project_package", b => _packages.InspectProjectPackageJson(Str(b, "file")));
            a.AddChange("import_project", b => _packages.ImportProjectJson(Str(b, "file"), Str(b, "targetFolder"), Flag(b, "overwrite")));

            // Import Task Recording: a SysTest class from a Task Recorder recording, created in modelName (a custom model).
            a.Add("inspect_task_recording", b => _taskRecordings.InspectJson(Str(b, "recordingPath"), Str(b, "modelName"), Str(b, "company"), Str(b, "className")));
            a.Add("import_task_recording", WriteKind.Create, b => _taskRecordings.ImportJson(Str(b, "recordingPath"), Str(b, "modelName"), Str(b, "company"),
                Str(b, "className"), Str(b, "onConflict")));
        }

        // ── Action handlers ──

        private string HandleCreateObject(string body)
        {
            BridgeLog("HandleCreateObject body=" + body);

            var req = new CreateObjectRequest
            {
                ObjectType = ExtractJsonString(body, "objectType"),
                ObjectName = ExtractJsonString(body, "objectName"),
                TypedMetadataJson = ExtractJsonObjectRaw(body, "typedMetadata"),
                Declaration = ExtractJsonString(body, "declaration"),
                Methods = ExtractMethodSources(body),
                ModelName = ExtractJsonString(body, "modelName"),
                FormatCode = !"false".Equals(ExtractJsonString(body, "formatCode"), StringComparison.OrdinalIgnoreCase),
                OwnershipChoice = ExtractJsonString(body, "ownershipChoice"),
                OwnershipReason = ExtractJsonString(body, "ownershipReason"),
                ConfirmSameModelExtension = Flag(body, "confirmSameModelExtension"),
                Properties = ExtractJsonObject(body, "properties"),
                EnumValues = ParseEnumValues(body),
                Fields = ParseFields(body),
                Indexes = ParseIndexes(body),
                FieldGroups = ParseFieldGroups(body),
                Relations = ParseRelations(body),
                EntryPoints = ParseEntryPoints(body),
                DataSources = ParseDataSources(body),
                Controls = ParseFormControls(body, "controls"),
                ControlModifications = ParseControlModifications(body),
                Parts = ParseFormParts(body),
                NodeMethods = ParseNodeMethods(body),
                Privileges = ExtractJsonStringArray(body, "privileges")?.ToList(),
                Duties = ExtractJsonStringArray(body, "duties")?.ToList(),
                DataEntityPermissions = ParseDataEntityPermissions(body),
                EntityFields = ParseEntityFields(body),
                MenuElements = ParseMenuElements(body),
                SkipStagingTable = "true".Equals(ExtractJsonString(body, "skipStagingTable"), StringComparison.OrdinalIgnoreCase)
            };

            // Reject any formatted markup in declaration, methods, or nested form nodeMethods
            string error = RejectIfFormattedContent(req.Declaration, "declaration")
                        ?? RejectIfFormattedContentArray(req.Methods, "methods")
                        ?? RejectIfFormattedNodeMethods(req.NodeMethods);
            if (error != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = error });

            // Fallback: Copilot may stuff typed metadata into "metadata" as a JSON string
            error = NormalizeFromMetadata(body, req);
            if (req.TypedMetadataJson == null && _schemaProvider == null)
                req.TypedMetadataJson = RootDataEntitiesAsTypedMetadata(body);
            if (error != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = error });

            PopulateParsedRequestEnvelope(body, out string rawIfInvalid, out var parsedDict);
            req.RawBodyJson = rawIfInvalid;
            req.ParsedRequest = _requestKeyUsage != null ? _requestKeyUsage.Track(parsedDict) : parsedDict;

            BridgeLog("create_object type=" + req.ObjectType + " name=" + req.ObjectName
                + " props=" + (req.Properties?.Count ?? 0)
                + " enumValues=" + (req.EnumValues?.Count ?? 0)
                + " fields=" + (req.Fields?.Count ?? 0));

            var result = _objects.CreateObject(req);
            result.Message += MetaModelBridge.IgnoredPropertiesReport();
            MetaModelBridge.ClearIgnoredProperties();
            if (!result.Success)
            {
                // Enhance error message with object context
                result.Message = "[CreateObject " + req.ObjectType + " '" + req.ObjectName + "'] " + result.Message;
                return SerializeResult(result);
            }

            // A label file is saved as one AxLabelFile per language ('<Id>_<lang>'); the create result lists them.
            if (req.ObjectType == "AxLabelFile")
                return SerializeResult(result);

            // Post-creation validation: verify object exists in project and metadata applied
            var createValidateReq = BuildValidateRequest(
                req.ObjectType, req.ObjectName, req.TypedMetadataJson,
                req.Properties, req.Fields, req.EnumValues, req.Indexes,
                req.Relations, req.FieldGroups, req.EntryPoints, req.DataSources);
            createValidateReq.Controls = req.Controls;
            createValidateReq.Parts = req.Parts;
            var validation = _objects.ValidateObject(createValidateReq);

            result.Message += _objects.BestPracticeReport(req.ObjectType, req.ObjectName);
            return SerializeResultWithValidation(result, validation);
        }

        private static void PopulateParsedRequestEnvelope(
            string body,
            out string rawJsonIfMalformed,
            out IReadOnlyDictionary<string, object> parsedRequest)
        {
            rawJsonIfMalformed = null;
            parsedRequest = null;
            if (string.IsNullOrWhiteSpace(body))
                return;

            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer
                {
                    MaxJsonLength = int.MaxValue,
                    RecursionLimit = 256
                };
                if (!(serializer.DeserializeObject(body) is Dictionary<string, object> root))
                {
                    rawJsonIfMalformed = body;
                    return;
                }

                var normalized = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in root)
                {
                    if (string.Equals(kv.Key, "action", StringComparison.OrdinalIgnoreCase))
                        continue;
                    normalized[kv.Key] = kv.Value;
                }

                // If legacy "metadata" JSON string was passed, unpack its keys and remove "metadata" so SchemaValidator validates the unpacked keys.
                string metaKey = normalized.Keys.FirstOrDefault(k => string.Equals(k, "metadata", StringComparison.OrdinalIgnoreCase));
                if (metaKey != null && normalized[metaKey] is string metaStr && !string.IsNullOrWhiteSpace(metaStr))
                {
                    if (serializer.DeserializeObject(metaStr) is Dictionary<string, object> metaObj)
                    {
                        normalized.Remove(metaKey);
                        foreach (var mkv in metaObj)
                        {
                            if (!normalized.Keys.Any(k => string.Equals(k, mkv.Key, StringComparison.OrdinalIgnoreCase)))
                                normalized[mkv.Key] = mkv.Value;
                        }
                    }
                }

                parsedRequest = normalized;
            }
            catch
            {
                rawJsonIfMalformed = body;
            }
        }

        private string HandleReadObject(string body)
        {
            string objectType = ExtractJsonString(body, "objectType");
            string objectName = ExtractJsonString(body, "objectName");
            BridgeLog("HandleReadObject type=" + objectType + " name=" + objectName);
            var result = _objects.ReadObject(objectType, objectName);
            BridgeLog("HandleReadObject DONE type=" + objectType + " name=" + objectName + " success=" + result?.Success);
            return SerializeReadResult(result);
        }

        private string HandleReadObjectByPath(string body)
        {
            string filePath = ExtractJsonString(body, "filePath");
            var result = _objects.ReadObjectByPath(filePath);
            return SerializeReadResult(result);
        }

        private string HandleUpdateObject(string body)
        {
            var req = new UpdateObjectRequest
            {
                ObjectType = ExtractJsonString(body, "objectType"),
                ObjectName = ExtractJsonString(body, "objectName"),
                ModelName = ExtractJsonString(body, "modelName"),
                TypedMetadataJson = ExtractJsonObjectRaw(body, "typedMetadata"),
                Declaration = ExtractJsonString(body, "declaration"),
                Methods = ExtractMethodSources(body),
                RemoveMethodNames = ExtractJsonStringArray(body, "removeMethodNames"),
                FormatCode = !"false".Equals(ExtractJsonString(body, "formatCode"), StringComparison.OrdinalIgnoreCase),
                OwnershipChoice = ExtractJsonString(body, "ownershipChoice"),
                OwnershipReason = ExtractJsonString(body, "ownershipReason"),
                ConfirmSameModelExtension = Flag(body, "confirmSameModelExtension"),
                Properties = ExtractJsonObject(body, "properties"),
                EnumValues = ParseEnumValues(body),
                Fields = ParseFields(body),
                Indexes = ParseIndexes(body),
                FieldGroups = ParseFieldGroups(body),
                Relations = ParseRelations(body),
                EntryPoints = ParseEntryPoints(body),
                DataSources = ParseDataSources(body),
                Controls = ParseFormControls(body, "controls"),
                ControlModifications = ParseControlModifications(body),
                Privileges = ExtractJsonStringArray(body, "privileges")?.ToList(),
                Duties = ExtractJsonStringArray(body, "duties")?.ToList(),
                DataEntityPermissions = ParseDataEntityPermissions(body),
                EntityFields = ParseEntityFields(body),
                MenuElements = ParseMenuElements(body),
                SkipStagingTable = "true".Equals(ExtractJsonString(body, "skipStagingTable"), StringComparison.OrdinalIgnoreCase),
                RemoveSecurityItems = ExtractJsonStringArray(body, "removeSecurityItems")?.ToList(),
                UpdateControls = ParseFormControls(body, "updateControls"),
                RemoveControls = ExtractJsonStringArray(body, "removeControls")?.ToList(),
                RemoveControlModifications = ExtractJsonStringArray(body, "removeControlModifications")?.ToList(),
                UpdateDataSources = ParseUpdateDataSources(body),
                RemoveDataSources = ExtractJsonStringArray(body, "removeDataSources")?.ToList(),
                Parts = ParseFormParts(body),
                RemoveParts = ExtractJsonStringArray(body, "removeParts")?.ToList(),
                NodeMethods = ParseNodeMethods(body),
                RemoveNodeMethods = ParseRemoveNodeMethods(body),
                UpdateFields = ParseFields(body, defaultFieldType: false, key: "updateFields"),
                RemoveFields = ExtractJsonStringArray(body, "removeFields")?.ToList(),
                RemoveIndexes = ExtractJsonStringArray(body, "removeIndexes")?.ToList(),
                RemoveFieldGroups = ExtractJsonStringArray(body, "removeFieldGroups")?.ToList(),
                RemoveRelations = ExtractJsonStringArray(body, "removeRelations")?.ToList()
            };

            // Reject any formatted markup in declaration, methods, or nested form nodeMethods
            string error = RejectIfFormattedContent(req.Declaration, "declaration")
                        ?? RejectIfFormattedContentArray(req.Methods, "methods")
                        ?? RejectIfFormattedNodeMethods(req.NodeMethods);
            if (error != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = error });

            // Fallback: Copilot may stuff typed metadata into "metadata" as a JSON string
            error = NormalizeFromMetadata(body, req);
            if (req.TypedMetadataJson == null && _schemaProvider == null)
                req.TypedMetadataJson = RootDataEntitiesAsTypedMetadata(body);
            if (error != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = error });

            PopulateParsedRequestEnvelope(body, out string rawIfInvalid, out var parsedDict);
            req.RawBodyJson = rawIfInvalid;
            req.ParsedRequest = _requestKeyUsage != null ? _requestKeyUsage.Track(parsedDict) : parsedDict;

            var result = _objects.UpdateObject(req);
            result.Message += MetaModelBridge.IgnoredPropertiesReport();
            MetaModelBridge.ClearIgnoredProperties();
            if (!result.Success)
            {
                // Enhance error message with object context
                result.Message = "[UpdateObject " + req.ObjectType + " '" + req.ObjectName + "'] " + result.Message;
                return SerializeResult(result);
            }

            // Post-update validation: verify metadata was applied
            var updateValidateReq = BuildValidateRequest(
                req.ObjectType, req.ObjectName, req.TypedMetadataJson,
                req.Properties, req.Fields, req.EnumValues, req.Indexes,
                req.Relations, req.FieldGroups, req.EntryPoints, req.DataSources);
            updateValidateReq.Controls = req.Controls;
            updateValidateReq.Parts = req.Parts;
            var validation = _objects.ValidateObject(updateValidateReq);

            result.Message += _objects.BestPracticeReport(req.ObjectType, req.ObjectName);
            return SerializeResultWithValidation(result, validation);
        }

        private ValidateObjectRequest BuildValidateRequest(string objectType, string objectName,
            string typedMetadataJson,
            Dictionary<string, string> properties,
            List<FieldDto> fields,
            List<EnumValueDto> enumValues,
            List<IndexDto> indexes,
            List<RelationDto> relations,
            List<FieldGroupDto> fieldGroups,
            List<EntryPointDto> entryPoints,
            List<QueryDataSourceDto> dataSources)
        {
            return new ValidateObjectRequest
            {
                ObjectType = objectType,
                ObjectName = objectName,
                TypedMetadataJson = typedMetadataJson,
                Properties = properties,
                Fields = fields,
                EnumValues = enumValues,
                Indexes = indexes,
                Relations = relations,
                FieldGroups = fieldGroups,
                EntryPoints = entryPoints,
                DataSources = dataSources
            };
        }

        private string HandleValidateObject(string body)
        {
            string objectType = ExtractJsonString(body, "objectType");
            string objectName = ExtractJsonString(body, "objectName");
            BridgeLog("HandleValidateObject type=" + objectType + " name=" + objectName);
            var req = BuildValidateRequest(
                objectType,
                objectName,
                ExtractJsonObjectRaw(body, "typedMetadata"),
                ExtractJsonObject(body, "properties"),
                ParseFields(body, defaultFieldType: false),
                ParseEnumValues(body),
                ParseIndexes(body),
                ParseRelations(body),
                ParseFieldGroups(body),
                ParseEntryPoints(body),
                ParseDataSources(body));
            req.Controls = ParseFormControls(body, "controls");
            req.Parts = ParseFormParts(body);
            req.RunPlatformValidators = true;
            var result = _objects.ValidateObject(req);
            BridgeLog("HandleValidateObject DONE type=" + objectType + " name=" + objectName + " valid=" + result?.Valid);
            return SerializeValidateResult(result);
        }

        private string HandleGetObjectTypeSchema(string body)
        {
            string objectType = ExtractJsonString(body, "objectType");
            var result = _discovery.GetObjectTypeSchema(objectType);
            return SerializeObjectTypeSchemaResult(result);
        }

        private string HandleGetFormLayout(string body)
        {
            string formName = ExtractJsonString(body, "formName") ?? ExtractJsonString(body, "objectName");
            string rootControl = ExtractJsonString(body, "rootControl");
            int.TryParse(ExtractJsonString(body, "maxDepth"), out int maxDepth);
            BridgeLog("HandleGetFormLayout form=" + formName + " root=" + rootControl + " depth=" + maxDepth);

            var result = _discovery.GetFormLayout(formName, rootControl, maxDepth);
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null)
                sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            if (result.Layout != null)
                sb.Append(",\"layout\":\"" + EscapeJson(result.Layout) + "\"");
            sb.Append("}");
            return sb.ToString();
        }

        private string HandleFindReferences(string body)
        {
            string objectType = ExtractJsonString(body, "objectType");
            string objectName = ExtractJsonString(body, "objectName");
            string referenceKind = ExtractJsonString(body, "referenceKind");
            string maxStr = ExtractJsonString(body, "maxResults");
            int maxResults = 25;
            if (!string.IsNullOrEmpty(maxStr)) int.TryParse(maxStr, out maxResults);
            if (maxResults < 1) maxResults = 1;
            if (maxResults > 100) maxResults = 100;

            var result = _discovery.FindReferences(objectType, objectName, ExtractJsonString(body, "memberName"), referenceKind, maxResults);

            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null)
                sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            if (result.TargetPath != null)
                sb.Append(",\"targetPath\":\"" + EscapeJson(result.TargetPath) + "\"");
            sb.Append(",\"count\":" + result.References.Count);
            sb.Append(",\"references\":[");
            for (int i = 0; i < result.References.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var r = result.References[i];
                sb.Append("{");
                sb.Append("\"sourcePath\":\"" + EscapeJson(r.SourcePath ?? "") + "\"");
                if (r.SourceObjectType != null)
                    sb.Append(",\"sourceObjectType\":\"" + EscapeJson(r.SourceObjectType) + "\"");
                if (r.SourceObjectName != null)
                    sb.Append(",\"sourceObjectName\":\"" + EscapeJson(r.SourceObjectName) + "\"");
                if (r.SourceMember != null)
                    sb.Append(",\"sourceMember\":\"" + EscapeJson(r.SourceMember) + "\"");
                sb.Append(",\"kind\":\"" + EscapeJson(r.Kind ?? "") + "\"");
                sb.Append(",\"lineNumber\":" + r.LineNumber);
                if (r.SourceModule != null)
                    sb.Append(",\"sourceModule\":\"" + EscapeJson(r.SourceModule) + "\"");
                sb.Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleFindObject(string body)
        {
            string objectName = ExtractJsonString(body, "objectName");
            string objectType = ExtractJsonString(body, "objectType");
            string exactStr = ExtractJsonString(body, "exactMatch");
            bool exact = "true".Equals(exactStr, StringComparison.OrdinalIgnoreCase);
            string maxStr = ExtractJsonString(body, "maxResults");
            int maxResults = 10;
            if (!string.IsNullOrEmpty(maxStr)) int.TryParse(maxStr, out maxResults);
            if (maxResults < 1) maxResults = 1;
            if (maxResults > 50) maxResults = 50;

            if (!exact && (objectName ?? "").Trim().Length < 3)
                return "{\"success\":false,\"message\":\"objectName must be at least 3 characters for partial matching (or set exactMatch=true). Search for a specific object name.\",\"matches\":[]}";

            var result = _discovery.FindObject(objectName, objectType, exact, maxResults);

            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null)
                sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            sb.Append(",\"matches\":[");
            for (int i = 0; i < result.Matches.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var m = result.Matches[i];
                sb.Append("{\"objectType\":\"" + EscapeJson(m.ObjectType) + "\"");
                sb.Append(",\"objectName\":\"" + EscapeJson(m.ObjectName) + "\"");
                sb.Append(",\"modelName\":\"" + EscapeJson(m.ModelName ?? "") + "\"");
                if (!string.IsNullOrEmpty(m.Label)) sb.Append(",\"label\":\"" + EscapeJson(m.Label) + "\"");
                sb.Append(",\"isCustom\":" + (m.IsCustom ? "true" : "false"));
                if (m.IsCustom && _ownershipClassifier != null)
                {
                    string matchOwnership = FormatCrossCustomMatchOwnership(m.ObjectType, m.ObjectName);
                    if (!string.IsNullOrEmpty(matchOwnership))
                        sb.Append(",\"ownership\":\"" + EscapeJson(matchOwnership) + "\"");
                }
                sb.Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleListObjects(string body)
        {
            string modelName = ExtractJsonString(body, "modelName");
            string objectType = ExtractJsonString(body, "objectType");
            string nameFilter = ExtractJsonString(body, "nameFilter");
            string maxStr = ExtractJsonString(body, "maxResults");
            int maxResults = 10;
            if (!string.IsNullOrEmpty(maxStr)) int.TryParse(maxStr, out maxResults);
            if (maxResults < 1) maxResults = 1;
            if (maxResults > 50) maxResults = 50;

            // Broad filters force a full metadata scan on the VS UI thread and freeze VS
            if (string.IsNullOrWhiteSpace(nameFilter) || nameFilter.Trim().Length < 3)
                return "{\"success\":false,\"message\":\"nameFilter must be at least 3 characters (e.g. 'CustTable'). To see what a model contains, use xpp_list_model_objects.\",\"objects\":[]}";
            if (!string.IsNullOrWhiteSpace(modelName) && string.IsNullOrWhiteSpace(objectType))
                return "{\"success\":false,\"message\":\"objectType is required when modelName is set (model filtering is expensive per object).\",\"objects\":[]}";

            var result = _discovery.ListObjects(modelName, objectType, nameFilter, maxResults);

            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null)
                sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            sb.Append(",\"objects\":[");
            for (int i = 0; i < result.Objects.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var o = result.Objects[i];
                sb.Append("{\"objectType\":\"" + EscapeJson(o.ObjectType) + "\"");
                sb.Append(",\"objectName\":\"" + EscapeJson(o.ObjectName) + "\"");
                sb.Append(",\"modelName\":\"" + EscapeJson(o.ModelName ?? "") + "\"");
                sb.Append(",\"isCustom\":" + (o.IsCustom ? "true" : "false") + "}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleGetModelInfo(string body)
        {
            string modelName = ExtractJsonString(body, "modelName") ?? ExtractJsonString(body, "name");
            var result = _models.GetModelInfo(modelName);
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null) sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            if (result.Name != null) sb.Append(",\"name\":\"" + EscapeJson(result.Name) + "\"");
            if (result.DisplayName != null) sb.Append(",\"displayName\":\"" + EscapeJson(result.DisplayName) + "\"");
            if (result.Publisher != null) sb.Append(",\"publisher\":\"" + EscapeJson(result.Publisher) + "\"");
            if (result.Version != null) sb.Append(",\"version\":\"" + EscapeJson(result.Version) + "\"");
            if (result.Layer != null) sb.Append(",\"layer\":\"" + EscapeJson(result.Layer) + "\"");
            if (result.Package != null) sb.Append(",\"package\":\"" + EscapeJson(result.Package) + "\"");
            if (!string.IsNullOrEmpty(result.Description)) sb.Append(",\"description\":\"" + EscapeJson(result.Description) + "\"");
            if (!string.IsNullOrEmpty(result.Customization)) sb.Append(",\"customization\":\"" + EscapeJson(result.Customization) + "\"");
            sb.Append(",\"isCustom\":" + (result.IsCustom ? "true" : "false"));
            if (result.Dependencies.Count > 0) sb.Append(",\"dependencies\":\"" + EscapeJson(string.Join(", ", result.Dependencies)) + "\"");
            if (result.InternalsVisibleTo != null && result.InternalsVisibleTo.Count > 0)
                sb.Append(",\"internalsVisibleTo\":\"" + EscapeJson(string.Join(", ", result.InternalsVisibleTo)) + "\"");
            if (result.DependentCustomPackages != null && result.DependentCustomPackages.Count > 0)
                sb.Append(",\"dependentCustomPackages\":\"" + EscapeJson(string.Join(", ", result.DependentCustomPackages)) + "\"");
            if (!string.IsNullOrEmpty(result.ProfileSummary))
                sb.Append(",\"profileSummary\":\"" + EscapeJson(result.ProfileSummary) + "\"");
            if (!string.IsNullOrEmpty(result.ProfileJson))
                sb.Append(",\"profile\":" + result.ProfileJson);
            sb.Append(",\"modelId\":" + result.ModelId);
            sb.Append("}");
            return sb.ToString();
        }

        private string HandleClassifyOwnership(string body)
        {
            if (_ownershipClassifier == null && _ownershipPolicy == null)
                return NotAvailable;

            string objectType = Str(body, "objectType");
            string objectName = Str(body, "objectName");
            if (string.IsNullOrWhiteSpace(objectType) || string.IsNullOrWhiteSpace(objectName))
                return SerializeResult(new MetaModelResult { Success = false, Message = "Parameters 'objectType' and 'objectName' are required." });

            string targetModel = Str(body, "modelName") ?? Str(body, "targetModel");
            string intent = Str(body, "intent") ?? "extend";
            string extensionKind = Str(body, "extensionKind");
            var decision = OwnershipDecisionInput.Parse(
                Str(body, "ownershipChoice"),
                Str(body, "ownershipReason"),
                Flag(body, "confirmSameModelExtension"));

            var c = _ownershipClassifier?.Classify(objectType, objectName, targetModel);
            OwnershipEvaluation eval = null;
            if (_ownershipPolicy != null)
            {
                if (string.Equals(intent, "edit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(intent, "directEdit", StringComparison.OrdinalIgnoreCase))
                {
                    eval = _ownershipPolicy.EvaluateDirectEditAttempt(objectType, objectName, targetModel, decision);
                }
                else
                {
                    string kindLabel;
                    if (string.Equals(extensionKind, "metadata", StringComparison.OrdinalIgnoreCase))
                        kindLabel = c?.MetadataExtensionType ?? ((objectType.StartsWith("Ax", StringComparison.OrdinalIgnoreCase) ? objectType : "Ax" + objectType) + "Extension");
                    else if (string.Equals(extensionKind, "coc", StringComparison.OrdinalIgnoreCase))
                        kindLabel = "Chain of Command";
                    else if (string.Equals(extensionKind, "eventHandler", StringComparison.OrdinalIgnoreCase))
                        kindLabel = "eventHandler";
                    else
                        kindLabel = extensionKind;

                    eval = _ownershipPolicy.EvaluateExtensionAttempt(objectType, objectName, kindLabel, targetModel, decision);
                }
            }
            if (c == null) c = eval?.Classification;

            bool kindOk = true;
            string kindWhy = null;
            if (!string.IsNullOrWhiteSpace(extensionKind))
            {
                if (string.Equals(extensionKind, "metadata", StringComparison.OrdinalIgnoreCase)
                    || (extensionKind.StartsWith("Ax", StringComparison.OrdinalIgnoreCase)
                        && extensionKind.EndsWith("Extension", StringComparison.OrdinalIgnoreCase)))
                {
                    kindOk = c?.SupportsMetadataExtension == true;
                    if (!kindOk)
                        kindWhy = c?.CannotExtendReason ?? (objectType + " '" + objectName + "' does not support metadata extensions.");
                }
                else if (string.Equals(extensionKind, "coc", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(extensionKind, "eventHandler", StringComparison.OrdinalIgnoreCase))
                {
                    kindOk = c?.SupportsCodeExtension == true;
                    if (!kindOk)
                        kindWhy = c?.CannotExtendReason ?? (objectType + " '" + objectName + "' does not support code extensions.");
                }
            }

            bool canExtend = c != null && c.CanExtend && kindOk;
            string cannotExtendReason = !canExtend ? (c?.CannotExtendReason ?? kindWhy) : c?.CannotExtendReason;
            bool needsPackageReference = (eval?.NeedsPackageReference == true)
                || (c != null && c.Case == OwnershipCase.UnreferencedCustomPackage && !c.WouldCreateReferenceCycle && canExtend);

            var optionsJson = (eval?.Options ?? Array.Empty<OwnershipOption>())
                .Select(o => new Dictionary<string, object>
                {
                    ["id"] = o.Id,
                    ["label"] = o.Label,
                    ["targetModel"] = o.TargetModelName,
                    ["targetPackage"] = o.TargetPackageName,
                    ["enabled"] = o.Enabled,
                    ["isDefault"] = o.IsDefault,
                    ["disabledReason"] = o.DisabledReason,
                })
                .ToList();

            string caseName = (c?.Case ?? OwnershipCase.NotFound).ToString();
            var response = new Dictionary<string, object>
            {
                ["success"] = true,
                ["allowed"] = eval?.Allowed ?? false,
                ["case"] = caseName,
                ["ownershipCase"] = caseName,
                ["ownerModel"] = c?.OwnerModelName,
                ["ownerPackage"] = c?.OwnerPackageName,
                ["targetModel"] = c?.TargetModelName,
                ["targetPackage"] = c?.TargetPackageName,
                ["isFriend"] = c?.IsFriend ?? false,
                ["wouldCreateReferenceCycle"] = c?.WouldCreateReferenceCycle ?? false,
                ["referenceCyclePath"] = c?.ReferenceCyclePath ?? Array.Empty<string>(),
                ["samePackageSealed"] = c?.SamePackageSealed ?? false,
                ["canEditOwner"] = c?.CanEditOwner ?? false,
                ["supportsMetadataExtension"] = c?.SupportsMetadataExtension ?? false,
                ["metadataExtensionType"] = c?.MetadataExtensionType,
                ["supportsCodeExtension"] = c?.SupportsCodeExtension ?? false,
                ["canExtend"] = canExtend,
                ["cannotExtendReason"] = cannotExtendReason,
                ["requiresUiWarning"] = eval?.RequiresUiWarning ?? false,
                ["requiresOwnershipChoice"] = eval?.RequiresOwnershipChoice ?? false,
                ["needsPackageReference"] = needsPackageReference,
                ["message"] = eval?.Message,
                ["friendPackageNote"] = eval?.FriendPackageNote,
                ["options"] = optionsJson,
            };

            return new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(response);
        }

        private string HandleGetModelProfile(string body)
        {
            if (_modelProfiles == null)
                return NotAvailable;

            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string modelName = Str(body, "modelName") ?? Str(body, "name");
            if (Flag(body, "all"))
            {
                var all = _modelProfiles.GetAllCustomProfiles()
                    .Select(p =>
                    {
                        var dict = _modelProfiles.FormatJsonSummary(p) ?? new Dictionary<string, object>();
                        dict["summary"] = _modelProfiles.FormatTextSummary(p);
                        return dict;
                    })
                    .ToList();
                return serializer.Serialize(new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["profiles"] = all,
                });
            }

            if (string.IsNullOrWhiteSpace(modelName))
                modelName = _discovery?.GetEnvironmentInfo()?.ActiveModelName;

            if (string.IsNullOrWhiteSpace(modelName))
            {
                var all = _modelProfiles.GetAllCustomProfiles()
                    .Select(p =>
                    {
                        var dict = _modelProfiles.FormatJsonSummary(p) ?? new Dictionary<string, object>();
                        dict["summary"] = _modelProfiles.FormatTextSummary(p);
                        return dict;
                    })
                    .ToList();
                return serializer.Serialize(new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["profiles"] = all,
                });
            }

            var profile = _modelProfiles.GetProfile(modelName);
            if (profile == null)
            {
                var info = _models?.GetModelInfo(modelName);
                if (info == null || !info.Success)
                {
                    return serializer.Serialize(new Dictionary<string, object>
                    {
                        ["success"] = false,
                        ["message"] = "Model '" + modelName + "' not found.",
                    });
                }
                return serializer.Serialize(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["modelName"] = info.Name,
                    ["packageName"] = info.Package,
                    ["isCustom"] = false,
                    ["message"] = "Model '" + info.Name + "' is a standard/non-custom model; architectural profiles are built for custom models.",
                });
            }

            var summaryJson = _modelProfiles.FormatJsonSummary(profile) ?? new Dictionary<string, object>();
            string textSummary = _modelProfiles.FormatTextSummary(profile);
            var payload = new Dictionary<string, object>(summaryJson)
            {
                ["success"] = true,
                ["summary"] = textSummary,
                ["profile"] = summaryJson,
            };
            return serializer.Serialize(payload);
        }

        private string FormatReadOwnershipSummary(string objectType, string objectName)
        {
            if (_ownershipClassifier == null || string.IsNullOrWhiteSpace(objectType) || string.IsNullOrWhiteSpace(objectName))
                return null;
            try
            {
                var c = _ownershipClassifier.Classify(objectType, objectName);
                if (c == null || c.Case == OwnershipCase.NotFound) return null;
                switch (c.Case)
                {
                    case OwnershipCase.SameModel:
                        return "SameModel (owned by active model '" + c.OwnerModelName + "', package '" + c.OwnerPackageName
                            + "') — edit directly with xpp_update_object; NEVER create a same-model extension, CoC, or non-delegate event handler.";
                    case OwnershipCase.SamePackageOtherCustomModel:
                        return "SamePackageOtherCustomModel (owner model '" + c.OwnerModelName + "' in shared package '" + c.OwnerPackageName
                            + "', active model '" + c.TargetModelName + "') — pass ownershipChoice ('editOwner' or 'extend') + ownershipReason"
                            + (c.SamePackageSealed ? " [extend blocked: package sealed]" : "") + ".";
                    case OwnershipCase.ReferencedCustomPackage:
                        return "ReferencedCustomPackage (owner model '" + c.OwnerModelName + "', package '" + c.OwnerPackageName
                            + "'; active model '" + c.TargetModelName + "' references '" + c.OwnerPackageName + "') — pass ownershipChoice ('editOwner' or 'extend') + ownershipReason"
                            + (c.IsFriend ? " [InternalsVisibleTo friend]" : "") + ".";
                    case OwnershipCase.UnreferencedCustomPackage:
                        return "UnreferencedCustomPackage (owner model '" + c.OwnerModelName + "', package '" + c.OwnerPackageName
                            + "'; active model '" + c.TargetModelName + "' does NOT reference '" + c.OwnerPackageName + "') — "
                            + (c.WouldCreateReferenceCycle
                                ? "extend BLOCKED (package cycle " + string.Join(" -> ", c.ReferenceCyclePath) + "); use ownershipChoice='editOwner' + ownershipReason."
                                : "pass ownershipChoice ('editOwner' or 'extend' to add package ref) + ownershipReason" + (c.IsFriend ? " [InternalsVisibleTo friend]" : "") + ".");
                    case OwnershipCase.StandardOrSealed:
                        return "StandardOrSealed (model '" + c.OwnerModelName + "', package '" + c.OwnerPackageName
                            + "') — read-only; extend in active model '" + (c.TargetModelName ?? "<select project>") + "'.";
                    default:
                        return null;
                }
            }
            catch { return null; }
        }

        private string FormatCrossCustomMatchOwnership(string objectType, string objectName)
        {
            if (_ownershipClassifier == null || string.IsNullOrWhiteSpace(objectType) || string.IsNullOrWhiteSpace(objectName))
                return null;
            try
            {
                var c = _ownershipClassifier.Classify(objectType, objectName);
                if (c == null) return null;
                if (c.Case == OwnershipCase.SamePackageOtherCustomModel
                    || c.Case == OwnershipCase.ReferencedCustomPackage
                    || c.Case == OwnershipCase.UnreferencedCustomPackage)
                {
                    return c.Case + " (ownerPackage=" + c.OwnerPackageName + ", activeModel=" + c.TargetModelName
                        + (c.WouldCreateReferenceCycle ? ", cycleBlocked" : "")
                        + (c.IsFriend ? ", friend" : "")
                        + "; pass ownershipChoice+ownershipReason)";
                }
                return null;
            }
            catch { return null; }
        }

        private string HandleListModels(string body)
        {
            var models = _models.ListModels();
            var sb = new StringBuilder();
            sb.Append("{\"success\":true,\"models\":[");
            for (int i = 0; i < models.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var m = models[i];
                sb.Append("{\"name\":\"" + EscapeJson(m.Name) + "\"");
                sb.Append(",\"displayName\":\"" + EscapeJson(m.DisplayName ?? "") + "\"");
                sb.Append(",\"isCustom\":" + (m.IsCustom ? "true" : "false") + "}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleReadLabel(string body)
        {
            string labelFileId = ExtractJsonString(body, "labelFileId");
            string language = ExtractJsonString(body, "language");
            string labelId = ExtractJsonString(body, "labelId");
            string searchText = ExtractJsonString(body, "searchText");
            string maxStr = ExtractJsonString(body, "maxResults");
            int maxResults = 25;
            if (!string.IsNullOrEmpty(maxStr)) int.TryParse(maxStr, out maxResults);
            if (maxResults < 1) maxResults = 1;
            if (maxResults > 100) maxResults = 100;
            var result = _labels.ReadLabel(labelFileId, language, labelId, searchText, maxResults);

            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (result.Success ? "true" : "false"));
            if (result.Message != null) sb.Append(",\"message\":\"" + EscapeJson(result.Message) + "\"");
            sb.Append(",\"labels\":[");
            for (int i = 0; i < result.Labels.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var l = result.Labels[i];
                sb.Append("{\"id\":\"" + EscapeJson(l.Id) + "\"");
                sb.Append(",\"text\":\"" + EscapeJson(l.Text) + "\"}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleCreateLabel(string body)
        {
            string labelFileId = ExtractJsonString(body, "labelFileId");
            string language = ExtractJsonString(body, "language");
            var labels = new List<LabelRequestDto>();
            string single = ExtractJsonString(body, "labelId");
            if (!string.IsNullOrEmpty(single))
                labels.Add(new LabelRequestDto
                {
                    LabelId = single,
                    Text = ExtractJsonString(body, "text"),
                    Comment = ExtractJsonString(body, "comment"),
                    Translations = ExtractJsonObject(body, "translations")
                });
            string array = ExtractJsonArray(body, "labels");
            if (array != null)
                foreach (string obj in SplitJsonObjects(array))
                    labels.Add(new LabelRequestDto
                    {
                        LabelId = ExtractJsonString(obj, "labelId") ?? ExtractJsonString(obj, "id"),
                        Text = ExtractJsonString(obj, "text"),
                        Comment = ExtractJsonString(obj, "comment"),
                        Translations = ExtractJsonObject(obj, "translations")
                    });

            string probeFileId = labelFileId;
            string probeLabelId = single ?? labels.FirstOrDefault()?.LabelId;
            LabelService.SplitLabelReference(ref probeFileId, ref probeLabelId);
            string ownershipDenial = CheckCrossModelLabelOwnership(body, probeFileId, out string approvedCrossModelNote);
            if (ownershipDenial != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = ownershipDenial });

            bool overwrite = Flag(body, "overwrite");
            var result = _labels.CreateLabels(labelFileId, language, labels, overwrite);
            string json = SerializeResult(result);
            return !string.IsNullOrEmpty(approvedCrossModelNote) ? AppendNoteToSuccessJson(json, approvedCrossModelNote) : json;
        }

        private string HandleSaveLabel(string body)
        {
            string labelFile = Str(body, "labelFile");
            string ownershipDenial = CheckCrossModelLabelOwnership(body, labelFile, out string approvedCrossModelNote);
            if (ownershipDenial != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = ownershipDenial });

            string json = _labels.SaveLabelJson(labelFile, Str(body, "labelId"), ExtractJsonObject(body, "texts"), Str(body, "comment"));
            return !string.IsNullOrEmpty(approvedCrossModelNote) ? AppendNoteToSuccessJson(json, approvedCrossModelNote) : json;
        }

        private string HandleDeleteLabel(string body)
        {
            string labelFile = Str(body, "labelFile");
            string ownershipDenial = CheckCrossModelLabelOwnership(body, labelFile, out string approvedCrossModelNote);
            if (ownershipDenial != null)
                return SerializeResult(new MetaModelResult { Success = false, Message = ownershipDenial });

            string json = _labels.DeleteLabelJson(labelFile, Str(body, "labelId"));
            return !string.IsNullOrEmpty(approvedCrossModelNote) ? AppendNoteToSuccessJson(json, approvedCrossModelNote) : json;
        }

        private string HandleAddToProject(string body)
        {
            string objectType = ExtractJsonString(body, "objectType");
            string objectName = ExtractJsonString(body, "objectName");
            var result = _projects.AddToProject(objectType, objectName);
            return SerializeResult(result);
        }

        private string HandleListProjectItems(string body)
        {
            var items = _projects.ListProjectItems();
            var sb = new StringBuilder();
            sb.Append("{\"success\":true,\"hasProject\":" + (_projects.HasActiveProject ? "true" : "false") + ",\"items\":[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"name\":\"" + EscapeJson(items[i].Name) + "\"");
                if (items[i].ObjectType != null)
                    sb.Append(",\"objectType\":\"" + EscapeJson(items[i].ObjectType) + "\"");
                if (items[i].FilePath != null)
                    sb.Append(",\"filePath\":\"" + EscapeJson(items[i].FilePath) + "\"");
                sb.Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string HandleGetEnvironment(string body)
        {
            var info = _discovery.GetEnvironmentInfo();
            var sb = new StringBuilder();
            sb.Append("{\"success\":true");
            sb.Append(",\"customMetadataFolder\":\"" + EscapeJson(info.CustomMetadataFolder ?? "") + "\"");
            sb.Append(",\"referenceMetadataFolders\":[");
            for (int i = 0; i < info.ReferenceMetadataFolders.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"" + EscapeJson(info.ReferenceMetadataFolders[i]) + "\"");
            }
            sb.Append("]");
            sb.Append(",\"activeProjectName\":\"" + EscapeJson(info.ActiveProjectName ?? "") + "\"");
            sb.Append(",\"activeModelName\":\"" + EscapeJson(info.ActiveModelName ?? "") + "\"");
            sb.Append(",\"activeModelId\":" + info.ActiveModelId);
            sb.Append(",\"activeModelLayer\":\"" + EscapeJson(info.ActiveModelLayer ?? "") + "\"");
            sb.Append("}");
            return sb.ToString();
        }

        // ── Serialization helpers ──

        private string SerializeResultWithValidation(MetaModelResult r, ValidateObjectResult v)
        {
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (r.Success ? "true" : "false"));
            sb.Append(",\"message\":\"" + EscapeJson(r.Message ?? "") + "\"");
            if (r.FilePath != null)
                sb.Append(",\"filePath\":\"" + EscapeJson(r.FilePath) + "\"");
            sb.Append(",\"validation\":");
            sb.Append(BuildValidationJson(v));
            sb.Append("}");
            return sb.ToString();
        }

        private string SerializeValidateResult(ValidateObjectResult v)
        {
            return BuildValidationJson(v);
        }

        private static string BuildValidationJson(ValidateObjectResult v)
        {
            var sb = new StringBuilder();
            sb.Append("{\"valid\":" + (v.Valid ? "true" : "false"));
            sb.Append(",\"exists\":" + (v.Exists ? "true" : "false"));
            sb.Append(",\"inProject\":" + (v.InProject ? "true" : "false"));
            if (v.ObjectType != null) sb.Append(",\"objectType\":\"" + EscapeJson(v.ObjectType) + "\"");
            if (v.ObjectName != null) sb.Append(",\"objectName\":\"" + EscapeJson(v.ObjectName) + "\"");
            if (v.ModelName != null) sb.Append(",\"modelName\":\"" + EscapeJson(v.ModelName) + "\"");
            sb.Append(",\"message\":\"" + EscapeJson(v.Message ?? "") + "\"");
            if (v.Mismatches != null && v.Mismatches.Count > 0)
            {
                sb.Append(",\"mismatches\":[");
                for (int i = 0; i < v.Mismatches.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append("\"" + EscapeJson(v.Mismatches[i]) + "\"");
                }
                sb.Append("]");
            }
            sb.Append("}");
            return sb.ToString();
        }

        private string SerializeResult(MetaModelResult r)
        {
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (r.Success ? "true" : "false"));
            sb.Append(",\"message\":\"" + EscapeJson(r.Message ?? "") + "\"");
            if (r.FilePath != null)
                sb.Append(",\"filePath\":\"" + EscapeJson(r.FilePath) + "\"");
            sb.Append("}");
            return sb.ToString();
        }

        private static string SerializeObjectTypeSchemaResult(ObjectTypeSchemaResult r)
        {
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (r.Success ? "true" : "false"));
            if (r.ObjectType != null)
                sb.Append(",\"objectType\":\"" + EscapeJson(r.ObjectType) + "\"");
            if (r.SchemaJson != null)
                sb.Append(",\"schema\":" + r.SchemaJson);
            if (r.Message != null)
                sb.Append(",\"message\":\"" + EscapeJson(r.Message) + "\"");
            sb.Append("}");
            return sb.ToString();
        }

        private string SerializeReadResult(ReadObjectResult r)
        {
            var sb = new StringBuilder();
            sb.Append("{\"success\":" + (r.Success ? "true" : "false"));
            if (r.Message != null) sb.Append(",\"message\":\"" + EscapeJson(r.Message) + "\"");
            if (r.ObjectType != null) sb.Append(",\"objectType\":\"" + EscapeJson(r.ObjectType) + "\"");
            if (r.ObjectName != null) sb.Append(",\"objectName\":\"" + EscapeJson(r.ObjectName) + "\"");
            if (r.TypedMetadataJson != null) sb.Append(",\"typedMetadata\":" + r.TypedMetadataJson);
            if (r.Declaration != null) sb.Append(",\"declaration\":\"" + EscapeJson(r.Declaration) + "\"");
            if (r.ModelName != null) sb.Append(",\"modelName\":\"" + EscapeJson(r.ModelName) + "\"");
            sb.Append(",\"isCustom\":" + (r.IsCustom ? "true" : "false"));
            if (r.Success && _ownershipClassifier != null)
            {
                string ownershipSummary = FormatReadOwnershipSummary(r.ObjectType, r.ObjectName);
                if (!string.IsNullOrEmpty(ownershipSummary))
                    sb.Append(",\"ownershipSummary\":\"" + EscapeJson(ownershipSummary) + "\"");
            }

            // Methods
            sb.Append(",\"methods\":[");
            for (int i = 0; i < r.Methods.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"name\":\"" + EscapeJson(r.Methods[i].Name) + "\"");
                sb.Append(",\"source\":\"" + EscapeJson(r.Methods[i].Source) + "\"}");
            }
            sb.Append("]");

            // Properties
            if (r.Properties != null && r.Properties.Count > 0)
            {
                sb.Append(",\"properties\":{");
                bool first = true;
                foreach (var kvp in r.Properties)
                {
                    if (!first) sb.Append(",");
                    sb.Append("\"" + EscapeJson(kvp.Key) + "\":\"" + EscapeJson(kvp.Value ?? "") + "\"");
                    first = false;
                }
                sb.Append("}");
            }

            // EnumValues
            SerializeEnumValues(sb, r.EnumValues);
            // Fields
            SerializeFields(sb, r.Fields);
            // Indexes
            SerializeIndexes(sb, r.Indexes);
            // FieldGroups
            SerializeFieldGroups(sb, r.FieldGroups);
            // Relations
            SerializeRelations(sb, r.Relations);
            // EntryPoints
            SerializeEntryPoints(sb, r.EntryPoints);
            // Query DataSources
            SerializeDataSources(sb, r.DataSources);
            if (r.EntityFields != null && r.EntityFields.Count > 0)
            {
                sb.Append(",\"entityFields\":[");
                sb.Append(string.Join(",", r.EntityFields.Select(f => "{\"name\":\"" + EscapeJson(f.Name ?? "") + "\",\"dataSource\":\""
                    + EscapeJson(f.DataSource ?? "") + "\",\"dataField\":\"" + EscapeJson(f.DataField ?? "") + "\"}")));
                sb.Append("]");
            }
            // Form extension controls
            SerializeFormControls(sb, "controls", r.Controls);
            SerializeControlModifications(sb, r.ControlModifications);
            if (r.RawArrays != null)
                foreach (var raw in r.RawArrays)
                    sb.Append(",\"" + EscapeJson(raw.Key) + "\":" + raw.Value);

            sb.Append("}");
            return sb.ToString();
        }

        private static void SerializeFormControls(StringBuilder sb, string key, System.Collections.Generic.List<FormControlDto> controls)
        {
            if (controls == null || controls.Count == 0) return;
            sb.Append(",\"" + key + "\":[");
            for (int i = 0; i < controls.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var c = controls[i];
                sb.Append("{\"name\":\"" + EscapeJson(c.Name) + "\"");
                AppendOptionalJsonString(sb, "controlType", c.ControlType);
                AppendOptionalJsonString(sb, "parent", c.Parent);
                AppendOptionalJsonString(sb, "position", c.Position);
                AppendOptionalJsonString(sb, "previousSibling", c.PreviousSibling);
                AppendOptionalJsonString(sb, "dataSource", c.DataSource);
                AppendOptionalJsonString(sb, "dataField", c.DataField);
                AppendOptionalJsonString(sb, "dataGroup", c.DataGroup);
                AppendOptionalJsonString(sb, "label", c.Label);
                AppendStringMap(sb, "properties", c.Properties);
                AppendOptionalJsonString(sb, "extension", c.Extension);
                AppendStringMap(sb, "extensionProperties", c.ExtensionProperties);
                if (c.Controls.Count > 0)
                {
                    var nested = new StringBuilder();
                    SerializeFormControls(nested, "controls", c.Controls);
                    sb.Append(nested);
                }
                sb.Append("}");
            }
            sb.Append("]");
        }

        private static void SerializeControlModifications(StringBuilder sb, System.Collections.Generic.List<ControlModificationDto> mods)
        {
            if (mods == null || mods.Count == 0) return;
            sb.Append(",\"controlModifications\":[");
            for (int i = 0; i < mods.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"name\":\"" + EscapeJson(mods[i].Name) + "\",\"properties\":{");
                bool first = true;
                foreach (var kv in mods[i].Properties ?? new System.Collections.Generic.Dictionary<string, string>())
                {
                    if (!first) sb.Append(",");
                    sb.Append("\"" + EscapeJson(kv.Key) + "\":\"" + EscapeJson(kv.Value ?? "") + "\"");
                    first = false;
                }
                sb.Append("}}");
            }
            sb.Append("]");
        }

        private static void AppendOptionalJsonString(StringBuilder sb, string key, string value)
        {
            if (!string.IsNullOrEmpty(value))
                sb.Append(",\"" + key + "\":\"" + EscapeJson(value) + "\"");
        }

        private static void AppendStringMap(StringBuilder sb, string key, System.Collections.Generic.IDictionary<string, string> map)
        {
            if (map == null || map.Count == 0) return;
            sb.Append(",\"" + key + "\":{" + string.Join(",", map.Select(kv => "\"" + EscapeJson(kv.Key) + "\":\"" + EscapeJson(kv.Value ?? "") + "\"")) + "}");
        }

        private static void SerializeEnumValues(StringBuilder sb, System.Collections.Generic.List<EnumValueDto> values)
        {
            if (values == null || values.Count == 0) return;
            sb.Append(",\"enumValues\":[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var v = values[i];
                sb.Append("{\"name\":\"" + EscapeJson(v.Name) + "\",\"value\":" + v.Value);
                if (!string.IsNullOrEmpty(v.Label))
                    sb.Append(",\"label\":\"" + EscapeJson(v.Label) + "\"");
                sb.Append("}");
            }
            sb.Append("]");
        }

        private static void SerializeFields(StringBuilder sb, System.Collections.Generic.List<FieldDto> fields)
        {
            if (fields == null || fields.Count == 0) return;
            sb.Append(",\"fields\":[");
            for (int i = 0; i < fields.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var f = fields[i];
                sb.Append("{\"name\":\"" + EscapeJson(f.Name) + "\",\"fieldType\":\"" + EscapeJson(f.FieldType ?? "String") + "\"");
                if (!string.IsNullOrEmpty(f.ExtendedDataType))
                    sb.Append(",\"extendedDataType\":\"" + EscapeJson(f.ExtendedDataType) + "\"");
                if (!string.IsNullOrEmpty(f.EnumType))
                    sb.Append(",\"enumType\":\"" + EscapeJson(f.EnumType) + "\"");
                if (!string.IsNullOrEmpty(f.Label))
                    sb.Append(",\"label\":\"" + EscapeJson(f.Label) + "\"");
                sb.Append("}");
            }
            sb.Append("]");
        }

        private static void SerializeIndexes(StringBuilder sb, System.Collections.Generic.List<IndexDto> indexes)
        {
            if (indexes == null || indexes.Count == 0) return;
            sb.Append(",\"indexes\":[");
            for (int i = 0; i < indexes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var idx = indexes[i];
                sb.Append("{\"name\":\"" + EscapeJson(idx.Name) + "\",\"allowDuplicates\":" + (idx.AllowDuplicates ? "true" : "false"));
                if (idx.AlternateKey)
                    sb.Append(",\"alternateKey\":true");
                sb.Append(",\"fields\":[");
                for (int j = 0; j < idx.Fields.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append("\"" + EscapeJson(idx.Fields[j]) + "\"");
                }
                sb.Append("]}");
            }
            sb.Append("]");
        }

        private static void SerializeFieldGroups(StringBuilder sb, System.Collections.Generic.List<FieldGroupDto> groups)
        {
            if (groups == null || groups.Count == 0) return;
            sb.Append(",\"fieldGroups\":[");
            for (int i = 0; i < groups.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var fg = groups[i];
                sb.Append("{\"name\":\"" + EscapeJson(fg.Name) + "\"");
                if (!string.IsNullOrEmpty(fg.Label))
                    sb.Append(",\"label\":\"" + EscapeJson(fg.Label) + "\"");
                sb.Append(",\"fields\":[");
                for (int j = 0; j < fg.Fields.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append("\"" + EscapeJson(fg.Fields[j]) + "\"");
                }
                sb.Append("]}");
            }
            sb.Append("]");
        }

        private static void SerializeRelations(StringBuilder sb, System.Collections.Generic.List<RelationDto> relations)
        {
            if (relations == null || relations.Count == 0) return;
            sb.Append(",\"relations\":[");
            for (int i = 0; i < relations.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var rel = relations[i];
                sb.Append("{\"name\":\"" + EscapeJson(rel.Name) + "\",\"relatedTable\":\"" + EscapeJson(rel.RelatedTable ?? "") + "\"");
                AppendRelationProperty(sb, "cardinality", rel.Cardinality);
                AppendRelationProperty(sb, "relatedTableCardinality", rel.RelatedTableCardinality);
                AppendRelationProperty(sb, "relationshipType", rel.RelationshipType);
                AppendRelationProperty(sb, "onDelete", rel.OnDelete);
                AppendOptionalJsonString(sb, "kind", rel.Kind);
                AppendOptionalJsonString(sb, "index", rel.Index);
                if (rel.Constraints != null && rel.Constraints.Count > 0)
                {
                    sb.Append(",\"constraints\":[");
                    for (int j = 0; j < rel.Constraints.Count; j++)
                    {
                        if (j > 0) sb.Append(",");
                        var c = rel.Constraints[j];
                        sb.Append("{\"field\":\"" + EscapeJson(c.Field ?? "") + "\",\"relatedField\":\"" + EscapeJson(c.RelatedField ?? "") + "\"}");
                    }
                    sb.Append("]");
                }
                sb.Append("}");
            }
            sb.Append("]");
        }

        // Relation properties at their "not set" value are left out of the read output.
        private static void AppendRelationProperty(StringBuilder sb, string key, string value)
        {
            if (!string.IsNullOrEmpty(value) && value != "NotSpecified" && value != "None")
                AppendOptionalJsonString(sb, key, value);
        }

        private static void SerializeEntryPoints(StringBuilder sb, System.Collections.Generic.List<EntryPointDto> entryPoints)
        {
            if (entryPoints == null || entryPoints.Count == 0) return;
            sb.Append(",\"entryPoints\":[");
            for (int i = 0; i < entryPoints.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var ep = entryPoints[i];
                sb.Append("{\"name\":\"" + EscapeJson(ep.Name) + "\"");
                if (!string.IsNullOrEmpty(ep.ObjectType))
                    sb.Append(",\"objectType\":\"" + EscapeJson(ep.ObjectType) + "\"");
                if (!string.IsNullOrEmpty(ep.ObjectName))
                    sb.Append(",\"objectName\":\"" + EscapeJson(ep.ObjectName) + "\"");
                if (!string.IsNullOrEmpty(ep.Grant))
                    sb.Append(",\"grant\":\"" + EscapeJson(ep.Grant) + "\"");
                sb.Append("}");
            }
            sb.Append("]");
        }

        private static void SerializeDataSources(StringBuilder sb, System.Collections.Generic.List<QueryDataSourceDto> dataSources)
        {
            if (dataSources == null || dataSources.Count == 0) return;
            sb.Append(",\"dataSources\":[");
            for (int i = 0; i < dataSources.Count; i++)
            {
                if (i > 0) sb.Append(",");
                SerializeDataSourceNode(sb, dataSources[i]);
            }
            sb.Append("]");
        }

        private static void SerializeDataSourceNode(StringBuilder sb, QueryDataSourceDto ds)
        {
            sb.Append("{\"name\":\"" + EscapeJson(ds.Name ?? "") + "\"");
            if (!string.IsNullOrEmpty(ds.Table))
                sb.Append(",\"table\":\"" + EscapeJson(ds.Table) + "\"");
            if (!string.IsNullOrEmpty(ds.ParentDataSource))
                sb.Append(",\"parentDataSource\":\"" + EscapeJson(ds.ParentDataSource) + "\"");
            if (!string.IsNullOrEmpty(ds.JoinMode))
                sb.Append(",\"joinMode\":\"" + EscapeJson(ds.JoinMode) + "\"");
            if (!string.IsNullOrEmpty(ds.LinkType))
                sb.Append(",\"linkType\":\"" + EscapeJson(ds.LinkType) + "\"");
            if (ds.DynamicFields.HasValue)
                sb.Append(",\"dynamicFields\":" + (ds.DynamicFields.Value ? "true" : "false"));
            if (ds.Fields != null && ds.Fields.Count > 0)
                sb.Append(",\"fields\":[" + string.Join(",", ds.Fields.Select(f => "\"" + EscapeJson(f) + "\"")) + "]");
            if (ds.Relations.HasValue)
                sb.Append(",\"relations\":" + (ds.Relations.Value ? "true" : "false"));
            if (ds.FirstOnly.HasValue)
                sb.Append(",\"firstOnly\":" + (ds.FirstOnly.Value ? "true" : "false"));
            AppendStringMap(sb, "properties", ds.Properties);

            if (ds.Ranges != null && ds.Ranges.Count > 0)
            {
                sb.Append(",\"ranges\":[");
                for (int j = 0; j < ds.Ranges.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    var r = ds.Ranges[j];
                    sb.Append("{");
                    bool wrote = false;
                    if (!string.IsNullOrEmpty(r.Name))
                    {
                        sb.Append("\"name\":\"" + EscapeJson(r.Name) + "\"");
                        wrote = true;
                    }
                    if (!string.IsNullOrEmpty(r.Field))
                    {
                        if (wrote) sb.Append(",");
                        sb.Append("\"field\":\"" + EscapeJson(r.Field) + "\"");
                        wrote = true;
                    }
                    if (!string.IsNullOrEmpty(r.Value))
                    {
                        if (wrote) sb.Append(",");
                        sb.Append("\"value\":\"" + EscapeJson(r.Value) + "\"");
                    }
                    sb.Append("}");
                }
                sb.Append("]");
            }

            // Recurse into child datasources
            if (ds.ChildDataSources != null && ds.ChildDataSources.Count > 0)
            {
                sb.Append(",\"dataSources\":[");
                for (int k = 0; k < ds.ChildDataSources.Count; k++)
                {
                    if (k > 0) sb.Append(",");
                    SerializeDataSourceNode(sb, ds.ChildDataSources[k]);
                }
                sb.Append("]");
            }

            sb.Append("}");
        }

        // ── Formatted content rejection helpers ──

        private static readonly string FormattedContentRejectionMessage =
            "ERROR: Formatted markup is not supported. You MUST use the strongly-typed JSON parameters "
          + "(objectType, objectName, properties, fields, indexes, relations, fieldGroups, enumValues, "
          + "entryPoints, declaration, methods). Do NOT send markup, CDATA, or angle-bracketed tags. "
          + "Call xpp_read_object on an existing object to see the correct JSON format.";

        /// <summary>Returns an error message if the value looks like formatted markup, null otherwise.</summary>
        private static string RejectIfFormattedContent(string value, string paramName)
        {
            if (string.IsNullOrEmpty(value)) return null;
            string t = value.TrimStart();
            if (t.StartsWith("<![CDATA[", StringComparison.Ordinal) || t.StartsWith("<?", StringComparison.Ordinal) || t.StartsWith("<Ax", StringComparison.Ordinal))
                return "ERROR: The '" + paramName + "' parameter contains markup. " + FormattedContentRejectionMessage;
            return null;
        }

        /// <summary>Returns an error if any array element looks like formatted markup.</summary>
        private static string RejectIfFormattedContentArray(string[] values, string paramName)
        {
            if (values == null) return null;
            foreach (string v in values)
            {
                string err = RejectIfFormattedContent(v, paramName);
                if (err != null) return err;
            }
            return null;
        }

        private static string RejectIfFormattedNodeMethods(List<FormNodeMethodDto> nodeMethods)
        {
            if (nodeMethods == null) return null;
            foreach (var entry in nodeMethods)
            {
                if (entry?.Methods == null) continue;
                string err = RejectIfFormattedContentArray(entry.Methods.ToArray(), "nodeMethods");
                if (err != null) return err;
            }
            return null;
        }

        // ── metadata normalization fallback (JSON only) ──

        /// <summary>
        /// If Copilot sends a "metadata" parameter it must contain JSON.
        /// Formatted markup is rejected with a clear error message.
        /// </summary>
        private string NormalizeFromMetadata(string body, CreateObjectRequest req)
        {
            if (req.Properties != null || req.EnumValues != null || req.Fields != null)
                return null; // Already have typed metadata, skip fallback

            string metadataStr = ExtractJsonString(body, "metadata");
            if (string.IsNullOrEmpty(metadataStr)) {
                BridgeLog("NormalizeFromMetadata (Create): metadata string not found — will use typed parameters");
                return null;
            }

            // Reject formatted markup — this app is JSON-only
            string trimmed = metadataStr.TrimStart();
            if (trimmed.StartsWith("<", StringComparison.Ordinal))
            {
                BridgeLog("REJECTED formatted markup in metadata — app is JSON-only");
                return "ERROR: Formatted markup is not supported. You MUST use the strongly-typed JSON parameters "
                     + "(objectType, objectName, properties, fields, indexes, relations, fieldGroups, enumValues, "
                     + "entryPoints, declaration, methods). Do NOT send markup, CDATA, or angle-bracketed tags. "
                     + "Call xpp_read_object on an existing object to see the correct JSON format.";
            }

            // metadataStr is a JSON string — parse typed arrays from it
            int parsedCount = 0;
            var beforeValues = req.EnumValues;
            if (req.EnumValues == null) { req.EnumValues = ParseEnumValues(metadataStr); if (req.EnumValues != null) parsedCount++; }
            var beforeFields = req.Fields;
            if (req.Fields == null) { req.Fields = ParseFields(metadataStr); if (req.Fields != null) parsedCount++; }
            var beforeIndexes = req.Indexes;
            if (req.Indexes == null) { req.Indexes = ParseIndexes(metadataStr); if (req.Indexes != null) parsedCount++; }
            var beforeFieldGroups = req.FieldGroups;
            if (req.FieldGroups == null) { req.FieldGroups = ParseFieldGroups(metadataStr); if (req.FieldGroups != null) parsedCount++; }
            var beforeRelations = req.Relations;
            if (req.Relations == null) { req.Relations = ParseRelations(metadataStr); if (req.Relations != null) parsedCount++; }
            var beforeEntryPoints = req.EntryPoints;
            if (req.EntryPoints == null) { req.EntryPoints = ParseEntryPoints(metadataStr); if (req.EntryPoints != null) parsedCount++; }
            if (req.DataSources == null) { req.DataSources = ParseDataSources(metadataStr); if (req.DataSources != null) parsedCount++; }
            if (req.Parts == null) { req.Parts = ParseFormParts(metadataStr); if (req.Parts != null) parsedCount++; }
            if (req.NodeMethods == null) { req.NodeMethods = ParseNodeMethods(metadataStr); if (req.NodeMethods != null) parsedCount++; }

            if (req.Properties == null)
                req.Properties = ExtractJsonObject(metadataStr, "properties") ?? ExtractFlatProperties(metadataStr);

            if (string.IsNullOrEmpty(req.ObjectType))
                req.ObjectType = ExtractJsonString(metadataStr, "objectType");
            if (string.IsNullOrEmpty(req.ObjectName))
                req.ObjectName = ExtractJsonString(metadataStr, "objectName");
            if (string.IsNullOrEmpty(req.ModelName))
                req.ModelName = ExtractJsonString(metadataStr, "modelName");
            if (string.IsNullOrEmpty(req.Declaration))
                req.Declaration = ExtractJsonString(metadataStr, "declaration");
            if (string.IsNullOrEmpty(req.OwnershipChoice))
                req.OwnershipChoice = ExtractJsonString(metadataStr, "ownershipChoice");
            if (string.IsNullOrEmpty(req.OwnershipReason))
                req.OwnershipReason = ExtractJsonString(metadataStr, "ownershipReason");

            BridgeLog("NormalizeFromMetadata (Create): parsed " + parsedCount + " metadata sections from fallback");
            return null; // success
        }

        private string NormalizeFromMetadata(string body, UpdateObjectRequest req)
        {
            if (req.Properties != null || req.EnumValues != null || req.Fields != null)
                return null;

            string metadataStr = ExtractJsonString(body, "metadata");
            if (string.IsNullOrEmpty(metadataStr)) {
                BridgeLog("NormalizeFromMetadata (Update): metadata string not found — will use typed parameters");
                return null;
            }

            string trimmed = metadataStr.TrimStart();
            if (trimmed.StartsWith("<", StringComparison.Ordinal))
            {
                BridgeLog("REJECTED formatted markup in metadata (update) — app is JSON-only");
                return "ERROR: Formatted markup is not supported. You MUST use the strongly-typed JSON parameters "
                     + "(objectType, objectName, properties, fields, indexes, relations, fieldGroups, enumValues, "
                     + "entryPoints, declaration, methods). Do NOT send markup, CDATA, or angle-bracketed tags. "
                     + "Call xpp_read_object on an existing object to see the correct JSON format.";
            }

            int parsedCount = 0;
            if (req.EnumValues == null) { req.EnumValues = ParseEnumValues(metadataStr); if (req.EnumValues != null) parsedCount++; }
            if (req.Fields == null) { req.Fields = ParseFields(metadataStr); if (req.Fields != null) parsedCount++; }
            if (req.Indexes == null) { req.Indexes = ParseIndexes(metadataStr); if (req.Indexes != null) parsedCount++; }
            if (req.FieldGroups == null) { req.FieldGroups = ParseFieldGroups(metadataStr); if (req.FieldGroups != null) parsedCount++; }
            if (req.Relations == null) { req.Relations = ParseRelations(metadataStr); if (req.Relations != null) parsedCount++; }
            if (req.EntryPoints == null) { req.EntryPoints = ParseEntryPoints(metadataStr); if (req.EntryPoints != null) parsedCount++; }
            if (req.DataSources == null) { req.DataSources = ParseDataSources(metadataStr); if (req.DataSources != null) parsedCount++; }
            if (req.UpdateDataSources == null) { req.UpdateDataSources = ParseUpdateDataSources(metadataStr); if (req.UpdateDataSources != null) parsedCount++; }
            if (req.RemoveDataSources == null) { req.RemoveDataSources = ExtractJsonStringArray(metadataStr, "removeDataSources")?.ToList(); if (req.RemoveDataSources != null) parsedCount++; }
            if (req.Parts == null) { req.Parts = ParseFormParts(metadataStr); if (req.Parts != null) parsedCount++; }
            if (req.RemoveParts == null) { req.RemoveParts = ExtractJsonStringArray(metadataStr, "removeParts")?.ToList(); if (req.RemoveParts != null) parsedCount++; }
            if (req.NodeMethods == null) { req.NodeMethods = ParseNodeMethods(metadataStr); if (req.NodeMethods != null) parsedCount++; }
            if (req.RemoveNodeMethods == null) { req.RemoveNodeMethods = ParseRemoveNodeMethods(metadataStr); if (req.RemoveNodeMethods != null) parsedCount++; }

            if (req.Properties == null)
                req.Properties = ExtractJsonObject(metadataStr, "properties") ?? ExtractFlatProperties(metadataStr);

            if (string.IsNullOrEmpty(req.ObjectType))
                req.ObjectType = ExtractJsonString(metadataStr, "objectType");
            if (string.IsNullOrEmpty(req.ObjectName))
                req.ObjectName = ExtractJsonString(metadataStr, "objectName");
            if (string.IsNullOrEmpty(req.ModelName))
                req.ModelName = ExtractJsonString(metadataStr, "modelName");
            if (string.IsNullOrEmpty(req.Declaration))
                req.Declaration = ExtractJsonString(metadataStr, "declaration");
            if (string.IsNullOrEmpty(req.OwnershipChoice))
                req.OwnershipChoice = ExtractJsonString(metadataStr, "ownershipChoice");
            if (string.IsNullOrEmpty(req.OwnershipReason))
                req.OwnershipReason = ExtractJsonString(metadataStr, "ownershipReason");

            BridgeLog("NormalizeFromMetadata (Update): parsed " + parsedCount + " metadata sections from fallback");
            return null; // success
        }

        // ── Typed metadata parsing helpers ──

        /// <summary>
        /// Find a JSON key only at the top level of the outermost object (depth 1).
        /// Prevents matching keys nested inside child objects/arrays.
        /// Returns the index of the opening quote of the key, or -1 if not found.
        /// </summary>
        private static int FindTopLevelKey(string json, string key)
        {
            if (json == null) return -1;
            string marker = "\"" + key + "\"";
            int depth = 0;
            bool inStr = false;
            bool esc = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                // Check for marker match BEFORE toggling string state
                if (!inStr && depth == 1 && c == '"'
                    && i + marker.Length <= json.Length
                    && string.CompareOrdinal(json, i, marker, 0, marker.Length) == 0)
                {
                    return i;
                }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{' || c == '[') depth++;
                if (c == '}' || c == ']') depth--;
            }
            return -1;
        }

        private static System.Collections.Generic.Dictionary<string, string> ExtractJsonObject(string json, string key)
        {
            if (json == null) return null;
            string marker = "\"" + key + "\"";
            int idx = FindTopLevelKey(json, key);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return null;
            int braceStart = json.IndexOf('{', colon);
            if (braceStart < 0) return null;

            // Find matching closing brace
            int depth = 0;
            bool inStr = false; bool esc = false; int braceEnd = -1;
            for (int i = braceStart; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{') depth++;
                if (c == '}') { depth--; if (depth == 0) { braceEnd = i; break; } }
            }
            if (braceEnd < 0) return null;

            string content = json.Substring(braceStart, braceEnd - braceStart + 1);
            var dict = new System.Collections.Generic.Dictionary<string, string>();

            // Parse key-value pairs from flat object
            int pos = 1; // skip opening brace
            while (pos < content.Length - 1)
            {
                string k = ReadJsonString(content, ref pos);
                if (k == null) break;
                SkipWhitespace(content, ref pos);
                if (pos < content.Length && content[pos] == ':') pos++;
                SkipWhitespace(content, ref pos);
                string v = ReadJsonValue(content, ref pos);
                if (v != null) dict[k] = v;
                SkipWhitespace(content, ref pos);
                if (pos < content.Length && content[pos] == ',') pos++;
            }
            return dict.Count > 0 ? dict : null;
        }

        private static string ExtractJsonArray(string json, string key)
        {
            if (json == null) return null;
            string marker = "\"" + key + "\"";
            int idx = FindTopLevelKey(json, key);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return null;
            int bracketStart = json.IndexOf('[', colon);
            if (bracketStart < 0) return null;

            int depth = 0; bool inStr = false; bool esc = false; int bracketEnd = -1;
            for (int i = bracketStart; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '[') depth++;
                if (c == ']') { depth--; if (depth == 0) { bracketEnd = i; break; } }
            }
            if (bracketEnd < 0) return null;
            return json.Substring(bracketStart, bracketEnd - bracketStart + 1);
        }

        // rootDataEntities (AxCompositeDataEntityView) is the typed graph's RootDataEntities with camelCase keys.
        private static string RootDataEntitiesAsTypedMetadata(string body)
        {
            string array = ExtractJsonArray(body, "rootDataEntities");
            if (array == null) return null;
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
            object PascalCase(object node)
            {
                if (node is Dictionary<string, object> dict)
                    return dict.ToDictionary(kv => kv.Key.Length > 0 && kv.Key[0] != '$' ? char.ToUpperInvariant(kv.Key[0]) + kv.Key.Substring(1) : kv.Key,
                        kv => PascalCase(kv.Value));
                if (node is object[] items) return items.Select(PascalCase).ToArray();
                if (node is System.Collections.ArrayList list) return list.Cast<object>().Select(PascalCase).ToArray();
                return node;
            }
            return serializer.Serialize(new Dictionary<string, object> { ["RootDataEntities"] = PascalCase(serializer.DeserializeObject(array)) });
        }

        private static string ExtractJsonObjectRaw(string json, string key)
        {
            if (json == null) return null;
            string marker = "\"" + key + "\"";
            int idx = FindTopLevelKey(json, key);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return null;
            int braceStart = json.IndexOf('{', colon);
            if (braceStart < 0) return null;

            int depth = 0;
            bool inStr = false;
            bool esc = false;
            int braceEnd = -1;

            for (int i = braceStart; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{') depth++;
                if (c == '}')
                {
                    depth--;
                    if (depth == 0) { braceEnd = i; break; }
                }
            }

            if (braceEnd < 0) return null;
            return json.Substring(braceStart, braceEnd - braceStart + 1);
        }

        private static System.Collections.Generic.List<string> SplitJsonObjects(string arrayJson)
        {
            var objects = new System.Collections.Generic.List<string>();
            if (string.IsNullOrEmpty(arrayJson) || arrayJson.Length < 2) return objects;
            string content = arrayJson.Substring(1, arrayJson.Length - 2); // strip [ ]

            int pos = 0;
            while (pos < content.Length)
            {
                int objStart = content.IndexOf('{', pos);
                if (objStart < 0) break;
                int depth = 0; bool inStr = false; bool esc = false; int objEnd = -1;
                for (int i = objStart; i < content.Length; i++)
                {
                    char c = content[i];
                    if (esc) { esc = false; continue; }
                    if (c == '\\') { esc = true; continue; }
                    if (c == '"') { inStr = !inStr; continue; }
                    if (inStr) continue;
                    if (c == '{') depth++;
                    if (c == '}') { depth--; if (depth == 0) { objEnd = i; break; } }
                }
                if (objEnd < 0) break;
                objects.Add(content.Substring(objStart, objEnd - objStart + 1));
                pos = objEnd + 1;
            }
            return objects;
        }

        private static string ReadJsonString(string json, ref int pos)
        {
            SkipWhitespace(json, ref pos);
            if (pos >= json.Length || json[pos] != '"') return null;
            var sb = new StringBuilder();
            pos++; // skip opening quote
            while (pos < json.Length)
            {
                char c = json[pos];
                if (c == '\\' && pos + 1 < json.Length)
                {
                    char next = json[pos + 1];
                    switch (next)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 5 < json.Length)
                            {
                                string hex = json.Substring(pos + 2, 4);
                                int cp;
                                if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out cp))
                                {
                                    sb.Append((char)cp);
                                    pos += 6;
                                    continue;
                                }
                            }
                            sb.Append('u'); break;
                        default: sb.Append(next); break;
                    }
                    pos += 2; continue;
                }
                if (c == '"') { pos++; return sb.ToString(); }
                sb.Append(c); pos++;
            }
            return sb.ToString();
        }

        private static string ReadJsonValue(string json, ref int pos)
        {
            SkipWhitespace(json, ref pos);
            if (pos >= json.Length) return null;
            if (json[pos] == '"') return ReadJsonString(json, ref pos);
            // Read number, bool, or null token
            int start = pos;
            while (pos < json.Length && json[pos] != ',' && json[pos] != '}' && json[pos] != ']' && !char.IsWhiteSpace(json[pos]))
                pos++;
            return json.Substring(start, pos - start);
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        private System.Collections.Generic.List<EnumValueDto> ParseEnumValues(string body)
        {
            string arrayJson = ExtractJsonArray(body, "enumValues");
            if (arrayJson == null) {
                BridgeLog("ParseEnumValues: enumValues array not found in body");
                return null;
            }
            var result = new System.Collections.Generic.List<EnumValueDto>();
            int skipped = 0;
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) { skipped++; continue; }
                var dto = new EnumValueDto { Name = name };
                string valStr = ExtractJsonString(obj, "value");
                if (!string.IsNullOrEmpty(valStr) && int.TryParse(valStr, out int v))
                    dto.Value = v;
                dto.Label = ExtractJsonString(obj, "label");
                result.Add(dto);
            }
            if (skipped > 0) BridgeLog("ParseEnumValues: skipped " + skipped + " items with missing name");
            BridgeLog("ParseEnumValues: parsed " + result.Count + " enum values");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<FieldDto> ParseFields(string body, bool defaultFieldType = true, string key = "fields")
        {
            string arrayJson = ExtractJsonArray(body, key);
            if (arrayJson == null) {
                BridgeLog("ParseFields: fields array not found in body");
                return null;
            }
            var result = new System.Collections.Generic.List<FieldDto>();
            int skipped = 0;
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) { skipped++; continue; }
                string enumType = ExtractJsonString(obj, "enumType");
                string fieldType = ExtractJsonString(obj, "fieldType");
                if (fieldType == null && defaultFieldType)
                    fieldType = string.IsNullOrEmpty(enumType) ? "String" : "Enum";
                result.Add(new FieldDto
                {
                    Name = name,
                    FieldType = fieldType,
                    ExtendedDataType = ExtractJsonString(obj, "extendedDataType"),
                    EnumType = enumType,
                    Label = ExtractJsonString(obj, "label"),
                    HelpText = ExtractJsonString(obj, "helpText"),
                    Properties = ExtractJsonObject(obj, "properties")
                });
            }
            if (skipped > 0) BridgeLog("ParseFields: skipped " + skipped + " items with missing name");
            BridgeLog("ParseFields: parsed " + result.Count + " fields");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<IndexDto> ParseIndexes(string body)
        {
            string arrayJson = ExtractJsonArray(body, "indexes");
            if (arrayJson == null) {
                BridgeLog("ParseIndexes: indexes array not found in body");
                return null;
            }
            var result = new System.Collections.Generic.List<IndexDto>();
            int skipped = 0;
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) { skipped++; continue; }
                var dto = new IndexDto { Name = name };
                string dup = ExtractJsonString(obj, "allowDuplicates");
                dto.AllowDuplicates = "true".Equals(dup, StringComparison.OrdinalIgnoreCase);
                dto.AllowDuplicatesSpecified = dup != null;
                dto.AlternateKey = "true".Equals(ExtractJsonString(obj, "alternateKey"), StringComparison.OrdinalIgnoreCase);
                string[] fields = ExtractJsonStringArray(obj, "fields");
                if (fields != null) dto.Fields.AddRange(fields);
                result.Add(dto);
            }
            if (skipped > 0) BridgeLog("ParseIndexes: skipped " + skipped + " items with missing name");
            BridgeLog("ParseIndexes: parsed " + result.Count + " indexes");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<FieldGroupDto> ParseFieldGroups(string body)
        {
            string arrayJson = ExtractJsonArray(body, "fieldGroups");
            if (arrayJson == null) {
                BridgeLog("ParseFieldGroups: fieldGroups array not found in body");
                return null;
            }
            var result = new System.Collections.Generic.List<FieldGroupDto>();
            int skipped = 0;
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) { skipped++; continue; }
                var dto = new FieldGroupDto { Name = name, Label = ExtractJsonString(obj, "label") };
                string[] fields = ExtractJsonStringArray(obj, "fields");
                if (fields != null) dto.Fields.AddRange(fields);
                result.Add(dto);
            }
            if (skipped > 0) BridgeLog("ParseFieldGroups: skipped " + skipped + " items with missing name");
            BridgeLog("ParseFieldGroups: parsed " + result.Count + " field groups");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<RelationDto> ParseRelations(string body)
        {
            string arrayJson = ExtractJsonArray(body, "relations");
            if (arrayJson == null) {
                BridgeLog("ParseRelations: relations array not found in body");
                return null;
            }
            var result = new System.Collections.Generic.List<RelationDto>();
            int skipped = 0;
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) { skipped++; continue; }
                var dto = new RelationDto
                {
                    Name = name,
                    RelatedTable = ExtractJsonString(obj, "relatedTable")
                };
                string constraintsJson = ExtractJsonArray(obj, "constraints");
                if (constraintsJson != null)
                {
                    foreach (string cObj in SplitJsonObjects(constraintsJson))
                    {
                        dto.Constraints.Add(new RelationConstraintDto
                        {
                            Field = ExtractJsonString(cObj, "field"),
                            RelatedField = ExtractJsonString(cObj, "relatedField")
                        });
                    }
                }
                result.Add(dto);
            }
            if (skipped > 0) BridgeLog("ParseRelations: skipped " + skipped + " items with missing name");
            BridgeLog("ParseRelations: parsed " + result.Count + " relations");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<EntryPointDto> ParseEntryPoints(string body)
        {
            string arrayJson = ExtractJsonArray(body, "entryPoints");
            if (arrayJson == null) return null;
            var result = new System.Collections.Generic.List<EntryPointDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new EntryPointDto
                {
                    Name = name,
                    ObjectType = ExtractJsonString(obj, "objectType"),
                    ObjectName = ExtractJsonString(obj, "objectName"),
                    Grant = ExtractJsonString(obj, "grant")
                });
            }
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<DataEntityPermissionDto> ParseDataEntityPermissions(string body)
        {
            string arrayJson = ExtractJsonArray(body, "dataEntityPermissions");
            if (arrayJson == null) return null;
            var result = new System.Collections.Generic.List<DataEntityPermissionDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new DataEntityPermissionDto
                {
                    Name = name,
                    Grant = ExtractJsonString(obj, "grant"),
                    IntegrationMode = ExtractJsonString(obj, "integrationMode")
                });
            }
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<MenuElementDto> ParseMenuElements(string body) =>
            ParseMenuElementsArray(ExtractJsonArray(body, "menuElements"));

        private System.Collections.Generic.List<MenuElementDto> ParseMenuElementsArray(string arrayJson)
        {
            if (arrayJson == null) return null;
            var result = new System.Collections.Generic.List<MenuElementDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new MenuElementDto
                {
                    Name = name,
                    ElementType = ExtractJsonString(obj, "elementType") ?? ExtractJsonString(obj, "type"),
                    Label = ExtractJsonString(obj, "label"),
                    MenuItemName = ExtractJsonString(obj, "menuItemName"),
                    MenuItemType = ExtractJsonString(obj, "menuItemType"),
                    Parent = ExtractJsonString(obj, "parent"),
                    Position = ExtractJsonString(obj, "position"),
                    PreviousSibling = ExtractJsonString(obj, "previousSibling"),
                    Elements = ParseMenuElementsArray(ExtractJsonArray(obj, "elements")),
                });
            }
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<EntityFieldDto> ParseEntityFields(string body)
        {
            string arrayJson = ExtractJsonArray(body, "entityFields");
            if (arrayJson == null) return null;
            var result = new System.Collections.Generic.List<EntityFieldDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                string mandatory = ExtractJsonString(obj, "mandatory");
                result.Add(new EntityFieldDto
                {
                    Name = name,
                    DataSource = ExtractJsonString(obj, "dataSource"),
                    DataField = ExtractJsonString(obj, "dataField"),
                    Label = ExtractJsonString(obj, "label"),
                    Mandatory = mandatory == null ? (bool?)null : "true".Equals(mandatory, StringComparison.OrdinalIgnoreCase)
                });
            }
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<FormControlDto> ParseFormControls(string json, string key)
        {
            string arrayJson = ExtractJsonArray(json, key);
            if (arrayJson == null) return null;

            var result = new System.Collections.Generic.List<FormControlDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new FormControlDto
                {
                    Name = name,
                    ControlType = ExtractJsonString(obj, "controlType") ?? ExtractJsonString(obj, "type"),
                    Parent = ExtractJsonString(obj, "parent"),
                    Position = ExtractJsonString(obj, "position"),
                    PreviousSibling = ExtractJsonString(obj, "previousSibling"),
                    DataSource = ExtractJsonString(obj, "dataSource"),
                    DataField = ExtractJsonString(obj, "dataField"),
                    DataGroup = ExtractJsonString(obj, "dataGroup"),
                    Label = ExtractJsonString(obj, "label"),
                    Properties = ExtractJsonObject(obj, "properties"),
                    Extension = ExtractJsonString(obj, "extension"),
                    ExtensionProperties = ExtractJsonObject(obj, "extensionProperties"),
                    ExtensionPropertyTypes = ExtractJsonObject(obj, "extensionPropertyTypes"),
                    ExtensionComponents = ExtractJsonStringArray(obj, "extensionComponents")?.ToList(),
                    Controls = ParseFormControls(obj, "controls") ?? new System.Collections.Generic.List<FormControlDto>()
                });
            }
            BridgeLog("ParseFormControls(" + key + "): parsed " + result.Count + " controls");
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<ControlModificationDto> ParseControlModifications(string body)
        {
            string arrayJson = ExtractJsonArray(body, "controlModifications");
            if (arrayJson == null) return null;

            var result = new System.Collections.Generic.List<ControlModificationDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                string name = ExtractJsonString(obj, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new ControlModificationDto { Name = name, Properties = ExtractJsonObject(obj, "properties") });
            }
            return result.Count > 0 ? result : null;
        }

        private static string DictString(Dictionary<string, object> dict, params string[] keys)
        {
            if (dict == null) return null;
            foreach (string key in keys)
            {
                foreach (var kv in dict)
                {
                    if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (kv.Value == null) return null;
                    if (kv.Value is bool b) return b ? "true" : "false";
                    return Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            return null;
        }

        private static Dictionary<string, string> DictProperties(Dictionary<string, object> dict, string key = "properties")
        {
            if (dict == null) return null;
            foreach (var kv in dict)
            {
                if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || !(kv.Value is Dictionary<string, object> inner))
                    continue;
                var props = new Dictionary<string, string>();
                foreach (var p in inner)
                {
                    if (p.Value == null) props[p.Key] = "";
                    else if (p.Value is bool b) props[p.Key] = b ? "true" : "false";
                    else props[p.Key] = Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture);
                }
                return props.Count > 0 ? props : null;
            }
            return null;
        }

        private static object[] ParseTopLevelObjectArray(string body, string key)
        {
            if (body == null || FindTopLevelKey(body, key) < 0) return null;
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            if (!(serializer.DeserializeObject(body) is Dictionary<string, object> root)) return null;
            foreach (var kv in root)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is object[] items)
                    return items;
            return null;
        }

        private List<FormDataSourceUpdateDto> ParseUpdateDataSources(string body)
        {
            object[] items = ParseTopLevelObjectArray(body, "updateDataSources");
            if (items == null || items.Length == 0) return null;
            var result = new List<FormDataSourceUpdateDto>();
            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> obj)) continue;
                result.Add(new FormDataSourceUpdateDto
                {
                    Name = DictString(obj, "name"),
                    Table = DictString(obj, "table", "tableName"),
                    ParentDataSource = DictString(obj, "parentDataSource", "joinSource"),
                    LinkType = DictString(obj, "linkType"),
                    Properties = DictProperties(obj)
                });
            }
            return result.Count > 0 ? result : null;
        }

        private List<FormPartRefDto> ParseFormParts(string body)
        {
            object[] items = ParseTopLevelObjectArray(body, "parts");
            if (items == null || items.Length == 0) return null;
            var result = new List<FormPartRefDto>();
            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> obj)) continue;
                result.Add(new FormPartRefDto
                {
                    Name = DictString(obj, "name"),
                    MenuItemName = DictString(obj, "menuItemName"),
                    MenuItemType = DictString(obj, "menuItemType", "partType"),
                    DataSource = DictString(obj, "dataSource"),
                    DataSourceRelation = DictString(obj, "dataSourceRelation"),
                    Properties = DictProperties(obj)
                });
            }
            return result.Count > 0 ? result : null;
        }

        private List<FormNodeMethodDto> ParseNodeMethods(string body)
        {
            object[] items = ParseTopLevelObjectArray(body, "nodeMethods");
            if (items == null || items.Length == 0) return null;
            var result = new List<FormNodeMethodDto>();
            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> obj)) continue;
                var dto = new FormNodeMethodDto
                {
                    Path = DictString(obj, "path", "target")
                };
                foreach (var kv in obj)
                {
                    if (!string.Equals(kv.Key, "methods", StringComparison.OrdinalIgnoreCase) || !(kv.Value is object[] methodItems))
                        continue;
                    foreach (object m in methodItems)
                    {
                        if (m is string text) dto.Methods.Add(text);
                        else if (m is Dictionary<string, object> mObj
                            && (mObj.TryGetValue("source", out object s) || mObj.TryGetValue("code", out s)
                                || mObj.TryGetValue("Source", out s) || mObj.TryGetValue("Code", out s))
                            && s is string code)
                            dto.Methods.Add(code);
                        else
                            throw new ArgumentException("Each 'nodeMethods[].methods' item must be the method's full X++ source as a string (or an object with 'source').");
                    }
                }
                result.Add(dto);
            }
            return result.Count > 0 ? result : null;
        }

        private List<FormNodeMethodRemovalDto> ParseRemoveNodeMethods(string body)
        {
            object[] items = ParseTopLevelObjectArray(body, "removeNodeMethods");
            if (items == null || items.Length == 0) return null;
            var result = new List<FormNodeMethodRemovalDto>();
            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> obj)) continue;
                var dto = new FormNodeMethodRemovalDto
                {
                    Path = DictString(obj, "path", "target")
                };
                foreach (var kv in obj)
                {
                    if (!string.Equals(kv.Key, "methodNames", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(kv.Key, "methods", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (kv.Value is object[] names)
                        foreach (object n in names)
                            if (n != null) dto.MethodNames.Add(Convert.ToString(n, System.Globalization.CultureInfo.InvariantCulture));
                }
                result.Add(dto);
            }
            return result.Count > 0 ? result : null;
        }

        private System.Collections.Generic.List<QueryDataSourceDto> ParseDataSources(string body)
        {
            string arrayJson = ExtractJsonArray(body, "dataSources");
            if (arrayJson == null) return null;

            var result = new System.Collections.Generic.List<QueryDataSourceDto>();
            foreach (string obj in SplitJsonObjects(arrayJson))
            {
                var ds = ParseDataSourceObject(obj, null);
                if (ds != null) result.Add(ds);
            }

            return result.Count > 0 ? result : null;
        }

        private QueryDataSourceDto ParseDataSourceObject(string objJson, string parentName)
        {
            string table = ExtractJsonString(objJson, "table") ?? ExtractJsonString(objJson, "tableName");
            string name = ExtractJsonString(objJson, "name") ?? table;
            if (string.IsNullOrWhiteSpace(name)) return null;

            var dto = new QueryDataSourceDto
            {
                Name = name,
                Table = table,
                ParentDataSource = ExtractJsonString(objJson, "parentDataSource") ?? parentName,
                JoinMode = ExtractJsonString(objJson, "joinMode"),
                LinkType = ExtractJsonString(objJson, "linkType")
            };

            string dynamicFields = ExtractJsonString(objJson, "dynamicFields");
            if (dynamicFields != null)
                dto.DynamicFields = "true".Equals(dynamicFields, StringComparison.OrdinalIgnoreCase)
                    || "yes".Equals(dynamicFields, StringComparison.OrdinalIgnoreCase);
            dto.Fields = ExtractJsonStringArray(objJson, "fields")?.ToList();

            string relations = ExtractJsonString(objJson, "relations");
            if (relations != null)
                dto.Relations = "true".Equals(relations, StringComparison.OrdinalIgnoreCase);

            string firstOnly = ExtractJsonString(objJson, "firstOnly");
            if (firstOnly != null)
                dto.FirstOnly = "true".Equals(firstOnly, StringComparison.OrdinalIgnoreCase);

            string rangesJson = ExtractJsonArray(objJson, "ranges");
            if (rangesJson != null)
            {
                foreach (string rangeObj in SplitJsonObjects(rangesJson))
                {
                    dto.Ranges.Add(new QueryRangeDto
                    {
                        Name = ExtractJsonString(rangeObj, "name"),
                        Field = ExtractJsonString(rangeObj, "field") ?? ExtractJsonString(rangeObj, "dataField"),
                        Value = ExtractJsonString(rangeObj, "value")
                    });
                }
            }

            string childrenJson = ExtractJsonArray(objJson, "childDataSources");
            if (childrenJson == null)
                childrenJson = ExtractJsonArray(objJson, "dataSources");

            if (childrenJson != null)
            {
                foreach (string childObj in SplitJsonObjects(childrenJson))
                {
                    var child = ParseDataSourceObject(childObj, name);
                    if (child != null) dto.ChildDataSources.Add(child);
                }
            }

            return dto;
        }

        // ── Flat-property extraction for metadata fallback ──

        /// <summary>
        /// Scans a JSON object for all top-level key-value pairs whose values are simple types
        /// (string, number, boolean). Skips arrays, objects, and known typed-array keys.
        /// Returns remaining pairs as a property dictionary.
        /// </summary>
        private static readonly System.Collections.Generic.HashSet<string> _reservedKeys =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "objectType", "objectName", "modelName", "declaration", "methods", "removeMethodNames",
                "enumValues", "fields", "indexes", "fieldGroups", "relations",
                "entryPoints", "dataSources", "updateDataSources", "removeDataSources",
                "controls", "updateControls", "removeControls", "controlModifications", "removeControlModifications",
                "parts", "removeParts", "nodeMethods", "removeNodeMethods",
                "typedMetadata", "properties", "action",
                "privileges", "duties", "dataEntityPermissions", "entityFields", "skipStagingTable", "removeSecurityItems", "menuElements"
            };

        private static System.Collections.Generic.Dictionary<string, string> ExtractFlatProperties(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var dict = new System.Collections.Generic.Dictionary<string, string>();
            int pos = json.IndexOf('{');
            if (pos < 0) return null;
            pos++; // skip opening brace

            while (pos < json.Length)
            {
                SkipWhitespace(json, ref pos);
                if (pos >= json.Length || json[pos] == '}') break;

                // Read key
                string key = ReadJsonString(json, ref pos);
                if (key == null) break;
                SkipWhitespace(json, ref pos);
                if (pos >= json.Length || json[pos] != ':') break;
                pos++; // skip colon
                SkipWhitespace(json, ref pos);
                if (pos >= json.Length) break;

                // Skip arrays and objects
                if (json[pos] == '[' || json[pos] == '{')
                {
                    // Skip the entire array/object
                    int depth = 0;
                    char open = json[pos], close = open == '[' ? ']' : '}';
                    bool inStr = false; bool esc = false;
                    for (int i = pos; i < json.Length; i++)
                    {
                        char c = json[i];
                        if (esc) { esc = false; continue; }
                        if (c == '\\') { esc = true; continue; }
                        if (c == '"') { inStr = !inStr; continue; }
                        if (inStr) continue;
                        if (c == open) depth++;
                        if (c == close) { depth--; if (depth == 0) { pos = i + 1; break; } }
                    }
                }
                else
                {
                    // Read simple value
                    string value = ReadJsonValue(json, ref pos);
                    if (value != null && !_reservedKeys.Contains(key))
                        dict[key] = value;
                }

                SkipWhitespace(json, ref pos);
                if (pos < json.Length && json[pos] == ',') pos++;
            }
            return dict.Count > 0 ? dict : null;
        }

        // ── Minimal JSON helpers (no external deps) ──

        private static string ExtractJsonString(string json, string key)
        {
            if (json == null) return null;
            string pattern = "\"" + key + "\"";
            int idx = FindTopLevelKey(json, key);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + pattern.Length);
            if (colon < 0) return null;
            int start = colon + 1;
            while (start < json.Length && char.IsWhiteSpace(json[start])) start++;
            if (start >= json.Length) return null;

            // Handle bare numbers
            if (char.IsDigit(json[start]) || json[start] == '-')
            {
                int numEnd = start;
                while (numEnd < json.Length && (char.IsDigit(json[numEnd]) || json[numEnd] == '.' || json[numEnd] == '-'))
                    numEnd++;
                return json.Substring(start, numEnd - start);
            }

            // Handle bare booleans
            if (json[start] == 't' || json[start] == 'f')
            {
                int tokenEnd = start;
                while (tokenEnd < json.Length && char.IsLetter(json[tokenEnd])) tokenEnd++;
                return json.Substring(start, tokenEnd - start);
            }

            if (json[start] == 'n') return null; // null literal
            if (json[start] != '"') return null;

            var sb = new StringBuilder();
            for (int i = start + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char next = json[i + 1];
                    switch (next)
                    {
                        case '"': sb.Append('"'); i++; continue;
                        case '\\': sb.Append('\\'); i++; continue;
                        case 'n': sb.Append('\n'); i++; continue;
                        case 'r': sb.Append('\r'); i++; continue;
                        case 't': sb.Append('\t'); i++; continue;
                        case 'u':
                            if (i + 5 < json.Length)
                            {
                                string hex = json.Substring(i + 2, 4);
                                int cp;
                                if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out cp))
                                {
                                    sb.Append((char)cp);
                                    i += 5;
                                    continue;
                                }
                            }
                            sb.Append('u'); i++; continue;
                        default: sb.Append(next); i++; continue;
                    }
                }
                if (c == '"') break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// The "methods" array: plain X++ source strings, or objects whose "source" holds the code (agents often send
        /// {name, source}). Collecting every string token would turn object keys and values into bogus methods.
        /// </summary>
        private static string[] ExtractMethodSources(string json)
        {
            if (json == null || FindTopLevelKey(json, "methods") < 0) return null;
            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                if (!(serializer.DeserializeObject(json) is Dictionary<string, object> root)
                    || !root.TryGetValue("methods", out object value) || !(value is object[] items))
                    return ExtractJsonStringArray(json, "methods");
                var sources = new List<string>();
                foreach (object item in items)
                {
                    if (item is string text) sources.Add(text);
                    else if (item is Dictionary<string, object> obj
                        && (obj.TryGetValue("source", out object s) || obj.TryGetValue("code", out s)) && s is string code)
                        sources.Add(code);
                    else
                        throw new ArgumentException("Each 'methods' item must be the method's full X++ source as a string (or an object with 'source').");
                }
                return sources.ToArray();
            }
            catch (ArgumentException) { throw; }
            catch { return ExtractJsonStringArray(json, "methods"); }
        }

        private static string[] ExtractJsonStringArray(string json, string key)
        {
            if (json == null) return null;
            string pattern = "\"" + key + "\"";
            int idx = FindTopLevelKey(json, key);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + pattern.Length);
            if (colon < 0) return null;
            int bracketStart = json.IndexOf('[', colon);
            if (bracketStart < 0) return null;

            int depth = 0;
            int bracketEnd = -1;
            bool inStr = false;
            bool esc = false;
            for (int i = bracketStart; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '[') depth++;
                if (c == ']') { depth--; if (depth == 0) { bracketEnd = i; break; } }
            }
            if (bracketEnd < 0) return null;

            string content = json.Substring(bracketStart + 1, bracketEnd - bracketStart - 1);
            var result = new System.Collections.Generic.List<string>();
            int pos = 0;
            while (pos < content.Length)
            {
                int qs = content.IndexOf('"', pos);
                if (qs < 0) break;
                var val = new StringBuilder();
                int j = qs + 1;
                while (j < content.Length)
                {
                    char c = content[j];
                    if (c == '\\' && j + 1 < content.Length)
                    {
                        char next = content[j + 1];
                        switch (next)
                        {
                            case '"': val.Append('"'); break;
                            case '\\': val.Append('\\'); break;
                            case '/': val.Append('/'); break;
                            case 'n': val.Append('\n'); break;
                            case 'r': val.Append('\r'); break;
                            case 't': val.Append('\t'); break;
                            case 'u':
                                if (j + 5 < content.Length)
                                {
                                    string hex = content.Substring(j + 2, 4);
                                    int cp;
                                    if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                                        System.Globalization.CultureInfo.InvariantCulture, out cp))
                                    {
                                        val.Append((char)cp);
                                        j += 6;
                                        continue;
                                    }
                                }
                                val.Append('u'); break;
                            default: val.Append(next); break;
                        }
                        j += 2; continue;
                    }
                    if (c == '"') break;
                    val.Append(c); j++;
                }
                result.Add(val.ToString());
                pos = j + 1;
            }
            return result.Count > 0 ? result.ToArray() : null;
        }

        private static string EscapeJson(string s) => XppVsCode.Server.Tools.JsonHelpers.EscapeJsonString(s);

    }
}
