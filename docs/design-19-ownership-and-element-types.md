# Design: Issue #19, Element Ownership, Strict Schemas, and Full Element-Type Architecture

Status: reviewed and revised design specification (December 2026).  
Source: GitHub issue #19, *"Developer agent creates AxFormExtension on forms of the same model, because xpp_update_object cannot edit AxForm controls incrementally"*, expanded to cover model/package ownership across all types, strict pre-save schema & validator enforcement, and SOLID per-type implementations across all 78 authorable D365FO element and extension types.

Each factual claim is tagged with its evidence source:

- **[code]**: verified in this repository (file and symbol named)
- **[platform]**: verified by reflection over installed D365FO `10.0.2790.108` (`PackagesLocalDirectory\bin`)
- **[compiler]**: verified by running `xppc.exe` in an isolated metadata folder
- **[Learn]**: verified on Microsoft Learn (URL cited)
- **[unverified]**: not yet tested against `xppc` / runtime

---

## 1. The Issue (#19)

- **Primary symptom:** When asked to add controls/buttons to a custom form owned by the model under development, the F&O Developer agent created `AxFormExtension` objects in that **same** model (4 times in one model). In two cases the base form's `ActionPane` was left empty and all actions lived in the same-model extension.
- **Root cause in session logs:** No `xpp_update_object` call on `AxForm` failed beforehand. The agent deliberately chose `AxFormExtension` because `xpp_update_object` on `AxForm` only exposed `typedMetadata.Design.Controls` (full control-tree replacement), and resending ~39 existing controls was judged too risky. A prior user chat instruction (*"Do not add extensions to objects that are already custom (our own model)"*) was not persisted across sessions, and `ValidateNewExtension` did not block same-model extensions.
- **Secondary `AxForm` bugs surfaced in the same logs (§5 of #19):**
  1. `xpp_create_object` on `AxForm` ignored `properties.Label` and `dataSources` during save, then failed post-save `ValidateObject` leaving a half-created form on disk.
  2. `typedMetadata` with `AllowEdit` / `AllowCreate` / `AllowDelete` on `ReferencedDataSources` failed without naming `AxFormDataSourceReferenced` or its valid properties.
  3. `typedMetadata.Design.Name: "Design"` saved as `"FormDesign"` (platform constant) and then failed post-save `ValidateObject`.
  4. `properties.Caption` on `AxForm` warned `no such property on AxForm` with no hint or routing to `Design.Caption`.
  5. `typedMetadata.Design.Controls: []` silently wiped the entire control tree.

---

## 2. Codebase Audit (Actual Current State)

### 2.1 Current Architecture & SOLID / DI Audit [code]

- **Composition root fakes separation of concerns ([Program.cs](../server/Program.cs)):** `Program.Run` instantiates a single `MetaModelBridge` God object (26 partial `.cs` files, >15,000 lines) and wires that **same instance** into 8 slots of `BridgeServices` (`Objects`, `Discovery`, `Designer`, `Projects`, `Policy`, `Reports`, `AgentWrites`, `Checkpoints`), while also passing it as `IMetadataCore` to the remaining services.
- **Lambda lookup table instead of per-type handlers ([MetaModelBridge.ElementTypes.cs](../server/Ported/MetaModel/MetaModelBridge.ElementTypes.cs)):** `ElementTypes` is a static dictionary of `Create` / `Update` / `Read` lambdas calling private methods scattered across 7 partial files (`TypeOperations.cs`, `Security.cs`, `SecurityPolicy.cs`, `FormExtensions.cs`, `DataEntityExtensions.cs`, `CompositeEntities.cs`, `AgentOps.cs`).
- **30 types registered in `ElementTypes` (`xpp_create_object` enum lists 34), with uneven completeness:**
  - *Full custom CRUD (13):* `AxClass`, `AxTable`, `AxForm`, `AxEdt`, `AxEnum`, `AxView`, `AxQuery`, `AxDataEntityView`, `AxSecurityPrivilege`, `AxTableExtension`, `AxEnumExtension`, `AxEdtExtension`, `AxFormExtension`.
  - *Partial (missing `Update` or `Read`, or generic read) (13):* `AxMenu`, `AxMenuItemDisplay`, `AxMenuItemOutput`, `AxMenuItemAction`, `AxSecurityDuty`, `AxSecurityRole`, `AxSecurityPolicy`, `AxCompositeDataEntityView`, `AxService`, `AxServiceGroup`, `AxTile`, `AxConfigurationKey`, `AxSecurityDutyExtension`, `AxSecurityRoleExtension`, `AxDataEntityViewExtension`, `AxMenuExtension`, `AxLabelFile`.
  - *Shortcut `CreateViaProvider` with zero template or validation (4):* `AxWorkflowCategory`, `AxWorkflowApproval`, `AxWorkflowTemplate`, `AxReport`.
  - *Unregistered (~48 provider types):* `CreateObject` returns `"Unsupported object type"`; `UpdateObject` falls back to reflection-only `UpdateGenericByTypedApi`.
- **Mutable `static` state across requests:** `MetaModelBridge.IgnoredProperties` (`Apply.cs`), `ActivityLog.Enabled`, and `DynamicsConfigurationReader.ConfigFileOverride` violate dependency inversion and test isolation.
- **Giant coupled request DTOs ([MetaModelContracts.cs](../server/Ported/MetaModel/MetaModelContracts.cs)):** `CreateObjectRequest` and `UpdateObjectRequest` hard-code ~30 type-specific lists (`Fields`, `Controls`, `MenuElements`, `EntityFields`, `Privileges`, ...), violating the Open/Closed Principle whenever a new element type needs incremental operations.

### 2.2 Existing Schema, Proxy & Validation Pipeline — and Its 5 Exact Strictness Leaks [code]

Contrary to the earlier draft, **the codebase already has an extensive schema, proxy, and domain-validation pipeline** ported and evolved from `vsix-companion`:

1. **Generated Strongly-Typed Proxies ([MetadataProxies.g.cs](../server/Ported/MetaModel/Generated/MetadataProxies.g.cs), 1,989 lines, + [MetaModelProxyGenerator.cs](../server/Ported/MetaModel/MetaModelProxyGenerator.cs)):**
   - Defines proxy contracts for 31 root types (`MetadataProxyManifest.RootObjectTypes`) and ~120 nested `Ax*Proxy` classes.
   - **Used on writes:** `ParseTypedMetadataToNode` (`MetaModelBridge.Apply.cs`) deserializes `typedMetadata` through `{ObjectType}Proxy` whenever `$type` is absent.
   - **Used on reads:** `BuildTypedMetadataJson` (`MetaModelBridge.cs`) serializes `Ax*` objects through those same proxies so `xpp_read_object` returns round-trippable JSON.
2. **Live Reflection Schema Tool (`xpp_get_object_type_schema` → `GetObjectTypeSchema` / `BuildTypeSchema` in [MetaModelBridge.Discovery.cs](../server/Ported/MetaModel/MetaModelBridge.Discovery.cs)):**
   - Reflects over any `Ax*` type (including concrete subtypes such as `AxEdtString`, `AxEdtEnum`), emits `kind` (`object`, `array`, `scalar`, `enum`), includes exact `Enum.GetNames(type)` values, omits read-only scalars, and guards cycles.
3. **Pre-Apply Key & Subtype Discriminator Checks (`CheckTypedMetadataKeys` + `CreateNodeInstance` in [MetaModelBridge.Apply.cs](../server/Ported/MetaModel/MetaModelBridge.Apply.cs)):**
   - Walks `typedMetadata` before applying, resolves `$type` subtypes and `AxFormControl` `Type` discriminators, rejects unknown property keys (`Nothing was applied`), and rejects abstract items missing `$type` while listing concrete subtypes (`ListConcreteSubtypes`).
4. **Hard-Won Domain Rules Already Implemented:**
   - Table & table-extension field base-type immutability + `removed-fields.json` tracking across deletes + relation/index dependency checks (`MetaModelBridge.TableChanges.cs`).
   - Table relation target & constraint field existence across base + extensions.
   - Transitive `entity -> view -> table (+ extensions)` field resolution + automatic staging-table extension sync (`MetaModelBridge.DataEntityExtensions.cs`).
   - `AxEdt` concrete subtype resolution from `EdtType`, parent `Extends`, or `EnumType` (`MetaModelBridge.TypeOperations.cs`).
   - `AxFormControl` dual discriminators (`Type: "Custom"` + `FormControlExtension` vs `$type`, #18).
   - `AxQuerySimple` recursive root/embedded data source & range mapping (`ApplyQueryDataSourcesFromTypedMetadata`).
   - `AxSecurityPrivilege` / `Duty` / `Role` target & grant validation (`MetaModelBridge.Security.cs`) and `AxSecurityPolicy` recursive XDS validation (`MetaModelBridge.SecurityPolicy.cs`).
   - Form extension placement, modification allow-list reflected from `AxFormExtensionValidator`, pattern auto-properties, FastTab fallback patterns, and dependency-scoped validator execution (`FormExtensions.cs`, `FormExtensionControls.cs`, `FormPatterns.cs`).
5. **Post-Save Mismatch Escalation (`DelegateToBridge` in [ToolRouter.cs](../server/Ported/Tools/ToolRouter.cs)):**
   - Marks MCP `isError = true` when post-save `ValidateObject` reports mismatches.

**Why invalid or mismatched writes still leaked through (the 5 exact holes to close):**

| # | Leak in Current Pipeline | Consequence (Seen in #19) |
|---|---|---|
| 1 | **Unconsumed / unknown top-level tool parameters** (`HandleCreateObject` / `HandleUpdateObject` in `MetaModelBridgeServer.cs`) | Passing `dataSources` on `AxForm` was silently ignored during `UpdateForm`, then flagged *after* disk save by `ValidateObject`. Unknown top-level keys are silently dropped. |
| 2 | **`ApplyProperties` (`properties` bag) warns instead of rejecting** (`MetaModelBridge.Apply.cs`) | Unknown property names or invalid enum/integer values append to `static IgnoredProperties` and **still save the object** with `WARNING - properties NOT applied`. |
| 3 | **Silent value skips inside `typedMetadata`** (`ApplyObjectNode` / `ApplyDictionaryToObject`) | Proxy classes type all enums as `string`, so deserialization accepts invalid enum names; `ConvertSimpleValue` then returns `null` and `if (converted != null)` **silently skips** setting the property. Read-only scalar keys in `typedMetadata` are also accepted by `CollectUnknownKeys` and silently skipped. |
| 4 | **Depth cutoffs & base-proxy slicing** (`BuildTypeSchema` stops at `depth > 8`; `CollectUnknownKeys` stops at `depth > 12`; `MetadataProxies.g.cs` covers 31 root types and base item classes) | Deeply nested form/report/menu trees truncate, and subtype properties are sliced unless `$type` bypasses the proxy. |
| 5 | **Non-atomic 2-step `CreateObject`** (`Create` blank XML on disk → `_host.Reset()` → `UpdateObject` → post-save `ValidateObject`) | Any failure caught only at `ValidateObject` (or `IgnoredProperties`) leaves the created/mutated file on disk and in `.rnrproj`. |

### 2.3 Ownership, Extensions, and `AxForm` Gaps Today [code]

- **Binary ownership (`IsCustomModel` in `MetaModelBridge.Extract.cs`):** Only checks whether a model lives under the custom metadata folder. Does not compare target model vs owner model, package (`ModelInfo.Module`), `ModuleReferences`, `Layer`, `Customization`, or `InternalsVisibleTo`.
- **Prompt bug (`XppCopilotSystemPrompt.txt` & `XppCopilotGuide.txt`):** Both say *"YOUR model (same ModelModule)"*. In D365FO, `ModelModule` (`ModelInfo.Module`) is the **package**, not the model (`ModelInfo.Name`) — two models in one legacy package share `ModelModule` (Case B, not Case A).
- **Silent cross-model edits:** `IWritePolicy.EditDenial` allows editing *any* custom model's object and saves silently into that object's model/package. Other write actions (`set_element_property`, `add_element_node`, `apply_form_pattern`, `set_report_design`, `duplicate_object`, etc.) go through the same binary `IWritePolicy`.
- **Code extensions (`AxClass`) are unchecked:**
  - CoC classes (`[ExtensionOf(...)]`) have no creation/update target ownership or wrappability check (wrappability logic exists in `ExtensionCompatibilityService`, used only for upgrade checks).
  - `XppSignature.ParseExtensionOf` only parses 1-arg `[ExtensionOf(classStr(X))]`, `[Pre/PostHandlerFor]`, `[SubscribesTo]`, and `[DataEventHandler]`. It misses 2- and 3-arg CoC intrinsics (`formDataSourceStr(Form, Ds)`, `formDataFieldStr(Form, Ds, Field)`, `formControlStr(Form, Control)`, `dataEntityDataSourceStr(Entity, Ds)`) and form event handlers (`FormEventHandler`, `FormDataSourceEventHandler`, `FormControlEventHandler`, `FormDataFieldEventHandler`).
- **UI vs server extension lists:** `src/aot.ts` `ExtensionTypes` lists 7 types (omitting `AxMenu`), while `MetaModelBridge.ElementDesigner.cs` `ExtensionBaseTypes` lists nonexistent `AxTileExtension` and omits `AxWorkflowTemplateExtension` and `AxSkillExtension`.
- **Custom `AxForm` trap on child methods & data sources:** `UpdateForm` only updates top-level `frm.Methods`. Without incremental support for **form data-source methods, data-field methods, and control methods** (plus `updateDataSources` / `removeDataSources` / `parts`), refusing same-model `[FormControlEventHandler]` and `[ExtensionOf(formControlStr(...))]` would leave the agent unable to add `clicked()` / `modified()` / `active()` logic on a custom form without resending the entire form `typedMetadata`.

---

## 3. Platform & Compiler Findings (`10.0.2790.108`)

### 3.1 Exact Surface Area of `Microsoft.Dynamics.AX.Metadata` [platform]

Reflection over `Microsoft.Dynamics.AX.Metadata.dll`, `Microsoft.Dynamics.AX.Metadata.Core.dll`, `Microsoft.Dynamics.AX.Metadata.Storage.dll`, and `Microsoft.Dynamics.AX.Metadata.Validation.dll` establishes the exact counts:

| Surface | Exact Count | Notes |
|---|---|---|
| `IMetadataProvider` properties | **84** | **60** root element providers + **18** extension providers = **78 authorable providers**, plus **6** non-element/infrastructure providers (`Item`, `ModelManifest`, `IgnoreLists`, `RuleSets`, `TypeForwarderLists`, `Updates`) |
| Public `Ax*` classes in `MetaModel` | **545** | **525** concrete classes + **20** abstract base classes |
| Public metadata enums (`Metadata` + `Core`) | **282** | Every enum's named values must be enforced in schema & conversion |
| Writable properties across concrete `Ax*` classes | **~4,000+** | All must be representable in schema and round-trip tests |
| `Validator` classes in `Metadata.Validation` | **81** | Cover root elements, extensions, form patterns, dimensions, measurements, security, queries, views, resources, workflows, etc. |

#### Exact 78 Authorable `IMetadataProvider` Sub-Providers (60 Root + 18 Extension)

| Area | Root Element Providers (60) | Extension Providers (18) |
|---|---|---|
| **Data Model (9 + 5)** | `Tables` (`AxTable`), `Views` (`AxView`), `Maps` (`AxMap`), `DataEntityViews` (`AxDataEntityView`), `CompositeDataEntityViews` (`AxCompositeDataEntityView`), `Queries` (`AxQuery`: `AxQuerySimple`, `AxQueryComposite`), `TableCollections` (`AxTableCollection`), `Edts` (`AxEdt`: 10 concrete subtypes), `Enums` (`AxEnum`) | `TableExtensions` (`AxTableExtension`), `ViewExtensions` (`AxViewExtension`), `MapExtensions` (`AxMapExtension`), `DataEntityViewExtensions` (`AxDataEntityViewExtension`), `QuerySimpleExtensions` (`AxQuerySimpleExtension`), *(plus `EdtExtensions`, `EnumExtensions` below)* |
| **Data Types Ext (0 + 2)** | *(counted above: `Edts`, `Enums`)* | `EdtExtensions` (`AxEdtExtension`), `EnumExtensions` (`AxEnumExtension`) |
| **Code & Resources (6 + 1)** | `Classes` (`AxClass` — class, interface, runnable, test, CoC, event handler), `MacroDictionaries` (`AxMacroDictionary`), `EventSubscriptions` (`AxEventSubscription`), `Resources` (`AxResource`), `References` (`AxReference`), `Skills` (`AxSkill`) | `SkillExtensions` (`AxSkillExtension`) |
| **Labels (1 + 0\*)** | `LabelFiles` (`AxLabelFile` — includes `<LabelId>_Extension` label extension files) | *(uses `AxLabelFile` naming `<Base>_Extension`)* |
| **User Interface (10 + 5)** | `Forms` (`AxForm`), `FormParts` (`AxFormPart`), `InfoParts` (`AxInfoPart`), `PartCues` (`AxPartCue`), `PartCueGroups` (`AxPartCueGroup`), `Menus` (`AxMenu`), `MenuItemDisplays` (`AxMenuItemDisplay`), `MenuItemActions` (`AxMenuItemAction`), `MenuItemOutputs` (`AxMenuItemOutput`), `Tiles` (`AxTile`) | `FormExtensions` (`AxFormExtension`), `MenuExtensions` (`AxMenuExtension`), `MenuItemDisplayExtensions` (`AxMenuItemDisplayExtension`), `MenuItemActionExtensions` (`AxMenuItemActionExtension`), `MenuItemOutputExtensions` (`AxMenuItemOutputExtension`) |
| **Security & Config (8 + 2)** | `SecurityPrivileges` (`AxSecurityPrivilege`), `SecurityDuties` (`AxSecurityDuty`), `SecurityRoles` (`AxSecurityRole`), `SecurityPolicies` (`AxSecurityPolicy`), `SecurityDirectAccessPermissions` (`AxSecurityDirectAccessPermission`), `ConfigurationKeys` (`AxConfigurationKey`), `ConfigurationKeyGroups` (`AxConfigurationKeyGroup`), `LicenseCodes` (`AxLicenseCode`) | `SecurityDutyExtensions` (`AxSecurityDutyExtension`), `SecurityRoleExtensions` (`AxSecurityRoleExtension`) |
| **Services (2 + 0)** | `Services` (`AxService`), `ServiceGroups` (`AxServiceGroup`) | — |
| **Workflow (8 + 3)** | `WorkflowCategories` (`AxWorkflowCategory`), `WorkflowTemplates` (`AxWorkflowTemplate`), `WorkflowApprovals` (`AxWorkflowApproval`), `WorkflowTasks` (`AxWorkflowTask`), `WorkflowAutomatedTasks` (`AxWorkflowAutomatedTask`), `WorkflowDueDateCalculationProviders` (`AxWorkflowDueDateCalculationProvider`), `WorkflowHierarchyAssignmentProviders` (`AxWorkflowHierarchyAssignmentProvider`), `WorkflowParticipantAssignmentProviders` (`AxWorkflowParticipantAssignmentProvider`), `WorkflowQueueAssignmentProviders` (`AxWorkflowQueueAssignmentProvider`) *(9 workflow root providers)* | `WorkflowTemplateExtensions` (`AxWorkflowTemplateExtension`), `WorkflowApprovalExtensions` (`AxWorkflowApprovalExtension`), `WorkflowTaskExtensions` (`AxWorkflowTaskExtension`) |
| **Analytics & BI (6 + 0)** | `KPIs` (`AxKPI`), `AggregateMeasurements` (`AxAggregateMeasurement`), `AggregateDimensions` (`AxAggregateDimension`), `AggregateDataEntities` (`AxAggregateDataEntity`), `AggregateCalculatedMeasureTemplates` (`AxAggregateCalculatedMeasureTemplate`), `AggregateCalculatedMeasureTemplateOtherPeriods` (`AxAggregateCalculatedMeasureTemplateOtherPeriod`) | — |
| **SSRS Reports (9 + 0)** | `Reports` (`AxReport`), `ReportEmbeddedImages` (`AxReportEmbeddedImage`), `ReportExternalDataSources` (`AxReportExternalDataSource`), `ReportLayoutTemplates` (`AxReportLayoutTemplate`), `ReportListStyleTemplates` (`AxReportListStyleTemplate`), `ReportMatrixStyleTemplates` (`AxReportMatrixStyleTemplate`), `ReportPieDoughnutChartStyleTemplates` (`AxReportPieDoughnutChartStyleTemplate`), `ReportTableStyleTemplates` (`AxReportTableStyleTemplate`), `ReportXYChartStyleTemplates` (`AxReportXYChartStyleTemplate`) | — |

*(Count check: 9 + 6 + 1 + 10 + 8 + 2 + 9 + 6 + 9 = **60** root providers; 5 + 2 + 1 + 5 + 2 + 3 = **18** extension providers; **6** infrastructure providers = **84** total.)*

#### The 16 Polymorphic Abstract Hierarchies Requiring `oneOf` / `$type` Support [platform]

- `AxFormControl` (**40+** concrete control classes + `Custom` with `FormControlExtension`)
- `AxDataEntityViewBaseField` (**25** concrete subtypes: mapped + unmapped/computed per data type)
- `AxEdt` (**10** concrete subtypes)
- `AxTableField` (**10** concrete subtypes)
- `AxMapBaseField` (**10** concrete subtypes)
- `AxViewField` (**9** concrete subtypes: bound + computed per data type)
- `AxAggregateMetabase` (**9** concrete subtypes)
- `AxDataEntity` (**7** concrete subtypes)
- `AxMenuElement` (**5** concrete subtypes)
- `AxTableRelationConstraint` (**5** concrete subtypes: `Field`, `Fixed`, `RelatedFixed`, `Array`, ...)
- `AxWorkflowProvider` (**4** concrete subtypes)
- `AxFormDataSource` (**3** concrete subtypes: `AxFormDataSourceRoot`, `AxFormDataSourceDerived`, `AxFormDataSourceReferenced`)
- `AxMenuItem` (**3**), `AxMenuItemExtension` (**3**), `AxQuery` (**2**: `AxQuerySimple`, `AxQueryComposite`), `AxSecurityPolicyConstrainedEntity` (**2**: `Table`, `Expression`), plus report data regions/groupings/parameters.

#### Visual Studio Item Templates Constraint [platform, code]

- `FinOpsTools\Templates\ProjectItems\...` `.vstemplate` ZIPs have empty `<TemplateContent/>`; Visual Studio builds initial objects in `Microsoft.Dynamics.Framework.Tools.ProjectSystem.ItemCreationWizard` (`FinOpsTools\Microsoft.Dynamics.Framework.Tools.ProjectSystem.17.0.dll`), which depends on Visual Studio assemblies (`EnvDTE`, `Microsoft.VisualStudio.Shell.*`).
- **Hard constraint:** `server/` must **never** reference or load `FinOpsTools` or Visual Studio DLLs at runtime (`FinOpsTools` is absent in CI `CompilerPackage`, in standalone `fno-studio-server` zips for Claude Code, and on machines without VS). Instead, `ItemCreationWizard` is inspected **once during development** (just as `deploy.ts` and `ReportDesignerProperties.txt` were), and clean first-party C# `IElementTemplate<TAx>` builders instantiate `Ax*` types from `Microsoft.Dynamics.AX.Metadata.dll`.

### 3.2 Ownership & Extensibility Rules [Learn]

- **Overlayering is unsupported** except legacy same-package higher-layer models where the target descriptor's `Customization` is not `DoNotAllow` ([extensibility home](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/extensibility-home-page), [lock models](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/dev-tools/lock-models)).
- **Cross-package extension requires `ModuleReferences`** ([CoC](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/method-wrapping-coc)).
- **CoC & Event Handler method rules** ([extensibility attributes](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/extensibility-attributes)):
  - `private` and `internal` methods: neither wrappable nor hookable.
  - `protected`: wrappable (unless `final`), not hookable unless `[Hookable(true)]`.
  - `public`: wrappable (unless `final` without `[Wrappable(true)]`) and hookable.
  - `[Hookable(false)]` blocks both CoC and pre/post handlers; `[Wrappable(false)]` blocks CoC; constructors cannot be wrapped; static methods on forms cannot be wrapped.
- **Per-type extension constraints** ([modify EDT](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/modify-edt), [add enum value](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/add-enum-value), [table properties](https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/extensibility/modify-properties)):
  - `AxEnumExtension` requires base `IsExtensible == true`.
  - `AxEdtExtension` `StringSize` may only be `>=` base `StringSize` and only when the EDT has no `Extends` parent.
  - `AxTableExtension`, `AxFormExtension`, `AxViewExtension`, `AxMenuItem*Extension` property modifications are restricted to the platform validator's supported modification list (reflected from Microsoft's `*ExtensionValidator` classes, matching `ModifiableControlProperties()`).

### 3.3 Friend Packages (`InternalsVisibleTo`) [compiler]

Verified via 6 `xppc.exe` experiments in an isolated metadata root:

1. Declared in `<InternalsVisibleTo>` of the **owner** model's descriptor.
2. Entries must name the friend's **package (`ModelInfo.Module`)**, **not** its model name (`ModelInfo.Name` is silently ignored with `InternalClassInaccessible` / `InternalMethodInaccessible`).
3. **Grants:** Calling `internal` instance/static methods and instantiating/calling `internal` classes across packages.
4. **Does NOT grant:** CoC wrapping of `internal` or `InternalUseOnly` methods (`ChainOfCommandInInternalMethodIsNotSupported` fires even for friends).
5. **Not transitive:** Package C befriended by B cannot access internals of A (befriended by B).
6. **[unverified]:** Same-package cross-model `Ax*Extension` behavior (Model 2 extending Base in Model 1 within the same package `P`) — must be tested with `xppc` before finalizing Case B's extension option.

---

## 4. Architecture & Detailed Design

### 4.1 Core Decisions (Locked)

1. **Same-model extensions, CoC, and event handlers (Case A):**
   - **Agent (`CallerKind.Agent`): unconditionally refused**, with zero override parameters. Refusal returns the exact direct-edit recipe (`xpp_update_object` with incremental form/table/method parameters). Exception: `[SubscribesTo]` on a delegate in the same model remains allowed.
   - **UI (`CallerKind.ExtensionUi`): modal warning**, defaulting to **Open `<BaseElement>`**, with **Create extension anyway** sending an explicit UI confirmation token honored *only* when `CallerKind == ExtensionUi` (injected at server startup in `Program.Run`, never spoofable via MCP tool JSON).
2. **Cross-custom-model changes (Cases B–D): content- & architecture-driven decision:**
   - Evaluated from (1) model descriptor `Description` + `.xpp/agent-rules.md`, (2) cached `ModelProfile` (abstract classes/interfaces/delegates/`SysExtension` points, incoming custom package references, functional areas), and (3) nature of the change (abstract contract/base field vs concrete implementation/consumer feature).
   - Clear fit → agent passes `ownershipChoice` (`"editOwner"` | `"extend"`) + mandatory `ownershipReason`; response surfaces target model + reason. Ambiguous fit → agent asks user. Changes spanning contract + implementation split cleanly across both models and route each element to its own model's `.rnrproj`.
3. **Every single one of the 78 authorable types gets a first-class implementation:** Template, complete schema, strict pre-save validation (schema + references + platform `Validator<T>`), bounded read, incremental update where structured, delete where-used check, and extension rules. **No generic unvalidated pass-throughs, no shortcuts.**
4. **Reparenting controls is a single atomic edit:** Add new parent (`controls`), move children into it (`updateControls`), and delete old parent (`removeControls`) in one request — on both `AxForm` and `AxFormExtension`.
5. **Event handlers are governed identically to CoC** across all table, form, data-source, data-field, control, pre/post, and delegate attributes.

---

### 4.2 Part A — Complete Incremental Authoring on `AxForm` & `AxFormExtension`

To ensure an agent never needs `typedMetadata.Design.Controls` full-tree replacement or same-model form extensions/handlers:

1. **Incremental `AxForm` operations (single atomic transaction on a cloned `ObjectCloner.MakeCopy(stored)` — never mutating cached `stored` in place):**
   - **Execution order:** `dataSources` / `parts` & `controls` (additions) → `updateDataSources` & `updateControls` (property edits, rebindings, moves — including into containers added in the same request) → `nodeMethods` / `removeNodeMethods` → `removeControls` & `removeDataSources`.
   - **Nested Form Code (`nodeMethods` / `removeNodeMethods`):** Add, replace, or remove X++ methods on `DataSources/<Ds>`, `DataSources/<Ds>/Fields/<Field>`, and `Controls/<Control>` (validating target node existence and method signature), closing the deadlock when same-model `[FormControlEventHandler]` / `formControlStr` CoC is refused.
   - **Data sources (`dataSources`, `updateDataSources`, `removeDataSources`):** Root, derived, and referenced data sources; `removeDataSources` checks that no remaining control or child data source binds to it.
2. **Pre-save checks on `AxForm`:**
   - Reuses `ResolvePlacement` & `ValidateControlDefinition` against `BuildEffectiveForm` (base + all extensions).
   - Base-form controls cannot be placed inside or anchored after extension-added controls.
   - `removeControls` is refused if any existing `AxFormExtension` places, anchors, or modifies controls inside the removed subtree (unless children were moved out in the same request).
   - `controlModifications` / `removeControlModifications` on `AxForm` → refused with `updateControls` hint.
   - Combining `typedMetadata.Design.Controls` (or `DataSources`) with incremental parameters → refused.
   - `typedMetadata.Design.Controls: []` on a non-empty form → refused; partial `Design.Controls` tree replacement warns with the exact list of dropped controls.
   - Control rename via `properties.Name` → refused (code and extensions reference control names; dedicated `F3` rename updates references).
   - Design properties passed in top-level `properties` (`Caption`, `Pattern`, `Style`, `TitleDataSource`, `DataSource`, with `Label` mapped to `Caption`) route cleanly to `frm.Design` on `AxForm` (while unknown properties fail pre-save!).
   - `Design.Name` in `typedMetadata` is normalized to `"FormDesign"` so round-trip validation never mismatches.
   - Pattern auto-properties (`ApplyPatternRequiredValues`) + `AxFormPatternValidator` run before save; newly introduced pattern errors reject the write cleanly before touching disk; post-save `VerifyFormPlacement` confirms exact sibling order (handling replaced `previousSibling` containers).
3. **`AxFormExtension` reparenting fix:**
   - Adding a new container and moving existing own controls into it in one request nests moved children inside the extension's own container (`PlaceExtensionControl`) rather than emitting top-level `AxFormExtensionControl` entries (which fail `AxFormExtensionValidator` with `ParentOfAdditionalControlNotFound`).

---

### 4.3 Part B — Ownership Service, Code Extensions & Multi-Project Routing

```mermaid
flowchart TD
    Req["Write Request (Create / Update / Designer / Pattern / Report)"] --> WP["IOwnershipPolicy (CallerKind: Agent vs ExtensionUi)"]
    WP --> OC["IOwnershipClassifier.Classify(targetElement, targetModel)"]
    OC --> CaseA{"Case A: Same Model<br/>(ownerModel == targetModel)"}
    CaseA -- "Extension / CoC / Handler*" --> AgentUI{"CallerKind?"}
    AgentUI -- "Agent" --> DenyA["Hard Refusal + Exact Direct-Edit Call"]
    AgentUI -- "ExtensionUi (unconfirmed)" --> WarnUI["Modal Warning: Open Base vs Create Anyway"]
    CaseA -- "Direct Edit" --> Allow["Proceed to Pre-Save Validation"]
    OC --> CaseBCD{"Cases B / C / D:<br/>Other Custom Model"}
    CaseBCD --> HasChoice{"ownershipChoice +<br/>ownershipReason?"}
    HasChoice -- "Missing" --> AskOrDecide["Refuse with ModelProfile Summary + Options<br/>(editOwner vs extend; cycle/lock check)"]
    HasChoice -- "Present" --> Route["Route SaveInfo + Project to Chosen Model"]
    OC --> CaseE{"Case E: Standard / Sealed ISV"}
    CaseE -- "Direct Edit" --> DenyStd["Hard Refusal (IWritePolicy)"]
    CaseE -- "Extension / CoC / Handler" --> ExtRules["Validate Extension & Wrappability/Hookability Rules"]
```

- **Applies to ALL write actions:** Wired into `IWritePolicy` / `MetaModelBridgeServer.WriteDenial`, covering `create_object`, `update_object`, `duplicate_object`, all `IElementDesigner` mutations (`set_element_property`, `add_element_node`, `delete_element_node`, `rename_element_node`, `duplicate_element_node`, `move_element_node`, `drop_on_node`, `drop_on_property`, `set_element_method`), `apply_form_pattern`, and `set_report_design`.
- **Complete `XppSignature` target parser:** Parses 1-, 2-, and 3-argument targets across `[ExtensionOf(classStr|tableStr|formStr|formDataSourceStr|formDataFieldStr|formControlStr|viewStr|dataEntityViewStr|dataEntityDataSourceStr|mapStr(...))]` and all event-handler attributes (`PreHandlerFor`, `PostHandlerFor`, `SubscribesTo`, `DataEventHandler`, `FormEventHandler`, `FormDataSourceEventHandler`, `FormDataFieldEventHandler`, `FormControlEventHandler`).
- **Pre-save CoC & Event-Handler semantic checks (Cases B–E when extending):**
  - CoC: target exists; package is referenced (or added in Case D after cycle check); wrapped method exists on target (or form control/DS/field original methods), is not `private`/`internal`, not `final` without `[Wrappable(true)]`, not `[Hookable(false)]`, not `[Wrappable(false)]`, not a constructor, not a static method on a form.
  - Pre/Post handlers: target method exists and is hookable (`public`, or `protected` with `[Hookable(true)]`, and not `[Hookable(false)]`).
  - Form/DS/DataField/Control event handlers: target form, data source, field, or control exists in `BuildEffectiveForm`, and `EventType` enum member is valid.
  - `[SubscribesTo]`: delegate exists and parameter signature matches (same-model allowed).
- **Project routing by model (`IProjectService`):** Scans solution/workspace `.rnrproj` files for one whose `Model` matches the target model:
  - Exactly 1 match → adds created element to that `.rnrproj`.
  - 0 matches → element is saved (if model is valid) and response states no `.rnrproj` in the workspace targets that model (never silently corrupts another model's `.rnrproj`).
  - >1 matches → prefers the active project if its model matches, else lists matching projects and asks which to add to.
- **`ModelService` & UI enhancements:** `Description` ("What belongs in this model") and `InternalsVisibleTo` ("Friend packages" — validated against known package names, never model names, sorted alphabetically as required by `AxModelInfo` XML schema).

---

### 4.4 Part C — Clean OOP, SOLID & Constructor-DI Architecture for All 78 Types

Replaces both the 26-partial-file `MetaModelBridge` monolith **and** the earlier draft's `IElementType` + `ElementContext` service-locator anti-pattern with single-responsibility collaborators wired in `Program.Run`:

```mermaid
classDiagram
    direction TB
    class IElementStore {
        <<interface>>
        +Create(rawJson) MetaModelResult
        +Update(rawJson) MetaModelResult
        +Read(objectType, objectName) ReadObjectResult
        +Delete(objectType, objectName, checkOnly) MetaModelResult
    }
    class IElementTypeRegistry {
        <<interface>>
        +Get(objectType) IElementHandler
        +All() IReadOnlyCollection~IElementHandler~
        +VerifyPlatformCoverage(IMetadataProvider)
    }
    class IElementHandler {
        <<interface>>
        +string ObjectType
        +Type ClrType
        +string BaseObjectType
        +Create(ElementWriteInput) MetaModelResult
        +Update(ElementWriteInput) MetaModelResult
        +Read(string name) ReadObjectResult
    }
    class IMetadataSchemaProvider {
        <<interface>>
        +GetTypeSchema(objectTypeOrClrType) TypeSchemaDocument
        +GetWriteContract(objectType) WriteContractSchema
    }
    class ISchemaValidator {
        <<interface>>
        +ValidateRequest(objectType, rawJson, isCreate) IReadOnlyList~ValidationIssue~
    }
    class IMetadataGraphMapper {
        <<interface>>
        +ApplyGraph(object target, Dictionary node)
        +ExtractGraph(object source, GraphFormat format) Dictionary
    }
    class IPlatformValidatorRunner {
        <<interface>>
        +ValidateCandidate~TAx~(TAx candidate, TAx previousOrNull) IReadOnlyList~DiagnosticItem~
    }
    class InMemoryOverlayMetadataProvider {
        +IMetadataProvider Inner
        +Overlay(objectType, name, candidate)
    }
    class IElementTemplate~TAx~ {
        <<interface>>
        +CreateNew(string name, IReadOnlyDictionary props) TAx
    }
    class IIncrementalPatcher~TAx, TPatch~ {
        <<interface>>
        +IReadOnlyCollection~string~ SupportedKeys
        +BindAndValidate(rawJson, TAx current) PatchPlan~TPatch~
        +Apply(TAx target, TPatch patch) IReadOnlyList~string~
    }

    IElementStore --> IElementTypeRegistry
    IElementStore --> IOwnershipPolicy
    IElementStore --> ISchemaValidator
    ISchemaValidator --> IMetadataSchemaProvider
    IPlatformValidatorRunner --> InMemoryOverlayMetadataProvider
    ElementHandler~TAx~ ..|> IElementHandler
    ElementHandler~TAx~ --> IElementTemplate~TAx~
    ElementHandler~TAx~ --> IMetadataGraphMapper
    ElementHandler~TAx~ --> IPlatformValidatorRunner
    ElementHandler~TAx~ --> IIncrementalPatcher~TAx, TPatch~
```

#### Why This Satisfies OOP, SOLID, and DI Strictly

1. **Single Responsibility (SRP):**
   - `MetadataSchemaProvider` owns reflection + `$defs`/`oneOf` schema generation (upgrading `BuildTypeSchema` without depth truncation).
   - `SchemaValidator` & `MetadataGraphMapper` own strict JSON ↔ `Ax*` mapping with **zero `static` mutable fields** (`IgnoredProperties` is deleted).
   - `PlatformValidatorRunner` + `InMemoryOverlayMetadataProvider` own running Microsoft's 81 `Validator` classes **in memory before disk write**.
   - `IElementTemplate<TAx>` owns Visual Studio-equivalent default instantiation.
   - `IIncrementalPatcher<TAx, TPatch>` owns type-specific delta operations (`FormIncrementalPatcher`, `TableIncrementalPatcher`, `MapIncrementalPatcher`, `QueryIncrementalPatcher`, `SecurityIncrementalPatcher`, ...).
2. **Open/Closed Principle (OCP):**
   - Adding incremental operations for `AxMap` (`mappings`), `AxView` (`computedFields`, `ranges`), or `AxWorkflowTemplate` (`supportedElements`) adds an `IIncrementalPatcher<TAx, TPatch>` whose `SupportedKeys` register into `WriteContractSchema` — **never** adding 50 nullable properties to a shared `UpdateObjectRequest` class!
3. **Interface Segregation (ISP):**
   - Simple scalar/leaf types (`AxLicenseCode`, `AxConfigurationKeyGroup`, `AxTableCollection`) inject `ElementHandler<TAx>` with template + schema + reference rules + platform validator, without implementing unused incremental-tree or extension methods.
   - Extension handlers implement `IExtensionRuleSet<TExt, TBase>` (allowed property modifications reflected from Microsoft's `*ExtensionValidator`, `IsExtensible`, `StringSize` monotonic rule, etc.).
   - Code extensions (`CoC` / event handlers) plug into `AxClassHandler` via `ICodeExtensionValidator` rather than pretending `CodeExtension` is a separate `IMetadataProvider` sub-provider.
4. **Dependency Inversion & Pure Constructor DI (DIP):**
   - No `ElementContext` service locator bag. Every handler and patcher declares its exact dependencies in its constructor, composed once in `Program.Run`.
5. **Context-Bounded Schema Delivery:**
   - [Tools.json](../server/Resources/Tools.json) stays lean (~60 KB): its `objectType` enum lists all 78 types (verified at startup against `IElementTypeRegistry`), and deep per-type / per-subtype schemas (`$defs` + `oneOf`) are served on demand via `xpp_get_object_type_schema` from the **exact same `IMetadataSchemaProvider`** that `ISchemaValidator` enforces on writes.
6. **100% Atomic Pre-Save Validation (Closing All 5 Leaks):**
   - Every `create_object` and `update_object`:
     1. Rejects unknown top-level keys and keys not in the target type's `WriteContractSchema`.
     2. Rejects unknown keys, read-only scalar keys, wrong scalar types, and invalid enum strings in **both** `properties` and `typedMetadata` at *every* depth, and requires valid `$type` (or registered shorthand like `Type` / `fieldType`) on abstract types.
     3. Instantiates `IElementTemplate<TAx>` (for create) or `ObjectCloner.MakeCopy(existing)` (for update) in memory, applies `typedMetadata` / `properties` / `IIncrementalPatcher`, validates cross-element references, and runs `IPlatformValidatorRunner` via `InMemoryOverlayMetadataProvider`.
     4. **Writes to `IMetadataProvider` on disk ONCE, only if steps 1–3 produce 0 errors** — eliminating the `Create blank -> Reset -> Update -> Rollback` two-step hazard.

---

### 4.5 Exhaustive Schema & Test Strategy (All 545 Classes, 16 Hierarchies, 282 Enums, 81 Validators)

To test thousands of metadata variations thoroughly **including real X++ compilation** without multi-hour test runs:

1. **Tier 1 — Exhaustive Reflection Completeness & Strict Mutation Suite (`test/server/ElementSchemaExhaustiveTests.cs`, xUnit, <30s):**
   - Walks all 84 `IMetadataProvider` properties: asserts the 6 infrastructure providers are explicitly classified and all **78** authorable providers have a registered `IElementHandler`.
   - Walks all **545** public `Ax*` classes, **20** abstract bases (**16** subtype hierarchies), **282** enums, and **~4,000+** writable properties: asserts 0 unmapped properties and 0 depth-truncated nodes in `IMetadataSchemaProvider`.
   - Auto-synthesizes valid JSON graphs for **every concrete `Ax*` class and every `$type` subtype**, verifies `ISchemaValidator` acceptance + `IMetadataGraphMapper` round-trip equality (`JSON -> Ax* -> JSON`), and runs automated negative mutations per class/property (unknown key, wrong primitive type, invalid enum name, read-only property write, missing `$type` on abstract item) asserting 100% pre-save rejection.
2. **Tier 2 — Batched Maximal-Variation ("Kitchen-Sink") Compiler Suite (`scripts/all-element-types-test.js`, ~15–30 min total):**
   - Guarded strictly to `XvsDemo___10.0.2790.108.json` (refuses to run if `ModelStoreFolder` is not the test store containing `testcust`).
   - Fails immediately if any type in `IElementTypeRegistry` is not exercised by the suite.
   - **Packs maximal variations into composite elements and compiles them together in batched `xppc` + `reportsc` + `LabelC` + `xppbp` passes** (instead of 1 `xppc` invocation per variation!):
     - *Forms:* kitchen-sink forms + pattern forms exercising all 40+ `AxFormControl` classes, `Custom` extension controls, `Root` / `Derived` / `Referenced` data sources, `Parts`, and nested methods on data sources, data fields, and controls + incremental reparent/update/remove.
     - *Tables & Maps & Views & Entities:* tables with all 10 `AxTableField` subtypes, all 5 `AxTableRelationConstraint` subtypes, indexes, field groups, mappings, delete actions, and state machines; views with bound + computed fields of each type; data entities with all 25 mapped/unmapped `AxDataEntityViewBaseField` subtypes + staging sync; composite + aggregate entities.
     - *Queries, Menus, Security, Workflows, Analytics, Reports, Resources:* `AxQuerySimple` + `AxQueryComposite`; menus with all 5 `AxMenuElement` subtypes; privileges/duties/roles + XDS `AxSecurityPolicy` with nested `Table` and `Expression` constraints; all 9 workflow types & providers; KPI + aggregate measurements/dimensions/templates; SSRS auto + precision designs + style/layout templates + embedded images; all **18** extension types + `<LabelId>_Extension` + CoC & event handlers.
   - Single batched `xppc` + `xppbp` compile surfaces every compiler/validator/BP issue across all variations at once; suite asserts 0 unexpected errors, tests incremental `Update` + `Read` + `Delete`, and cleans up `testcust`.
3. **Tier 3 — Characterization Regression Gate Before Porting Existing 30 Types:**
   - Dedicated xUnit characterization tests in `test/server/` for all 7 existing complex domain rules (§2.2 #4) **before** moving code out of `MetaModelBridge`, plus Golden Master (`scripts/golden-master.js`), `form-pattern-test.js`, `scaffold-test.js`, and `security-probes.js`.

---

### 4.6 Phased Execution Plan

1. **Phase 0 — Test-Environment Safety Guard:** Add a shared helper in `scripts/` so **every** write-capable test script (`golden-master.js`, `smoke-test.ps1`, `form-pattern-test.js`, `scaffold-test.js`, `dotnet-xpp-test.js`, `form-edit-test.js`, etc.) requires `XvsDemo___10.0.2790.108.json` / `testcust` in `C:\CustomXppMetadata2vxeu0wu.5pd` and refuses client configurations.
2. **Phase 1 — Complete #19 (`AxForm` & `AxFormExtension` Incremental Authoring):**
   - Fix `ObjectCloner.MakeCopy(stored)` unconditional cloning in `UpdateForm`; add `nodeMethods` / `removeNodeMethods`, `updateDataSources` / `removeDataSources`, and `parts`; fix the `ModelModule` vs `Model` wording in prompts; build & run `form-edit-test.js` (26/26 + nested method & DS checks), `form-pattern-test.js`, `smoke-test.ps1`, `security-probes.js`.
3. **Phase 2 — Ownership Classifier, Policy, Code Extensions & Multi-Project Routing:**
   - Run the quick `xppc` check on Case B (same-package cross-model extension); implement `IOwnershipClassifier`, `IModelProfileService`, `IOwnershipPolicy` (`CallerKind`), full `XppSignature` 1/2/3-arg intrinsic & handler validation, workspace `.rnrproj` routing by model, UI modals, `Description` + `InternalsVisibleTo` in `ModelService`, and `scripts/ownership-test.js`.
4. **Phase 3 — SOLID Element Architecture & Two-Step Migration of Existing 30 Types:**
   - **3A (Behavior-frozen extraction):** Build `IMetadataSchemaProvider` (`$defs`/`oneOf`), `InMemoryOverlayMetadataProvider`, `IPlatformValidatorRunner`, `IElementTypeRegistry`, and characterization unit tests; extract the 30 existing types into `server/ElementTypes/<Area>/` with Golden Master **IDENTICAL**.
   - **3B (Strict pre-save cutover):** Enable atomic 1-step pre-save schema/property/value/validator rejection (removing `IgnoredProperties` save-anyway warnings and 2-step blank-file `CreateObject`), audit `src/scaffolding/` wizards, and verify with Tier 1 mutation tests.
5. **Phase 4 — Full Implementation of Remaining 48 Root & Extension Types + Kitchen-Sink Compiler Suite:**
   - Reverse-engineer `ItemCreationWizard` defaults once during development; implement each remaining area (`DataModel`, `UI`, `Workflow`, `Analytics`, `Security/Config`, `Code/Resources`, `Reports`), turn on startup `VerifyPlatformCoverage` (all 78/78 required), and pass Tier 1 + Tier 2 (`scripts/all-element-types-test.js`).

---

## 5. Incident Log During Earlier Analysis

- **What happened:** Earlier runs invoked `golden-master.js` against the active registry configuration (`<ClientRepo>___...`) and `org2f1d2adc___...`, both pointing to a client repository's `Metadata` folder, creating an untracked `Metadata\testcust` folder twice.
- **Remediation:** Removed `Metadata\testcust` both times and verified clean `git status` in that repository. Updated `.github/copilot-instructions.md` to mandate `XvsDemo___10.0.2790.108.json` (`C:\CustomXppMetadata2vxeu0wu.5pd`). Phase 0 hardens every script in `scripts/` so this can never recur.

## 6. Uncommitted Prototype State in Working Tree

From before analysis-only mode was requested, the working tree contains uncommitted prototype edits for initial `AxForm` control edits (`MetaModelBridge.FormEdits.cs`, `TypeOperations.cs`, `FormExtensions.cs`, `FormExtensionControls.cs`, `FormPatterns.cs`, `FormPatternBuilder.cs`, `Apply.cs`, `Validation.cs`, `Tools.json`, `XppCopilotSystemPrompt.txt`, `XppCopilotGuide.txt`, `scripts/form-edit-test.js`). Before Phase 1 resumes, review against §4.2 (specifically: fix unconditional `ObjectCloner.MakeCopy`, fix the `"same ModelModule"` prompt wording, and add nested form `nodeMethods` + `updateDataSources`/`removeDataSources`).

