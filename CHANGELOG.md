# Changelog

Release notes of F&O Studio for VS Code. They are generated from the "What's new" sections of [docs/FEATURES.md](https://github.com/nazmolla/xpp-vscode/blob/HEAD/docs/FEATURES.md); edit them there.

## 0.24

### 0.24.0

**Import Task Recording, platform change checks, cleaner builds.**
- **Import Task Recording:** like Visual Studio's Dynamics 365 > Import Task Recording, a Task Recorder developer recording (`.xml`) or an RSAT/LCS package (`.axtr`) becomes a SysTest class that replays the process through the FormAdaptors. F&O Studio runs Microsoft's own generator from your installation (no Visual Studio needed), offers Merge or Rename when the class exists, lists the FormAdaptor packages your model doesn't reference yet and adds them on request. Agents use `xpp_import_task_recording`.
- **Platform changes in upgrade readiness:** Find Deprecations and Check Conformance also report code hit by breaking platform changes from Microsoft's update notes (for example `client`/`server` method modifiers, aggregates in `update_recordset`), with the fix; the safe ones are fixed by Fix Safe Issues.
- **Index fields without a column:** Check Conformance flags indexes on table fields with no database column (the build fails with IndexCannotContainVirtualField).
- **TODO comments in builds:** new setting `xpp.build.todoComments` leaves TODO comments out of the build messages (compilers 10.0.48 and later).

## 0.23

### 0.23.5

**Module sync on UDE deploys, agents create models, nested form control code.**
- **Deploy with a module sync ([#23](https://github.com/nazmolla/xpp-vscode/issues/23)):** a UDE's setup (`Setup.exe -syncmode partiallist`) fails with a FormatException on any module list, so a deploy with `dbSync: "Module"` now runs a full database sync, like **Synchronize Database** already did. The log says so.
- **Agents can create models:** the new `xpp_create_model` tool creates a custom model in its own package, with the Create Model wizard's defaults (layer USR; references ApplicationPlatform, ApplicationFoundation, ApplicationSuite).
- **Code on nested form controls:** reading a form lists each data source, field and control method with its node (`Controls/Company: public boolean modified()`), and `methodNames` takes `Controls/<Control>.<method>` or a node alone. Methods can be added to controls at any depth, by name or by full path (`Controls/Tab/TabPage/MyButton`).

### 0.23.4

**Module database sync on package deployment.**
- Deploying with `dbSync: "Module"` now includes the deployed module names in both the Dataverse package and package definition, so UDE database sync jobs receive the module list ([#23](https://github.com/nazmolla/xpp-vscode/issues/23)).

### 0.23.3

**Agent checkpoints for the Claude plugin.**
- The agent's MCP server now also serves checkpoint listing and revert, so the F&O Studio plugin for Claude can show and revert an agent session from the chat (after the user confirms). In VS Code nothing changes: Copilot agents still can't revert on their own; you revert from the Copilot Activity view.

### 0.23.2

**Read-only server mode (for the Claude plugin).**
- `XppVsCode.Server.exe --read-only` hides and refuses every tool and action that changes metadata, labels, the project or build output (37 of 47 tools stay). The VS Code extension doesn't use it; the F&O Studio plugin for Claude starts in it by default.
- Connect to Environment's shared setup code takes an option to leave Visual Studio's active configuration unchanged (used by the Claude plugin, which keeps its own).

### 0.23.1

**Smaller agent instructions, faster first code search.**
- **Agent instructions cut from 13k to 1.6k tokens:** the instructions F&O Studio sends with every Copilot request now hold only the core rules and an index of guide topics; the rest moved into the guide, which agents load by topic (`xpp_get_guide`). Together with tool search this leaves more context for your work and keeps models with a 200K context window working alongside other MCP servers.
- **Code search pre-index:** after the metadata loads, the server fills the code search cache of Microsoft's models in the background (one server at a time, a few minutes once per version). The first searches no longer stop at the time limit; a search that finds its matches answers in well under a second, a full scan of a large model in seconds.

### 0.23.0

**Computed columns and virtual fields, tool search, and metadata read only through the API.**
- **Computed columns and virtual fields:** views and data entities get the same checks as Microsoft's objects (6,122 standard computed-column methods surveyed). A computed column's method must exist, be static and return the SQL expression as a string; extensions reference it as `Class::method`. A virtual field without `postLoad` gets a warning. Reading a view or entity shows each field's kind and method, and saving a read entity back no longer turns virtual fields into computed columns. A new guide topic (`xpp_get_guide('computed columns')`) explains when to use which and how to write them, and **Performance Analysis** flags virtual fields on public and data management entities that could be computed columns.
- **Field groups with display methods ([#22](https://github.com/nazmolla/xpp-vscode/issues/22)):** a table field group may list display and edit methods (on the table, its base tables or a Chain of Command class), as standard field groups do. Members already stored in a group no longer block unrelated changes such as adding an index.
- **Tool search:** the agent's tool list now carries each tool's name and summary (16 KB instead of 132 KB of context); the agent loads the rules and inputs of the tools it uses with the new `xpp_get_tool_schema`. Set `xpp.mcp.toolList` to `full` for the old list.
- **Metadata read only through the API:** the last places that read AOT XML files (model listing, code search, extension index, security analysis, BI planning, project export and import) now use the metadata API. Code search across all models is much faster once its source cache is filled.
- **Model conformance:** **Check Model Conformance** and **Fix Safe Issues** check and fix the whole model in time-limited steps. A precision design's style template may be a table or list style template, and assembly reference identities are a warning, as in standard references.

## 0.22

### 0.22.0

**Copilot creates metadata the way Microsoft builds it.**
An audit compared what the agent tools create for all 77 metadata types (everything but classes) with Microsoft's own objects. Many objects were accepted, validated and even compiled, yet differed from every standard object of their type: some broke Visual Studio's designer or the AOS at run time ([#21](https://github.com/nazmolla/xpp-vscode/issues/21)). Defaults, validation and guidance now follow the standard objects, rule by rule.
- **Security ([#21](https://github.com/nazmolla/xpp-vscode/issues/21)):** a privilege no longer grants Invoke alone on an action menu item. Without a grant, display and output items get Read, action items Read for View privileges and Correct, Create, Delete, Read, Update otherwise, service operations all six. Invoke alone, empty grants and Deny mixed with Allow are refused. "Maintain" includes Correct, as in standard privileges. **Analyze Security** no longer recommends Invoke and reports grants that no standard privilege uses.
- **Menu items:** licenses are limited to the values standard menu items use (Project, Finance, SCM, HR, Commerce and Functional are refused) and new items get Universal / Enterprise. Output items take a class or an SSRS report (with its design), action items need an object with `main`, and setting the `*Permissions` properties gets a warning. Menus, menu extensions and tiles are checked too.
- **Enums, EDTs, tables:** extensible enums keep distinct values. Relations get cardinality and relationship type, and RecId and key relations become foreign-key relations. AutoIdentification keeps AutoPopulate, enum fields get their EnumType, and fields added to a standard field group go into a field group extension.
- **Extensions:** the properties an extension may change follow Microsoft's documented lists for every type (for example, a table extension can no longer change TableGroup or SaveDataPerCompany). EDT size and decimals follow the base EDT.
- **Data entities:** a public entity with data management gets its staging table, built like standard staging tables. Duplicate public names are refused.
- **Forms:** `Pattern` in create or update applies the pattern. RecId references get reference groups, and pattern data sources get the standard settings. Quick filters, parts and cues are checked.
- **Workflow, services, reports:** approvals disable Deny and need menu items for enabled outcomes. Workflow classes must extend or implement what the framework expects, service operations must be public instance methods, and service groups deploy automatically. A report design is refused until its contract class is built. Assembly references read the real assembly version, and event subscriptions that can't be saved are refused with how to subscribe in code.
- **Validation you can trust:** correct views, entities and queries are no longer reported as failed. Microsoft's validator results that mean an object doesn't work block the save, and `xpp_validate_object` reports them. Unknown input keys are refused with the keys allowed there, and every key the tools accept is documented.
- **Check Model Conformance:** checks the objects of a model created with earlier versions against the same rules, lists what differs and fixes the safe cases on request. Also a step of the **Pre-Deploy Checklist** and the `xpp_check_conformance` agent tool. Calls stop after a time budget (45 s with Microsoft's validators) and return `continueAfter` to resume, so large models no longer time out.
- **Foreign keys and lookups:** reading an EDT shows its table references, including inherited ones and the legacy relations of older EDTs (read-only; new references are written as table references). The guidance explains how EDT references, table relations, indexes, replacement keys and reference groups work together, from the standard objects. A PrimaryIndex or ClusterIndex must name an index of the table; leave it empty to use RecId.
- **Database credentials for agents:** the new `xpp_request_database_credentials` tool requests just-in-time SQL credentials after you confirm the reason and role, so `xpp_query_data` and `xpp_reconcile_data` no longer stop at "no database access".
- **Deploy and DB sync:** a database sync failing with "FailedDependency" now shows the operation log's errors. Deploys no longer send a module list (the environment's setup failed on it), and deploy, sync and test runs refuse to start while the environment is busy. Agents can check first with the new `xpp_environment_status` tool.

## 0.21

### 0.21.3

**Switch Account, to recover from signing in with the wrong account.**
- **F&O Studio: Switch Account** (environment menu, Environment group of the Dynamics 365 view, Command Palette) shows VS Code's account picker, with your other accounts and **Sign in to another account**. The account you pick becomes the one F&O Studio uses from then on. Before, VS Code silently reused the first account you picked, and the only way out was through VS Code's Accounts menu.
- When signing in or connecting fails because of the account (the user isn't in the environment or the tenant, access denied, sign-in cancelled), the error names the account that was used and offers **Use Another Account**. **Connect to Environment** and **Check Environment Connection** then run again with the new account, and a failed setup in the Dynamics 365 view has a **Use Another Account…** entry next to **Retry**.
- The environment's status bar tooltip and **Check Environment Connection** show which account F&O Studio is signed in with.

### 0.21.2

**Any SQL Server for the cross-reference database.**
- **Connect to Environment** no longer requires LocalDB. As in Visual Studio, any SQL Server on the machine works: the one the configuration already uses, LocalDB, or any installed instance, whether a full edition (default instance) or a named one such as `SQLEXPRESS` from SQL Server Express's Basic setup. Before, a machine with SQL Server Express but without LocalDB failed with "Unable to locate a Local Database Runtime installation". The configuration records the server that was used, and the instance's service account gets access to the backup and data files.
- **Check Prerequisites** accepts any of them and offers to install LocalDB only when no SQL Server answers.

### 0.21.1

**Connect to Environment installs missing prerequisites.**
- On a machine that isn't set up for development, **Connect to Environment** first checks everything it needs: Windows 10 1803 or later (64-bit), Windows `tar`, .NET Framework 4.8, SQL Server Express LocalDB and 16 GB of free disk space. It lists what's missing, asks once, then downloads Microsoft's installers and installs them. LocalDB comes from the SQL Server 2025 Express installer, which downloads only the LocalDB package (about 60 MB). Windows asks for administrator permission, and each installer's Microsoft signature is checked before it runs. A LocalDB that is installed but not running is created and started without administrator rights.
- **Check Prerequisites** (Environment group of the Dynamics 365 view, environment menu, Command Palette) runs the same check on its own.

### 0.21.0

**Incremental custom form editing, model ownership & friend packages, and full metadata coverage across all 78 element and extension types.**
- **Incremental custom form editing ([#19](https://github.com/nazmolla/xpp-vscode/issues/19)):** `xpp_create_object` and `xpp_update_object` on `AxForm` now edit custom forms step by step without replacing the whole `Design.Controls` tree — adding, updating, reparenting and removing controls (`controls`, `updateControls`, `removeControls`), adding, updating and removing data sources and form parts (`dataSources`, `updateDataSources`, `removeDataSources`, `parts`, `removeParts`), and adding or removing nested X++ methods on controls, data sources and data fields (`nodeMethods`, `removeNodeMethods`). Moving controls into a newly created container and removing the old container works in a single atomic request on both `AxForm` and `AxFormExtension`. Design properties (`Caption`, `Label` → `Design.Caption`, `Pattern`, `Style`, `TitleDataSource`, `DataSource`) route automatically to `Design`, and `Design.Controls: []` refuses accidental full-tree wipes.
- **Model ownership & friend packages (`InternalsVisibleTo`):** Copilot is now refused when attempting to create an extension, Chain of Command class or non-delegate event handler on an element owned by the same model (`ModelInfo.Name`), receiving the exact direct-edit call instead; VS Code's **Create Extension**, **Create Code Extension** and **Copy Event Handler** commands show a modal warning defaulting to opening the base element while allowing explicit confirmation. Changes targeting another custom model evaluate model descriptions, architectural profiles (`xpp_get_model_info`), friend-package visibility and package reference cycles (`ownershipChoice` + `ownershipReason`), automatically adding missing `ModuleReferences` when extending and routing created items to the matching `.rnrproj` in multi-project workspaces. **Create Model** and **Update Model** now edit model descriptions and **Friend packages (`InternalsVisibleTo`)**.
- **All 78 authorable element and extension types:** Dedicated per-type handlers, Visual Studio-faithful templates, reference checks and in-memory platform validator execution now cover all **60** root element types and all **18** metadata extension types (adding maps, table collections, form/info parts, cues and cue groups, composite queries, workflow tasks, automated tasks and all four workflow assignment/due-date providers, KPIs, aggregate measurements, dimensions, entities and calculated measure templates, configuration key groups, license codes, direct access permissions, macros, resources, assembly references, event subscriptions, skills, report layout/style templates, embedded images, external data sources, label file extensions and all 10 previously missing extension types). Application Explorer offers **Create Extension** across all 18 extension types.
- **Strict pre-save validation & compact `$defs` / `oneOf` schemas:** Every create and update validates top-level keys, `properties`, polymorphic `$type` / `Type` sub-objects, enum values, cross-element references and Microsoft's metadata validators in memory before writing to disk, so invalid requests never leave partial files behind. `xpp_get_object_type_schema` now returns compact recursive `$defs` / `oneOf` schemas plus each type's `writeContract` without internal compiler AST bloat.

## 0.20

### 0.20.0

**Extensible data security (XDS) policies, typed custom controls and native tree previews.**
- **XDS policies (`AxSecurityPolicy`):** create and update them with `xpp_create_object` / `xpp_update_object` or **New Element**, through the metadata API. The primary table, query, role and every constrained table's relation are checked before anything is saved; constrained tables and expressions keep their concrete type, nested up to four levels. New Element creates a policy disabled. Review the policy and test effective access in a non-production environment before you enable or deploy it.
- **Custom controls:** form controls of type Custom take typed extension properties (`extensionPropertyTypes`, a `CompilerBaseType` per property) and extension components (`extensionComponents`), and `xpp_get_form_layout` shows each custom control's extension and properties. A new JavaScript-backed control is a last resort; its HTML, JavaScript and CSS resources are created manually by the developer, and the agents describe what they must contain instead of writing them.
- **Form preview:** native tree controls show a sample hierarchy (not live data) instead of a grid, and custom controls are labelled with their extension. Scripts are never run in the preview.
- **BI security drafts** list matching XDS policies with nested constrained entities, context and operation; they are still listed for review, not translated.
- **Export Project** takes a resource's content from the path its descriptor names, and reports a missing or unsafe path instead of leaving the file out.

## 0.19

### 0.19.1

**Fixes to the BI tools' output (semantic model, row-level security, starter views, reconciliation) and to deploy, MCP launch and configuration handling.** Generated TMDL and SQL are now tested with Microsoft's own TMDL and T-SQL parsers.
- **Row-level security (security fix):** the 0.19.0 Fabric SQL predicate didn't filter on the requested roles, so any enabled user whose role assignment had no company restriction (for example System user) could see every company. Access now requires an enabled, currently valid assignment of a requested role (or of a role that contains it), with no organization restriction or restricted to that company (`SECURITYUSERROLECONDITION`, the rule standard F&O code uses). Baseline roles get a warning, and the script is valid T-SQL that can be re-run. Regenerate any 0.19.0 RLS script.
- **Power BI roles:** `xpp_draft_bi_security` now also generates the hidden `Security User Company` bridge table and its SQL view, and each role filters every per-company table by the companies of that role. Pass the same tables, `language` and `mode` as the semantic model; *Draft BI Row-Level Security…* can save the files into the model folder. Object-level security isn't generated.
- **Semantic model:** relationships refer to the columns' business names, so the model loads. A target that isn't unique (a per-company natural key) is many-to-many, composite and fixed-value relations are emitted inactive on their first field, and a second filter path is inactive; the summary lists them. No `relationships.tmdl` file when there are none, no enum import tables in a Direct Lake model, RecId is the only key column, and the columns relations use are always included.
- **Starter entity views (`xpp_plan_fabric_link`):** joins come from the entity's data source relations, with `DATAAREAID` between per-company tables, exists joins as `EXISTS`, every mapped field, and quoted names. A join that can't be resolved is `ON 1 = 0` with a TODO instead of a row-multiplying `ON 1 = 1`.
- **Reconciliation:** a query that returns NULL or no rows fails the check instead of counting as 0, more than 50 checks are refused instead of silently cut, cancelling stops the run, and the confirmation lists every query.
- **Data dictionary and ERD:** the primary key of a per-company table includes `DataAreaId`. *Copy SQL Join* joins `DATAAREAID` only between per-company tables and filters a `@dataAreaId` variable instead of `'usmf'`.
- **Faster:** describing tables is about twice as fast (enums, types and extensions are read once per request).
- **`xpp_deploy`:** the confirmation now describes what runs: on a local AOS, a full SyncEngine sync and no upload; the packages actually chosen. `syncOnly` with `dbSync: "None"` is refused instead of running a module sync.
- **Other fixes:** VS Code Insiders gets its own MCP server junction (it no longer flips Stable's), a configuration file read mid-write no longer stops F&O Studio from noticing later changes, report parameters are no longer shared between datasets of different data providers, saved TMDL file paths can't leave the chosen folder, an agent's project choice survives a reload, runtime links of reference folders with the same name no longer collide, and the label conflict message says when only the comment differs.

### 0.19.0

**BI, Analytics & Microsoft Fabric / Synapse Link suite (6 new MCP tools, `xpp_reconcile_data`, UI commands, and the `F&O BI & Fabric Analyst` agent).**
- **Data lineage & data questions (`xpp_describe_data_model`, `F&O BI & Fabric Analyst` agent):** answer *"where does this number come from?"* in one call with effective fields (base + table extensions with custom origin), localized business labels and HelpText, enum value/label maps (`GlobalOptionsetMetadata` guidance), `Extends` table inheritance chains, Microsoft Fabric/Synapse Link `AllowRowVersionChangeTracking` eligibility (including the 19 documented kernel tables), relations and top X++ writers. ERD and Browse Data panels also add **Copy SQL Join**, **Data Dictionary…**, and **Trace Origin** actions.
- **Fabric Link & Synapse Link planner (`xpp_plan_fabric_link`, *Plan Fabric / Synapse Link…*):** table-first planning for Link to Microsoft Fabric (Delta Parquet / OneLake) and Azure Synapse Link for Dataverse—resolves physical tables from tables, entities, forms, Entity Store measurements or models, includes all `Extends` ancestor base tables required for inheritance, lists custom extension fields, checks Row Version Change Tracking eligibility (`Ready`, `NeedsExtension`, `Ineligible`, `Kernel24h`), and emits starter Lakehouse/Warehouse SQL views.
- **BYOD & Entity Store migration assessor (`xpp_assess_bi_migration`, *Assess BYOD & Entity Store Migration…*):** keeps the two F&O pathways strictly separate—**Track A (BYOD Data Entities, `AxDataEntityView`)** and **Track B (Entity Store / Power BI Embedded, `AxAggregateMeasurement` / `AxAggregateDimension`)**—with complexity/effort heuristics, deduplicated Fabric Link physical table lists, Markdown/CSV output, and optional live AxDB verification queries (`DMFDEFINITIONGROUPENTITY`, `BIMEASUREMENT`).
- **Semantic model generator in PBIP/TMDL (`xpp_generate_semantic_model`, *Generate Semantic Model (TMDL)…*):** generates standard PBIP/TMDL files (`database.tmdl`, `model.tmdl`, `expressions.tmdl`, `relationships.tmdl`, `tables/*.tmdl`) with Fact/Dimension classification from `TableGroup`, localized business names, `Company` (`DATAAREA`) dimension, enum lookup tables, Direct Lake or Import partitions, and handoff guidance for Microsoft's **Power BI Authoring MCP** (`@microsoft/powerbi-modeling-mcp`).
- **Measure reconciliation engine (`xpp_reconcile_data` / `xppReconcileData`, *Run Reconciliation Suite…*):** compares Power BI / Fabric / DAX measure values against authoritative read-only AxDB `SELECT` queries (rolled back, user-confirmed) and diagnoses F&O-specific variance causes (`DATAAREAID`, 1:N join fan-out, `AmountCur` vs `AmountMST`, UTC timezone cutoffs, `ValidTimeState`, Fabric Link `IsDelete`/duplicates).
- **Security & handover (`xpp_draft_bi_security`, `xpp_generate_data_dictionary`, *Draft BI Row-Level Security…*, *Export Data Dictionary…*):** drafts Power BI TMDL roles and Fabric Warehouse `CREATE SECURITY POLICY` RLS from F&O roles and synced kernel security tables, and exports localized Markdown/CSV reporting data dictionaries. XDS policies are listed for review, not translated; review and test the draft before use.

## 0.18

### 0.18.8

**SSRS RDL bare label detection and auto-normalization (`=Labels!@...`).**
- `xpp_set_report_design` automatically normalizes bare D365FO label IDs (`@SYS...`, `@File:Id`) inside `<TextRun><Value>` to `=Labels!@...` so `reportsc` compiles them as localized label expressions instead of literal strings.
- `xpp_get_report_design` and `xpp_render_report` now warn on bare label IDs in existing RDL designs and render them literally in local preview (matching D365FO SSRS instead of masking the issue).

### 0.18.7

**Existing Copilot chat sessions pick up upgraded MCP server binaries automatically.**
- F&O Studio now launches the MCP server through a stable, non-versioned path (`%LOCALAPPDATA%\FnOStudio\mcp\current\XppVsCode.Server.exe`, a directory junction updated on activation to the active extension's `server\bin`). Long-lived Copilot chat sessions that pin the MCP command path now automatically run the latest server after an extension upgrade instead of staying stuck on an older extension folder.

### 0.18.6

**MCP server restarts and refreshes tool schemas automatically on extension upgrade.**
- `McpStdioServerDefinition.version` now uses the installed extension version (and executable path) instead of a fixed `0.1.0`, so VS Code automatically restarts the F&O Studio MCP server and refreshes tool schemas after an upgrade instead of keeping an older cached server running. The server also reports its real build version in `initialize.serverInfo.version`.

### 0.18.5

**`xpp_create_label` can update existing labels and translations.**
- `xpp_create_label` now accepts `overwrite: true` to update existing label texts and comments in place (in one read/write per language file via `LabelStore.UpsertMany`, preserving ID sort order and untouched comments) instead of failing on existing label IDs. When `overwrite` is omitted (`false`), the error message tells the agent to pass `overwrite=true`, and the tool and system prompt instruct agents never to edit `.label.txt` files directly.

### 0.18.4

**SSRS report parameter binding, menu extension submenus, and parameter/dimension guidance.**
- **SSRS report dataset parameter bindings:** `xpp_create_object` and `xpp_update_object` on `AxReport` automatically populate and bind empty `ReportDataProvider`/`Query` dataset parameters from the data source (reusing existing `<DataSet>_<Param>` entries in `DefaultParameterGroup` without duplicating them) so `reportsc` emits `<QueryParameters>` and D365FO does not show contract parameters twice in the report dialog. `set_report_dataset_query` also reuses dataset-prefixed report parameters and removes stale ones on refresh, and `xpp_get_report_design` / `xpp_set_report_design` display dataset parameter bindings and warn on any unbound or missing contract parameters.
- **Submenus in menu extensions:** `xpp_create_object` and `xpp_update_object` on `AxMenuExtension` accept `elementType: "SubMenu"` with `label` and nested `elements`, allow referencing an extension-defined submenu via `parent`, and cleanly move previously flat items into a submenu without leaving duplicate top-level entries.
- **Agent guidance:** added the standard D365FO find-or-create pattern for parameter tables/forms (`ParametersKey`, `Company::createParameter`, `find()` in `init()` before `super()`, `delete()` throwing `@SYS23721`) and dynamic `DimensionAttribute` lookup guidance for financial dimension pickers.

### 0.18.3

**Agent UDE deploy & database sync; projects open in the current workspace; reports start from auto designs.**
- **Copilot can deploy and sync on unified developer environments (`xppDeploy` / `xpp_deploy`).** After building locally with `xpp_build`, an agent can upload your built custom package(s) (with C# references and portable PDBs) to the connected UDE and run `Module`, `Full` or `None` database synchronization — or standalone database sync (`syncOnly=true`) — right from Chat, after your confirmation, before running `xppRunTests` or verifying in the live app.
- Opening or creating a D365FO project now loads it directly in the current VS Code window instead of opening a second VS Code instance, keeping your open repository, editors and running chat sessions intact. Closing a project clears the active D365FO project without closing your folder.
- Copilot and the VS Code UI stay in sync on the active project: when an agent selects a project with `xpp_select_project`, the D365FO Project view and status bar load it immediately, and switching or closing a project in the UI updates the running MCP server on the next call without a restart. `xpp_select_project` also discovers `.rnrproj` files inside the open workspace folders.
- New tabular and list SSRS reports start from an auto design: `xpp_set_report_design` accepts `dataSource` (populating dataset fields, captions and all `AX_*` and contract parameters with Microsoft's schema analyzer) and builds the auto design (`ReportLayoutStyleTemplate`, report header, company name, page numbers, run timestamp and table/list) before generating the precision design with `fromAutoDesign`. The Report Designer offers **Generate from dataset (with header & company)…** when a report has datasets and no design yet, renders D365FO header and formatted field expressions cleanly instead of `«Expr»`, aligns merged `ColSpan` rows accurately, and saves RDL 2016 number/date formats on `TextRun`.

### 0.18.2

**Opening a project no longer breaks Copilot or ends its session.**
- The workspace F&O Studio makes for a project is now saved in `%LOCALAPPDATA%\FnOStudio\workspaces`. Before, it was in VS Code's own user data folder, where VS Code doesn't give the workspace's folders normal file paths, and every Copilot request in that window failed ("Failed to load allowed model policy file /vscode-userdata/..."). A window still on such a workspace reopens the project from the new location, with the folders and settings you added.
- Opening or creating a project (also when an agent does it) opens it in a new window when this window already has a folder or workspace open. Replacing the window's workspace restarted VS Code's extensions and ended every chat and agent session in it. An empty window is still reused.

### 0.18.1

**Several configurations for one environment.**
- An environment is now one entry however many configurations it has: configurations are grouped by their Finance and Operations URL, not their file name, so a configuration Visual Studio made for a repository (`MyRepo___10.0.x.json`) no longer shows as a separate environment.
- **Select Configuration…** (environment menu in the Dynamics 365 view, status bar, Command Palette) picks the configuration for this workspace. Without a choice F&O Studio uses Visual Studio's active configuration when it belongs to the environment, else the environment's own. A deleted choice, or one of another environment, falls back the same way, and a newer version of the chosen configuration is picked up after a metadata update. Switching restarts the trees, code intelligence and the agent tools on the new configuration.
- **New Configuration…** copies the environment's configuration with its own models folder and runtime links, sharing the cross-reference database by default, for this workspace only or also as Visual Studio's active configuration. Every member Visual Studio needs is written; existing files are never changed.
- Connecting again or updating the metadata keeps each configuration's own models folder, gives each configuration of the environment its own runtime links, and leaves Visual Studio's active configuration alone when it is already one of this environment's. The tooltip of the environment shows the configuration and its models folder.
- The X++ servers and the agent tools (MCP server) restart when the active configuration changes outside F&O Studio: its file is edited (for example `ModelStoreFolder`), or Visual Studio makes another configuration of the environment the active one (picked up when the window gets focus). Before, the agent tools kept using the old custom folder until VS Code restarted.

### 0.18.0

**Forms from patterns (templates): the controls a pattern requires are created for you.**
- **New Form from Pattern…** (Dynamics 365 view > Create, New Element > Form from pattern): pick a name, one of the 34 form patterns (Simple List, Simple List and Details, Details Master, Details Transaction, List Page, Table of Contents, Dialog, workspaces and more) and a table. Every control the pattern requires is created from Microsoft's pattern definitions, nested patterns included, such as the quick filter of a Simple List, already pointed at its grid. The property values the pattern requires are set too. Then you pick the fields or field groups for each grid, tab page or group. The new form passes the build's pattern check.
- **Apply Form Pattern…** (right-click one of your forms, or the element designer's `…` menu) does the same on an existing form. It keeps the form's controls and adds only what is missing, and it shows the changes before saving. Run it with the form's own pattern to fix the controls the pattern check reports missing.
- Copilot uses the same engine through the new tool `xpp_apply_form_pattern` (list the patterns, preview the controls and field slots, apply with field bindings). The F&O Developer agent creates new forms this way.

## 0.17

### 0.17.3

**Copilot can create forms with quick filters and every other control type.**
- Quick filters work: `xpp_create_object` and `xpp_update_object` accept a form control with `Type: "Custom"` and a `FormControlExtension` (for example `QuickFilterControl`), so SimpleList and other pattern forms that need a quick filter build without errors ([#18](https://github.com/nazmolla/xpp-vscode/issues/18)).
- Every form control type that has a metadata class is accepted (`DropDialogButton`, `SegmentedEntry` and others), named by `Type` or by its class in `$type`, as before 0.17.2.
- Form extensions can add a quick filter: in `controls`, use `controlType` `Custom` with `extension` and `extensionProperties`.
- The pattern guidance in `xpp_get_form_layout` shows a quick filter as `Custom(extension QuickFilterControl)`, and validation after saving no longer reports properties of typed controls as missing.
- The `typedMetadata` description now says that `Design.Controls` replaces the whole control tree.
- The Add Reference and New C# Project commands show their ellipsis again instead of a question mark.
- User documentation is now a searchable site: [nazmolla.github.io/xpp-vscode/docs](https://nazmolla.github.io/xpp-vscode/docs/).

### 0.17.2

**Copilot can create forms with typed, nested controls.**
- `xpp_create_object` now accepts form controls such as grids, action panes and bound fields in `typedMetadata`, including nested controls and their data sources and fields ([#17](https://github.com/nazmolla/xpp-vscode/issues/17)).
- Environment discovery and setup, deployment and database sync, database access and SysTest runs now use the reusable, VS Code-free `@fno-studio/core` package. Existing F&O Studio behavior is unchanged.
- The GitHub release includes a standalone server package and its SHA-256 checksum for MCP hosts outside VS Code.

### 0.17.1

**Debugging the local AOS when the C# extension is disabled.**
- Debugging a cloud-hosted or VHD environment uses the C# extension's .NET debugger. When that extension was installed but disabled, F&O Studio kept offering to install it and then asked to reload the window, again and again. It now says the extension is disabled and opens its page so you can enable it. It no longer reports an install it didn't see, and it shows the error when an install fails ([#16](https://github.com/nazmolla/xpp-vscode/issues/16)).

### 0.17.0

**SSRS reports without Visual Studio: design them yourself, or let Copilot build them from a scanned form.** Reports were the last part of F&O development that needed Visual Studio. Cheques, purchase orders, invoices and other preprinted forms can now be laid out to the millimetre, previewed, built and deployed from VS Code.

*Design it yourself, as in Visual Studio:*
- **New Element… → Report** creates an empty report and opens it; build it from scratch. **Report (wizard)** still creates the whole chain (data provider, contract, controller, menu item, privilege) when you want it.
- **The report in the element designer looks like Visual Studio's:** Datasets, Designs, Images and Parameters, with Visual Studio's property names, categories and hidden properties. Page size, margins and the other sizes are expandable rows in the Properties pane.
- **Datasets:** New → Data Set, then the **Query** property's `…` picks the source for the Data Source Type: a report data provider class and its table, a query or an enum, then the fields. The dataset's fields and parameters and the report's parameters (the hidden `AX_*` ones, the contract's, the dynamic filter) are filled in by Microsoft's own schema code, as in Visual Studio.
- **Auto designs:** New → Auto Design, **Add Data Region from Data Set…** for a table or list, then **Create Precision Design…** turns it into a precision design with Microsoft's report generator, as Visual Studio does.
- **Report Designer** for precision designs (right-click a precision design → **Open Report Designer**, or double-click it):
  - a page with rulers in mm or inches, grid, snap and zoom; move and resize with the mouse, or by 0.1 mm with `Ctrl`+arrows; align, same size, distribute;
  - textboxes, rectangles, lines, images and tablixes; fields, parameters and labels dragged from the report data;
  - warnings while you design: a body wider than the page (blank pages), items outside the body, growing textboxes that push others down, fonts D365FO doesn't render;
  - **Scan overlay** and **measure** tool: lay a scanned form under the page to place each field on preprinted stationery;
  - **Preview** with Microsoft's report engine (downloaded from nuget.org on first use, after you accept Microsoft's licence), with sample data or your own rows.
- **Build** compiles the reports (`reportsc`) into the package, as Visual Studio does, so **Deploy** puts them on the environment.

*Let Copilot build it from a scanned form:*
- **F&O Report Builder** agent: give it a scan or sample of the form (cheque, PO, invoice, preprinted stationery). It measures the scan, decides between a new report and a copy of the standard one, lists the elements it will create (only the ones needed: for a cheque, the copy of the standard cheque and one controller extension), writes the precision design to the measured positions, renders it and compares it with the scan until every field lines up, then builds.
- **New agent tools:** `xpp_get_report_design`, `xpp_set_report_design` (save a design, copy a standard report, or generate a precision design from an auto design), `xpp_render_report` (pages as images, PDF), `xpp_measure_image` (scale, deskew, boxes, rules and text positions in mm, with Windows' local OCR) and `xpp_compare_layout` (overlay of the render on the scan, offset of each field in mm).
- The F&O Report Developer agent and the development guide now cover the report data sources, extending standard reports and print management, and create only the elements a report needs.
- *Tested:* a Canadian cheque built by the agent from a scan, deployed to a UDE and printed there with **Print test**: the fields land within half a millimetre of the scan. *Not tested yet:* MICR lines on a real printer.

## 0.16

### 0.16.0

**C# projects in your solution, like Visual Studio's Solution Explorer.**
- **The project view shows the solution:** your X++ project with its **References**, the other X++ projects of the solution (**Open This Project** switches to one), and the C# projects of the solution or that your project references, with their files. Click a `.cs` file to edit it; the C# projects are folders of the project's workspace, so the C# extension gives you IntelliSense.
- **Add Reference…** to a C# project of the solution, any `.csproj`, or an assembly (`.dll`); **Remove Reference**. As in Visual Studio, this writes the reference into the `.rnrproj` and an `AxReference` into your model, through which X++ code uses the assembly's types.
- **New C# Project…** creates a .NET Framework 4.8 class library next to your X++ project, adds it to the solution and references it. It compiles against Finance and Operations' assemblies (X++ types are in `Dynamics.AX.Application`) without copying them, and finds them through the active configuration, so it builds on every developer machine.
- **Build** (and `xpp_build` for agents) builds the referenced C# projects first with MSBuild and copies what they need into your package's `bin` folder before X++ is compiled: the assemblies with their dependencies, PDB and XML files and satellite assemblies, and files marked *Copy to Output Directory*. Finance and Operations' own assemblies are never copied. **Deploy** refreshes them first, so the package carries them.
- **Debugging** loads the symbols of the assemblies your projects reference, so breakpoints in their C# code bind next to your X++ breakpoints.
- MSBuild comes from Visual Studio or the Build Tools, else from the .NET SDK; `xpp.build.msbuildPath` picks another one.
- **Packages linked into your metadata folder** with a junction or symbolic link are offered for deploy and build ([#14](https://github.com/nazmolla/xpp-vscode/issues/14)).
- **Analyze Trace** opens long traces: call trees no longer fail with "RecursionLimit exceeded", and the calls the report leaves out load when you expand a call or click **Show N more calls** ([#12](https://github.com/nazmolla/xpp-vscode/issues/12)).
- The code view, formatter and syntax colouring handle `@'...'` verbatim strings and interfaces, so the trace viewer and Go to Definition open those classes ([#11](https://github.com/nazmolla/xpp-vscode/issues/11)).
- **`@fno` is removed:** VS Code retires chat participants. Pick an F&O agent in the chat's agent picker instead (see Copilot below, [#13](https://github.com/nazmolla/xpp-vscode/issues/13)).
- **Form preview, redrawn after the web client** ([#15](https://github.com/nazmolla/xpp-vscode/issues/15)): the action pane card with its toolbar (New, Delete and the other root buttons), tabs and button groups in columns of three; menu buttons open their list; details forms open on the list and the record link opens the details view; only the first fast tab is open and the others show their summary fields; table of contents, grids, filters and fields with the web client's sizes. Width, Height, DisplayLength, multi-line text, ArrangeMethod, Columns and VisibleRows change the drawing as you edit them. Hidden controls, what extensions added and controls behind a configuration key show on request.
- **Go to Definition across X++ and C#:** from X++ to C# types and members of the referenced projects, from C# to X++ elements (`Dynamics.AX.Application`), with hover and completion of .NET types in X++.
- **Code view of classes with tab-indented methods** no longer re-indents them on save (round trip of `PurchFormLetter`, `TaxCalculation` and others).
- **Visual Studio side by side:** configurations F&O Studio writes now carry every member of Microsoft's template, so Visual Studio lists them in *Manage local XPP configurations* and loads metadata with them; existing ones are completed when the extension starts. **Check Visual Studio's FinOps Tools Version** (and a one-time prompt, only when a Visual Studio with the FinOps tools is installed) offers to install the tools that match the environment, because Visual Studio's Application Explorer does not open when they differ. F&O Studio itself never needs Visual Studio.
- The first form opened after start no longer fails with "An item with the same key has already been added".
- *Tested:* X++ calling C# and C# calling X++ (`CustTable`) build together on this machine's UDE configuration; the solution view in an extension host. *Not tested yet:* hitting a C# breakpoint on a UDE or VHD.

## 0.15

### 0.15.6

**Deploy and debug your own code like Visual Studio, on unified, VHD and cloud-hosted environments.**

*Unified developer environments (UDE):*
- **Deploy Models to Environment** uploads your packages as you built them, through the environment's Dataverse, as Visual Studio's Deploy Models to Online Environment does. Nothing is recompiled, so the environment runs the build you debug. Before, the command recompiled an empty copy of your model with pac's own compiler.
- Pick the packages to deploy (your project's package is preselected) and the database sync: None, Module (the deployed packages) or Full. Progress shows in the **X++ Deploy** output.
- **Synchronize Database** also runs through Dataverse. The Power Platform CLI (`pac`) is no longer needed for deploy or database sync.
- The `deploy` task takes `"dbSync": "None" | "Module" | "Full"`; `Incremental` (which needed an argument file with pac) now runs a Module sync.
- Breakpoints in your own code stop after the deploy: they bind, step, show variables, and the stop shows in your code view.

*Cloud-hosted and VHD environments, like Visual Studio's F5:*
- Start debugging and F&O Studio attaches to the AOS of the runtime host type set in Visual Studio's Dynamics 365 options: the AOS site's application pool in IIS, or IIS Express. No process list to pick from. To debug the batch service, set `"processName": "Batch.exe"`.
- Breakpoints in your own code bind and stop.
- After a successful build, the AOS hosts that are running (IIS Express or the IIS application pool, and the batch service) restart so they load the new build, as Visual Studio does. The debugger detaches first. The batch service is ended and started again right away; batch tasks that were running are cut off. Turn this off with `xpp.build.restartLocalAos`.
- Stopping the debugger only detaches; the AOS keeps running.
- PackagesLocalDirectory and the AOS are found from Visual Studio's Dynamics 365 options, the batch service and the AOS web.config, on any drive.
- Needs the C# extension (its .NET debugger); F&O Studio offers to install it and waits for its debugger download.

*All environments:* the compiler writes Windows PDBs, which the VS Code debugger can't read, so every successful build converts them to portable PDBs with Microsoft's Pdb2Pdb (included). Visual Studio debugs the converted PDBs too.

*Tested on:*
- **UDE** (10.0.2790.108): deploy without a database sync, Synchronize Database (Module), then a breakpoint in a class of your own bound, stopped in the code view, stepped and showed variables and the Infolog; standard-code breakpoints as in 0.15.4–0.15.5.
- **VHD** (10.0.46, on IIS and on IIS Express): build converts the PDBs and restarts the AOS, attach without a process list, breakpoints in your own and in standard code stop, step, continue, Infolog; stopping leaves the AOS running. The new way of restarting the batch service has not been run on a VHD yet.
- **Cloud-hosted environments** use the same code path as VHD environments but have **not been tested** yet.
- Not tested yet: deploying with a Module or Full sync, several packages in one deploy, packages larger than 100 MB.

### 0.15.5

**Debugging shows your code view, and the debugger is configurable.**
- When the debugger stops in an element, it shows the X++ code view you set the breakpoint in (for example `PurchTable.xpp`), not a separate debug copy of the file.
- Configure the debugger in `.vscode/launch.json`: `justMyCode`, `additionalModules`, `symbolOptions` and `logging` (see Debugger options under Settings).

### 0.15.4

**Debugging Microsoft's code uses Visual Studio's debugger settings.**
- Breakpoints in standard code are set up the way Visual Studio sets them up: Just My Code stays on and only the module that holds the element loads symbols. Before, the environment could stop responding while the debugger was attached.
- Tip: open the form or run the code once before you start the debugger, so the breakpoint binds right away.

### 0.15.3

**The debugger never leaves the environment frozen.**
- While the debugger is stopped (at a breakpoint or after Pause), the environment's server is suspended for every user. Disconnecting, closing or reloading the window now resumes it first and only detaches, never ends it.
- A debugger left attached by a VS Code window that crashed is stopped the next time F&O Studio starts.

### 0.15.2

**Breakpoints in Microsoft's code (and in your own) bind and stop on unified developer environments.**
- A breakpoint in a standard element's code view, for example the `init` method of the PurchTable form, now binds, stops, steps and shows its variables. Before, it stayed hollow with "No symbols have been loaded for this document".
- The debug source is the element's code as the compiler numbers it (for forms, with their data source and control classes), so breakpoints land on the right line.
- The breakpoint you set in the code view shows the same state as the one the debugger binds, and breakpoints you add while debugging are picked up right away.

### 0.15.1

**Fixes from an end-to-end trial of every tool and command.**
- Run Best Practice Checks no longer fails with "line must be non-negative" (metadata findings without a line).
- Forms: `xpp_read_object` returns their data sources, and `xpp_validate_object` checks form data sources and controls correctly.
- Copilot checkpoints no longer block a change when the element's earlier state can't be saved; Revert names that element.
- Browse Table Data without database credentials asks in a dialog instead of waiting on a notification.
- New labels show their text in the designer and form preview right away.
- `xpp_read_label` accepts full references (`@SYS7149`, `@SCM:SalesStatusLabel`); model and object lists mark your own models; exact name matches come first.
- **Report Problem** on every unexpected error, and it can file the GitHub issue directly with your GitHub sign-in.
- The Kusto snippets were removed (they needed a Kusto extension); the Telemetry Queries command has the same queries.

- **Copilot agents for developers and functional consultants.** 23 agents in the Copilot agent picker, each with its own instructions and the next agent to hand off to:
  - **Developers:** F&O Developer, Code Reviewer, Support, Performance, Upgrade Reviewer, Test Engineer, Report Developer, Workflow & Events, Release Manager, Code Archaeologist.
  - **Developers and consultants:** Solution Designer, Architect, Security & License, Integration.
  - **Functional consultants:** Functional Explainer, Setup Advisor, Data Investigator, Functional Triage, Role Designer, Test Scenarios, Fit-Gap Analyst, Data Migration, Release Notes. They answer in business terms and use the live environment through the Dynamics 365 ERP MCP server or the browser.
  - When you haven't picked an agent, Copilot suggests the one that fits, or runs it for a self-contained part of the task. Agents change data, setup or metadata only after you allow it, and never in production.
- **Find Message Source for mandatory fields.** For "Field '…' must be filled in." it first lists the mandatory table fields with that label (the platform raises it when a field whose Mandatory property is Yes is empty), then code that raises it for one of those fields, and keeps code that reuses the text for other fields apart. `xpp_find_message_source` does the same for agents.

## 0.14

### 0.14.1

**Server internals and a security analysis fix.** Bridge actions, agent tools and element types are each registered once; `tools/list` comes from the same registry that serves the calls, and write checks come from each action's registration. Behaviour is unchanged (every action and tool is checked against a recorded baseline). `xpp_analyze_security` with `op=license` or `op=access` and no `objectName` now says what is missing instead of failing with an internal error.

- **New wizards:** **New Table with Form…** (key EDT, table with an alternate key and find/exist, a SimpleList form, menu item, View and Maintain privileges) and **New Data Entity…** (entity for OData and data management, staging table, privileges).
- **Rename everywhere:** rename a field of your table in the designer, or **Rename…** one of your elements in the Application Explorer. X++ code that uses it changes in the refactor preview, and the metadata of your other elements (menu items, form controls, data sources, entity fields, relations, security) follows.
- **View Dependencies:** what an element uses, from the cross-reference database. Every diagram exports Mermaid.
- **Debugger on cloud-hosted and VHD environments** (*preview*): Launch Debugger attaches to the local AOS (w3wp.exe or Batch.exe) with the C# extension's .NET debugger.
- **Export Labels… / Import Labels…** as CSV with one column per language.
- **Tasks:** `deploy` (with database sync) and `syncDatabase` next to the build tasks.
- **Analyze Performance** checks form data sources: OnlyFetchActive for grids that show few fields, and Delayed or Active data sources shown in the parent's grid instead of joined.
- **Azure DevOps:** **Link Work Item…** adds the work item to the commit message, Review My Changes lists the branch's work items, **Open Pipelines** opens Azure Pipelines or GitHub Actions.

## 0.13

### 0.13.3

**Analyze Trace on VHD environments, Copilot opens code in the editor.** Analyze Trace finds the event manifests on local VHD environments (`AosService\WebRoot\Monitoring` or the registered trace providers), or in the folder set in `xpp.trace.manifestFolder` / `manifestFolder` ([#10](https://github.com/nazmolla/xpp-vscode/issues/10)). The new `xpp_open_element` tool lets Copilot show an element in the X++ code editor or designer, at a method and line, instead of opening its XML. **Open Element…** opens the element when you press Enter before the results appear, and has its own icon.

### 0.13.2

**Build compiles label files.** LabelC now gets the label file names with their language (`Id_en-US,Id_de` instead of `Id`), so models with label files build, and Build and best practice checks find a model whose package has a different name ([#9](https://github.com/nazmolla/xpp-vscode/issues/9)).

### 0.13.1

**Analyze Trace for errors and integrations.** The trace analyzer lists every AOS and session in the trace with its user (dual-write, OData, batch, other users), finds errors and exceptions with their full X++ call stack, shows UTC times to match integration logs, and filters by AOS, session, user, method or time window (also in `xpp_analyze_trace`).

Features marked *preview* have not yet been verified on a live environment.

**Daily loop**
- **Code folding** for methods, statements, `case` blocks, comments and `// region` blocks.
- **Build Project** from an X++ editor with `Ctrl+Shift+B`. Unsaved code is saved first, and a failed build offers **Show Problems**.
- **New Element…** works like Visual Studio's Add New Item. It covers every element and extension type plus the wizards, from `+` on the project view.
- **Open Element…** (`Ctrl+Alt+O`) shows recent elements and filters by type prefix (`t:` tables, `c:` classes, `f:` forms).
- **F&O Studio panel:** Results, Infolog and Copilot Activity in one place.
  - Review My Changes, the Pre-Deploy Checklist and Upgrade Readiness show their findings in Results. Click a finding to open it; use **Run Again**, **Copy Report as Markdown** or **Export Report…**.
- **Dynamics 365 view grouped by task:** Environment, Create, Build and check, Deploy, Data, Analyze, Find, Security, Labels, Model and project, Copilot, Debug.
- **Properties grid:** filter, categories, changed values marked, a label picker that finds or creates labels, and element pickers (`Alt+Down`). **Go to Referenced Element…** replaces the separate Go to commands.
- **Browse Table Data** has a record inspector that follows relations to the related rows.
- Element and form designers, the label editor, data tabs and trace tabs come back after a restart.

**Environment and team**
- **Version drift guard** (*preview*): you get a warning when the environment runs a newer application version than the metadata on this machine.
  - **Update Metadata** downloads the new version.
  - **Clean Up Old Application Versions…** frees disk space and keeps the newest older version for Standard Code Drift.
- **Environment setup** shows its steps in the Dynamics 365 view and can retry a failed step. Switching environments no longer needs a window reload.
- **Open Team Repository…** (*preview*) clones a repository, links its packages into your metadata folder and builds them in dependency order.
- **Deployed or not:** the project's status bar item shows when the build is newer than the last deploy from this machine. Run Tests, the debugger and `xpp_run_tests` warn first and offer **Deploy First**.

**Upgrades and review**
- **Standard Code Drift of Wrapped Methods…** shows the standard methods your Chain of Command code wraps that changed between two installed versions, with a diff for each.
- **Upgrade Readiness** also reports collisions with other models' extensions: the same field, index, field group, enum value or form control, and several wrappers of one method.
- **Data entity readiness** in Analyze Performance, Review My Changes and the Pre-Deploy Checklist: public names, keys, staging fields, mandatory fields and set-based processing.
- The **Pre-Deploy Checklist** fails while Run Snippet's scratch class is still in the model.

**Create and test**
- New wizards: **New Business Event…**, **Add Number Sequence…** and **New Feature (Feature Management)…**. **Show Feature Usage** finds where a feature is checked in code.
- **Generate SysTest Class with Test Data (ATL)** builds test data (customers, vendors, items, warehouses) with the Acceptance Test Library and adds the model references it needs.
- **Try Data Entity (OData)…** and **Try Service Operation…** (*preview*) call the active environment and save each request as an `.http` file. Service calls ask first, and the access token is never written to the file.

**Copilot**
- **Checkpoints:** **Start Copilot Checkpoint**, then **Revert Copilot Changes Since the Checkpoint…** to undo every element, label and project change Copilot made.
- **Set Copilot Scope…** limits the elements Copilot may change. The server enforces the scope.
- **Verify Changes in the Running App (Copilot)** (*preview*) turns your changed elements into check steps. Copilot agent mode then runs them with the Dynamics 365 ERP MCP server, which you set up separately.

**Support**
- **Report a Problem…** builds a redacted diagnostics bundle for you to preview and send yourself; nothing is sent automatically. Every command error offers it.
- **Configure Code Intelligence…** turns code intelligence features on or off in one place.

## Earlier releases

- **0.12:** Browse Table Data and SQL queries (temporary UDE credentials, local AxDB), Analyze Performance with live database insights, Analyze Trace, Upgrade Readiness, wizards (batch job, report, approval workflow, custom service), best practice checks, Review My Changes, the Pre-Deploy Checklist, `@fno` in chat, Copilot Activity, team rules, Test Explorer, build tasks and an accessibility pass.
- **0.11:** Go to referenced elements, F12 in code, element history, drag and drop from the Application Explorer, one workspace per project, server-side write checks.
