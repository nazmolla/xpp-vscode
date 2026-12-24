using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XppVsCode.Server.Tools
{
    /// <summary>
    /// Routes MCP tool calls to the MetaModel bridge running inside the VSIX.
    /// All metadata operations go through the strongly-typed MetaModel API.
    /// </summary>
    internal sealed class ToolRouter
    {
        private readonly BridgeClient _bridge;
        private readonly DocSearchHandler _docSearch;
        private readonly ModelObjectLister _modelLister;
        private readonly Host.IElementSnapshots _snapshots;
        private readonly Host.IModelCatalog _catalog;
        private readonly XRefQuery _xref;
        internal XRefQuery XRef => _xref;
        private readonly ICodeSearch _codeSearch;
        private readonly CodeExamples _examples;
        private CodeExamples Examples => _examples;
        private readonly SecurityAnalysis _security;
        private readonly MessageTrace _messageTrace;
        private MessageTrace Messages => _messageTrace;

        /// <summary>The bridge actions served from the cross-reference database; they don't use the metadata API and run at once.</summary>
        public void AddXRefActions(MetaModel.BridgeActionRegistry actions)
        {
            actions.Add(new MetaModel.BridgeAction("where_used", MetaModel.WriteKind.Read, WhereUsedJson, usesMetadata: false));
            actions.Add(new MetaModel.BridgeAction("list_tags", MetaModel.WriteKind.Read, TagsJson, usesMetadata: false));
            actions.Add(new MetaModel.BridgeAction("tag_references", MetaModel.WriteKind.Read, TagReferencesJson, usesMetadata: false));
            actions.Add(new MetaModel.BridgeAction("label_usage", MetaModel.WriteKind.Read, LabelUsageJson, usesMetadata: false));
            actions.Add(new MetaModel.BridgeAction("element_dependencies", MetaModel.WriteKind.Read, DependenciesJson, usesMetadata: false));
        }

        /// <summary>Structured where-used for the extension's references list.</summary>
        public string WhereUsedJson(string body)
        {
            int max = int.TryParse(JsonHelpers.ExtractJsonString(body, "maxResults"), out int m) ? Math.Max(1, Math.Min(m, 1000)) : 500;
            return _xref.QueryJson(JsonHelpers.ExtractJsonString(body, "objectType"), JsonHelpers.ExtractJsonString(body, "objectName"),
                JsonHelpers.ExtractJsonString(body, "memberName"), max, JsonHelpers.ExtractJsonString(body, "referenceKind"));
        }

        public string TagsJson(string body) => _xref.TagsJson(JsonHelpers.ExtractJsonString(body, "filter"), 500);

        public string TagReferencesJson(string body) => _xref.TagReferencesJson(JsonHelpers.ExtractJsonString(body, "tag"), 1000);

        public string DependenciesJson(string body) => _xref.DependenciesJson(JsonHelpers.ExtractJsonString(body, "objectType"),
            JsonHelpers.ExtractJsonString(body, "objectName"), int.TryParse(JsonHelpers.ExtractJsonString(body, "maxResults"), out int m) ? Math.Max(1, Math.Min(m, 500)) : 200);

        /// <summary>The label IDs of a label file that the cross-reference database records a use of.</summary>
        public string LabelUsageJson(string body)
        {
            var json = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string file = JsonHelpers.ExtractJsonString(body, "labelFileId");
            if (string.IsNullOrWhiteSpace(file) || !System.Text.RegularExpressions.Regex.IsMatch(file, @"^\w+$"))
                return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "labelFileId is required." });
            using (var conn = _xref.TryOpen(out string problem))
            {
                if (conn == null)
                    return json.Serialize(new Dictionary<string, object> { ["success"] = false, ["message"] = "The cross-reference database is not available: " + problem });
                var used = new List<string>();
                using (var cmd = new System.Data.SqlClient.SqlCommand("SELECT t.Path FROM Names t WHERE t.Path LIKE @p AND EXISTS (SELECT 1 FROM [References] r WHERE r.TargetId = t.Id)", conn) { CommandTimeout = 120 })
                {
                    cmd.Parameters.AddWithValue("@p", "/Labels/@" + file + ":%");
                    using (var r = cmd.ExecuteReader())
                        while (r.Read()) used.Add(r.GetString(0).Substring(("/Labels/@" + file + ":").Length));
                }
                return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["used"] = used });
            }
        }

        // Above this total method source size, reads return signatures only unless methodNames is given.
        private const int MaxInlineMethodSourceChars = 40000;


        public ToolRouter(BridgeClient bridge, ModelObjectLister modelLister, XRefQuery xref, ICodeSearch codeSearch, CodeExamples examples,
            SecurityAnalysis security, MessageTrace messages, Host.IElementSnapshots snapshots, Host.IModelCatalog catalog, IToolListFormat listFormat,
            Host.IChangePolicy changes, IPlatformChangeReport platformChanges)
        {
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _platformChanges = platformChanges ?? throw new ArgumentNullException(nameof(platformChanges));
            _modelLister = modelLister ?? throw new ArgumentNullException(nameof(modelLister));
            _xref = xref ?? throw new ArgumentNullException(nameof(xref));
            _codeSearch = codeSearch ?? throw new ArgumentNullException(nameof(codeSearch));
            _examples = examples ?? throw new ArgumentNullException(nameof(examples));
            _security = security ?? throw new ArgumentNullException(nameof(security));
            _messageTrace = messages ?? throw new ArgumentNullException(nameof(messages));
            _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _docSearch = new DocSearchHandler();
            _changes = changes ?? throw new ArgumentNullException(nameof(changes));
            RegisterTools();
            _tools.AttachDefinitions(McpToolRegistry.LoadDefinitions(), listFormat ?? throw new ArgumentNullException(nameof(listFormat)),
                tool => tool.Is(ToolTraits.Changes) && _changes.ChangeDenial(tool.Name) != null);
        }

        private readonly McpToolRegistry _tools = new McpToolRegistry();
        private readonly Host.IChangePolicy _changes;
        private readonly IPlatformChangeReport _platformChanges;

        /// <summary>The agent tools: handlers, traits and definitions.</summary>
        internal McpToolRegistry Tools => _tools;

        /// <summary>Verifies at startup that Tools.json xpp_create_object.inputSchema.properties.objectType.enum lists all 78 canonical authorable types.</summary>
        internal void VerifyCreateObjectEnumCoverage(ElementTypes.IElementTypeRegistry registry)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            var createTool = _tools.Find("xpp_create_object");
            if (createTool?.Definition == null
                || !createTool.Definition.TryGetValue("inputSchema", out object schemaObj)
                || !(schemaObj is Dictionary<string, object> schemaDict)
                || !schemaDict.TryGetValue("properties", out object propsObj)
                || !(propsObj is Dictionary<string, object> propsDict)
                || !propsDict.TryGetValue("objectType", out object objTypeObj)
                || !(objTypeObj is Dictionary<string, object> objTypeDict)
                || !objTypeDict.TryGetValue("enum", out object enumObj)
                || !(enumObj is System.Collections.IEnumerable enumSeq))
            {
                throw new InvalidOperationException("Tools.json xpp_create_object is missing inputSchema.properties.objectType.enum.");
            }

            var declaredEnum = new HashSet<string>(
                enumSeq.Cast<object>().Where(x => x != null).Select(x => x.ToString()),
                StringComparer.Ordinal);

            var missing = registry.AuthorableProviderMappings
                .Select(m => m.CanonicalObjectType)
                .Where(t => !declaredEnum.Contains(t))
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();

            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    "Tools.json xpp_create_object.objectType.enum is missing " + missing.Count + " canonical authorable type(s): "
                    + string.Join(", ", missing) + ".");
            }
        }

        /// <summary>Read-only tools run in parallel with other requests.</summary>
        public bool IsParallelRead(string toolName) => _tools.Find(toolName)?.Is(ToolTraits.ParallelRead) == true;

        private void RegisterTools()
        {
            const ToolTraits Read = ToolTraits.ParallelRead, Write = ToolTraits.WritesElement | ToolTraits.Changes, Change = ToolTraits.Changes, None = ToolTraits.None;
            var t = _tools;
            // Elements
            t.Add("xpp_create_object", Write, (id, json) => DelegateToBridge(id, json, "create_object"));
            t.Add("xpp_read_object", Read, HandleReadObject);
            t.Add("xpp_update_object", Write, (id, json) => DelegateToBridge(id, json, "update_object"));
            t.Add("xpp_update_current_object", Write | ToolTraits.Unlisted, (id, json) => DelegateToBridge(id, json, "update_object"));
            t.Add("xpp_delete_object", Write, HandleDeleteObject);
            t.Add("xpp_validate_object", Read, HandleValidateObject);
            t.Add("xpp_get_object_type_schema", Read, HandleGetObjectTypeSchema);
            t.Add(CompactToolList.DiscoveryTool, Read, HandleGetToolSchema);
            t.Add("xpp_get_form_layout", Read, HandleGetFormLayout);
            // Discovery
            t.Add("xpp_find_object", Read, HandleFindObject);
            t.Add("xpp_list_objects", Read, HandleListObjects);
            t.Add("xpp_list_model_objects", Read, _modelLister.Handle);
            t.Add("xpp_find_references", Read, HandleFindReferences);
            t.Add("xpp_find_examples", Read, HandleFindExamples);
            t.Add("xpp_search_code", Read, HandleSearchCode);
            t.Add("xpp_find_message_source", Read, HandleFindMessageSource);
            t.Add("xpp_get_model_info", Read, HandleGetModelInfo);
            t.Add("xpp_list_models", Read, (id, json) => DelegateToBridge(id, json, "list_models"));
            t.Add("xpp_create_model", Change, HandleCreateModel);
            t.Add("xpp_get_environment", Read, (id, json) => DelegateToBridge(id, json, "get_environment"));
            t.Add("xpp_search_docs", Read, _docSearch.Handle);
            t.Add("xpp_get_guide", Read, (id, json) => JsonHelpers.BuildToolResult(id,
                AgentGuide.Get("XppVsCode.Server.Guide.txt", JsonHelpers.ExtractArgString(JsonHelpers.ExtractToolArgumentsObject(json), "topic"))));
            // Labels
            t.Add("xpp_read_label", Read, HandleReadLabel);
            t.Add("xpp_create_label", Change, HandleCreateLabel);
            // Project
            t.Add("xpp_add_to_project", Change, HandleAddToProject);
            t.Add("xpp_list_project_items", Read, (id, json) => DelegateToBridge(id, json, "list_project_items"));
            t.Add("xpp_remove_from_project", Change, (id, json) => DelegateToBridge(id, json, "remove_from_project"));
            t.Add("xpp_select_project", None, (id, json) => DelegateToBridge(id, json, "select_project"));
            // Build, best practice, packages, changes
            t.Add("xpp_build", Change, (id, json) => DelegateToBridge(id, json, "build"));
            t.Add("xpp_check_best_practice", None, (id, json) => DelegateToBridge(id, json, "best_practice"));
            t.Add("xpp_package", Change, (id, json) => DelegateToBridge(id, json, "create_package"));
            t.Add("xpp_diff_changes", None, (id, json) => JsonHelpers.BuildToolResult(id,
                ChangedElementsReport.Report(JsonHelpers.ExtractArgString(JsonHelpers.ExtractToolArgumentsObject(json), "baseBranch"), _catalog)));
            // Analysis
            t.Add("xpp_analyze_security", Read, HandleAnalyzeSecurity);
            t.Add("xpp_analyze_performance", Read, HandleAnalyzePerformance);
            // Reads a model's elements; with fix: true it changes them (fix_conformance is a write action: custom models, scope, checkpoint).
            t.Add("xpp_check_conformance", None, HandleCheckConformance);
            t.Add("xpp_find_deprecations", Read, HandleFindDeprecations);
            t.Add("xpp_analyze_trace", Read, HandleAnalyzeTrace);
            // Reports: precision designs, preview, and measuring scanned forms
            var reports = new ReportTools(_bridge);
            t.Add("xpp_get_report_design", Read, reports.HandleGetDesign);
            // The bridge's set_report_design is an Edit action: custom models only, agent scope and checkpoint.
            t.Add("xpp_set_report_design", Change, reports.HandleSetDesign);
            t.Add("xpp_render_report", Read, reports.HandleRender);
            t.Add("xpp_measure_image", Read, reports.HandleMeasure);
            t.Add("xpp_compare_layout", Read, reports.HandleCompare);
            // Form patterns as templates; the bridge's apply_form_pattern is an Edit action (custom models, scope, checkpoint).
            t.Add("xpp_apply_form_pattern", Write, HandleApplyFormPattern);
            // Visual Studio's Import Task Recording; the bridge's import_task_recording is a Create action (custom models, scope, checkpoint).
            t.Add("xpp_import_task_recording", Change, HandleImportTaskRecording);
            // BI / Fabric data lineage, reporting data dictionaries, Fabric Link planner and BYOD/Entity Store assessor (read-only metadata + XRef).
            t.Add("xpp_describe_data_model", Read, HandleDescribeDataModel);
            t.Add("xpp_generate_data_dictionary", Read, HandleGenerateDataDictionary);
            t.Add("xpp_plan_fabric_link", Read, HandlePlanFabricLink);
            t.Add("xpp_assess_bi_migration", Read, HandleAssessBiMigration);
            t.Add("xpp_generate_semantic_model", Read, HandleGenerateSemanticModel);
            t.Add("xpp_draft_bi_security", Read, HandleDraftBiSecurity);
        }

        // Same defaults as the Create Model wizard (d365Tools.ts createModel): nothing compiles without the platform packages.
        private static readonly IReadOnlyList<string> DefaultModelReferences =
            Array.AsReadOnly(new[] { "ApplicationPlatform", "ApplicationFoundation", "ApplicationSuite" });

        /// <summary>Creates a custom model in its own new package, as Visual Studio's Create Model wizard does.</summary>
        private string HandleCreateModel(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            string Arg(string key) => args.TryGetValue(key, out object v) ? v as string : null;
            string[] Strings(string key) => args.TryGetValue(key, out object v) && v is object[] a
                ? a.OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray() : null;

            string name = Arg("modelName");
            if (string.IsNullOrWhiteSpace(name))
                return JsonHelpers.BuildToolResult(idToken, "Parameter 'modelName' is required.", isError: true);
            var references = Strings("references");
            if (references == null || references.Length == 0) references = DefaultModelReferences.ToArray();
            var body = new Dictionary<string, object>
            {
                ["name"] = name.Trim(),
                ["displayName"] = Arg("displayName"),
                ["publisher"] = Arg("publisher"),
                ["description"] = Arg("description"),
                ["layer"] = string.IsNullOrWhiteSpace(Arg("layer")) ? "USR" : Arg("layer"),
                ["references"] = references,
            };
            var friends = Strings("internalsVisibleTo");
            if (friends != null) body["internalsVisibleTo"] = friends;

            var result = serializer.DeserializeObject(_bridge.Call("create_model", serializer.Serialize(body))) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            bool success = result.TryGetValue("success", out object s) && s is bool ok && ok;
            string message = result.TryGetValue("message", out object m) ? m as string : "No result.";
            if (!success) return JsonHelpers.BuildToolResult(idToken, message, isError: true);
            return JsonHelpers.BuildToolResult(idToken, message
                + " References: " + string.Join(", ", references) + "."
                + "\nCreate objects in it with xpp_create_object modelName='" + body["name"] + "'. A project for the model is created in the editor"
                + " (F&O Studio: Create D365FO Project); until one is selected, new objects are not added to a project.");
        }

        /// <summary>Lists the form patterns, or applies one to a form: the required controls, property values and field bindings.</summary>
        private string HandleApplyFormPattern(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            string Arg(string key) => args.TryGetValue(key, out object v) ? v as string : null;
            var sb = new StringBuilder();

            if (string.IsNullOrWhiteSpace(Arg("objectName")))
            {
                var list = serializer.DeserializeObject(_bridge.Call("list_form_patterns", "{}")) as Dictionary<string, object>;
                sb.AppendLine("Form patterns (name version: friendly name; required structure). Apply one with objectName=<form> and pattern=<name>.");
                foreach (var p in (list?["patterns"] as object[]) ?? new object[0])
                    if (p is Dictionary<string, object> d)
                        sb.AppendLine(d["name"] + " " + d["version"] + ": " + d["friendlyName"] + "; " + d["structure"]);
                return JsonHelpers.BuildToolResult(idToken, sb.ToString());
            }

            var body = new Dictionary<string, object>
            {
                ["objectType"] = "AxForm",
                ["objectName"] = Arg("objectName"),
                ["pattern"] = Arg("pattern"),
                ["patternVersion"] = Arg("patternVersion"),
                ["dataSource"] = Arg("dataSource"),
                ["checkOnly"] = args.TryGetValue("preview", out object pv) && pv is bool preview && preview,
            };
            if (args.TryGetValue("bindings", out object bindings)) body["bindings"] = bindings;
            if (!string.IsNullOrEmpty(Arg("ownershipChoice"))) body["ownershipChoice"] = Arg("ownershipChoice");
            if (!string.IsNullOrEmpty(Arg("ownershipReason"))) body["ownershipReason"] = Arg("ownershipReason");
            if (args.TryGetValue("confirmSameModelExtension", out object csme) && csme is bool csmeFlag && csmeFlag)
                body["confirmSameModelExtension"] = true;
            var result = serializer.DeserializeObject(_bridge.Call("apply_form_pattern", serializer.Serialize(body))) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            bool success = result.TryGetValue("success", out object s) && s is bool ok && ok;
            sb.AppendLine(result.TryGetValue("message", out object m) ? m as string : "No result.");
            if (!success) return JsonHelpers.BuildToolResult(idToken, sb.ToString(), isError: true);

            void Lines(string key, string title, int max)
            {
                var items = (result.TryGetValue(key, out object v) ? v as object[] : null) ?? new object[0];
                if (items.Length == 0) return;
                sb.AppendLine().AppendLine(title);
                foreach (var item in items.Take(max)) sb.AppendLine("  " + item);
                if (items.Length > max) sb.AppendLine("  ... " + (items.Length - max) + " more.");
            }
            Lines("changes", "Changes:", 80);
            var slots = (result.TryGetValue("slots", out object sl) ? sl as object[] : null) ?? new object[0];
            if (slots.Length > 0)
            {
                sb.AppendLine().AppendLine("Field slots (bind with bindings=[{control, fields | fieldGroups}]):");
                foreach (var slot in slots.OfType<Dictionary<string, object>>())
                    sb.AppendLine("  " + slot["control"] + " [" + slot["type"] + "] " + slot["part"] + ": takes "
                        + string.Join(" or ", ((object[])slot["accepts"]).Cast<string>())
                        + (((object[])slot["bound"]).Length > 0 ? "; has " + string.Join(", ", ((object[])slot["bound"]).Cast<string>().Take(10)) : ""));
            }
            Lines("remaining", "The build's pattern check still reports:", 30);
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        /// <summary>Generates a SysTest class from a Task Recorder recording (.xml or .axtr), as Visual Studio's Import Task Recording does.</summary>
        private string HandleImportTaskRecording(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            string Arg(string key) => args.TryGetValue(key, out object v) ? (v as string)?.Trim() : null;
            Dictionary<string, object> Call(string action, Dictionary<string, object> body) =>
                serializer.DeserializeObject(_bridge.Call(action, serializer.Serialize(body))) as Dictionary<string, object> ?? new Dictionary<string, object>();
            string Text(Dictionary<string, object> d, string key) => d.TryGetValue(key, out object v) ? v as string : null;
            bool Ok(Dictionary<string, object> d) => d.TryGetValue("success", out object s) && s is bool b && b;
            List<string> Strings(Dictionary<string, object> d, string key) =>
                ((d.TryGetValue(key, out object v) ? v as object[] : null) ?? new object[0]).OfType<string>().ToList();

            string onConflict = string.IsNullOrEmpty(Arg("onConflict")) ? "cancel" : Arg("onConflict").ToLowerInvariant();
            if (onConflict != "cancel" && onConflict != "merge" && onConflict != "rename")
                return JsonHelpers.BuildToolResult(idToken, "onConflict must be cancel, merge or rename.", isError: true);
            var request = new Dictionary<string, object>
            {
                ["recordingPath"] = Arg("recordingPath"),
                ["modelName"] = Arg("model") ?? Arg("modelName"),
                ["company"] = string.IsNullOrEmpty(Arg("company")) ? "USMF" : Arg("company"),
                ["className"] = Arg("className"),
            };
            // The class name comes from the recording: learn it first, so the write is checked (scope, checkpoint) on that class.
            var inspected = Call("inspect_task_recording", request);
            if (!Ok(inspected))
                return JsonHelpers.BuildToolResult(idToken, Text(inspected, "message") ?? "No result.", isError: true);
            string name = Text(inspected, "className");
            bool exists = inspected.TryGetValue("exists", out object e) && e is bool x && x;
            if ((exists || !string.IsNullOrEmpty(Text(inspected, "nameTakenBy"))) && onConflict == "rename" && !string.IsNullOrEmpty(Text(inspected, "suggestedName")))
                name = Text(inspected, "suggestedName");
            request["modelName"] = Text(inspected, "modelName");
            request["className"] = name;
            request["onConflict"] = onConflict;
            request["objectType"] = "AxClass";
            request["objectName"] = name;

            var result = Call("import_task_recording", request);
            var sb = new StringBuilder();
            sb.AppendLine(Text(result, "message") ?? "No result.");
            if (!Ok(result))
                return JsonHelpers.BuildToolResult(idToken, sb.ToString(), isError: true);
            foreach (var cls in ((result.TryGetValue("classes", out object c) ? c as object[] : null) ?? new object[0]).OfType<Dictionary<string, object>>().Take(10))
            {
                var methods = Strings(cls, "methods");
                sb.AppendLine("AxClass " + Text(cls, "name") + " (" + Text(cls, "action") + "): " + methods.Count + " method(s): " + string.Join(", ", methods.Take(30))
                    + (methods.Count > 30 ? ", ..." : ""));
            }
            if (!string.IsNullOrWhiteSpace(Text(result, "project"))) sb.AppendLine(Text(result, "project"));
            var required = Strings(result, "requiredPackages");
            var missing = Strings(result, "missingReferences");
            if (required.Count > 0) sb.AppendLine("Packages the class uses: " + string.Join(", ", required) + ".");
            sb.AppendLine(missing.Count > 0
                ? "MISSING model references: " + string.Join(", ", missing) + ". The class doesn't compile until model " + Text(result, "modelName")
                    + " references them: ask the user to add them (F&O Studio: Update Model Parameters), then build."
                : "The model references every package the class uses.");
            sb.AppendLine("Read the class with xpp_read_object; build with xpp_build. The test runs against the deployed code (deploy, then xpp_run_tests).");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        /// <summary>Describes a table, view or data entity for BI/Fabric lineage: effective fields, localized labels, enums, relations, Fabric Link eligibility and top X++ writers.</summary>
        private string HandleDescribeDataModel(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            string Arg(string key) => args.TryGetValue(key, out object v) ? v as string : null;
            bool includeWriters = !(args.TryGetValue("includeWriters", out object iw) && iw is bool b && !b);
            int maxRelations = args.TryGetValue("maxRelations", out object mr) && mr != null && int.TryParse(mr.ToString(), out int rLim) ? rLim : 40;
            string objectType = string.IsNullOrWhiteSpace(Arg("objectType")) ? "AxTable" : Arg("objectType").Trim();
            string objectName = Arg("objectName");
            string language = string.IsNullOrWhiteSpace(Arg("language")) ? "en-US" : Arg("language").Trim();

            var body = new Dictionary<string, object>
            {
                ["objectType"] = objectType,
                ["objectName"] = objectName,
                ["language"] = language,
                ["maxRelations"] = maxRelations,
            };
            var res = serializer.DeserializeObject(_bridge.Call("describe_data_model", serializer.Serialize(body))) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to describe data model.", isError: true);

            string S(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out object v) && v != null ? v.ToString() : "";
            bool B(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out object v) && v is bool bv && bv;

            var sb = new StringBuilder();
            string label = S(res, "label");
            sb.AppendLine(S(res, "objectType") + " " + S(res, "name") + (string.IsNullOrEmpty(label) ? "" : " — \"" + label + "\"") + " (" + S(res, "language") + ")");
            sb.AppendLine("Model: " + S(res, "model") + (B(res, "isCustom") ? " [custom]" : " [standard]")
                + (string.IsNullOrEmpty(S(res, "tableGroup")) ? "" : " | TableGroup: " + S(res, "tableGroup"))
                + (string.IsNullOrEmpty(S(res, "tableType")) ? "" : " | TableType: " + S(res, "tableType")));
            sb.AppendLine("SaveDataPerCompany: " + (B(res, "saveDataPerCompany") ? "Yes" : "No")
                + (string.IsNullOrEmpty(S(res, "validTimeState")) || S(res, "validTimeState") == "None" ? "" : " | ValidTimeState: " + S(res, "validTimeState"))
                + (res.ContainsKey("allowRowVersionChangeTracking") ? " | AllowRowVersionChangeTracking: " + (B(res, "allowRowVersionChangeTracking") ? "Yes" : "No") : "")
                + (res.ContainsKey("fabricLinkEligible") ? " | FabricLinkEligible: " + (B(res, "fabricLinkEligible") ? "Yes" : "No") : ""));

            if (res.TryGetValue("primaryKey", out object pko) && pko is object[] pk && pk.Length > 0)
                sb.AppendLine("PrimaryKey: " + string.Join(", ", pk.Select(x => x?.ToString())));
            if (res.TryGetValue("inheritanceChain", out object ico) && ico is object[] ic && ic.Length > 0)
                sb.AppendLine("Extends (inheritance chain): " + string.Join(" -> ", ic.Select(x => x?.ToString())));
            if (res.TryGetValue("extensions", out object exo) && exo is object[] exts && exts.Length > 0)
                sb.AppendLine("Extensions: " + string.Join(", ", exts.Select(x => x?.ToString())));
            if (res.TryGetValue("fabricLinkNotes", out object fno) && fno is object[] fnotes && fnotes.Length > 0)
                foreach (var n in fnotes) sb.AppendLine("Fabric/Synapse note: " + n);

            if (res.TryGetValue("dataSources", out object dso) && dso is object[] dss && dss.Length > 0)
            {
                sb.AppendLine().AppendLine("Data sources (" + dss.Length + "):");
                foreach (var ds in dss.OfType<Dictionary<string, object>>())
                    sb.AppendLine("  " + S(ds, "name") + " -> " + S(ds, "table") + (string.IsNullOrEmpty(S(ds, "parent")) ? "" : " (" + S(ds, "joinMode") + " to " + S(ds, "parent") + ")"));
            }

            if (res.TryGetValue("fields", out object fo) && fo is object[] fields)
            {
                const int maxFields = 120;
                sb.AppendLine().AppendLine("Effective fields (" + fields.Length + (fields.Length > maxFields ? ", showing first " + maxFields : "") + "):");
                foreach (var f in fields.OfType<Dictionary<string, object>>().Take(maxFields))
                {
                    string meta = S(f, "type")
                        + (string.IsNullOrEmpty(S(f, "extendedDataType")) ? "" : "/" + S(f, "extendedDataType"))
                        + (string.IsNullOrEmpty(S(f, "enumType")) ? "" : " [Enum:" + S(f, "enumType") + "]")
                        + (B(f, "isKey") ? " [PK]" : "")
                        + (B(f, "mandatory") ? " [Mandatory]" : "")
                        + (string.IsNullOrEmpty(S(f, "addedBy")) ? "" : " [Ext:" + S(f, "addedBy") + "]")
                        + (string.IsNullOrEmpty(S(f, "computedFieldMethod")) ? "" : " [Computed:" + S(f, "computedFieldMethod") + "]")
                        + (B(f, "isVirtual") ? " [Virtual]" : "");
                    string fl = S(f, "label");
                    sb.AppendLine("  " + S(f, "name") + " (" + meta + ")" + (string.IsNullOrEmpty(fl) ? "" : " — \"" + fl + "\""));
                }
            }

            if (res.TryGetValue("enums", out object eo) && eo is Dictionary<string, object> enums && enums.Count > 0)
            {
                sb.AppendLine().AppendLine("Enums (" + enums.Count + "; in Fabric Link join GlobalOptionsetMetadata):");
                foreach (var kv in enums.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(30))
                {
                    if (!(kv.Value is Dictionary<string, object> ed)) continue;
                    string extNote = B(ed, "isExtensible") ? " [extensible]" : "";
                    var vals = (ed.TryGetValue("values", out object vo) ? vo as object[] : null) ?? new object[0];
                    string summary = string.Join(", ", vals.OfType<Dictionary<string, object>>().Take(15).Select(v =>
                        (v.TryGetValue("value", out object iv) && iv != null ? iv.ToString() : "ext") + "=" + S(v, "name")
                        + (string.IsNullOrEmpty(S(v, "label")) ? "" : "(\"" + S(v, "label") + "\")")));
                    if (vals.Length > 15) summary += ", ... +" + (vals.Length - 15);
                    sb.AppendLine("  " + kv.Key + extNote + ": " + summary);
                }
            }

            if (res.TryGetValue("relations", out object ro) && ro is object[] rels && rels.Length > 0)
            {
                sb.AppendLine().AppendLine("Outgoing relations (" + rels.Length + " of " + S(res, "totalRelations") + "):");
                foreach (var r in rels.OfType<Dictionary<string, object>>())
                {
                    var cs = (r.TryGetValue("constraints", out object co) ? co as object[] : null) ?? new object[0];
                    string on = string.Join(" AND ", cs.OfType<Dictionary<string, object>>().Select(c =>
                        !string.IsNullOrEmpty(S(c, "relatedField")) ? S(c, "field") + "=" + S(c, "relatedField") : S(c, "field") + "=" + S(c, "value")));
                    sb.AppendLine("  " + S(r, "name") + " -> " + S(r, "relatedTable") + " (" + S(r, "cardinality") + ") ON " + on);
                }
            }

            if (res.TryGetValue("incomingRelations", out object iro) && iro is object[] inc && inc.Length > 0)
                sb.AppendLine().AppendLine("Incoming relations (" + inc.Length + " of " + S(res, "totalIncomingRelations") + "): " + string.Join(", ", inc.Select(x => x?.ToString())));

            if (includeWriters && string.Equals(objectType, "AxTable", StringComparison.OrdinalIgnoreCase))
            {
                var writers = new List<string>();
                foreach (string method in new[] { "insert", "update", "write" })
                {
                    try
                    {
                        var xr = serializer.DeserializeObject(_xref.QueryJson("AxTable", objectName, method, 10, "MethodCall")) as Dictionary<string, object>;
                        if (xr != null && xr.TryGetValue("references", out object refsObj) && refsObj is object[] refs)
                        {
                            foreach (var rf in refs.OfType<Dictionary<string, object>>())
                            {
                                string caller = S(rf, "sourceObject") + (string.IsNullOrEmpty(S(rf, "sourceMember")) ? "" : "." + S(rf, "sourceMember"));
                                if (!string.IsNullOrEmpty(caller) && !writers.Contains(caller)) writers.Add(caller + " [" + method + "]");
                            }
                        }
                    }
                    catch { }
                }
                if (writers.Count > 0)
                {
                    sb.AppendLine().AppendLine("Top X++ writers (from cross-reference DB; read with xpp_read_object):");
                    foreach (string w in writers.Take(20)) sb.AppendLine("  " + w);
                }
            }

            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        /// <summary>Generates a client-ready Markdown or CSV reporting data dictionary for tables, entities, or a model.</summary>
        private string HandleGenerateDataDictionary(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string rawArgs = JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}";
            var res = serializer.DeserializeObject(_bridge.Call("generate_data_dictionary", rawArgs)) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to generate data dictionary.", isError: true);
            return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("content", out object c) ? c as string : "");
        }

        /// <summary>Plans Link to Microsoft Fabric or Azure Synapse Link for Dataverse: resolves physical tables, inheritance base tables, custom fields, row-version eligibility and starter SQL views.</summary>
        private string HandlePlanFabricLink(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string rawArgs = JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}";
            var res = serializer.DeserializeObject(_bridge.Call("plan_fabric_link", rawArgs)) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to plan Fabric Link.", isError: true);
            return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("markdown", out object md) ? md as string : "");
        }

        /// <summary>Assesses BYOD (Data Entities) and Entity Store / Power BI Embedded (Aggregate Measurements) for migration to Microsoft Fabric.</summary>
        private string HandleAssessBiMigration(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string rawArgs = JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}";
            var res = serializer.DeserializeObject(_bridge.Call("assess_bi_migration", rawArgs)) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to assess BI migration.", isError: true);
            return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("content", out object c) ? c as string : "");
        }

        /// <summary>Generates a star-schema semantic model in TMDL (model.tmdl, relationships.tmdl, expressions.tmdl, tables/*.tmdl) ready for Microsoft's Power BI Authoring MCP server.</summary>
        private string HandleGenerateSemanticModel(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string rawArgs = JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}";
            var res = serializer.DeserializeObject(_bridge.Call("generate_semantic_model", rawArgs)) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to generate semantic model.", isError: true);

            var sb = new StringBuilder();
            sb.AppendLine(res.TryGetValue("summary", out object sum) ? sum as string : "");
            if (res.TryGetValue("files", out object fo) && fo is Dictionary<string, object> files)
            {
                const int maxInlineChars = 35000;
                int written = 0;
                foreach (var kv in files.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    string body = kv.Value as string ?? "";
                    if (written + body.Length > maxInlineChars)
                    {
                        sb.AppendLine().AppendLine("... remaining TMDL files omitted from inline output (use the VS Code command 'F&O Studio: Generate Semantic Model (TMDL)…' to write all files to disk).");
                        break;
                    }
                    sb.AppendLine().AppendLine("### `" + kv.Key + "`").AppendLine("```tmdl").AppendLine(body.TrimEnd()).AppendLine("```");
                    written += body.Length;
                }
            }
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        /// <summary>Drafts Power BI TMDL roles and Fabric Warehouse SQL Row-Level Security (RLS) from F&O roles, XDS security policies and synced kernel security tables.</summary>
        private string HandleDraftBiSecurity(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string rawArgs = JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}";
            var res = serializer.DeserializeObject(_bridge.Call("draft_bi_security", rawArgs)) as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            if (!(res.TryGetValue("success", out object s) && s is bool ok && ok))
                return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("message", out object m) ? m as string : "Failed to draft BI security.", isError: true);
            return JsonHelpers.BuildToolResult(idToken, res.TryGetValue("markdown", out object md) ? md as string : "");
        }

        /// <summary>tools/list: the registered tools with their definitions (Resources/Tools.json).</summary>
        public string BuildToolsListResponse(string idToken) => JsonHelpers.BuildResult(idToken, _tools.ListJson());

        public string HandleToolCall(string idToken, string json)
        {
            string toolName = JsonHelpers.ExtractNestedString(json, "params", "name");
            if (!Host.ActivityLog.Enabled)
                return DispatchTool(idToken, json, toolName);
            string args = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractJsonString(args ?? "{}", "objectType");
            string objectName = JsonHelpers.ExtractJsonString(args ?? "{}", "objectName");
            bool write = _tools.Find(toolName)?.Is(ToolTraits.WritesElement) == true;
            string snapshot = write ? _snapshots.Save(objectType, objectName) : null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string response = DispatchTool(idToken, json, toolName);
            bool failed = response == null || response.Contains("\"isError\":true") || response.Contains("\"error\":{");
            string after = write && !failed ? _snapshots.Save(objectType, objectName) : null;
            Host.ActivityLog.Write(toolName, args, watch.ElapsedMilliseconds, !failed, objectType, objectName, snapshot, after, write);
            return response;
        }

        private string DispatchTool(string idToken, string json, string toolName)
        {
            McpLogger.Log("tools/call name=" + (toolName ?? "<null>"));
            McpTool tool = _tools.Find(toolName);
            if (tool == null)
                return JsonHelpers.BuildError(idToken, -32602, "Unknown tool: " + toolName);
            string refused = tool.Is(ToolTraits.Changes) ? _changes.ChangeDenial(toolName) : null;
            return refused != null ? JsonHelpers.BuildToolResult(idToken, refused, isError: true) : tool.Handler(idToken, json);
        }

        private static string HandleAnalyzeTrace(string idToken, string json)
        {
            string args = JsonHelpers.ExtractToolArgumentsObject(json);
            string min = JsonHelpers.ExtractJsonValueToken(args, "minRequestMs");
            double minRequestMs = double.TryParse(min, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 50;
            try
            {
                var filter = Host.TraceFilter.Create(key => JsonHelpers.ExtractArgString(args, key));
                return JsonHelpers.BuildToolResult(idToken, Host.TraceService.AnalyzeText(JsonHelpers.ExtractArgString(args, "path"), minRequestMs, filter));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.IO.IOException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is UnauthorizedAccessException || ex is FormatException)
            {
                return JsonHelpers.BuildToolResult(idToken, ex.Message, isError: true);
            }
        }

        private string HandleFindDeprecations(string idToken, string json)
        {
            string model = JsonHelpers.ExtractArgString(JsonHelpers.ExtractToolArgumentsObject(json), "modelName");
            string previous = JsonHelpers.ExtractArgString(JsonHelpers.ExtractToolArgumentsObject(json), "previousPackagesFolder");
            if (string.IsNullOrWhiteSpace(model))
                return JsonHelpers.BuildToolResult(idToken, "Pass modelName.", isError: true);
            // The cross-reference database groups code by package; a model's package usually has its name.
            string body = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new Dictionary<string, string> { ["modelName"] = model });
            string info = _bridge.IsAvailable() ? _bridge.Call("get_model_info", body) : null;
            string package = (info == null ? null : JsonHelpers.ExtractJsonString(info, "package") ?? JsonHelpers.ExtractJsonString(info, "Package")) ?? model;
            string report = new DeprecationReport(_xref, Examples).Report(package)
                + "\n\n" + _platformChanges.Report(model, package);
            if (_bridge.IsAvailable())
                report += "\n\n" + CompatibilityText(_bridge.Call("extension_compatibility", body))
                    + "\n\n" + CollisionsText(_bridge.Call("extension_collisions", body));
            if (_bridge.IsAvailable() && !string.IsNullOrWhiteSpace(previous))
                report += "\n\n" + DriftText(_bridge.Call("wrapper_drift", new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
                    new Dictionary<string, string> { ["modelName"] = model, ["previousFolder"] = Environment.ExpandEnvironmentVariables(previous) })));
            return JsonHelpers.BuildToolResult(idToken, report);
        }

        /// <summary>Clashes with other models' extensions of the same elements.</summary>
        internal static string CollisionsText(string resultJson)
        {
            var result = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(resultJson);
            if (!(result.TryGetValue("success", out object ok) && ok is bool success && success))
                return "Collisions with other models: " + (result.TryGetValue("message", out object m) ? m : "not checked") + ".";
            var findings = ((System.Collections.ArrayList)result["findings"]).Cast<Dictionary<string, object>>().ToList();
            var sb = new StringBuilder();
            sb.Append("Collisions with other models: ").Append(result["extensions"]).Append(" extension(s) compared with the other installed models' extensions of the same elements; ")
              .Append(findings.Count == 0 ? "no clashes." : findings.Count + " finding(s):");
            foreach (var f in findings.Take(200))
                sb.Append("\n- ").Append(f["severity"]).Append(" ").Append(f["rule"]).Append(": ").Append(f["objectName"])
                  .Append(f["member"] is string member && member.Length > 0 ? "." + member : "").Append(": ").Append(f["message"]);
            return sb.ToString();
        }

        /// <summary>Wrapped standard methods whose code changed since the earlier version (names and size of the change; no code).</summary>
        internal static string DriftText(string resultJson)
        {
            var result = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(resultJson);
            if (!(result.TryGetValue("success", out object ok) && ok is bool success && success))
                return "Standard code drift: " + (result.TryGetValue("message", out object m) ? m : "not checked") + ".";
            var changed = ((System.Collections.ArrayList)result["changed"]).Cast<Dictionary<string, object>>().ToList();
            var sb = new StringBuilder();
            sb.Append("Standard code drift: ").Append(result["wrappers"]).Append(" wrapper(s); ").Append(changed.Count).Append(" target method(s) changed since the earlier version, ")
              .Append(result["unchanged"]).Append(" unchanged").Append(Convert.ToInt32(result["notFound"]) > 0 ? ", " + result["notFound"] + " not found in one of the versions" : "").Append('.');
            foreach (var c in changed.Take(100))
                sb.Append("\n- ").Append(c["className"]).Append('.').Append(c["method"]).Append(" wraps ").Append(c["target"]).Append('.').Append(c["method"])
                  .Append(": ").Append(c["changedLines"]).Append(" line(s) differ; read both versions and check the logic around next.");
            return sb.ToString();
        }

        /// <summary>Readable extension compatibility findings (Chain of Command, handlers, metadata extensions).</summary>
        internal static string CompatibilityText(string resultJson)
        {
            var result = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(resultJson);
            if (!(result.TryGetValue("success", out object ok) && ok is bool success && success))
                return "Extension compatibility: " + (result.TryGetValue("message", out object m) ? m : "not checked") + ".";
            var findings = ((System.Collections.ArrayList)result["findings"]).Cast<Dictionary<string, object>>().ToList();
            var sb = new StringBuilder();
            sb.Append("Extension compatibility: ").Append(result["wrappers"]).Append(" Chain of Command wrapper(s), ").Append(result["handlers"])
                .Append(" event handler(s) and ").Append(result["extensions"]).Append(" metadata extension(s) checked against the installed code; ")
                .Append(findings.Count == 0 ? "no problems found." : findings.Count + " finding(s):");
            foreach (var f in findings.Take(300))
                sb.Append("\n- ").Append(f["severity"]).Append(" ").Append(f["rule"]).Append(": ").Append(f["objectName"])
                    .Append(f["member"] is string member && member.Length > 0 ? "." + member : "").Append(": ").Append(f["message"]);
            return sb.ToString();
        }

        private string HandleCheckConformance(string idToken, string json)
        {
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object> ?? new Dictionary<string, object>();
            object Arg(string key) => args.TryGetValue(key, out object v) ? v : null;
            bool fix = Arg("fix") is bool b ? b : string.Equals(Convert.ToString(Arg("fix")), "true", StringComparison.OrdinalIgnoreCase);
            var filters = new Dictionary<string, object>
            {
                ["modelName"] = Arg("modelName"), ["objectTypes"] = Arg("objectTypes"), ["severity"] = Arg("severity"), ["rule"] = Arg("rule"),
                ["platform"] = Arg("platform"),
            };
            var sb = new StringBuilder();
            if (fix)
            {
                var fixBody = new Dictionary<string, object>(filters) { ["select"] = Arg("select"), ["fixes"] = Arg("fixes"), ["maxSeconds"] = Arg("maxSeconds"), ["continueAfter"] = Arg("continueAfter") };
                var fixed_ = serializer.Deserialize<Dictionary<string, object>>(_bridge.Call("fix_conformance", serializer.Serialize(fixBody)));
                if (!(fixed_.TryGetValue("success", out object fok) && fok is bool fsuccess && fsuccess))
                    return JsonHelpers.BuildToolResult(idToken, fixed_.TryGetValue("message", out object fm) ? fm as string : "Fix failed.", isError: true);
                sb.Append(fixed_["message"]);
                foreach (var a in (fixed_["applied"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<Dictionary<string, object>>().Take(50))
                    sb.Append("\n- fixed ").Append(a["objectType"]).Append(' ').Append(a["objectName"]).Append(": ")
                      .Append(string.Join("; ", (a["changes"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<object>()));
                foreach (var s in (fixed_["skipped"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<Dictionary<string, object>>().Take(50))
                    sb.Append("\n- skipped ").Append(s["objectType"]).Append(' ').Append(s["objectName"]).Append(": ").Append(s["reason"]);
                foreach (var m in (fixed_["manual"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<Dictionary<string, object>>().Take(50))
                    sb.Append("\n- manual ").Append(m["objectType"]).Append(' ').Append(m["objectName"]).Append(' ').Append(m["rule"]).Append(": ").Append(m["fix"]);
                sb.Append("\n\nAfter the fixes:\n");
            }

            var checkBody = new Dictionary<string, object>(filters) { ["offset"] = Arg("offset"), ["maxFindings"] = Arg("maxFindings") ?? 30, ["maxSeconds"] = Arg("maxSeconds"), ["continueAfter"] = Arg("continueAfter") };
            var result = serializer.Deserialize<Dictionary<string, object>>(_bridge.Call("check_conformance", serializer.Serialize(checkBody)));
            if (!(result.TryGetValue("success", out object ok) && ok is bool success && success))
                return JsonHelpers.BuildToolResult(idToken, result.TryGetValue("message", out object m2) ? m2 as string : "Check failed.", isError: true);
            sb.Append(result["message"]);
            if (result["summary"] is Dictionary<string, object> summary && summary["byRule"] is Dictionary<string, object> byRule && byRule.Count > 0)
                sb.Append("\nBy rule: ").Append(string.Join(", ", byRule.Select(kv => kv.Key + " " + kv.Value))).Append('.');
            var findings = (result["findings"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<Dictionary<string, object>>().ToList();
            int offset = Convert.ToInt32(result["offset"]), total = Convert.ToInt32(result["total"]);
            if (findings.Count > 0)
                sb.Append("\nFindings ").Append(offset + 1).Append('-').Append(offset + findings.Count).Append(" of ").Append(total).Append(':');
            foreach (var f in findings)
                sb.Append("\n- [").Append(f["severity"]).Append("] ").Append(f["rule"]).Append(' ').Append(f["objectType"]).Append(' ').Append(f["objectName"])
                  .Append(" (").Append(f["path"]).Append("): ").Append(f["message"])
                  .Append("\n  Standard: ").Append(f["standard"]).Append("\n  Fix: ").Append(f["fix"]);
            if (result["nextOffset"] != null)
                sb.Append("\nMore findings: call again with offset ").Append(result["nextOffset"]).Append('.');
            if (!fix && findings.Any(f => f["safeFix"] is bool safe && safe))
                sb.Append("\nApply the safe fixes with fix: true and select: 'safe' (or fixes: [{ objectType, objectName, rule }]) after the user agrees.");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        private string HandleAnalyzePerformance(string idToken, string json)
        {
            string args = JsonHelpers.ExtractToolArgumentsObject(json);
            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken, "MetaModel bridge is not available.", isError: true);
            var result = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .Deserialize<Dictionary<string, object>>(_bridge.Call("analyze_performance", args));
            if (!(result.TryGetValue("success", out object ok) && ok is bool success && success))
                return JsonHelpers.BuildToolResult(idToken, result.TryGetValue("message", out object m) ? m as string : "Analysis failed.", isError: true);
            var findings = (result["findings"] as System.Collections.ArrayList ?? new System.Collections.ArrayList()).OfType<Dictionary<string, object>>().ToList();
            var sb = new StringBuilder();
            sb.Append(result["objectName"]).Append(": ").Append(findings.Count).Append(" performance finding(s) in ").Append(result["methods"]).Append(" method(s).");
            foreach (var f in findings.Take(100))
                sb.Append("\n- [").Append(f["severity"]).Append("] ").Append(f["rule"]).Append(" in ").Append(f["method"]).Append(" line ").Append(f["line"])
                  .Append(": ").Append(f["message"]).Append(" Fix: ").Append(f["fix"]);
            if (findings.Count > 100) sb.Append("\n... ").Append(findings.Count - 100).Append(" more.");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        private string DelegateToBridge(string idToken, string json, string action, Func<string, string> postText = null)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);

            // Log full arguments for create/update to aid debugging
            if (action == "create_object" || action == "update_object")
                McpLogger.Log("bridge args (" + action + "): " + argsJson);

            if (!_bridge.IsAvailable())
            {
                return JsonHelpers.BuildToolResult(idToken,
                    "MetaModel bridge is not available. Check that the active D365FO configuration points to an extracted PackagesLocalDirectory.",
                    isError: true);
            }

            string bridgeResponse = _bridge.Call(action, argsJson);

            // Parse bridge response and format as MCP tool result
            string message = JsonHelpers.ExtractJsonString(bridgeResponse, "message");

            // validate_object reports its outcome as "valid" rather than "success".
            bool isSuccess = ReadBool(bridgeResponse, action == "validate_object" ? "valid" : "success");
            bool isError = !isSuccess;

            // For rich results, pass through relevant data
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(message))
                sb.AppendLine(message);

            string validation = JsonHelpers.ExtractNestedObject(bridgeResponse, "validation");
            if (isSuccess && !string.IsNullOrEmpty(validation))
            {
                bool valid = ReadBool(validation, "valid");
                sb.AppendLine("Validation: " + (valid ? "PASSED" : "FAILED") + " - " + JsonHelpers.ExtractJsonString(validation, "message"));
                if (!valid)
                {
                    // The object is saved but does not match the request: report it as an error so it is not missed.
                    isError = true;
                    sb.AppendLine("The object was saved, but it does not contain everything requested (see the mismatches above). "
                        + "Fix it with xpp_update_object, or delete it with xpp_delete_object.");
                }
            }

            if (isSuccess && (action == "list_objects" || action == "find_object")
                && ReadObjectArray(bridgeResponse, action == "find_object" ? "matches" : "objects").Count == 0
                && string.IsNullOrEmpty(message))
                sb.AppendLine("0 matches.");
            if (isSuccess && action == "list_project_items" && ReadObjectArray(bridgeResponse, "items").Count == 0)
                sb.AppendLine(ReadBool(bridgeResponse, "hasProject")
                    ? "The active project is empty."
                    : "No active project. Select one with xpp_select_project.");

            string layout = JsonHelpers.ExtractJsonString(bridgeResponse, "layout");
            if (!string.IsNullOrEmpty(layout))
                sb.AppendLine(layout);

            // Append matches/objects/items/labels if present
            AppendArrayField(sb, bridgeResponse, "matches", "objectType", "objectName", "modelName", "isCustom", "ownership", "label");
            AppendArrayField(sb, bridgeResponse, "objects", "objectType", "objectName", "modelName", "isCustom");
            AppendArrayField(sb, bridgeResponse, "models", "name", "displayName", "isCustom");
            AppendArrayField(sb, bridgeResponse, "labels", "id", "text");
            AppendArrayField(sb, bridgeResponse, "items", "name", "filePath");

            // Append read result fields
            string declaration = JsonHelpers.ExtractJsonString(bridgeResponse, "declaration");
            if (!string.IsNullOrEmpty(declaration))
            {
                sb.AppendLine("\n=== Declaration ===");
                sb.AppendLine(declaration);
            }

            if (action == "read_object" || action == "read_object_by_path")
            {
                AppendMethods(sb, bridgeResponse, JsonHelpers.ExtractJsonStringArray(argsJson, "methodNames"));
                AppendGenericMetadata(sb, bridgeResponse, argsJson);
            }
            if (action == "find_references")
                AppendReferences(sb, bridgeResponse);

            // Append typed metadata (properties, enumValues, fields, indexes, etc.)
            AppendTypedMetadata(sb, bridgeResponse);

            string objectType = JsonHelpers.ExtractJsonString(bridgeResponse, "objectType");
            string objectName = JsonHelpers.ExtractJsonString(bridgeResponse, "objectName");
            string modelName = JsonHelpers.ExtractJsonString(bridgeResponse, "modelName");
            string ownershipSummary = JsonHelpers.ExtractJsonString(bridgeResponse, "ownershipSummary");
            string isCustom = ReadBool(bridgeResponse, "isCustom") ? "true" : "false";
            bool hasEditability = JsonHelpers.ExtractJsonValueToken(bridgeResponse, "isCustom") != null;

            if (!string.IsNullOrEmpty(objectType))
                sb.Insert(0, "ObjectType: " + objectType + "\nName: " + objectName
                    + "\nModel: " + modelName
                    + (hasEditability ? "\nEditable: " + (isCustom == "true" ? "YES" : "NO") : "")
                    + (!string.IsNullOrEmpty(ownershipSummary) ? "\nOwnership: " + ownershipSummary : "") + "\n\n");

            // Environment info
            string customFolder = JsonHelpers.ExtractJsonString(bridgeResponse, "customMetadataFolder");
            if (!string.IsNullOrEmpty(customFolder))
            {
                sb.AppendLine("CustomMetadataFolder: " + customFolder);
                string projectName = JsonHelpers.ExtractJsonString(bridgeResponse, "activeProjectName");
                string activeModel = JsonHelpers.ExtractJsonString(bridgeResponse, "activeModelName");
                string layer = JsonHelpers.ExtractJsonString(bridgeResponse, "activeModelLayer");
                if (!string.IsNullOrEmpty(projectName)) sb.AppendLine("ActiveProject: " + projectName);
                else sb.AppendLine("ActiveProject: none. New objects are not added to a project and scope=project builds are unavailable; list and select one with xpp_select_project.");
                if (!string.IsNullOrEmpty(activeModel)) sb.AppendLine("ActiveModel: " + activeModel);
                if (!string.IsNullOrEmpty(layer)) sb.AppendLine("Layer: " + layer);
                foreach (string folder in JsonHelpers.ExtractJsonStringArray(bridgeResponse, "referenceMetadataFolders") ?? new string[0])
                    sb.AppendLine("ReferenceMetadataFolder: " + folder);
            }

            if (action == "get_model_info" && isSuccess)
            {
                foreach (string key in new[] { "name", "displayName", "publisher", "version", "layer", "modelId", "package", "customization", "description", "dependencies", "internalsVisibleTo", "dependentCustomPackages", "profileSummary" })
                {
                    string value = JsonHelpers.ExtractJsonString(bridgeResponse, key)
                        ?? JsonHelpers.ExtractJsonValueToken(bridgeResponse, key);
                    if (!string.IsNullOrEmpty(value))
                        sb.AppendLine(char.ToUpperInvariant(key[0]) + key.Substring(1) + ": " + value);
                }
            }

            string text = sb.ToString().Trim();
            if (string.IsNullOrEmpty(text)) text = isError ? "Operation failed." : "Operation completed.";
            if (postText != null && !isError) text = postText(text);

            return JsonHelpers.BuildToolResult(idToken, text, isError);
        }

        // Bridge returns booleans as JSON true/false; older paths may send them as strings.
        private static bool ReadBool(string json, string key)
        {
            string token = JsonHelpers.ExtractJsonValueToken(json, key);
            if (string.IsNullOrWhiteSpace(token)) return false;
            return "true".Equals(token.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);
        }

        private static System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>> ReadObjectArray(string json, string key)
        {
            var result = new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>>();
            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                if (serializer.DeserializeObject(json) is System.Collections.Generic.Dictionary<string, object> root
                    && root.TryGetValue(key, out object value) && value is object[] items)
                    foreach (var item in items)
                        if (item is System.Collections.Generic.Dictionary<string, object> d) result.Add(d);
            }
            catch (Exception ex)
            {
                McpLogger.Log("ReadObjectArray(" + key + ") failed: " + ex.Message);
            }
            return result;
        }

        private static string Str(System.Collections.Generic.Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out object v) ? v?.ToString() : null;

        private static void AppendMethods(StringBuilder sb, string bridgeResponse, string[] methodNames)
        {
            var methods = ReadObjectArray(bridgeResponse, "methods");
            if (methods.Count == 0) return;

            var wanted = methodNames == null || methodNames.Length == 0 ? null
                : new System.Collections.Generic.HashSet<string>(methodNames, StringComparer.OrdinalIgnoreCase);
            // With methodNames the caller already knows the signatures; listing all of them again only floods the context.
            if (wanted == null)
            {
                sb.AppendLine("\n=== Methods (" + methods.Count + ") ===");
                foreach (var m in methods)
                {
                    // Form node methods are named '<node path>.<method>'; without the path, 20 modified() methods can't be told apart.
                    string node = NodePathOf(Str(m, "name"));
                    sb.AppendLine("  " + (node != null ? node + ": " : "") + (MethodSignature(Str(m, "source")) ?? Str(m, "name")));
                }
            }
            else
                sb.AppendLine("\n=== Methods (requested " + wanted.Count + " of " + methods.Count + ") ===");
            var selected = wanted == null ? methods : methods.FindAll(m => MatchesRequested(Str(m, "name"), wanted));
            int totalChars = 0;
            foreach (var m in selected) totalChars += (Str(m, "source") ?? "").Length;

            if (wanted != null)
            {
                var missing = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(methodNames,
                    n => !selected.Exists(m => MatchesRequested(Str(m, "name"), new System.Collections.Generic.HashSet<string>(new[] { n }, StringComparer.OrdinalIgnoreCase)))));
                if (missing.Count > 0)
                    sb.AppendLine("\nNot found on this object: " + string.Join(", ", missing));
            }

            if (wanted == null && totalChars > MaxInlineMethodSourceChars)
            {
                sb.AppendLine("\nMethod source omitted: " + totalChars + " characters in total. "
                    + "Call xpp_read_object again with methodNames=[...] (from the list above) to get the full source of the methods you need"
                    + (methods.Exists(m => NodePathOf(Str(m, "name")) != null)
                        ? "; for a data source, field or control method pass '<node path>.<method>' (e.g. 'Controls/MyButton.clicked'), or the node path alone for all its methods."
                        : "."));
                return;
            }

            foreach (var m in selected)
            {
                sb.AppendLine("\n--- " + Str(m, "name") + " ---");
                sb.AppendLine(Str(m, "source"));
            }
        }

        // 'Controls/MyButton.clicked' -> 'Controls/MyButton'; top-level methods have no node path.
        private static string NodePathOf(string methodName)
        {
            if (string.IsNullOrEmpty(methodName) || methodName.IndexOf('/') < 0) return null;
            int dot = methodName.LastIndexOf('.');
            return dot > 0 ? methodName.Substring(0, dot) : null;
        }

        // A requested name matches the method's full name, or its node path (all methods of that data source, field or control).
        private static bool MatchesRequested(string methodName, System.Collections.Generic.HashSet<string> wanted)
        {
            if (string.IsNullOrEmpty(methodName)) return false;
            if (wanted.Contains(methodName)) return true;
            string node = NodePathOf(methodName);
            return node != null && wanted.Contains(node);
        }

        // First declaration line(s) of a method, without doc comments and attributes, so access modifiers are visible.
        private static string MethodSignature(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            var sig = new StringBuilder();
            int depth = 0;
            bool opened = false;
            foreach (string raw in source.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (sig.Length == 0 && (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("[", StringComparison.Ordinal)
                    || line.StartsWith("/*", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal)))
                    continue;
                if (line.StartsWith("{", StringComparison.Ordinal)) break;
                sig.Append(sig.Length > 0 ? " " : "").Append(line);
                foreach (char c in line)
                {
                    if (c == '(') { depth++; opened = true; }
                    else if (c == ')') depth--;
                }
                if (opened && depth <= 0) break;
            }
            return sig.Length > 0 ? sig.ToString() : null;
        }

        // Types without dedicated extractors (maps, reports, workflows...) would otherwise hide their structure.
        private const int MaxGenericMetadataChars = 30000;
        private static readonly System.Collections.Generic.HashSet<string> TypesWithDedicatedOutput =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "AxClass", "AxTable", "AxForm", "AxEnum", "AxEdt", "AxView", "AxQuery", "AxDataEntityView",
                "AxTableExtension", "AxEnumExtension", "AxEdtExtension", "AxFormExtension"
            };

        private static void AppendGenericMetadata(StringBuilder sb, string bridgeResponse, string argsJson = null)
        {
            string readType = JsonHelpers.ExtractJsonString(bridgeResponse, "objectType") ?? "";
            bool compositeQuery = readType == "AxQuery"
                && !string.IsNullOrEmpty(JsonHelpers.ExtractJsonString(JsonHelpers.ExtractNestedObject(bridgeResponse, "properties") ?? "{}", "Query"));
            bool explicitlyRequested = false;
            if (!string.IsNullOrEmpty(argsJson))
            {
                var secArgs = JsonHelpers.ExtractJsonStringArray(argsJson, "sections")
                    ?? JsonHelpers.ExtractArgString(argsJson, "sections")?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (secArgs != null)
                {
                    explicitlyRequested = secArgs.Any(s =>
                    {
                        string norm = new string((s ?? "").Where(char.IsLetter).ToArray()).ToLowerInvariant();
                        return norm == "typedmetadata" || norm == "metadata";
                    });
                }
            }
            if (TypesWithDedicatedOutput.Contains(readType) && !compositeQuery && !explicitlyRequested) return;

            string typed = JsonHelpers.ExtractNestedObject(bridgeResponse, "typedMetadata");
            if (string.IsNullOrEmpty(typed) || typed.Length < 3) return;

            sb.AppendLine("\n=== Metadata (typedMetadata) ===");
            if (typed.Length > MaxGenericMetadataChars)
                sb.AppendLine(typed.Substring(0, MaxGenericMetadataChars) + "\n[truncated at " + MaxGenericMetadataChars
                    + " characters; the full graph is available to xpp_update_object via typedMetadata]");
            else
                sb.AppendLine(typed);
        }

        private static void AppendReferences(StringBuilder sb, string bridgeResponse)
        {
            var refs = ReadObjectArray(bridgeResponse, "references");
            if (refs.Count == 0) return;
            sb.AppendLine("\n=== References (" + refs.Count + ", via metadata provider) ===");
            foreach (var r in refs)
                sb.AppendLine("  " + (Str(r, "sourceObjectType") ?? "?") + " " + (Str(r, "sourceObjectName") ?? Str(r, "sourcePath"))
                    + (Str(r, "sourceMember") != null ? "." + Str(r, "sourceMember") + "()" : "")
                    + " line " + Str(r, "lineNumber") + ": " + Str(r, "kind")
                    + (Str(r, "sourceModule") != null ? "  [" + Str(r, "sourceModule") + "]" : ""));
        }

        private string HandleDeleteObject(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName");
            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName))
                return JsonHelpers.BuildToolResult(idToken, "Parameters 'objectType' and 'objectName' are required.", isError: true);

            string note = "";
            // Ownership and existence come first, so a standard object is refused for that reason, not for its where-used.
            string check = _bridge.Call("delete_object", "{\"objectType\":\"" + JsonHelpers.EscapeJsonString(objectType)
                + "\",\"objectName\":\"" + JsonHelpers.EscapeJsonString(objectName) + "\",\"checkOnly\":\"true\"}");
            if (!ReadBool(check, "success"))
                return JsonHelpers.BuildToolResult(idToken, JsonHelpers.ExtractJsonString(check, "message") ?? "Delete failed.", isError: true);

            if (!ReadBool(argsJson, "force"))
            {
                string refs = _xref.QueryJson(objectType, objectName, null, 25);
                var users = ReadObjectArray(refs, "references")
                    .Where(r => !(string.Equals(Str(r, "objectType"), objectType, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Str(r, "objectName"), objectName, StringComparison.OrdinalIgnoreCase)))
                    .Select(r => Str(r, "objectType") + " " + Str(r, "objectName"))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (users.Count > 0)
                    return JsonHelpers.BuildToolResult(idToken, objectType + " '" + objectName + "' is still referenced by "
                        + users.Count + " object(s): " + string.Join(", ", users) + ". Not deleted. Remove the references first, or pass force=true.", isError: true);
                if (!ReadBool(refs, "success"))
                    note = "\n(Where-used could not be checked: " + JsonHelpers.ExtractJsonString(refs, "message") + ")";
            }

            string response = _bridge.Call("delete_object", argsJson);
            bool deleted = ReadBool(response, "success");
            if (deleted)
            {
                string xrefNote = _xref.RemoveObject(objectType, objectName);
                if (xrefNote != null) note += "\n" + xrefNote;
            }
            return JsonHelpers.BuildToolResult(idToken, (JsonHelpers.ExtractJsonString(response, "message") ?? "Delete failed.") + note,
                isError: !deleted);
        }

        private string HandleReadObject(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string filePath = JsonHelpers.ExtractArgString(argsJson, "filePath", "path");
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType", "type");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName", "name");

            // If filePath provided, use read_object_by_path
            if (!string.IsNullOrEmpty(filePath))
                return DelegateToBridge(idToken, json, "read_object_by_path");

            // Otherwise use typed API
            if (!string.IsNullOrEmpty(objectType) && !string.IsNullOrEmpty(objectName))
            {
                var sections = (JsonHelpers.ExtractJsonStringArray(argsJson, "sections")
                    ?? JsonHelpers.ExtractArgString(argsJson, "sections")?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    ?.Select(s =>
                    {
                        string norm = new string((s ?? "").Where(char.IsLetter).ToArray()).ToLowerInvariant();
                        return norm == "typedmetadata" ? "metadata" : s;
                    })
                    .ToArray();
                bool methodsAsked = (JsonHelpers.ExtractJsonStringArray(argsJson, "methodNames")?.Length ?? 0) > 0;
                // A form's design (controls) can be thousands of nodes: xpp_get_form_layout returns it bounded by depth.
                string formHint = objectType == "AxForm"
                    ? "\n\nControls and design: xpp_get_form_layout formName=" + objectName + " (depth-limited; rootControl to expand a container)."
                    : "";
                return DelegateToBridge(idToken, json, "read_object", text => SelectReadSections(text, sections, methodsAsked) + formHint);
            }

            return JsonHelpers.BuildToolResult(idToken,
                "Either (objectType + objectName) or filePath is required.", isError: true);
        }

        // Reads above this size return the small sections and an index of the large ones (#45).
        private const int ReadSummaryThreshold = 25000;
        private const int SummaryInlineSectionChars = 3000;

        private sealed class ReadSection
        {
            public string Title;
            public string Key;
            public string Body;
        }

        /// <summary>
        /// Filters a formatted read result to the requested sections ("=== Title ===" blocks). Without sections, a result
        /// larger than ReadSummaryThreshold keeps its small sections and lists the large ones with their size.
        /// </summary>
        private static string SelectReadSections(string text, string[] wanted, bool methodsAsked)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var header = new StringBuilder();
            var sections = new System.Collections.Generic.List<ReadSection>();
            foreach (string line in lines)
            {
                if (line.StartsWith("=== ", StringComparison.Ordinal) && line.EndsWith(" ===", StringComparison.Ordinal))
                {
                    string title = line.Substring(4, line.Length - 8);
                    string key = new string(title.Split('(')[0].Where(char.IsLetter).ToArray()).ToLowerInvariant();
                    if (key == "metadatatypedmetadata") key = "typedmetadata";
                    if (key.StartsWith("entityfields", StringComparison.Ordinal)) key = "entityfields";
                    sections.Add(new ReadSection { Title = title, Key = key, Body = "" });
                }
                else if (sections.Count == 0) header.AppendLine(line);
                else sections[sections.Count - 1].Body += line + "\n";
            }

            var requested = (wanted ?? new string[0]).Select(w => new string(w.Where(char.IsLetter).ToArray()).ToLowerInvariant())
                .Select(w => w == "typedmetadata" ? "metadata" : w)
                .Where(w => w.Length > 0).ToList();
            if (methodsAsked && requested.Count > 0 && !requested.Contains("methods")) requested.Add("methods");
            if (methodsAsked && requested.Count == 0 && text.Length > ReadSummaryThreshold) requested.Add("methods");
            if (requested.Contains("all") || sections.Count == 0 || (requested.Count == 0 && text.Length <= ReadSummaryThreshold))
                return text;

            string Describe(ReadSection sec)
            {
                string body = sec.Body.Trim();
                int items = body.StartsWith("[", StringComparison.Ordinal) ? CountTopLevelObjects(body) : -1;
                return sec.Key + " (" + sec.Title + "): " + body.Length + " chars" + (items >= 0 ? ", " + items + " item(s)" : "");
            }

            var sb = new StringBuilder(header.ToString().TrimEnd()).AppendLine();
            if (requested.Count == 0 || requested.Contains("summary"))
            {
                bool inlineSmall = requested.Count == 0;
                sb.AppendLine();
                sb.AppendLine(inlineSmall
                    ? "Large object (" + text.Length + " chars): small sections are shown in full, large ones only listed. Call again with sections=[...] (keys below) or sections=[\"all\"]."
                    : "Sections (call again with sections=[...]):");
                foreach (var sec in sections.Where(x => !inlineSmall || x.Body.Trim().Length > SummaryInlineSectionChars))
                    sb.AppendLine("  " + Describe(sec));
                if (inlineSmall)
                    foreach (var sec in sections.Where(x => x.Body.Trim().Length <= SummaryInlineSectionChars))
                        sb.AppendLine().AppendLine("=== " + sec.Title + " ===").Append(sec.Body.TrimEnd()).AppendLine();
                return sb.ToString().TrimEnd();
            }

            var unknown = requested.Where(r => !sections.Any(x => x.Key == r || x.Key.StartsWith(r, StringComparison.Ordinal))).ToList();
            foreach (var sec in sections.Where(x => requested.Any(r => x.Key == r || x.Key.StartsWith(r, StringComparison.Ordinal))))
                sb.AppendLine().AppendLine("=== " + sec.Title + " ===").Append(sec.Body.TrimEnd()).AppendLine();
            if (unknown.Count > 0)
                sb.AppendLine().AppendLine("Not in this object's output: " + string.Join(", ", unknown) + ". Available sections: "
                    + string.Join(", ", sections.Select(x => x.Key)) + ".");
            return sb.ToString().TrimEnd();
        }

        private static int CountTopLevelObjects(string json)
        {
            int depth = 0, count = 0;
            bool inStr = false, esc = false;
            foreach (char c in json)
            {
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '[' || c == '{') { if (depth == 1 && c == '{') count++; depth++; }
                else if (c == ']' || c == '}') depth--;
            }
            return count;
        }

        private string HandleFindObject(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName", "name");

            if (string.IsNullOrEmpty(objectName))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'objectName' is required.", isError: true);

            return DelegateToBridge(idToken, json, "find_object");
        }

        private string HandleListObjects(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string nameFilter = JsonHelpers.ExtractArgString(argsJson, "nameFilter");
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType");
            string modelName = JsonHelpers.ExtractArgString(argsJson, "modelName");

            if (string.IsNullOrWhiteSpace(nameFilter) || nameFilter.Trim().Length < 3)
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'nameFilter' must be at least 3 characters and specific (e.g., 'CustTable', 'SalesOrder'). "
                    + "To see what a model contains, use xpp_list_model_objects instead.", isError: true);

            if (!string.IsNullOrWhiteSpace(modelName) && string.IsNullOrWhiteSpace(objectType))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'objectType' is required when 'modelName' is set (e.g., AxClass, AxTable).", isError: true);

            return DelegateToBridge(idToken, json, "list_objects");
        }

        private string HandleFindReferences(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName");

            if (string.IsNullOrEmpty(objectType))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'objectType' is required (e.g. AxTable, AxClass).", isError: true);
            if (string.IsNullOrEmpty(objectName))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'objectName' is required.", isError: true);

            if (ArgFlag(argsJson, "includeCode"))
            {
                string withCode = ReferencesWithCode(argsJson, objectType, objectName);
                if (withCode != null) return JsonHelpers.BuildToolResult(idToken, withCode);
            }

            string direct = _xref.TryHandle(idToken, json, out string unusableReason);
            if (direct != null) return direct;

            McpLogger.Log("XRef database unusable: " + unusableReason);
            string viaVs = DelegateToBridge(idToken, json, "find_references");
            if (!viaVs.Contains("\"isError\": true")) return viaVs;

            return JsonHelpers.BuildToolResult(idToken,
                "Where-used is unavailable.\n- Cross-reference database: " + unusableReason
                + "\n- No other cross-reference source is available."
                + "\nTell the user exactly this. Do NOT search metadata XML files or use the terminal as a substitute.",
                isError: true);
        }

        /// <summary>Where-used with the code lines that use the target (how existing code calls the API).</summary>
        private string ReferencesWithCode(string argsJson, string objectType, string objectName)
        {
            string member = JsonHelpers.ExtractArgString(argsJson, "memberName");
            int max = int.TryParse(JsonHelpers.ExtractArgString(argsJson, "maxResults"), out int m) ? Math.Max(1, Math.Min(m, 25)) : 15;
            var parsed = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(_xref.QueryJson(objectType, objectName, member, max * 4, JsonHelpers.ExtractArgString(argsJson, "referenceKind"))) as Dictionary<string, object>;
            if (parsed == null || !parsed.TryGetValue("success", out object ok) || !(ok is bool okFlag) || !okFlag) return null;
            var refs = (parsed["references"] as object[] ?? new object[0]).Cast<Dictionary<string, object>>().ToList();
            string token = string.IsNullOrEmpty(member) ? objectName : member;
            var tokenRx = new System.Text.RegularExpressions.Regex(@"\b" + System.Text.RegularExpressions.Regex.Escape(token) + @"\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            // Members: accessed as .member / ::member, not a same-named enum or EDT used as Name::Value.
            var strictRx = string.IsNullOrEmpty(member) ? tokenRx : new System.Text.RegularExpressions.Regex(
                @"(\.|::)\s*" + System.Text.RegularExpressions.Regex.Escape(token) + @"\b(?!\s*::)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var sb = new StringBuilder();
            sb.AppendLine("Code using " + objectName + (string.IsNullOrEmpty(member) ? "" : "." + member) + " (" + refs.Count + (parsed.ContainsKey("more") && parsed["more"] is bool more && more ? "+" : "") + " references; showing up to " + max + " places):");
            var sourceCache = new Dictionary<string, List<KeyValuePair<string[], string>>>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int shown = 0;
            foreach (var r in refs)
            {
                string type = r.TryGetValue("objectType", out object t) ? t as string : null;
                string name = r.TryGetValue("objectName", out object n) ? n as string : null;
                var path = (r.TryGetValue("memberPath", out object mp) ? mp as object[] : null)?.Select(x => x as string == "DataFields" ? "Fields" : x as string).ToArray() ?? new string[0];
                if (type == null || name == null || !seen.Add(type + "/" + name + "/" + string.Join("/", path))) continue;
                if (!sourceCache.TryGetValue(type + "/" + name, out var sources)) sourceCache[type + "/" + name] = sources = _codeSearch.SourcesOf(type, name);
                var source = sources?.FirstOrDefault(sx => path.Length >= 2 && sx.Key.Length >= 2
                    && string.Equals(sx.Key[sx.Key.Length - 1], path[path.Length - 1], StringComparison.OrdinalIgnoreCase)
                    && (path.Length == 2 || sx.Key.Length < 3 || string.Equals(sx.Key[sx.Key.Length - 3], path[path.Length - 3], StringComparison.OrdinalIgnoreCase)));
                var lines = source?.Value?.Replace("\r\n", "\n").Split('\n');
                var hits = lines == null ? new List<int>() : Enumerable.Range(0, lines.Length).Where(i => strictRx.IsMatch(lines[i])).Take(2).ToList();
                if (hits.Count == 0 && lines != null)
                    hits = Enumerable.Range(0, lines.Length).Where(i => tokenRx.IsMatch(lines[i])).Take(2).ToList();
                sb.AppendLine("- " + type + " " + name + (path.Length > 0 ? " / " + string.Join("/", path) : "") + " [" + (r.TryGetValue("kind", out object k) ? k : "") + "]");
                foreach (int i in hits)
                    sb.AppendLine("    line " + (i + 1) + ": " + lines[i].Trim());
                if (++shown >= max) break;
            }
            sb.AppendLine("Read a whole method with xpp_read_object (methodNames) when you want to copy or adapt it.");
            return sb.ToString();
        }

        // Booleans arrive as JSON tokens (true) or, from some clients, as strings ("true").
        private static bool ArgFlag(string argsJson, string key) =>
            "true".Equals(JsonHelpers.ExtractJsonValueToken(argsJson, key) ?? JsonHelpers.ExtractArgString(argsJson, key), StringComparison.OrdinalIgnoreCase);

        private string HandleFindExamples(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string query = JsonHelpers.ExtractArgString(argsJson, "query");
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName");
            if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(objectName))
                return JsonHelpers.BuildToolResult(idToken, "Give a query (what you need to implement) and/or objectType + objectName (an object to resemble).", isError: true);
            int max = int.TryParse(JsonHelpers.ExtractArgString(argsJson, "maxResults"), out int m) ? m : 15;
            var result = Examples.Find(query, objectType, objectName, max);
            if (!(result["success"] is bool ok && ok)) return JsonHelpers.BuildToolResult(idToken, result["message"] as string ?? "Search failed.", isError: true);
            var items = (List<Dictionary<string, object>>)result["items"];
            var sb = new StringBuilder();
            sb.AppendLine("Standard examples: " + result["interpretation"]);
            if (items.Count == 0) sb.AppendLine("(none found; rephrase the query with framework words, or give an object to resemble)");
            foreach (var i in items)
                sb.AppendLine("- " + i["objectType"] + " " + i["objectName"] + (i["model"] != null ? " [" + i["model"] + "]" : "") + " - " + i["reason"]);
            sb.AppendLine("Next: xpp_read_object the closest one or two, then reuse (call), extend (CoC / events) or, if neither is possible, copy and adapt; name the precedent in your plan.");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        private string HandleFindMessageSource(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            int Num(string key, int fallback) => int.TryParse(JsonHelpers.ExtractArgString(argsJson, key), out int v) ? v : fallback;
            var r = Messages.Trace(JsonHelpers.ExtractArgString(argsJson, "message", "text"), JsonHelpers.ExtractArgString(argsJson, "language"),
                Num("maxLabels", 5), Num("maxResults", 15));
            if (!(r["success"] is bool ok && ok)) return JsonHelpers.BuildToolResult(idToken, r["message"] as string, isError: true);
            var sb = new StringBuilder();
            var labels = (List<Dictionary<string, object>>)r["labels"];
            var literal = (List<Dictionary<string, object>>)r["literal"];
            string Where(Dictionary<string, object> u) => u["objectType"] == null ? "metadata " + u["objectName"]
                : u["objectType"] + " " + u["objectName"] + (((string[])u["memberPath"]).Length > 0 ? " / " + string.Join("/", (string[])u["memberPath"]) : "")
                  + " line " + u["line"] + (u["text"] is string t && t.Length > 0 ? ": " + t : "");
            if (labels.Count == 0) sb.AppendLine("No " + r["language"] + " label text matches this message.");
            var mandatory = r["mandatory"] as Dictionary<string, object>;
            if (mandatory != null)
            {
                var fields = (List<Dictionary<string, object>>)mandatory["fields"];
                sb.AppendLine("Mandatory-field message: the platform raises \"Field %1 must be filled in.\" (" + mandatory["platformLabel"]
                    + ") when a field whose Mandatory property is Yes is empty on insert or update; %1 is the field label, \"" + mandatory["field"] + "\".");
                sb.AppendLine("Mandatory fields labelled \"" + mandatory["field"] + "\" (" + fields.Count + " of " + mandatory["labelledFields"] + " fields with this label):");
                foreach (var f in fields.Take(15))
                    sb.AppendLine("  - " + f["table"] + "." + f["field"] + " [" + f["model"] + "], Mandatory set by " + f["setBy"]);
                if (fields.Count > 15) sb.AppendLine("  (+" + (fields.Count - 15) + " more; most used tables first)");
                if (fields.Count == 0) sb.AppendLine("  none on tables: check Mandatory on form data source fields and controls, the user's personalization, or the code below.");
                else sb.AppendLine("  Also check form data source fields and controls (Mandatory) of the form in use.");
            }
            foreach (var l in labels)
            {
                var usages = (List<Dictionary<string, object>>)l["usages"];
                var ids = (List<string>)l["labels"];
                sb.AppendLine(string.Join(", ", ids.Take(6)) + (ids.Count > 6 ? " (+" + (ids.Count - 6) + " more with the same text)" : "")
                    + " \"" + l["text"] + "\"" + ((bool)l["whole"] ? " (the whole message)" : " (part of the message)") + ":");
                if ((int)l["usageCount"] < 0) sb.AppendLine("  (where-used unavailable: " + r["xrefProblem"] + ")");
                else if (usages.Count == 0) sb.AppendLine("  not used in X++ or metadata of the indexed packages: the platform (kernel) raises it, or its package was not built with cross-reference data.");
                if (mandatory != null && (int)l["usageCount"] > 0)
                {
                    bool IsRelated(Dictionary<string, object> u) => u.TryGetValue("related", out object v) && v is bool b && b;
                    var forField = usages.Where(IsRelated).ToList();
                    var others = (int)l["usageCount"] - (int)l["relatedCount"];
                    sb.AppendLine("  Code that raises it for \"" + mandatory["field"] + "\" (names one of those fields or its label): " + (forField.Count == 0 ? "none" : ""));
                    foreach (var u in forField) sb.AppendLine("  - " + Where(u));
                    if (others > 0)
                    {
                        sb.AppendLine("  Same text raised by code for other fields (" + others + "), unrelated unless the field name is computed:");
                        foreach (var u in usages.Where(u => !IsRelated(u)).Take(3)) sb.AppendLine("  - " + Where(u));
                    }
                    continue;
                }
                foreach (var u in usages) sb.AppendLine("  - " + Where(u));
            }
            if (literal.Count > 0)
            {
                sb.AppendLine("Code with the message as literal text:");
                foreach (var u in literal) sb.AppendLine("  - " + Where(u));
            }
            sb.AppendLine(mandatory != null
                ? "Read the field's table (xpp_read_object) for its Mandatory property and the code that fills it; a raising method's condition is in xpp_read_object (methodNames)."
                : "Read the raising method with xpp_read_object (methodNames) to see the condition; the caller chain is in xpp_find_references.");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        private string HandleAnalyzeSecurity(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string op = JsonHelpers.ExtractArgString(argsJson, "op");
            var result = _security.Handle(op, k => JsonHelpers.ExtractArgString(argsJson, k),
                k => JsonHelpers.ExtractJsonStringArray(argsJson, k), k => ArgFlag(argsJson, k));
            if (!(result.TryGetValue("success", out object ok) && ok is bool okFlag && okFlag))
                return JsonHelpers.BuildToolResult(idToken, result.TryGetValue("message", out object m) ? m as string : "Failed.", isError: true);
            if (op == "report") return JsonHelpers.BuildToolResult(idToken, result["text"] as string);
            return JsonHelpers.BuildToolResult(idToken, SecurityText(op, result));
        }

        /// <summary>Readable text of a security analysis result for the agent.</summary>
        private static string SecurityText(string op, Dictionary<string, object> r)
        {
            var sb = new StringBuilder();
            switch (op)
            {
                case "license":
                    sb.AppendLine(r["kind"] + " " + r["name"] + " requires license: " + r["license"]);
                    sb.AppendLine("Entry points by license: " + string.Join(", ", ((Dictionary<string, object>)r["byLicense"]).Select(kv => kv.Key + " " + kv.Value))
                        + "; " + r["duties"] + " duties, " + r["privileges"] + " privileges.");
                    var drivers = (List<Dictionary<string, object>>)r["drivers"];
                    if (drivers.Count > 0)
                    {
                        sb.AppendLine("Menu items that require " + r["license"] + " (" + r["driverCount"] + "):");
                        foreach (var d in drivers.Take(30))
                            sb.AppendLine("- " + d["menuItem"] + " [" + d["type"] + ", " + d["grant"] + "; view " + d["viewLicense"] + " / maintain " + d["maintainLicense"] + "] via " + string.Join("; ", (List<string>)d["via"]));
                    }
                    var hints = (List<string>)r["lowerWithReadOnly"];
                    if (hints.Count > 0) { sb.AppendLine("Read-only would lower the license for:"); foreach (string h in hints) sb.AppendLine("- " + h); }
                    var missing = (List<string>)r["missing"];
                    if (missing.Count > 0) sb.AppendLine("Missing objects: " + string.Join("; ", missing));
                    break;
                case "access":
                    foreach (var m in (List<Dictionary<string, object>>)r["menuItems"])
                        sb.AppendLine("Menu item " + m["type"] + " " + m["name"] + ": view " + m["viewLicense"] + ", maintain " + m["maintainLicense"]);
                    var viaForms = r.TryGetValue("viaForms", out object vf) ? (List<string>)vf : new List<string>();
                    if (viaForms.Count > 0) sb.AppendLine("Through the forms using this table: " + string.Join(", ", viaForms.Take(40)) + (viaForms.Count > 40 ? ", ..." : ""));
                    var rows = (List<Dictionary<string, object>>)r["privileges"];
                    sb.AppendLine(rows.Count + " privilege(s), " + r["roleCount"] + " role(s) reach " + r["objectType"] + " " + r["name"] + ":");
                    foreach (var p in rows.Take(80))
                        sb.AppendLine("- " + p["privilege"] + " [" + p["model"] + "] " + p["grant"] + "; duties: " + string.Join(", ", (List<string>)p["duties"])
                            + "; roles: " + string.Join(", ", ((List<string>)p["roles"]).Take(15)) + (((List<string>)p["roles"]).Count > 15 ? ", ..." : ""));
                    break;
                case "placement":
                    sb.AppendLine("Standard roles for this duty (related objects: " + string.Join(", ", (List<string>)r["related"]) + "):");
                    foreach (var role in (List<Dictionary<string, object>>)r["roles"])
                        sb.AppendLine("- " + role["name"] + " '" + role["label"] + "' [" + role["model"] + ", license " + role["license"] + ", score " + role["score"] + "]: "
                            + string.Join("; ", ((List<string>)role["reasons"]).Take(4)));
                    sb.AppendLine("Extend the role(s) that do the job with a role extension (Role.YourSuffix) that adds the duty; if the requirement's role "
                        + "name has no standard role, state the mapping as an assumption in your summary. Check the license with op=license afterwards.");
                    break;
                case "gaps":
                    var findings = (List<Dictionary<string, object>>)r["findings"];
                    sb.AppendLine(findings.Count + " security finding(s) in " + string.Join(", ", (List<string>)r["models"]) + (findings.Count == 0 ? "." : ":"));
                    foreach (var f in findings.Take(150)) sb.AppendLine("- " + f["severity"] + " " + f["kind"] + " " + f["objectType"] + " " + f["name"] + ": " + f["message"]);
                    break;
                case "sod":
                    var conflicts = (List<Dictionary<string, object>>)r["conflicts"];
                    sb.AppendLine("Segregation of duties: " + r["rulesChecked"] + " rule(s) checked on " + ((List<string>)r["roles"]).Count + " role(s); " + conflicts.Count + " conflict(s).");
                    foreach (var c in conflicts) sb.AppendLine("- " + c["severity"] + " " + c["role"] + ": " + c["rule"] + " (" + c["first"] + " + " + c["second"] + "): " + c["reason"]);
                    var skipped = (List<string>)r["rulesSkipped"];
                    if (skipped.Count > 0) sb.AppendLine("Rules skipped (duties not in this version): " + string.Join("; ", skipped));
                    break;
                default:
                    sb.Append(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(r));
                    break;
            }
            return sb.ToString();
        }

        private string HandleSearchCode(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string pattern = JsonHelpers.ExtractArgString(argsJson, "pattern");
            bool regex = ArgFlag(argsJson, "regex");
            bool caseSensitive = ArgFlag(argsJson, "caseSensitive");
            int max = int.TryParse(JsonHelpers.ExtractArgString(argsJson, "maxResults"), out int m) ? Math.Max(1, Math.Min(m, 200)) : 50;
            var types = JsonHelpers.ExtractJsonStringArray(argsJson, "objectTypes");
            var result = _codeSearch.Search(pattern, regex, caseSensitive, types, JsonHelpers.ExtractArgString(argsJson, "model"), max);
            if (result.Error != null && result.Hits.Count == 0) return JsonHelpers.BuildToolResult(idToken, result.Error, isError: true);
            var sb = new StringBuilder();
            sb.AppendLine(result.Hits.Count + (result.Truncated ? "+" : "") + " match(es) for '" + pattern + "' (" + result.Scanned + " files, " + result.Ms + " ms)"
                + (result.Truncated ? "; stopped at the first matches found by the parallel scan (which ones, and the file count, vary between calls); "
                    + "more exist: narrow with objectTypes, model (a model or package) or a more specific pattern" : "") + ":");
            foreach (var h in result.Hits)
                sb.AppendLine("- " + h.ObjectType + " " + h.ObjectName + " [" + h.Model + "] " + string.Join("/", h.MemberPath) + " line " + h.Line + ": " + h.Text);
            if (result.Error != null) sb.AppendLine(result.Error);
            return JsonHelpers.BuildToolResult(idToken, sb.ToString());
        }

        private string HandleGetModelInfo(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string modelName = JsonHelpers.ExtractArgString(argsJson, "modelName");

            if (string.IsNullOrEmpty(modelName))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'modelName' is required.", isError: true);

            return DelegateToBridge(idToken, json, "get_model_info");
        }

        private string HandleReadLabel(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string labelFileId = JsonHelpers.ExtractArgString(argsJson, "labelFileId");
            string labelId = JsonHelpers.ExtractArgString(argsJson, "labelId");

            if (string.IsNullOrEmpty(labelFileId) && (string.IsNullOrEmpty(labelId) || labelId[0] != '@'))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'labelFileId' is required, unless labelId is a full label reference (e.g. '@SYS7149' or '@SCM:SalesStatusLabel').", isError: true);

            return DelegateToBridge(idToken, json, "read_label");
        }

        private string HandleCreateLabel(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string labelFileId = JsonHelpers.ExtractArgString(argsJson, "labelFileId");
            string labelId = JsonHelpers.ExtractArgString(argsJson, "labelId");
            string text = JsonHelpers.ExtractArgString(argsJson, "text");
            bool hasList = argsJson != null && argsJson.Contains("\"labels\"");

            if (string.IsNullOrEmpty(labelFileId) || (!hasList && (string.IsNullOrEmpty(labelId) || string.IsNullOrEmpty(text))))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'labelFileId' is required, plus either 'labels' (array of {labelId, text, comment?, translations?}) or 'labelId' and 'text'.", isError: true);

            return DelegateToBridge(idToken, json, "create_label");
        }

        private string HandleAddToProject(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType", "type");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName", "name");

            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameters 'objectType' and 'objectName' are required.", isError: true);

            return DelegateToBridge(idToken, json, "add_to_project");
        }

        private string HandleValidateObject(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType", "type");
            string objectName = JsonHelpers.ExtractArgString(argsJson, "objectName", "name");

            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameters 'objectType' and 'objectName' are required.", isError: true);

            return DelegateToBridge(idToken, json, "validate_object");
        }

        private string HandleGetFormLayout(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string formName = JsonHelpers.ExtractArgString(argsJson, "formName", "objectName");

            if (string.IsNullOrWhiteSpace(formName))
                return JsonHelpers.BuildToolResult(idToken, "Parameter 'formName' is required.", isError: true);
            if (formName.Contains("."))
                return JsonHelpers.BuildToolResult(idToken,
                    "Pass the base form name (e.g. 'CustTable'), not an extension name like '" + formName + "'.", isError: true);

            return DelegateToBridge(idToken, json, "get_form_layout");
        }

        /// <summary>
        /// Tool search: the full definitions (description with its rules, input schema) of the named tools, or the names and
        /// summaries of the tools matching a query.
        /// </summary>
        private string HandleGetToolSchema(string idToken, string json)
        {
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var args = serializer.DeserializeObject(JsonHelpers.ExtractToolArgumentsObject(json) ?? "{}") as Dictionary<string, object> ?? new Dictionary<string, object>();
            var names = (args.TryGetValue("tools", out object t) ? t is string one ? new object[] { one } : (t as System.Collections.IEnumerable)?.Cast<object>() : null)
                ?.Select(o => Convert.ToString(o)?.Trim()).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                ?? new List<string>();
            string query = args.TryGetValue("query", out object q) ? Convert.ToString(q)?.Trim() : null;
            var listed = _tools.Listed.Where(x => x.Definition != null).ToList();

            if (names.Count == 0)
            {
                if (string.IsNullOrEmpty(query))
                    return JsonHelpers.BuildToolResult(idToken, "Pass tools (names from the tool list, e.g. [\"xpp_create_object\"]) or a query (keywords).", isError: true);
                var words = query.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                var hits = listed
                    .Select(x => new { x.Name, Text = (x.Name + " " + (x.Definition.TryGetValue("description", out object d) ? d as string : "")) })
                    .Select(x => new { x.Name, x.Text, Score = words.Sum(w => (x.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 ? 3 : 0) + (x.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0)) })
                    .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(10).ToList();
                if (hits.Count == 0)
                    return JsonHelpers.BuildToolResult(idToken, "No tool matches '" + query + "'. The tool list has every tool name.");
                var sb = new StringBuilder("Tools matching '" + query + "' (call " + CompactToolList.DiscoveryTool + " with tools: [...] for their inputs):\n");
                foreach (var h in hits)
                    sb.Append("- ").Append(h.Name).Append(": ").Append(CompactToolList.Summary(h.Text.Substring(h.Name.Length).Trim())).Append('\n');
                return JsonHelpers.BuildToolResult(idToken, sb.ToString().TrimEnd());
            }

            var unknown = names.Where(n => !listed.Any(x => x.Name == n)).ToList();
            var found = names.Select(n => listed.FirstOrDefault(x => x.Name == n)).Where(x => x != null)
                .Select(x => new Dictionary<string, object>
                {
                    ["name"] = x.Name,
                    ["description"] = x.Definition.TryGetValue("description", out object d) ? d : null,
                    ["inputSchema"] = x.Definition.TryGetValue("inputSchema", out object s) ? s : null,
                }).ToList();
            string text = serializer.Serialize(found)
                + (unknown.Count > 0 ? "\nUnknown tool(s): " + string.Join(", ", unknown) + ". The tool list has every tool name." : "");
            return JsonHelpers.BuildToolResult(idToken, text, isError: found.Count == 0);
        }

        private string HandleGetObjectTypeSchema(string idToken, string json)
        {
            string argsJson = JsonHelpers.ExtractToolArgumentsObject(json);
            string objectType = JsonHelpers.ExtractArgString(argsJson, "objectType", "type");

            if (string.IsNullOrEmpty(objectType))
                return JsonHelpers.BuildToolResult(idToken,
                    "Parameter 'objectType' is required.", isError: true);

            if (!_bridge.IsAvailable())
                return JsonHelpers.BuildToolResult(idToken,
                    "MetaModel bridge is not available. Check that the active D365FO configuration points to an extracted PackagesLocalDirectory.",
                    isError: true);

            string bridgeResponse = _bridge.Call("get_object_type_schema", argsJson);
            bool isSuccess = ReadBool(bridgeResponse, "success");
            string message = JsonHelpers.ExtractJsonString(bridgeResponse, "message");
            if (!isSuccess)
                return JsonHelpers.BuildToolResult(idToken, message ?? "Schema generation failed.", isError: true);

            string resolvedType = JsonHelpers.ExtractJsonString(bridgeResponse, "objectType") ?? objectType;
            string schemaObj = JsonHelpers.ExtractNestedObject(bridgeResponse, "schema");
            var sb = new StringBuilder();
            sb.AppendLine("ObjectType: " + resolvedType);
            if (!string.IsNullOrEmpty(message))
                sb.AppendLine(message);
            if (!string.IsNullOrEmpty(schemaObj))
            {
                sb.AppendLine();
                sb.AppendLine("=== Schema ($defs / oneOf) ===");
                sb.AppendLine(schemaObj);
            }
            return JsonHelpers.BuildToolResult(idToken, sb.ToString().TrimEnd());
        }

        private static void AppendArrayField(StringBuilder sb, string json, string arrayKey,
            params string[] fields)
        {
            // Simple heuristic: check if the array key exists and has content
            string marker = "\"" + arrayKey + "\":[";
            int idx = json.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) return;

            // Find closing bracket
            int start = idx + marker.Length;
            if (start >= json.Length || json[start] == ']') return;

            // Extract items by parsing simple JSON objects
            int depth = 1;
            int pos = start;
            while (pos < json.Length && depth > 0)
            {
                if (json[pos] == '[') depth++;
                if (json[pos] == ']') depth--;
                pos++;
            }
            if (pos <= start) return;

            string arrayContent = json.Substring(start, pos - start - 1);

            // Parse each object in the array
            int objStart = arrayContent.IndexOf('{');
            int count = 0;
            while (objStart >= 0 && count < 200)
            {
                int objEnd = arrayContent.IndexOf('}', objStart);
                if (objEnd < 0) break;
                string obj = arrayContent.Substring(objStart, objEnd - objStart + 1);

                var line = new StringBuilder();
                foreach (string field in fields)
                {
                    if (field == "isCustom")
                    {
                        // A boolean, not a string: mark only your own models, so long lists stay short.
                        if (JsonHelpers.ExtractJsonValueToken(obj, field) == "true")
                            line.Append(" | custom (editable)");
                        continue;
                    }
                    string val = JsonHelpers.ExtractJsonString(obj, field);
                    if (val != null)
                    {
                        if (line.Length > 0) line.Append(" | ");
                        line.Append(field + "=" + val);
                    }
                }
                if (line.Length > 0)
                    sb.AppendLine("  " + line);

                objStart = arrayContent.IndexOf('{', objEnd);
                count++;
            }
        }

        /// <summary>
        /// Extracts typed metadata (properties, enumValues, fields, indexes, etc.)
        /// from the bridge JSON response and formats them for display.
        /// The output uses the same JSON parameter names that xpp_create_object and
        /// xpp_update_object accept, enabling round-trip usage.
        /// </summary>
        private static void AppendTypedMetadata(StringBuilder sb, string json)
        {
            // Properties (JSON object): the object's own, never a nested "properties" (data sources, control modifications)
            string propsObj = ExtractTopLevelObject(json, "properties");
            if (!string.IsNullOrEmpty(propsObj) && propsObj != "{}")
            {
                sb.AppendLine("\n=== Properties (use in \"properties\" parameter) ===");
                sb.AppendLine(propsObj);
            }

            // Enum Values
            AppendJsonArray(sb, json, "enumValues", "Enum Values");
            // Fields
            AppendJsonArray(sb, json, "fields", "Fields");
            // Indexes
            AppendJsonArray(sb, json, "indexes", "Indexes");
            // Field Groups
            AppendJsonArray(sb, json, "fieldGroups", "Field Groups");
            // Relations
            AppendJsonArray(sb, json, "relations", "Relations");
            // Entry Points
            AppendJsonArray(sb, json, "entryPoints", "Entry Points");
            // Query Data Sources
            AppendJsonArray(sb, json, "dataSources", "Data Sources");
            AppendJsonArray(sb, json, "entityFields", "Entity fields (name, dataSource, dataField)");
            AppendJsonArray(sb, json, "keys", "Keys");
            AppendJsonArray(sb, json, "ranges", "Ranges");
            AppendJsonArray(sb, json, "tables", "Tables");
            AppendJsonArray(sb, json, "fieldModifications", "Field modifications");
            // EDT references (lookups and validation): table references are written by the tools; legacy relations are read only
            AppendJsonArray(sb, json, "tableReferences", "Table references: lookup and validation of fields typed with this EDT (write with typedMetadata TableReferences)", inputKey: false);
            AppendJsonArray(sb, json, "legacyEdtRelations", "Legacy EDT relations (older EDTs; read only: write TableReferences instead)", inputKey: false);
            // Form extension controls
            AppendJsonArray(sb, json, "controls", "Controls");
            AppendJsonArray(sb, json, "controlModifications", "Control Modifications");
        }

        /// <summary>The value of a top-level key of a JSON object when it is an object; null when the key is absent at depth 1.</summary>
        private static string ExtractTopLevelObject(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string marker = "\"" + key + "\":";
            int depth = 0; bool inStr = false; bool esc = false;
            for (int i = 0; i < json.Length - marker.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (!inStr && depth == 1 && c == '"' && string.CompareOrdinal(json, i, marker, 0, marker.Length) == 0)
                {
                    int start = i + marker.Length;
                    while (start < json.Length && char.IsWhiteSpace(json[start])) start++;
                    return start < json.Length && json[start] == '{' ? JsonHelpers.ExtractNestedObject(json.Substring(i), key) : null;
                }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{' || c == '[') depth++;
                if (c == '}' || c == ']') depth--;
            }
            return null;
        }

        private static void AppendJsonArray(StringBuilder sb, string json, string key, string label, bool inputKey = true)
        {
            string marker = "\"" + key + "\":[";

            // Find the marker only at the top level of the JSON object (depth <= 1)
            // to avoid matching nested arrays with the same key name (e.g. "fields"
            // inside index or fieldGroup objects).
            int idx = -1;
            {
                int d = 0; bool inS = false; bool es = false;
                for (int i = 0; i < json.Length - marker.Length; i++)
                {
                    char c = json[i];
                    if (es) { es = false; continue; }
                    if (c == '\\') { es = true; continue; }

                    // Check for marker BEFORE toggling string state, so that the
                    // opening quote of a JSON key at the top level is matched.
                    if (!inS && d == 1 && c == '"'
                        && string.CompareOrdinal(json, i, marker, 0, marker.Length) == 0)
                    {
                        idx = i;
                        break;
                    }

                    if (c == '"') { inS = !inS; continue; }
                    if (inS) continue;
                    if (c == '{' || c == '[') d++;
                    if (c == '}' || c == ']') d--;
                }
            }
            if (idx < 0) return;

            // Find the full array including brackets
            int arrStart = idx + marker.Length - 1; // position of [
            int depth = 0; bool inStr = false; bool esc = false; int arrEnd = -1;
            for (int i = arrStart; i < json.Length; i++)
            {
                char c = json[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '[') depth++;
                if (c == ']') { depth--; if (depth == 0) { arrEnd = i; break; } }
            }
            if (arrEnd < 0 || arrEnd == arrStart + 1) return; // empty array

            string arrayJson = json.Substring(arrStart, arrEnd - arrStart + 1);
            sb.AppendLine("\n=== " + label + (inputKey ? " (use in \"" + key + "\" parameter)" : "") + " ===");
            sb.AppendLine(arrayJson);
        }
    }
}
