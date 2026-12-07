using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Service;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>Create and update of each element type (dispatched through the element type table).</summary>
    public sealed partial class MetaModelBridge
    {
        // ── Private helpers: Create operations ──

        private MetaModelResult CreateClass(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateClass(new AxClass
            {
                Name = req.ObjectName,
                Declaration = "class " + req.ObjectName + "\n{\n}"
            }, saveInfo);
            return Ok("Created AxClass '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateTable(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateTable(new AxTable { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxTable '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateForm(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var form = new AxForm { Name = req.ObjectName };
            EnsureDeclaration(form, "AxForm");
            MetaService.CreateForm(form, saveInfo);
            return Ok("Created AxForm '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateEdt(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string kind = null;
            req.Properties?.TryGetValue("EdtType", out kind);
            string extends = null;
            req.Properties?.TryGetValue("Extends", out extends);
            if (string.IsNullOrEmpty(kind) && !string.IsNullOrEmpty(extends))
            {
                var parent = MetaService.GetExtendedDataType(extends);
                if (parent == null) return Fail("Extends: EDT '" + extends + "' does not exist.");
                kind = parent.GetType().Name.Substring("AxEdt".Length);
            }
            if (string.IsNullOrEmpty(kind))
                kind = req.Properties != null && req.Properties.ContainsKey("EnumType") ? "Enum" : "String";
            if (kind.Equals("DateTime", StringComparison.OrdinalIgnoreCase)) kind = "UtcDateTime";

            Type edtType = typeof(AxEdt).Assembly.GetTypes()
                .FirstOrDefault(t => !t.IsAbstract && typeof(AxEdt).IsAssignableFrom(t) && t.Name.Equals("AxEdt" + kind, StringComparison.OrdinalIgnoreCase));
            if (edtType == null)
                return Fail("Unknown EdtType '" + kind + "'. Use String, Int, Int64, Real, Enum, Date, UtcDateTime, Time, Guid or Container.");

            var edt = (AxEdt)Activator.CreateInstance(edtType);
            edt.Name = req.ObjectName;
            MetaService.CreateExtendedDataType(edt, saveInfo);
            return Ok("Created AxEdt '" + req.ObjectName + "' (" + edtType.Name.Substring("AxEdt".Length) + ").");
        }

        private MetaModelResult CreateEnum(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateEnum(new AxEnum { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxEnum '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateMenuItemDisplay(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var item = new AxMenuItemDisplay { Name = req.ObjectName };
            ApplyTypedMetadata(item, req);
            MetaService.CreateMenuItemDisplay(item, saveInfo);
            return Ok("Created AxMenuItemDisplay '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateMenuItemOutput(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var item = new AxMenuItemOutput { Name = req.ObjectName };
            ApplyTypedMetadata(item, req);
            MetaService.CreateMenuItemOutput(item, saveInfo);
            return Ok("Created AxMenuItemOutput '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateMenuItemAction(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var item = new AxMenuItemAction { Name = req.ObjectName };
            ApplyTypedMetadata(item, req);
            MetaService.CreateMenuItemAction(item, saveInfo);
            return Ok("Created AxMenuItemAction '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateQuery(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var query = new AxQuerySimple { Name = req.ObjectName };
            EnsureDeclaration(query, "AxQuery");
            MetaService.CreateQuery(query, saveInfo);
            return Ok("Created AxQuery '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateView(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var view = new AxView { Name = req.ObjectName };
            EnsureDeclaration(view, "AxView");
            MetaService.CreateView(view, saveInfo);
            return Ok("Created AxView '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateDataEntityView(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            // DataEntityView has no Create API; UpdateDataEntityView creates-or-updates.
            var entity = new AxDataEntityView { Name = req.ObjectName };
            EnsureDeclaration(entity, "AxDataEntityView");
            MetaService.UpdateDataEntityView(entity, saveInfo);
            return Ok("Created AxDataEntityView '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateSecurityPrivilege(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateSecurityPrivilege(new AxSecurityPrivilege { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxSecurityPrivilege '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateSecurityDuty(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateSecurityDuty(new AxSecurityDuty { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxSecurityDuty '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateSecurityRole(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateSecurityRole(new AxSecurityRole { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxSecurityRole '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateService(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var svc = new AxService { Name = req.ObjectName };
            ApplyTypedMetadata(svc, req);
            MetaService.CreateService(svc, saveInfo);
            return Ok("Created AxService '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateServiceGroup(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var grp = new AxServiceGroup { Name = req.ObjectName };
            ApplyTypedMetadata(grp, req);
            MetaService.CreateServiceGroup(grp, saveInfo);
            return Ok("Created AxServiceGroup '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateMenu(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            MetaService.CreateMenu(new AxMenu { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxMenu '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateTile(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var tile = new AxTile { Name = req.ObjectName };
            ApplyTypedMetadata(tile, req);
            MetaService.CreateTile(tile, saveInfo);
            return Ok("Created AxTile '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateConfigurationKey(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var key = new AxConfigurationKey { Name = req.ObjectName };
            ApplyTypedMetadata(key, req);
            MetaService.CreateConfigurationKey(key, saveInfo);
            return Ok("Created AxConfigurationKey '" + req.ObjectName + "'.");
        }

        /// <summary>Workflow categories, types and approvals and reports: built from typedMetadata/properties, saved by their provider's Create.</summary>
        private MetaModelResult CreateViaProvider(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            Type type = ResolveMetadataType(req.ObjectType);
            object sub = SubProvider(req.ObjectType, out Type providerType);
            var create = sub == null || type == null ? null : FindProviderMethod(providerType, "Create", type, typeof(ModelSaveInfo));
            if (create == null) return Fail("The metadata API can't create " + req.ObjectType + ".");
            object element = Activator.CreateInstance(type);
            type.GetProperty("Name")?.SetValue(element, req.ObjectName);
            ApplyTypedMetadata(element, req);
            type.GetProperty("Name")?.SetValue(element, req.ObjectName);
            if (element is AxReport createdReport)
                SyncEmptyReportDataSetParameters(createdReport);
            create.Invoke(sub, new[] { element, saveInfo });
            string msg = "Created " + req.ObjectType + " '" + req.ObjectName + "'.";
            if (element is AxReport savedReport)
            {
                var paramWarnings = CheckReportParameterBindings(savedReport);
                if (paramWarnings.Count > 0) msg += "\nWARNING: " + string.Join("\nWARNING: ", paramWarnings);
            }
            return Ok(msg);
        }

        // ── Private helpers: Extension operations ──

        private MetaModelResult CreateTableExtension(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string error = ValidateNewExtension(req, "AxTable",
                baseName => MetaService.GetTable(baseName) != null,
                () => MetadataProvider.TableExtensions.Exists(req.ObjectName));
            if (error != null) return Fail(error);

            MetadataProvider.TableExtensions.Create(new AxTableExtension { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxTableExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateEnumExtension(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string error = ValidateNewExtension(req, "AxEnum",
                baseName => MetaService.GetEnum(baseName) != null,
                () => MetadataProvider.EnumExtensions.Exists(req.ObjectName));
            if (error != null) return Fail(error);

            MetadataProvider.EnumExtensions.Create(new AxEnumExtension { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxEnumExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult CreateEdtExtension(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string error = ValidateNewExtension(req, "AxEdt",
                baseName => MetaService.GetExtendedDataType(baseName) != null,
                () => MetadataProvider.EdtExtensions.Exists(req.ObjectName));
            if (error != null) return Fail(error);

            MetadataProvider.EdtExtensions.Create(new AxEdtExtension { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxEdtExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateTableExtension(UpdateObjectRequest req)
        {
            var ext = MetaService.GetTableExtension(req.ObjectName);
            if (ext == null)
                return Fail("TableExtension '" + req.ObjectName + "' not found.");

            var saveInfo = GetExtensionSaveInfo("AxTableExtension", req.ObjectName, out string error);
            if (saveInfo == null) return Fail(error);

            ApplyTypedMetadata(ext, req);
            MetadataProvider.TableExtensions.Update(ext, saveInfo);
            return Ok("Updated AxTableExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateEnumExtension(UpdateObjectRequest req)
        {
            var ext = MetaService.GetEnumExtension(req.ObjectName);
            if (ext == null)
                return Fail("EnumExtension '" + req.ObjectName + "' not found.");

            var saveInfo = GetExtensionSaveInfo("AxEnumExtension", req.ObjectName, out string error);
            if (saveInfo == null) return Fail(error);

            ApplyTypedMetadata(ext, req);
            MetadataProvider.EnumExtensions.Update(ext, saveInfo);
            return Ok("Updated AxEnumExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateEdtExtension(UpdateObjectRequest req)
        {
            var ext = MetaService.GetEdtExtension(req.ObjectName);
            if (ext == null)
                return Fail("EdtExtension '" + req.ObjectName + "' not found.");

            var saveInfo = GetExtensionSaveInfo("AxEdtExtension", req.ObjectName, out string error);
            if (saveInfo == null) return Fail(error);

            ApplyTypedMetadata(ext, req);
            MetadataProvider.EdtExtensions.Update(ext, saveInfo);
            return Ok("Updated AxEdtExtension '" + req.ObjectName + "'.");
        }

        private string ValidateNewExtension(CreateObjectRequest req, string baseType,
            Func<string, bool> baseExists, Func<bool> extensionExists)
        {
            if (MetadataProvider == null)
                return "D365FO metadata provider not available; cannot create extensions.";

            int dot = req.ObjectName.IndexOf('.');
            if (dot <= 0 || dot == req.ObjectName.Length - 1)
                return req.ObjectType + " name must be '<Base" + baseType.Substring(2)
                    + ">.<Suffix>' (e.g. CustTable.MyModelExtension).";

            string baseName = req.ObjectName.Substring(0, dot);
            if (!baseExists(baseName))
                return baseType + " '" + baseName + "' not found. The part before '.' must be the name of the object being extended.";

            if (extensionExists())
                return req.ObjectType + " '" + req.ObjectName + "' already exists. Use xpp_update_object to change it.";

            string targetModel = ResolveTargetModelName(req.ModelName);
            if (!IsCustomModel(targetModel))
                return "Extensions must be created in a custom model; '" + (targetModel ?? "<unresolved>")
                    + "' is not one. Pass modelName of your own model.";

            return EvaluateNewExtensionOwnership(req, baseType, baseName, targetModel);
        }

        private ModelSaveInfo GetExtensionSaveInfo(string objectType, string objectName, out string error)
        {
            error = null;
            if (MetadataProvider == null)
            {
                error = "D365FO metadata provider not available; cannot update extensions.";
                return null;
            }

            string modelName = GetObjectModelName(objectType, objectName);
            if (string.IsNullOrEmpty(modelName))
            {
                error = "Cannot resolve model for '" + objectName + "'.";
                return null;
            }

            // Extensions shipped in standard models are not ours to change.
            if (!IsCustomModel(modelName))
            {
                error = objectType + " '" + objectName + "' belongs to standard model '" + modelName
                    + "' and cannot be changed. Create your own extension in a custom model.";
                return null;
            }

            var saveInfo = GetModelSaveInfo(modelName);
            if (saveInfo == null)
                error = "Cannot resolve model for '" + objectName + "'.";
            return saveInfo;
        }

        // ── Private helpers: Update operations ──

        private MetaModelResult UpdateClass(UpdateObjectRequest req)
        {
            var cls = MetaService.GetClass(req.ObjectName);
            if (cls == null)
                return Fail("Class '" + req.ObjectName + "' not found.");

            string ownerModel = GetObjectModelName("AxClass", req.ObjectName);
            var saveInfo = !string.IsNullOrEmpty(ownerModel) ? GetModelSaveInfo(ownerModel) : GetModelSaveInfo(null);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            var candidate = ObjectCloner.MakeCopy(cls);
            if (!string.IsNullOrEmpty(req.Declaration))
                candidate.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            UpdateMethods(candidate.Methods, req.Methods, req.RemoveMethodNames, req.FormatCode);
            ApplyTypedMetadata(candidate, req);

            var notes = new List<string>();
            if (!req.SkipPostCreateRevalidation)
            {
                string codeExtError = ValidateAxClassCodeExtensionPreUpdate(cls, candidate, req, ownerModel, notes);
                if (codeExtError != null)
                    return Fail(codeExtError);
                saveInfo = !string.IsNullOrEmpty(ownerModel) ? GetModelSaveInfo(ownerModel) : GetModelSaveInfo(null);
                if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");
            }

            MetaService.UpdateClass(candidate, saveInfo);
            return Ok("Updated AxClass '" + req.ObjectName + "'." + (notes.Count > 0 ? "\n" + string.Join("\n", notes) : ""));
        }

        private MetaModelResult UpdateTable(UpdateObjectRequest req)
        {
            var tbl = MetaService.GetTable(req.ObjectName);
            if (tbl == null)
                return Fail("Table '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxTable", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            if (!string.IsNullOrEmpty(req.Declaration))
                tbl.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            UpdateMethods(tbl.Methods, req.Methods, req.RemoveMethodNames, req.FormatCode);
            try
            {
                ApplyTypedMetadata(tbl, req);
            }
            catch (Exception ex)
            {
                return Fail("ApplyTypedMetadata failed for AxTable '" + req.ObjectName + "': " + Cause(ex));
            }
            MetaService.UpdateTable(tbl, saveInfo);
            return Ok("Updated AxTable '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateForm(UpdateObjectRequest req)
        {
            var stored = MetaService.GetForm(req.ObjectName);
            if (stored == null)
                return Fail("Form '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxForm", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            var notes = new List<string>();
            string requestError = CheckFormRequest(stored, req, notes);
            if (requestError != null) return Fail(requestError);

            // Always clone stored unconditionally so an exception during declaration/methods/properties/typedMetadata
            // never leaves the cached MetaService instance half-mutated in memory.
            bool edits = HasFormEdits(req);
            EffectiveForm before = null;
            if (edits)
            {
                before = BuildEffectiveForm(req.ObjectName);
                var errors = ValidateFormEdits(stored, before, req);
                if (errors.Count > 0)
                    return Fail("Form not saved. Fix these and retry (call xpp_get_form_layout to see valid parents and siblings):\n  - "
                        + string.Join("\n  - ", errors.Distinct()));
            }
            var frm = ObjectCloner.MakeCopy(stored);

            if (!string.IsNullOrEmpty(req.Declaration))
                frm.SourceCode.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            UpdateMethods(frm.Methods, req.Methods, req.RemoveMethodNames, req.FormatCode);

            // Properties of the design given on the form (Caption, Pattern, ...; Label means Caption) are set on the design.
            var formProperties = req.Properties;
            var designProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (req.Properties != null)
            {
                formProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in req.Properties)
                {
                    string designName = FormDesignPropertyName(kv.Key);
                    if (designName == null) formProperties[kv.Key] = kv.Value;
                    else
                    {
                        designProperties[designName] = kv.Value;
                        notes.Add(kv.Key + " is a property of the form's design: set Design." + designName + ".");
                    }
                }
            }
            var requested = req.Properties;
            req.Properties = formProperties;
            try { ApplyTypedMetadata(frm, req); }
            finally { req.Properties = requested; }
            if (designProperties.Count > 0)
            {
                if (frm.Design == null) frm.Design = new AxFormDesign();
                ApplyProperties(frm.Design, designProperties);
            }

            var report = new List<string>();
            var moved = new List<FormControlDto>();
            if (edits)
            {
                var errorsBefore = new HashSet<string>(RunFormPatternValidator(stored, out _).Where(IsErrorSeverity).Select(FormatDiagnostic));
                report = ApplyFormEdits(frm, req, out moved);
                if ((req.RemoveControls?.Count ?? 0) > 0) notes.AddRange(RemovedControlsInCode(stored, frm, req.RemoveControls));

                var newControls = new Dictionary<string, FormControlDto>(StringComparer.OrdinalIgnoreCase);
                FlattenControls(req.Controls, newControls);
                var patternApplied = ApplyPatternRequiredValues(new PatternTarget
                {
                    Preview = () => BuildEffectiveForm(req.ObjectName, null, frm),
                    Find = name => FindDesignControl(frm.Design, name)?.Control,
                }, newControls.Keys.ToList(), (req.UpdateControls ?? new List<FormControlDto>()).Select(u => u.Name).Where(n => !string.IsNullOrEmpty(n)).ToList());
                if (patternApplied.Count > 0) report.Add("Set as the form pattern requires:\n  - " + string.Join("\n  - ", patternApplied));

                var blocking = RunFormPatternValidator(frm, out _).Where(IsErrorSeverity).Select(FormatDiagnostic)
                    .Where(d => !errorsBefore.Contains(d)).Distinct().ToList();
                if (blocking.Count > 0)
                    return Fail("Form not saved: with this change the build would report:\n  - " + string.Join("\n  - ", blocking)
                        + "\nCall xpp_get_form_layout on the parent to see what its pattern expects, adjust the request and retry. Nothing was saved.");
            }

            MetaService.UpdateForm(frm, saveInfo);

            if (edits)
            {
                var saved = MetadataProvider.Forms.Read(req.ObjectName) ?? frm;
                var toVerify = new List<FormControlDto>(req.Controls ?? new List<FormControlDto>());
                toVerify.AddRange(moved);
                var placement = VerifyFormPlacement(req.ObjectName, toVerify, before, saved,
                    new HashSet<string>(req.RemoveControls ?? new List<string>(), StringComparer.OrdinalIgnoreCase));
                if ((req.RemoveControls?.Count ?? 0) > 0)
                {
                    var after = BuildEffectiveForm(req.ObjectName, null, saved);
                    foreach (string name in req.RemoveControls.Where(n => after.ByName.ContainsKey(n)))
                        placement.Errors.Add("'" + name + "' is still on the form after removal.");
                }
                if (placement.Errors.Count > 0)
                    return Fail("Saved AxForm '" + req.ObjectName + "', but the placement check failed:\n  - " + string.Join("\n  - ", placement.Errors));
                if (placement.Placed.Count > 0) report.Add("Placement verified:\n  - " + string.Join("\n  - ", placement.Placed));
            }
            report.AddRange(notes);
            return Ok("Updated AxForm '" + req.ObjectName + "'." + (report.Count > 0 ? "\n" + string.Join("\n", report) : ""));
        }

        private MetaModelResult UpdateEdt(UpdateObjectRequest req)
        {
            var edt = MetaService.GetExtendedDataType(req.ObjectName);
            if (edt == null)
                return Fail("EDT '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxEdt", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            ApplyTypedMetadata(edt, req);
            MetaService.UpdateExtendedDataType(edt, saveInfo);
            return Ok("Updated AxEdt '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateEnum(UpdateObjectRequest req)
        {
            var enm = MetaService.GetEnum(req.ObjectName);
            if (enm == null)
                return Fail("Enum '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxEnum", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            ApplyTypedMetadata(enm, req);
            // The compiler rejects extensible enums with explicit values.
            if (enm.IsExtensible)
                TrySetPropertyValue(enm, "No", "UseEnumValue");
            MetaService.UpdateEnum(enm, saveInfo);
            return Ok("Updated AxEnum '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateView(UpdateObjectRequest req)
        {
            var view = MetaService.GetView(req.ObjectName);
            if (view == null)
                return Fail("View '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxView", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            if (!string.IsNullOrEmpty(req.Declaration))
                view.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            UpdateMethods(view.Methods, req.Methods, req.RemoveMethodNames, req.FormatCode);
            ApplyTypedMetadata(view, req);
            MetaService.UpdateView(view, saveInfo);
            return Ok("Updated AxView '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateQuery(UpdateObjectRequest req)
        {
            var qry = MetaService.GetQuery(req.ObjectName);
            if (qry == null)
                return Fail("Query '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxQuery", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            ApplyTypedMetadata(qry, req);
            EnsureDeclaration(qry, "AxQuery");
            MetaService.UpdateQuery(qry, saveInfo);
            return Ok("Updated AxQuery '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateDataEntityView(UpdateObjectRequest req)
        {
            var entity = MetaService.GetDataEntityView(req.ObjectName);
            if (entity == null)
                return Fail("DataEntityView '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxDataEntityView", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            if (!string.IsNullOrEmpty(req.Declaration))
                entity.Declaration = PrepareSource(req.Declaration, req.FormatCode);

            ApplyTypedMetadata(entity, req);
            MetaService.UpdateDataEntityView(entity, saveInfo);
            return Ok("Updated AxDataEntityView '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateMenu(UpdateObjectRequest req)
        {
            var menu = MetaService.GetMenu(req.ObjectName);
            if (menu == null)
                return Fail("Menu '" + req.ObjectName + "' not found.");

            var saveInfo = GetModelSaveInfoForObject("AxMenu", req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            ApplyTypedMetadata(menu, req);
            MetaService.UpdateMenu(menu, saveInfo);
            return Ok("Updated AxMenu '" + req.ObjectName + "'.");
        }

        // Simple metadata types (menu items, services, tiles, configuration keys, ...): MetaService.Get<X>/Update<X> by reflection.
        private MetaModelResult UpdateGenericByTypedApi(UpdateObjectRequest req)
        {
            string core = req.ObjectType.StartsWith("Ax", StringComparison.Ordinal) ? req.ObjectType.Substring(2) : req.ObjectType;
            Type metaType = ResolveMetadataType(req.ObjectType);
            var svcType = MetaService.GetType();
            var getter = svcType.GetMethod("Get" + core, new[] { typeof(string) });
            var updater = metaType == null ? null : svcType.GetMethods().FirstOrDefault(m => m.Name == "Update" + core
                && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType.IsAssignableFrom(metaType));
            if (getter == null || updater == null)
                return Fail("Update for type '" + req.ObjectType + "' is not supported.");

            object obj = getter.Invoke(MetaService, new object[] { req.ObjectName });
            if (obj == null)
                return Fail(req.ObjectType + " '" + req.ObjectName + "' not found.");
            var saveInfo = GetModelSaveInfoForObject(req.ObjectType, req.ObjectName);
            if (saveInfo == null) return Fail("Cannot resolve model for '" + req.ObjectName + "'.");

            ApplyTypedMetadata(obj, req);
            if (obj is AxReport updatedReport)
                SyncEmptyReportDataSetParameters(updatedReport);
            updater.Invoke(MetaService, new object[] { obj, saveInfo });
            string msg = "Updated " + req.ObjectType + " '" + req.ObjectName + "'.";
            if (obj is AxReport savedReport)
            {
                var paramWarnings = CheckReportParameterBindings(savedReport);
                if (paramWarnings.Count > 0) msg += "\nWARNING: " + string.Join("\nWARNING: ", paramWarnings);
            }
            return Ok(msg);
        }
    }
}
