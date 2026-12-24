using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class FormExtensionPatch
    {
        public List<FormDataSourcePatchEntry> DataSources { get; } = new List<FormDataSourcePatchEntry>();
        public List<FormControlPatchNode> Controls { get; } = new List<FormControlPatchNode>();
        public List<FormControlPatchNode> UpdateControls { get; } = new List<FormControlPatchNode>();
        public List<string> RemoveControls { get; } = new List<string>();
        public List<FormControlModificationPatchEntry> ControlModifications { get; } = new List<FormControlModificationPatchEntry>();
        public List<string> RemoveControlModifications { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxFormExtension"/> supporting <c>dataSources</c>,
    /// <c>controls</c> / <c>updateControls</c> / <c>removeControls</c> (including nesting inside same-extension containers!),
    /// and <c>controlModifications</c> / <c>removeControlModifications</c>.
    /// </summary>
    public sealed class FormExtensionPatcher : IncrementalPatcherBase<AxFormExtension, FormExtensionPatch>
    {
        private static readonly string[] CreateKeyList = { "dataSources", "controls", "controlModifications" };
        private static readonly string[] UpdateKeyList =
        {
            "dataSources",
            "controls", "updateControls", "removeControls",
            "controlModifications", "removeControlModifications"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly ExtensionModificationCatalog _catalog;
        private readonly FormAuthoringSupport _support;

        public FormExtensionPatcher(
            Func<IMetadataProvider> providerAccessor,
            IMetadataSchemaProvider schemaProvider,
            IMetadataGraphMapper graphMapper,
            ExtensionModificationCatalog catalog = null,
            FormAuthoringSupport support = null)
            : base(CreateKeyList, UpdateKeyList)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _catalog = catalog ?? new ExtensionModificationCatalog();
            _support = support ?? new FormAuthoringSupport(schemaProvider, graphMapper);
        }

        public override PatchPlan<FormExtensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxFormExtension current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new FormExtensionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);

            var provider = _providerAccessor();
            string extName = current?.Name ?? PatchJsonReader.ReadString(rawRequest, "objectName") ?? "";

            patch.DataSources.AddRange(FormAuthoringSupport.ParseFormDataSources(rawRequest, "dataSources", errors));
            patch.Controls.AddRange(FormAuthoringSupport.ParseControlsList(rawRequest, "controls", "controls", errors));
            if (!isCreate)
            {
                patch.UpdateControls.AddRange(FormAuthoringSupport.ParseControlsList(rawRequest, "updateControls", "updateControls", errors));
                var rmCtls = PatchJsonReader.ReadStringArray(rawRequest, "removeControls", "removeControls", errors);
                if (rmCtls != null) patch.RemoveControls.AddRange(rmCtls.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

                var rmMods = PatchJsonReader.ReadStringArray(rawRequest, "removeControlModifications", "removeControlModifications", errors);
                if (rmMods != null) patch.RemoveControlModifications.AddRange(rmMods.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
            }

            ParseControlModifications(rawRequest, patch.ControlModifications, errors);

            if (errors.Count > 0 || provider == null)
                return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);

            if (!DataModelReferenceLookup.TrySplitExtensionName(extName, out string baseFormName, out _))
                return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);

            var effective = _support.BuildEffectiveForm(provider, baseFormName, unsavedExtension: current);
            if (effective == null)
                return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);

            // 1. Validate DataSources
            var dsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in FormIncrementalPatcher.CollectAllDataSources(effective.Form))
                if (!string.IsNullOrEmpty(ds.Name)) dsTables[ds.Name] = ds.Table;

            for (int i = 0; i < patch.DataSources.Count; i++)
            {
                var ds = patch.DataSources[i];
                string dsPath = "dataSources[" + i + "]";
                if (string.IsNullOrWhiteSpace(ds.Name) || string.IsNullOrWhiteSpace(ds.Table))
                {
                    errors.Add(new ValidationIssue(dsPath, "DataSource requires 'name' and 'table'."));
                    continue;
                }
                if (dsTables.ContainsKey(ds.Name))
                    errors.Add(new ValidationIssue(dsPath + ".name", "DataSource '" + ds.Name + "' already exists on form '" + baseFormName + "'."));
                else if (!DataModelReferenceLookup.TableLikeExists(provider, ds.Table))
                    errors.Add(new ValidationIssue(dsPath + ".table", "Table '" + ds.Table + "' not found."));
                else
                    dsTables[ds.Name] = ds.Table;
            }
            for (int i = 0; i < patch.DataSources.Count; i++)
            {
                var ds = patch.DataSources[i];
                if (!string.IsNullOrEmpty(ds.ParentDataSource) && !dsTables.ContainsKey(ds.ParentDataSource))
                    errors.Add(new ValidationIssue("dataSources[" + i + "].parentDataSource", "ParentDataSource '" + ds.ParentDataSource + "' not found on form."));
            }

            // 2. Validate new controls placement & definition (using controlsView so flat sequential controls can parent/anchor to earlier siblings in the same array!)
            var controlsView = _support.BuildEffectiveForm(provider, baseFormName, unsavedExtension: current) ?? effective;
            var requestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < patch.Controls.Count; i++)
            {
                var cDto = patch.Controls[i];
                string cPath = "controls[" + i + "]";
                int errBefore = errors.Count;
                var parentNode = _support.ResolvePlacement(controlsView, cDto, cPath, errors);
                string inheritedDs = parentNode?.Control?.GetType().GetProperty("DataSource")?.GetValue(parentNode.Control) as string;
                _support.ValidateControlDefinition(cDto, inheritedDs, effective, dsTables, provider, requestNames, cPath, errors);
                if (errors.Count == errBefore)
                    _support.RegisterValidatedControlInView(controlsView, parentNode, cDto, addedByExtension: extName);
            }

            // 3. Validate controlModifications
            var addedNow = new Dictionary<string, FormControlPatchNode>(StringComparer.OrdinalIgnoreCase);
            FormAuthoringSupport.FlattenControlNodes(patch.Controls, addedNow);
            var modifiableProps = new HashSet<string>(_catalog.FormControlModifications, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < patch.ControlModifications.Count; i++)
            {
                var mod = patch.ControlModifications[i];
                string mPath = "controlModifications[" + i + "]";
                if (addedNow.ContainsKey(mod.Name))
                {
                    errors.Add(new ValidationIssue(mPath + ".name", "Control '" + mod.Name + "' is added by this request; set properties directly in 'controls'."));
                    continue;
                }
                if (!effective.ByName.TryGetValue(mod.Name, out var targetNode))
                {
                    errors.Add(new ValidationIssue(mPath + ".name", "Control '" + mod.Name + "' not found on form '" + baseFormName + "'."));
                    continue;
                }
                if (string.Equals(targetNode.AddedByExtension, extName, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(
                        mPath + ".name",
                        "Control '" + mod.Name + "' was added by this extension; modify it via 'updateControls' rather than 'controlModifications'."));
                    continue;
                }
                foreach (string pk in mod.Properties.Keys)
                {
                    if (!modifiableProps.Contains(pk))
                    {
                        errors.Add(new ValidationIssue(
                            mPath + ".properties." + pk,
                            "Property '" + pk + "' cannot be modified by AxFormExtension.",
                            allowedValues: modifiableProps.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            if (errors.Count > 0 || isCreate || current == null)
                return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);

            // 4. Validate updateControls, removeControls, removeControlModifications
            var placementPreview = effective;
            if (patch.Controls.Count > 0 && patch.UpdateControls.Any(FormAuthoringSupport.WantsMove))
            {
                var tempExt = ObjectCloner.MakeCopy(current);
                foreach (var cDto in patch.Controls)
                    PlaceExtensionControl(tempExt, _support.BuildFormControl(cDto), cDto);
                placementPreview = _support.BuildEffectiveForm(provider, baseFormName, unsavedExtension: tempExt) ?? effective;
            }

            bool IsOwn(string name) => effective.ByName.TryGetValue(name ?? "", out var n)
                && string.Equals(n.AddedByExtension, extName, StringComparison.OrdinalIgnoreCase);

            var movedOut = new HashSet<string>(patch.UpdateControls.Where(FormAuthoringSupport.WantsMove).Select(u => u.Name ?? ""), StringComparer.OrdinalIgnoreCase);
            var removingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rc in patch.RemoveControls)
            {
                if (!IsOwn(rc))
                {
                    errors.Add(new ValidationIssue(
                        "removeControls",
                        effective.ByName.ContainsKey(rc)
                            ? "Control '" + rc + "' was not added by '" + extName + "' (hide base controls with controlModifications Visible=No)."
                            : "Control '" + rc + "' not found on form."));
                    continue;
                }
                var own = FindOwnControl(current, rc);
                if (own != null)
                {
                    foreach (string subName in CollectSubtreeNames(own.Control, movedOut))
                        removingSet.Add(subName);
                }
            }

            if (removingSet.Count > 0)
            {
                FormAuthoringSupport.ValidateReferencesToRemovedControls(effective, removingSet, "removeControls", errors);
                foreach (var top in current.Controls.Where(t => t.FormControl != null && !removingSet.Contains(t.FormControl.Name) && !movedOut.Contains(t.FormControl.Name)))
                {
                    if (removingSet.Contains(top.Parent ?? "") || removingSet.Contains(top.PreviousSibling ?? ""))
                        errors.Add(new ValidationIssue("removeControls", "Extension control '" + top.FormControl.Name + "' is anchored to a removed control."));
                }
            }

            for (int i = 0; i < patch.UpdateControls.Count; i++)
            {
                var uc = patch.UpdateControls[i];
                string uPath = "updateControls[" + i + "]";
                if (string.IsNullOrWhiteSpace(uc.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "updateControls entry requires 'name'."));
                    continue;
                }
                if (addedNow.ContainsKey(uc.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + uc.Name + "' is added in 'controls'; set its properties there."));
                    continue;
                }
                if (!IsOwn(uc.Name))
                {
                    errors.Add(new ValidationIssue(
                        uPath + ".name",
                        effective.ByName.ContainsKey(uc.Name)
                            ? "Control '" + uc.Name + "' belongs to the base form or another extension; use 'controlModifications'."
                            : "Control '" + uc.Name + "' not found on form."));
                    continue;
                }
                if (removingSet.Contains(uc.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + uc.Name + "' is being removed."));
                    continue;
                }

                var ctl = (AxFormControl)effective.ByName[uc.Name].Control;
                FormAuthoringSupport.ValidateScalarPropsOnClrType(ctl.GetType(), uc.Properties, uPath + ".properties", errors);

                if (FormAuthoringSupport.WantsMove(uc))
                {
                    var targetParent = _support.ResolvePlacement(placementPreview, uc, uPath, errors);
                    if (targetParent != null && removingSet.Contains(targetParent.Name))
                        errors.Add(new ValidationIssue(uPath + ".parent", "New parent '" + targetParent.Name + "' is being removed."));
                }
            }

            foreach (string entry in patch.RemoveControlModifications)
            {
                SplitModKey(entry, out string ctlName, out string propName);
                var mod = current.ControlModifications.FirstOrDefault(m => string.Equals(m.Name, ctlName, StringComparison.OrdinalIgnoreCase));
                if (mod == null)
                    errors.Add(new ValidationIssue("removeControlModifications", "No controlModification found for '" + ctlName + "'."));
                else if (propName != null && !mod.PropertyModifications.Any(p => string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase)))
                    errors.Add(new ValidationIssue("removeControlModifications", "ControlModification on '" + ctlName + "' does not modify '" + propName + "'."));
            }

            return new PatchPlan<FormExtensionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxFormExtension target, FormExtensionPatch patch)
        {
            var report = new List<string>();
            var provider = _providerAccessor();

            foreach (var ds in patch.DataSources)
                target.DataSources.Add(_support.BuildFormDataSource(ds, provider));
            if (patch.DataSources.Count > 0)
                report.Add("Data sources added: " + string.Join(", ", patch.DataSources.Select(d => d.Name)));

            // Place newly added controls first so reparenting in updateControls can nest inside them!
            foreach (var cDto in patch.Controls)
                PlaceExtensionControl(target, _support.BuildFormControl(cDto), cDto);
            if (patch.Controls.Count > 0)
            {
                var all = new Dictionary<string, FormControlPatchNode>(StringComparer.OrdinalIgnoreCase);
                FormAuthoringSupport.FlattenControlNodes(patch.Controls, all);
                report.Add("Controls added: " + string.Join(", ", all.Keys));
            }

            foreach (var uc in patch.UpdateControls)
            {
                var own = FindOwnControl(target, uc.Name);
                if (own == null) continue;
                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(uc.DataSource)) props["DataSource"] = uc.DataSource;
                if (!string.IsNullOrEmpty(uc.DataField)) props["DataField"] = uc.DataField;
                if (!string.IsNullOrEmpty(uc.DataGroup)) props["DataGroup"] = uc.DataGroup;
                if (!string.IsNullOrEmpty(uc.Label) && FormAuthoringSupport.ResolveLabelPropertyName(own.Control.GetType()) is string lblProp)
                    props[lblProp] = uc.Label;
                if (uc.Properties != null) foreach (var kv in uc.Properties) props[kv.Key] = kv.Value;
                if (props.Count > 0) _graphMapper.ApplyScalarProperties(own.Control, props);

                if (FormAuthoringSupport.WantsMove(uc))
                {
                    DetachOwnControl(target, own);
                    PlaceExtensionControl(target, own.Control, uc);
                    report.Add("Control moved: " + uc.Name + " -> " + uc.Parent);
                }
                else if (props.Count > 0)
                {
                    report.Add("Control updated: " + uc.Name);
                }
            }

            foreach (string rc in patch.RemoveControls)
            {
                var own = FindOwnControl(target, rc);
                if (own == null) continue;
                var names = new HashSet<string>(CollectSubtreeNames(own.Control, null), StringComparer.OrdinalIgnoreCase);
                DetachOwnControl(target, own);
                foreach (var mod in target.ControlModifications.Where(m => names.Contains(m.Name)).ToList())
                    target.ControlModifications.Remove(mod);
                report.Add("Control removed: " + rc);
            }

            foreach (var mod in patch.ControlModifications)
            {
                var existing = target.ControlModifications.FirstOrDefault(m => string.Equals(m.Name, mod.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new AxExtensionModification { Name = mod.Name };
                    target.ControlModifications.Add(existing);
                }
                foreach (var kv in mod.Properties)
                {
                    var ep = existing.PropertyModifications.FirstOrDefault(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (ep != null) ep.Value = kv.Value;
                    else existing.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                }
                report.Add("Control modification applied: " + mod.Name);
            }

            foreach (string rmMod in patch.RemoveControlModifications)
            {
                SplitModKey(rmMod, out string ctlName, out string propName);
                var mod = target.ControlModifications.FirstOrDefault(m => string.Equals(m.Name, ctlName, StringComparison.OrdinalIgnoreCase));
                if (mod == null) continue;
                if (propName == null)
                {
                    target.ControlModifications.Remove(mod);
                }
                else
                {
                    foreach (var p in mod.PropertyModifications.Where(x => string.Equals(x.Name, propName, StringComparison.OrdinalIgnoreCase)).ToList())
                        mod.PropertyModifications.Remove(p);
                    if (mod.PropertyModifications.Count == 0)
                        target.ControlModifications.Remove(mod);
                }
                report.Add("Control modification removed: " + rmMod);
            }

            return report;
        }

        internal sealed class OwnControlHit
        {
            public AxFormExtensionControl Top;
            public AxFormControl Control;
            public IList<AxFormControl> ParentList;
        }

        internal static OwnControlHit FindOwnControl(AxFormExtension ext, string name)
        {
            if (ext?.Controls == null || string.IsNullOrWhiteSpace(name)) return null;
            foreach (var top in ext.Controls)
            {
                if (top?.FormControl == null) continue;
                if (string.Equals(top.FormControl.Name, name, StringComparison.OrdinalIgnoreCase))
                    return new OwnControlHit { Top = top, Control = top.FormControl };
                var nested = SearchNested(top.FormControl, name);
                if (nested != null)
                {
                    nested.Top = top;
                    return nested;
                }
            }
            return null;

            OwnControlHit SearchNested(AxFormControl container, string targetName)
            {
                if (!(container.GetType().GetProperty("Controls")?.GetValue(container) is IList<AxFormControl> children))
                    return null;
                foreach (var c in children)
                {
                    if (c == null) continue;
                    if (string.Equals(c.Name, targetName, StringComparison.OrdinalIgnoreCase))
                        return new OwnControlHit { Control = c, ParentList = children };
                    var hit = SearchNested(c, targetName);
                    if (hit != null) return hit;
                }
                return null;
            }
        }

        private static void DetachOwnControl(AxFormExtension ext, OwnControlHit own)
        {
            if (own.ParentList == null) ext.Controls.Remove(own.Top);
            else own.ParentList.Remove(own.Control);
        }

        /// <summary>
        /// Places a control inside a same-extension container if its parent belongs to this extension
        /// (preventing <c>ParentOfAdditionalControlNotFound</c>), otherwise adds a top-level <see cref="AxFormExtensionControl"/>.
        /// </summary>
        internal static void PlaceExtensionControl(AxFormExtension ext, AxFormControl control, FormControlPatchNode placement)
        {
            var ownParent = FormAuthoringSupport.IsDesignRoot(placement.Parent) ? null : FindOwnControl(ext, placement.Parent)?.Control;
            if (ownParent?.GetType().GetProperty("Controls")?.GetValue(ownParent) is IList<AxFormControl> children)
            {
                int idx = placement.Position == "begin" ? 0 : children.Count;
                if (placement.Position == "after")
                {
                    for (int i = 0; i < children.Count; i++)
                        if (string.Equals(children[i].Name, placement.PreviousSibling, StringComparison.OrdinalIgnoreCase)) idx = i + 1;
                }
                children.Insert(idx, control);
                return;
            }

            var posType = placement.Position == "after" ? ExtensionItemPositionType.AfterItem
                : placement.Position == "begin" ? ExtensionItemPositionType.Begin
                : ExtensionItemPositionType.End;

            ext.Controls.Add(new AxFormExtensionControl
            {
                Name = control.Name,
                FormControl = control,
                Parent = FormAuthoringSupport.IsDesignRoot(placement.Parent) ? null : placement.Parent,
                PositionType = posType,
                PreviousSibling = posType == ExtensionItemPositionType.AfterItem ? placement.PreviousSibling : null
            });
        }

        private static IEnumerable<string> CollectSubtreeNames(AxFormControl ctl, HashSet<string> skip)
        {
            if (ctl == null || (skip != null && skip.Contains(ctl.Name))) yield break;
            yield return ctl.Name;
            foreach (var child in FormExtensionMerger.ChildrenOf(ctl))
                foreach (string n in CollectSubtreeNames(child, skip))
                    yield return n;
        }

        private static void ParseControlModifications(
            IReadOnlyDictionary<string, object> req,
            List<FormControlModificationPatchEntry> target,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "controlModifications", "controlModifications", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string mPath = "controlModifications[" + i + "]";
                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(mPath + ".name", "controlModifications entry requires 'name'."));
                    continue;
                }
                var props = PatchJsonReader.ReadStringDictionary(d, "properties", mPath, errors);
                if (props == null || props.Count == 0)
                {
                    errors.Add(new ValidationIssue(mPath + ".properties", "controlModifications 'properties' cannot be empty."));
                    continue;
                }
                target.Add(new FormControlModificationPatchEntry { Name = name, Properties = props });
            }
        }

        private static void SplitModKey(string raw, out string controlName, out string propName)
        {
            int dot = (raw ?? "").LastIndexOf('.');
            controlName = dot > 0 ? raw.Substring(0, dot) : raw;
            propName = dot > 0 ? raw.Substring(dot + 1) : null;
        }
    }

    /// <summary>
    /// Extension rule set for <see cref="AxFormExtension"/> validating placement against merged effective form,
    /// <see cref="ExtensionModificationCatalog"/> root/control/dataSource modifications, and duplicate control/dataSource checks.
    /// </summary>
    public sealed class FormExtensionRuleSet : IExtensionRuleSet<AxFormExtension, AxForm>
    {
        private readonly ExtensionModificationCatalog _catalog;
        private readonly FormAuthoringSupport _support;

        public FormExtensionRuleSet(
            IMetadataSchemaProvider schemaProvider,
            IMetadataGraphMapper graphMapper,
            ExtensionModificationCatalog catalog = null,
            FormAuthoringSupport support = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
            _support = support ?? new FormAuthoringSupport(schemaProvider, graphMapper);
        }

        public string ExtensionObjectType => "AxFormExtension";
        public string BaseObjectType => "AxForm";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxFormExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxFormExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxFormExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxFormExtension name must be '<BaseForm>.<Suffix>' (e.g. 'SalesTable.MyExtension')."));
                return issues;
            }

            AxForm baseForm = provider?.Forms?.Read(baseName);
            if (baseForm == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxForm '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseForm, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxFormExtension candidate, AxForm baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            // Build effective form WITHOUT candidate first to check collisions and anchors against base + other extensions.
            var otherPairs = new List<KeyValuePair<string, AxFormExtension>>();
            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.FormExtensions.GetPrimaryKeys(), baseElement.Name))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var other = provider.FormExtensions.Read(extKey);
                if (other != null)
                    otherPairs.Add(new KeyValuePair<string, AxFormExtension>(extKey, ObjectCloner.MakeCopy(other)));
            }

            var mergedWithoutSelf = ObjectCloner.MakeCopy(baseElement);
            if (mergedWithoutSelf.Design == null)
                mergedWithoutSelf.Design = new AxFormDesign { Name = "FormDesign" };
            FormExtensionMerger.Merge(mergedWithoutSelf, otherPairs);

            var existingControls = new Dictionary<string, AxFormControl>(StringComparer.OrdinalIgnoreCase);
            foreach (var rootCtl in mergedWithoutSelf.Design.Controls)
                IndexControls(rootCtl, existingControls);

            var existingDs = new HashSet<string>(
                FormIncrementalPatcher.CollectAllDataSources(mergedWithoutSelf).Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);

            // 1. Validate candidate DataSources
            foreach (var ds in candidate.DataSources ?? Enumerable.Empty<AxFormDataSourceRoot>())
            {
                if (ds == null) continue;
                if (existingDs.Contains(ds.Name))
                    issues.Add(new ValidationIssue("DataSources[" + ds.Name + "]", "DataSource '" + ds.Name + "' already exists on form '" + baseElement.Name + "' or another extension."));
                if (string.IsNullOrWhiteSpace(ds.Table) || !DataModelReferenceLookup.TableLikeExists(provider, ds.Table))
                    issues.Add(new ValidationIssue("DataSources[" + ds.Name + "].Table", "Table '" + ds.Table + "' not found."));
            }

            // 2. Validate candidate Controls placement & uniqueness
            var ownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var extCtl in candidate.Controls ?? Enumerable.Empty<AxFormExtensionControl>())
            {
                if (extCtl?.FormControl == null) continue;
                FormExtensionMerger.Collect(extCtl.FormControl, n =>
                {
                    if (!ownNames.Add(n))
                        issues.Add(new ValidationIssue("Controls[" + n + "]", "Duplicate control name '" + n + "' inside '" + candidate.Name + "'."));
                    else if (existingControls.ContainsKey(n))
                        issues.Add(new ValidationIssue("Controls[" + n + "]", "Control '" + n + "' already exists on form '" + baseElement.Name + "' or another extension."));
                });

                if (!string.IsNullOrWhiteSpace(extCtl.Parent))
                {
                    if (ownNames.Contains(extCtl.Parent))
                    {
                        issues.Add(new ValidationIssue(
                            "Controls[" + extCtl.FormControl.Name + "].Parent",
                            "Control '" + extCtl.FormControl.Name + "' references same-extension container '" + extCtl.Parent
                            + "' as a top-level Parent; nest it inside '" + extCtl.Parent + ".Controls' instead."));
                    }
                    else if (!existingControls.TryGetValue(extCtl.Parent, out var parentCtl))
                    {
                        issues.Add(new ValidationIssue("Controls[" + extCtl.FormControl.Name + "].Parent", "Parent control '" + extCtl.Parent + "' not found on merged form '" + baseElement.Name + "'."));
                    }
                    else if (!FormAuthoringSupport.IsContainerControlInstance(parentCtl))
                    {
                        issues.Add(new ValidationIssue("Controls[" + extCtl.FormControl.Name + "].Parent", "Parent control '" + extCtl.Parent + "' is not a container."));
                    }
                }

                if (extCtl.PositionType == ExtensionItemPositionType.AfterItem)
                {
                    if (string.IsNullOrWhiteSpace(extCtl.PreviousSibling))
                        issues.Add(new ValidationIssue("Controls[" + extCtl.FormControl.Name + "].PreviousSibling", "AfterItem placement requires PreviousSibling."));
                    else if (!existingControls.ContainsKey(extCtl.PreviousSibling) && !ownNames.Contains(extCtl.PreviousSibling))
                        issues.Add(new ValidationIssue("Controls[" + extCtl.FormControl.Name + "].PreviousSibling", "PreviousSibling '" + extCtl.PreviousSibling + "' not found on form '" + baseElement.Name + "'."));
                }
            }

            // 3. Validate root PropertyModifications, ControlModifications, DataSourceModifications
            var allowedRoot = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var pm in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedRoot.Contains(pm.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + pm.Name + "]",
                        "Property '" + pm.Name + "' cannot be modified by AxFormExtension.",
                        allowedValues: allowedRoot.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }

            var allowedCtlMods = new HashSet<string>(_catalog.FormControlModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var cm in candidate.ControlModifications ?? Enumerable.Empty<AxExtensionModification>())
            {
                if (cm == null || string.IsNullOrWhiteSpace(cm.Name)) continue;
                if (ownNames.Contains(cm.Name))
                {
                    issues.Add(new ValidationIssue("ControlModifications[" + cm.Name + "]", "An extension cannot modify its own control '" + cm.Name + "' via ControlModifications."));
                    continue;
                }
                if (!existingControls.ContainsKey(cm.Name))
                {
                    issues.Add(new ValidationIssue("ControlModifications[" + cm.Name + "]", "Control '" + cm.Name + "' not found on form '" + baseElement.Name + "'."));
                    continue;
                }
                foreach (var pm in cm.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                {
                    if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedCtlMods.Contains(pm.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "ControlModifications[" + cm.Name + "]." + pm.Name,
                            "Control property '" + pm.Name + "' cannot be modified by AxFormExtension.",
                            allowedValues: allowedCtlMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            var allowedDsMods = new HashSet<string>(_catalog.FormDataSourceModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var dm in candidate.DataSourceModifications ?? Enumerable.Empty<AxExtensionModification>())
            {
                if (dm == null || string.IsNullOrWhiteSpace(dm.Name)) continue;
                if (!existingDs.Contains(dm.Name))
                {
                    issues.Add(new ValidationIssue("DataSourceModifications[" + dm.Name + "]", "DataSource '" + dm.Name + "' not found on form '" + baseElement.Name + "'."));
                    continue;
                }
                foreach (var pm in dm.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                {
                    if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedDsMods.Contains(pm.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "DataSourceModifications[" + dm.Name + "]." + pm.Name,
                            "DataSource property '" + pm.Name + "' cannot be modified by AxFormExtension.",
                            allowedValues: allowedDsMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            return issues;
        }

        private static void IndexControls(AxFormControl ctl, Dictionary<string, AxFormControl> map)
        {
            if (ctl == null || string.IsNullOrEmpty(ctl.Name)) return;
            map[ctl.Name] = ctl;
            foreach (var child in FormExtensionMerger.ChildrenOf(ctl))
                IndexControls(child, map);
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxFormExtension"/> (<c>IMetadataProvider.FormExtensions</c>).
    /// </summary>
    public sealed class AxFormExtensionHandler : ElementHandler<AxFormExtension>
    {
        private readonly FormAuthoringSupport _support;

        public AxFormExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            IMetadataSchemaProvider schemaProvider,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IReadOutputWriter readOutput,
            ExtensionModificationCatalog extensionCatalog = null,
            FormAuthoringSupport support = null,
            FormExtensionPatcher patcher = null,
            FormExtensionRuleSet ruleSet = null,
            IElementTemplate<AxFormExtension> template = null)
            : base(
                "AxFormExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxFormExtension>("AxFormExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new FormExtensionPatcher(providerAccessor, schemaProvider, graphMapper, extensionCatalog, support ?? new FormAuthoringSupport(schemaProvider, graphMapper)),
                extensionRules: ruleSet ?? new FormExtensionRuleSet(schemaProvider, graphMapper, extensionCatalog, support ?? new FormAuthoringSupport(schemaProvider, graphMapper)))
        {
            _support = support ?? new FormAuthoringSupport(schemaProvider, graphMapper);
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
        }

        private readonly IReadOutputWriter _readOutput;

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxFormExtension candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseFormName, out _))
            {
                // Auto-populate pattern required values on extension controls before PlatformValidatorRunner executes!
                var ownControlNames = new List<string>();
                foreach (var top in candidate.Controls ?? Enumerable.Empty<AxFormExtensionControl>())
                    if (top?.FormControl != null)
                        FormExtensionMerger.Collect(top.FormControl, n => ownControlNames.Add(n));

                if (ownControlNames.Count > 0)
                {
                    _support.ApplyPatternRequiredValues(
                        () => _support.BuildEffectiveForm(provider, baseFormName, unsavedExtension: candidate),
                        name => FormExtensionPatcher.FindOwnControl(candidate, name)?.Control,
                        ownControlNames,
                        null);
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxFormExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
            result.DataSources = (element.DataSources ?? Enumerable.Empty<AxFormDataSourceRoot>())
                .Where(ds => ds != null)
                .Select(ds => new QueryDataSourceDto
                {
                    Name = ds.Name,
                    Table = ds.Table,
                    ParentDataSource = ds.JoinSource,
                    LinkType = string.IsNullOrEmpty(ds.JoinSource) ? null : ds.LinkType.ToString(),
                    Properties = NullIfEmpty(_readOutput.NonDefaultScalars(ds, "Name", "Type", "ElementPosition", "Table", "JoinSource", "LinkType"))
                }).ToList();

            result.Controls = (element.Controls ?? Enumerable.Empty<AxFormExtensionControl>())
                .Where(c => c?.FormControl != null)
                .Select(c =>
                {
                    var dto = ExtractControlDto(c.FormControl);
                    dto.Parent = c.Parent;
                    dto.Position = c.PositionType == ExtensionItemPositionType.AfterItem ? "after"
                        : c.PositionType == ExtensionItemPositionType.Begin ? "begin" : "end";
                    dto.PreviousSibling = c.PreviousSibling;
                    return dto;
                }).ToList();

            result.ControlModifications = (element.ControlModifications ?? Enumerable.Empty<AxExtensionModification>())
                .Where(m => m != null)
                .Select(m => new ControlModificationDto
                {
                    Name = m.Name,
                    Properties = DataModelReferenceLookup.ExtractPropertyModifications(m.PropertyModifications)
                }).ToList();
        }

        private static Dictionary<string, string> NullIfEmpty(Dictionary<string, string> d) => d == null || d.Count == 0 ? null : d;

        // Everything the control has set, in the shape the 'controls' input takes, so the read output round-trips.
        private FormControlDto ExtractControlDto(AxFormControl ctl)
        {
            var dto = new FormControlDto
            {
                Name = ctl.Name,
                ControlType = ctl.Type.ToString(),
                DataSource = ctl.GetType().GetProperty("DataSource")?.GetValue(ctl) as string,
                DataField = ctl.GetType().GetProperty("DataField")?.GetValue(ctl) as string,
                DataGroup = ctl.GetType().GetProperty("DataGroup")?.GetValue(ctl) as string,
                Label = (ctl.GetType().GetProperty("Label")?.GetValue(ctl) as string)
                        ?? (ctl.GetType().GetProperty("Caption")?.GetValue(ctl) as string),
                Properties = NullIfEmpty(_readOutput.NonDefaultScalars(ctl, "Name", "Type", "ElementPosition", "DataSource", "DataField", "DataGroup", "Label", "Caption")),
                Extension = ctl.FormControlExtension?.Name,
                ExtensionProperties = NullIfEmpty(ctl.FormControlExtension?.ExtensionProperties?.Cast<AxFormControlExtensionProperty>()
                    .Where(p => !string.IsNullOrEmpty(p?.Name) && !string.IsNullOrEmpty(p.Value))
                    .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Value))
            };
            foreach (var child in FormExtensionMerger.ChildrenOf(ctl))
                dto.Controls.Add(ExtractControlDto(child));
            return dto;
        }
    }
}
