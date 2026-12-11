using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class FormPatch
    {
        public string Declaration { get; set; }
        public List<FormDataSourcePatchEntry> DataSources { get; } = new List<FormDataSourcePatchEntry>();
        public List<FormDataSourcePatchEntry> UpdateDataSources { get; } = new List<FormDataSourcePatchEntry>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<FormPartPatchEntry> Parts { get; } = new List<FormPartPatchEntry>();
        public List<string> RemoveParts { get; } = new List<string>();
        public List<FormControlPatchNode> Controls { get; } = new List<FormControlPatchNode>();
        public List<FormControlPatchNode> UpdateControls { get; } = new List<FormControlPatchNode>();
        public List<string> RemoveControls { get; } = new List<string>();
        public List<FormNodeMethodPatchEntry> NodeMethods { get; } = new List<FormNodeMethodPatchEntry>();
        public List<FormNodeMethodRemovalPatchEntry> RemoveNodeMethods { get; } = new List<FormNodeMethodRemovalPatchEntry>();
    }

    /// <summary>
    /// Full atomic incremental patcher for <see cref="AxForm"/>:
    /// 1. Additions (<c>dataSources</c>, <c>parts</c>, <c>controls</c>)
    /// 2. Updates &amp; moves (<c>updateDataSources</c>, <c>updateControls</c> — including moves into new containers)
    /// 3. Nested X++ methods (<c>nodeMethods</c>, <c>removeNodeMethods</c>)
    /// 4. Removals (<c>removeControls</c>, <c>removeDataSources</c>, <c>removeParts</c>)
    /// </summary>
    public sealed class FormIncrementalPatcher : IncrementalPatcherBase<AxForm, FormPatch>
    {
        private static readonly string[] CreateKeyList = { "dataSources", "controls", "parts", "nodeMethods" };
        private static readonly string[] UpdateKeyList =
        {
            "dataSources", "updateDataSources", "removeDataSources",
            "controls", "updateControls", "removeControls",
            "parts", "removeParts",
            "nodeMethods", "removeNodeMethods"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly FormAuthoringSupport _support;

        public FormIncrementalPatcher(
            Func<IMetadataProvider> providerAccessor,
            IMetadataSchemaProvider schemaProvider,
            IMetadataGraphMapper graphMapper,
            FormAuthoringSupport support = null)
            : base(CreateKeyList, UpdateKeyList)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _support = support ?? new FormAuthoringSupport(schemaProvider, graphMapper);
        }

        public override PatchPlan<FormPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxForm current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new FormPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<FormPatch>(patch, errors, warnings);

            patch.Declaration = PatchJsonReader.ReadString(rawRequest, "declaration", "Declaration");
            var provider = _providerAccessor();

            patch.DataSources.AddRange(FormAuthoringSupport.ParseFormDataSources(rawRequest, "dataSources", errors));
            if (!isCreate)
                patch.UpdateDataSources.AddRange(FormAuthoringSupport.ParseFormDataSources(rawRequest, "updateDataSources", errors));

            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeControls", patch.RemoveControls, errors);
            ReadRemovals(rawRequest, "removeParts", patch.RemoveParts, errors);

            patch.Controls.AddRange(FormAuthoringSupport.ParseControlsList(rawRequest, "controls", "controls", errors));
            if (!isCreate)
                patch.UpdateControls.AddRange(FormAuthoringSupport.ParseControlsList(rawRequest, "updateControls", "updateControls", errors));

            ParseParts(rawRequest, patch.Parts, errors);
            ParseNodeMethods(rawRequest, patch.NodeMethods, errors);
            if (!isCreate)
                ParseRemoveNodeMethods(rawRequest, patch.RemoveNodeMethods, errors);

            if (errors.Count > 0)
                return new PatchPlan<FormPatch>(patch, errors, warnings);

            bool hasIncremental = patch.DataSources.Count > 0 || patch.UpdateDataSources.Count > 0 || patch.RemoveDataSources.Count > 0
                || patch.Controls.Count > 0 || patch.UpdateControls.Count > 0 || patch.RemoveControls.Count > 0
                || patch.Parts.Count > 0 || patch.RemoveParts.Count > 0
                || patch.NodeMethods.Count > 0 || patch.RemoveNodeMethods.Count > 0;

            if (!hasIncremental || current == null || provider == null)
                return new PatchPlan<FormPatch>(patch, errors, warnings);

            // Default parent on top-level controls to "Design" unless anchored via position="after".
            foreach (var c in patch.Controls)
            {
                if (string.IsNullOrWhiteSpace(c.Parent)
                    && !string.Equals(c.Position?.Trim(), "after", StringComparison.OrdinalIgnoreCase))
                {
                    c.Parent = FormAuthoringSupport.DesignRootName;
                }
            }

            var before = _support.BuildEffectiveForm(provider, current.Name, unsavedBase: current);

            // 1. Validate DataSources additions, updates, removals
            var dsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in CollectAllDataSources(before.Form))
                if (!string.IsNullOrEmpty(ds.Name)) dsTables[ds.Name] = ds.Table;

            for (int i = 0; i < patch.DataSources.Count; i++)
            {
                var ds = patch.DataSources[i];
                string dsPath = "dataSources[" + i + "]";
                if (string.IsNullOrWhiteSpace(ds.Name) || string.IsNullOrWhiteSpace(ds.Table))
                {
                    errors.Add(new ValidationIssue(dsPath, "Form dataSource requires 'name' and 'table'."));
                    continue;
                }
                if (dsTables.ContainsKey(ds.Name))
                {
                    errors.Add(new ValidationIssue(dsPath + ".name", "DataSource '" + ds.Name + "' already exists on form '" + current.Name + "'."));
                    continue;
                }
                if (!DataModelReferenceLookup.TableLikeExists(provider, ds.Table))
                {
                    errors.Add(new ValidationIssue(dsPath + ".table", "Table '" + ds.Table + "' not found."));
                    continue;
                }
                if (!string.IsNullOrEmpty(ds.ParentDataSource) && before.DataSourceAddedBy.TryGetValue(ds.ParentDataSource, out string dsOwner))
                {
                    errors.Add(new ValidationIssue(dsPath + ".parentDataSource", "Base-form data source '" + ds.Name + "' cannot join to extension data source '" + ds.ParentDataSource + "' (" + dsOwner + ")."));
                }
                dsTables[ds.Name] = ds.Table;
            }
            for (int i = 0; i < patch.DataSources.Count; i++)
            {
                var ds = patch.DataSources[i];
                if (!string.IsNullOrEmpty(ds.ParentDataSource) && !dsTables.ContainsKey(ds.ParentDataSource))
                    errors.Add(new ValidationIssue("dataSources[" + i + "].parentDataSource", "ParentDataSource '" + ds.ParentDataSource + "' not found on form."));
            }

            var removingDs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rmDs in patch.RemoveDataSources)
            {
                if (before.DataSourceAddedBy.TryGetValue(rmDs, out string extOwner))
                {
                    errors.Add(new ValidationIssue("removeDataSources", "DataSource '" + rmDs + "' belongs to extension '" + extOwner + "'; remove it there."));
                    continue;
                }
                var dsHit = FindFormDataSource(current, rmDs, out _);
                if (dsHit == null)
                {
                    errors.Add(new ValidationIssue("removeDataSources", "DataSource '" + rmDs + "' not found on form '" + current.Name + "'."));
                    continue;
                }
                foreach (var sub in WalkSubtree(dsHit))
                    if (!string.IsNullOrEmpty(sub.Name)) removingDs.Add(sub.Name);
            }

            for (int i = 0; i < patch.UpdateDataSources.Count; i++)
            {
                var uds = patch.UpdateDataSources[i];
                string uPath = "updateDataSources[" + i + "]";
                if (string.IsNullOrWhiteSpace(uds.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "updateDataSources entry requires 'name'."));
                    continue;
                }
                if (before.DataSourceAddedBy.TryGetValue(uds.Name, out string extOwner))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "DataSource '" + uds.Name + "' belongs to extension '" + extOwner + "'."));
                    continue;
                }
                var dsHit = FindFormDataSource(current, uds.Name, out _);
                if (dsHit == null)
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "DataSource '" + uds.Name + "' not found on form."));
                    continue;
                }
                if (removingDs.Contains(uds.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "DataSource '" + uds.Name + "' cannot be both updated and removed."));
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(uds.Table))
                {
                    if (!DataModelReferenceLookup.TableLikeExists(provider, uds.Table))
                        errors.Add(new ValidationIssue(uPath + ".table", "Table '" + uds.Table + "' not found."));
                    else
                        dsTables[uds.Name] = uds.Table;
                }
                FormAuthoringSupport.ValidateScalarPropsOnClrType(dsHit.GetType(), uds.Properties, uPath + ".properties", errors);
            }

            // 2. Validate Controls additions (using controlsView so flat sequential controls can parent/anchor to earlier siblings in the same array!)
            var controlsView = _support.BuildEffectiveForm(provider, current.Name, unsavedBase: current) ?? before;
            var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < patch.Controls.Count; i++)
            {
                var cDto = patch.Controls[i];
                string cPath = "controls[" + i + "]";
                int errBefore = errors.Count;
                var parentNode = _support.ResolvePlacement(controlsView, cDto, cPath, errors);
                if (parentNode != null && parentNode.AddedByExtension != null)
                {
                    errors.Add(new ValidationIssue(cPath + ".parent", "Base-form control '" + cDto.Name + "' cannot be placed inside extension container '" + parentNode.Name + "' (" + parentNode.AddedByExtension + ")."));
                }
                if (!string.IsNullOrEmpty(cDto.PreviousSibling)
                    && controlsView.ByName.TryGetValue(cDto.PreviousSibling, out var sibNode)
                    && sibNode.AddedByExtension != null)
                {
                    errors.Add(new ValidationIssue(cPath + ".previousSibling", "Base-form control '" + cDto.Name + "' cannot anchor after extension control '" + sibNode.Name + "' (" + sibNode.AddedByExtension + ")."));
                }
                string inheritedDs = parentNode?.Control?.GetType().GetProperty("DataSource")?.GetValue(parentNode.Control) as string;
                _support.ValidateControlDefinition(cDto, inheritedDs, before, dsTables, provider, newNames, cPath, errors, warnings);
                if (errors.Count == errBefore)
                    _support.RegisterValidatedControlInView(controlsView, parentNode, cDto, addedByExtension: null);
            }
            FormAuthoringSupport.ValidateQuickFilterTargets(patch.Controls, controlsView, "controls", errors, warnings);

            if (errors.Count > 0)
                return new PatchPlan<FormPatch>(patch, errors, warnings);

            // Build preview including newly added containers so atomic reparenting via updateControls validates cleanly!
            var preview = before;
            var addedByName = new Dictionary<string, FormControlPatchNode>(StringComparer.OrdinalIgnoreCase);
            FormAuthoringSupport.FlattenControlNodes(patch.Controls, addedByName);
            if (addedByName.Count > 0 && patch.UpdateControls.Any(FormAuthoringSupport.WantsMove))
            {
                var work = ObjectCloner.MakeCopy(current);
                var anchored = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var dsDto in patch.DataSources)
                    work.DataSources.Add(_support.BuildFormDataSource(dsDto, provider));
                foreach (var cDto in patch.Controls)
                    FormAuthoringSupport.PlaceInDesign(work, _support.BuildFormControl(cDto), cDto, anchored);
                preview = _support.BuildEffectiveForm(provider, current.Name, unsavedBase: work) ?? before;
            }

            // 3. Validate removeControls & updateControls
            var movedOut = new HashSet<string>(
                patch.UpdateControls.Where(FormAuthoringSupport.WantsMove).Select(u => u.Name ?? ""),
                StringComparer.OrdinalIgnoreCase);
            var removingControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rc in patch.RemoveControls)
            {
                if (!before.ByName.TryGetValue(rc, out var cNode))
                {
                    errors.Add(new ValidationIssue("removeControls", "Control '" + rc + "' not found on form '" + current.Name + "'."));
                    continue;
                }
                if (cNode.AddedByExtension != null)
                {
                    errors.Add(new ValidationIssue("removeControls", "Control '" + rc + "' belongs to extension '" + cNode.AddedByExtension + "'; remove it there."));
                    continue;
                }
                CollectNodeNames(cNode, movedOut, removingControls);
            }

            if (removingControls.Count > 0)
            {
                foreach (string extName in before.ExtensionNames)
                {
                    var ext = provider.FormExtensions.Read(extName);
                    if (ext == null) continue;
                    foreach (var top in ext.Controls ?? Enumerable.Empty<AxFormExtensionControl>())
                    {
                        if (removingControls.Contains(top.Parent ?? "") || removingControls.Contains(top.PreviousSibling ?? ""))
                        {
                            errors.Add(new ValidationIssue(
                                "removeControls",
                                "Extension '" + extName + "' anchors control '" + top.FormControl?.Name + "' to removed control '"
                                + (removingControls.Contains(top.Parent ?? "") ? top.Parent : top.PreviousSibling) + "'."));
                        }
                    }
                    foreach (var mod in ext.ControlModifications ?? Enumerable.Empty<AxExtensionModification>())
                    {
                        if (removingControls.Contains(mod.Name ?? ""))
                            errors.Add(new ValidationIssue("removeControls", "Extension '" + extName + "' modifies control '" + mod.Name + "'; update that extension first."));
                    }
                }
            }

            for (int i = 0; i < patch.UpdateControls.Count; i++)
            {
                var u = patch.UpdateControls[i];
                string uPath = "updateControls[" + i + "]";
                if (string.IsNullOrWhiteSpace(u.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "updateControls entry requires 'name'."));
                    continue;
                }
                if (addedByName.ContainsKey(u.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + u.Name + "' is added in 'controls'; set its properties there."));
                    continue;
                }
                if (!before.ByName.TryGetValue(u.Name, out var node))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + u.Name + "' not found on form."));
                    continue;
                }
                if (node.AddedByExtension != null)
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + u.Name + "' belongs to extension '" + node.AddedByExtension + "'."));
                    continue;
                }
                if (removingControls.Contains(u.Name))
                {
                    errors.Add(new ValidationIssue(uPath + ".name", "Control '" + u.Name + "' is being removed."));
                    continue;
                }

                var ctl = (AxFormControl)node.Control;
                if (!string.IsNullOrWhiteSpace(u.ControlType)
                    && _support.ControlClasses.ContainsKey(u.ControlType)
                    && !string.Equals(ctl.Type.ToString(), u.ControlType, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(uPath + ".controlType", "Control type cannot be changed in place ('" + ctl.Type + "' -> '" + u.ControlType + "')."));
                }

                FormAuthoringSupport.ValidateScalarPropsOnClrType(ctl.GetType(), u.Properties, uPath + ".properties", errors);

                if (FormAuthoringSupport.WantsMove(u))
                {
                    var targetParent = _support.ResolvePlacement(preview, u, uPath, errors);
                    if (targetParent != null)
                    {
                        if (targetParent.AddedByExtension != null)
                            errors.Add(new ValidationIssue(uPath + ".parent", "Base-form control cannot move into extension container '" + targetParent.Name + "'."));
                        else if (removingControls.Contains(targetParent.Name))
                            errors.Add(new ValidationIssue(uPath + ".parent", "New parent '" + targetParent.Name + "' is being removed."));
                        else if (preview.ByName.TryGetValue(u.Name, out var movingNode))
                        {
                            var ownSubtree = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            CollectNodeNames(movingNode, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ownSubtree);
                            if (ownSubtree.Contains(targetParent.Name))
                                errors.Add(new ValidationIssue(uPath + ".parent", "Cannot move control '" + u.Name + "' into itself or one of its children."));
                        }
                    }
                    if (string.Equals(u.PreviousSibling, u.Name, StringComparison.OrdinalIgnoreCase))
                        errors.Add(new ValidationIssue(uPath + ".previousSibling", "previousSibling cannot be the control itself."));
                }
            }

            // 4. Check surviving control bindings against removedDataSources
            if (removingDs.Count > 0)
            {
                foreach (var n in before.ByName.Values)
                {
                    if (removingControls.Contains(n.Name)) continue;
                    string boundDs = n.Control?.GetType().GetProperty("DataSource")?.GetValue(n.Control) as string;
                    var upd = patch.UpdateControls.FirstOrDefault(u => string.Equals(u.Name, n.Name, StringComparison.OrdinalIgnoreCase));
                    if (upd?.DataSource != null) boundDs = upd.DataSource;
                    if (!string.IsNullOrEmpty(boundDs) && removingDs.Contains(boundDs))
                    {
                        errors.Add(new ValidationIssue("removeDataSources", "removeDataSources '" + boundDs + "': control '" + n.Name + "' still binds to dataSource '" + boundDs + "'; rebind or remove that control first."));
                    }
                }
            }

            // 5. Validate Parts & RemoveParts
            foreach (string rp in patch.RemoveParts)
            {
                if (!current.Parts.Any(p => string.Equals(p.Name, rp, StringComparison.OrdinalIgnoreCase)))
                    errors.Add(new ValidationIssue("removeParts", "Part '" + rp + "' not found on form '" + current.Name + "'."));
            }

            for (int i = 0; i < patch.Parts.Count; i++)
            {
                var pt = patch.Parts[i];
                string pPath = "parts[" + i + "]";
                if (string.IsNullOrWhiteSpace(pt.Name))
                {
                    errors.Add(new ValidationIssue(pPath + ".name", "Form part requires 'name'."));
                    continue;
                }
                string mi = !string.IsNullOrWhiteSpace(pt.MenuItemName) ? pt.MenuItemName : pt.Name;
                if (!provider.MenuItemDisplays.Exists(mi))
                    errors.Add(new ValidationIssue(pPath + ".menuItemName", "Display menu item '" + mi + "' not found."));
                if (!string.IsNullOrEmpty(pt.DataSource) && (!dsTables.ContainsKey(pt.DataSource) || removingDs.Contains(pt.DataSource)))
                    errors.Add(new ValidationIssue(pPath + ".dataSource", "DataSource '" + pt.DataSource + "' not found on form."));
                FormAuthoringSupport.ValidateScalarPropsOnClrType(typeof(AxFormPartReference), pt.Properties, pPath + ".properties", errors);
            }

            // 6. Validate nodeMethods & removeNodeMethods
            for (int i = 0; i < patch.NodeMethods.Count; i++)
            {
                var nm = patch.NodeMethods[i];
                string nmPath = "nodeMethods[" + i + "]";
                if (!TryParseNodePath(nm.Path, out var kind, out string first, out string second, out string parseErr))
                {
                    errors.Add(new ValidationIssue(nmPath + ".path", parseErr));
                    continue;
                }
                ValidateNodeMethodTarget(current, before, kind, first, second, addedByName, dsTables, removingDs, removingControls, nmPath, errors);
                if (nm.Methods.Count == 0)
                    errors.Add(new ValidationIssue(nmPath + ".methods", "methods list cannot be empty."));
                foreach (string src in nm.Methods)
                {
                    string mName = ExtractMethodName(src);
                    if (string.IsNullOrEmpty(mName)
                        || string.Equals(mName, "unknownMethod", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mName, "classDeclaration", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new ValidationIssue(nmPath + ".methods", "could not parse a valid X++ method signature from source (pass full X++ method source, e.g. 'public void clicked()\\n{\\n    super();\\n}')."));
                    }
                }
            }

            for (int i = 0; i < patch.RemoveNodeMethods.Count; i++)
            {
                var rnm = patch.RemoveNodeMethods[i];
                string rnmPath = "removeNodeMethods[" + i + "]";
                if (!TryParseNodePath(rnm.Path, out _, out _, out _, out string parseErr))
                    errors.Add(new ValidationIssue(rnmPath + ".path", parseErr));
            }

            return new PatchPlan<FormPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxForm target, FormPatch patch)
        {
            var report = new List<string>();
            var provider = _providerAccessor();
            var anchored = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (target.Design == null)
                target.Design = new AxFormDesign { Name = "FormDesign" };

            if (!string.IsNullOrWhiteSpace(patch.Declaration))
            {
                string formattedDecl = AxFormHandler.NormalizeFormDeclaration(patch.Declaration, formatCode: false);
                var cd = target.Methods.FirstOrDefault(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase));
                if (cd != null) cd.Source = formattedDecl;
                else target.Methods.Insert(0, new AxMethod { Name = "classDeclaration", Source = formattedDecl });
                if (target.SourceCode != null)
                    target.SourceCode.Declaration = null;
            }

            // Phase 1: Additions (dataSources, parts, controls)
            foreach (var ds in patch.DataSources)
                target.DataSources.Add(_support.BuildFormDataSource(ds, provider));
            if (patch.DataSources.Count > 0)
                report.Add("Data sources added: " + string.Join(", ", patch.DataSources.Select(d => d.Name)));

            var partsAdded = new List<string>();
            var partsUpdated = new List<string>();
            foreach (var pt in patch.Parts)
            {
                var part = target.Parts.FirstOrDefault(p => string.Equals(p.Name, pt.Name, StringComparison.OrdinalIgnoreCase));
                bool isNew = part == null;
                if (isNew)
                {
                    part = new AxFormPartReference
                    {
                        Name = pt.Name,
                        MenuItemName = !string.IsNullOrWhiteSpace(pt.MenuItemName) ? pt.MenuItemName : pt.Name
                    };
                    target.Parts.Add(part);
                }
                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (pt.Properties != null) foreach (var kv in pt.Properties) props[kv.Key] = kv.Value;
                if (!string.IsNullOrWhiteSpace(pt.MenuItemName)) props["MenuItemName"] = pt.MenuItemName;
                if (pt.DataSource != null) props["DataSource"] = pt.DataSource;
                if (pt.DataSourceRelation != null) props["DataSourceRelation"] = pt.DataSourceRelation;
                if (props.Count > 0) _graphMapper.ApplyScalarProperties(part, props);
                if (isNew) partsAdded.Add(part.Name + " (" + part.MenuItemName + ")");
                else partsUpdated.Add(part.Name);
            }
            if (partsAdded.Count > 0) report.Add("Parts added: " + string.Join(", ", partsAdded));
            if (partsUpdated.Count > 0) report.Add("Parts updated: " + string.Join("; ", partsUpdated));

            foreach (var c in patch.Controls)
                FormAuthoringSupport.PlaceInDesign(target, _support.BuildFormControl(c), c, anchored);
            if (patch.Controls.Count > 0)
            {
                var allAdded = new Dictionary<string, FormControlPatchNode>(StringComparer.OrdinalIgnoreCase);
                FormAuthoringSupport.FlattenControlNodes(patch.Controls, allAdded);
                report.Add("Controls added: " + string.Join(", ", allAdded.Keys));
            }

            // Phase 2: Updates & moves (updateDataSources, updateControls)
            var dsUpdated = new List<string>();
            foreach (var uds in patch.UpdateDataSources)
            {
                var dsHit = FindFormDataSource(target, uds.Name, out _);
                if (dsHit == null) continue;
                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (uds.Properties != null) foreach (var kv in uds.Properties) props[kv.Key] = kv.Value;
                if (!string.IsNullOrEmpty(uds.Table)) props["Table"] = uds.Table;
                if (uds.ParentDataSource != null) props["JoinSource"] = uds.ParentDataSource;
                if (!string.IsNullOrEmpty(uds.LinkType)) props["LinkType"] = uds.LinkType;
                if (props.Count > 0)
                {
                    _graphMapper.ApplyScalarProperties(dsHit, props);
                    dsUpdated.Add(uds.Name + " (" + string.Join(", ", props.Select(kv => kv.Key + "=" + kv.Value)) + ")");
                }
            }
            if (dsUpdated.Count > 0) report.Add("Data sources updated: " + string.Join("; ", dsUpdated));

            var controlsUpdated = new List<string>();
            var controlsMoved = new List<string>();
            foreach (var uc in patch.UpdateControls)
            {
                var ctl = FormAuthoringSupport.FindDesignControl(target.Design, uc.Name, out var siblings);
                if (ctl == null) continue;
                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(uc.DataSource)) props["DataSource"] = uc.DataSource;
                if (!string.IsNullOrEmpty(uc.DataField)) props["DataField"] = uc.DataField;
                if (!string.IsNullOrEmpty(uc.DataGroup)) props["DataGroup"] = uc.DataGroup;
                if (!string.IsNullOrEmpty(uc.Label) && FormAuthoringSupport.ResolveLabelPropertyName(ctl.GetType()) is string lblProp)
                    props[lblProp] = uc.Label;
                if (uc.Properties != null) foreach (var kv in uc.Properties) props[kv.Key] = kv.Value;
                if (props.Count > 0)
                {
                    _graphMapper.ApplyScalarProperties(ctl, props);
                    controlsUpdated.Add(uc.Name + " (" + string.Join(", ", props.Select(kv => kv.Key + "=" + kv.Value)) + ")");
                }

                if (FormAuthoringSupport.WantsMove(uc) && siblings != null)
                {
                    siblings.Remove(ctl);
                    FormAuthoringSupport.PlaceInDesign(target, ctl, uc, anchored);
                    controlsMoved.Add(uc.Name + " -> " + uc.Parent + " (" + uc.Position + (uc.Position == "after" ? " " + uc.PreviousSibling : "") + ")");
                }
            }
            if (controlsUpdated.Count > 0) report.Add("Controls updated: " + string.Join("; ", controlsUpdated));
            if (controlsMoved.Count > 0) report.Add("Controls moved: " + string.Join("; ", controlsMoved));

            // Phase 3: Nested node methods (nodeMethods, removeNodeMethods)
            var nodeMethodsUpdated = new List<string>();
            foreach (var nm in patch.NodeMethods)
            {
                var methodsCol = ResolveNodeMethodsCollection(target, provider, nm.Path, createFieldIfMissing: true, out string canonicalPath);
                if (methodsCol == null) continue;
                var namesAdded = new List<string>();
                foreach (string rawSrc in nm.Methods)
                {
                    string cleanSrc = ElementHandler<AxForm>.IndentMethodSource(ElementHandler<AxForm>.PrepareMethodOrDeclSource(rawSrc, formatCode: true));
                    string mName = ExtractMethodName(cleanSrc);
                    if (string.IsNullOrEmpty(mName)) continue;
                    var existing = methodsCol.FirstOrDefault(m => string.Equals(m.Name, mName, StringComparison.OrdinalIgnoreCase));
                    if (existing != null) existing.Source = cleanSrc;
                    else methodsCol.Add(new AxMethod { Name = mName, Source = cleanSrc });
                    namesAdded.Add(mName);
                }
                if (namesAdded.Count > 0)
                    nodeMethodsUpdated.Add(canonicalPath + " (" + string.Join(", ", namesAdded) + ")");
            }
            if (nodeMethodsUpdated.Count > 0) report.Add("Node methods updated: " + string.Join("; ", nodeMethodsUpdated));

            var nodeMethodsRemoved = new List<string>();
            foreach (var rnm in patch.RemoveNodeMethods)
            {
                var methodsCol = ResolveNodeMethodsCollection(target, provider, rnm.Path, createFieldIfMissing: false, out string canonicalPath);
                if (methodsCol == null) continue;
                var namesRemoved = new List<string>();
                foreach (string rmName in rnm.MethodNames)
                {
                    var existing = methodsCol.FirstOrDefault(m => string.Equals(m.Name, rmName, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        methodsCol.Remove(existing);
                        namesRemoved.Add(rmName);
                    }
                }
                if (namesRemoved.Count > 0)
                    nodeMethodsRemoved.Add(canonicalPath + " (" + string.Join(", ", namesRemoved) + ")");
            }
            if (nodeMethodsRemoved.Count > 0) report.Add("Node methods removed: " + string.Join("; ", nodeMethodsRemoved));

            // Phase 4: Removals (removeControls, removeDataSources, removeParts)
            var controlsRemoved = new List<string>();
            foreach (string rc in patch.RemoveControls)
            {
                var ctl = FormAuthoringSupport.FindDesignControl(target.Design, rc, out var siblings);
                if (ctl != null && siblings != null)
                {
                    int subCount = 0;
                    FormExtensionMerger.Collect(ctl, _ => subCount++);
                    siblings.Remove(ctl);
                    controlsRemoved.Add(rc + (subCount > 1 ? " (with " + (subCount - 1) + " child control(s))" : ""));
                }
            }
            if (controlsRemoved.Count > 0) report.Add("Controls removed: " + string.Join(", ", controlsRemoved));

            var dsRemoved = new List<string>();
            foreach (string rds in patch.RemoveDataSources)
            {
                var dsHit = FindFormDataSource(target, rds, out var remover);
                if (dsHit != null && remover != null)
                {
                    remover();
                    dsRemoved.Add(dsHit.Name);
                }
            }
            if (dsRemoved.Count > 0) report.Add("Data sources removed: " + string.Join(", ", dsRemoved));

            var partsRemoved = new List<string>();
            foreach (string rp in patch.RemoveParts)
            {
                var part = target.Parts.FirstOrDefault(p => string.Equals(p.Name, rp, StringComparison.OrdinalIgnoreCase));
                if (part != null && target.Parts.Remove(part))
                    partsRemoved.Add(part.Name);
            }
            if (partsRemoved.Count > 0) report.Add("Parts removed: " + string.Join(", ", partsRemoved));

            if (patch.Controls.Count > 0 || controlsMoved.Count > 0)
                report.Add("Placement verified.");

            return report;
        }

        // ── Helpers ──

        private enum NodeKind { DataSource, DataSourceField, Control }

        private static bool TryParseNodePath(string rawPath, out NodeKind kind, out string first, out string second, out string error)
        {
            kind = NodeKind.Control;
            first = null;
            second = null;
            error = null;

            string cleaned = (rawPath ?? "").Trim().Replace('\\', '/').Trim('/');
            var parts = cleaned.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
            if (parts.Count > 2 && string.Equals(parts[parts.Count - 1], "Methods", StringComparison.OrdinalIgnoreCase))
                parts.RemoveAt(parts.Count - 1);

            if (parts.Count == 2 && (parts[0].Equals("DataSources", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("DataSource", StringComparison.OrdinalIgnoreCase)))
            {
                kind = NodeKind.DataSource;
                first = parts[1];
                return true;
            }
            if (parts.Count == 4
                && (parts[0].Equals("DataSources", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("DataSource", StringComparison.OrdinalIgnoreCase))
                && (parts[2].Equals("Fields", StringComparison.OrdinalIgnoreCase) || parts[2].Equals("Field", StringComparison.OrdinalIgnoreCase)))
            {
                kind = NodeKind.DataSourceField;
                first = parts[1];
                second = parts[3];
                return true;
            }
            if (parts.Count == 2 && (parts[0].Equals("Controls", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("Control", StringComparison.OrdinalIgnoreCase)))
            {
                kind = NodeKind.Control;
                first = parts[1];
                return true;
            }
            if (parts.Count == 3 && parts[0].Equals("Design", StringComparison.OrdinalIgnoreCase)
                && (parts[1].Equals("Controls", StringComparison.OrdinalIgnoreCase) || parts[1].Equals("Control", StringComparison.OrdinalIgnoreCase)))
            {
                kind = NodeKind.Control;
                first = parts[2];
                return true;
            }

            error = "Invalid node path '" + rawPath + "'. Expected 'DataSources/<Ds>', 'DataSources/<Ds>/Fields/<Field>', or 'Controls/<Control>'.";
            return false;
        }

        private static void ValidateNodeMethodTarget(
            AxForm stored,
            EffectiveFormView before,
            NodeKind kind,
            string first,
            string second,
            Dictionary<string, FormControlPatchNode> addedControls,
            Dictionary<string, string> dsTables,
            HashSet<string> removingDs,
            HashSet<string> removingControls,
            string path,
            List<ValidationIssue> errors)
        {
            switch (kind)
            {
                case NodeKind.DataSource:
                    if (removingDs.Contains(first))
                        errors.Add(new ValidationIssue(path + ".path", "DataSource '" + first + "' is being removed."));
                    else if (before.DataSourceAddedBy.TryGetValue(first, out string dsExt))
                        errors.Add(new ValidationIssue(path + ".path", "DataSource '" + first + "' belongs to extension '" + dsExt + "'; use CoC [ExtensionOf(formDataSourceStr(...))]."));
                    else if (FindFormDataSource(stored, first, out _) == null && !dsTables.ContainsKey(first))
                        errors.Add(new ValidationIssue(path + ".path", "DataSource '" + first + "' not found on form."));
                    break;

                case NodeKind.DataSourceField:
                    if (removingDs.Contains(first))
                        errors.Add(new ValidationIssue(path + ".path", "DataSource '" + first + "' is being removed."));
                    else if (!dsTables.ContainsKey(first))
                        errors.Add(new ValidationIssue(path + ".path", "DataSource '" + first + "' not found on form."));
                    break;

                default:
                    if (removingControls.Contains(first))
                        errors.Add(new ValidationIssue(path + ".path", "Control '" + first + "' is being removed."));
                    else if (before.ByName.TryGetValue(first, out var cn))
                    {
                        if (cn.AddedByExtension != null)
                            errors.Add(new ValidationIssue(path + ".path", "Control '" + first + "' belongs to extension '" + cn.AddedByExtension + "'; use CoC [ExtensionOf(formControlStr(...))]."));
                    }
                    else if (!addedControls.ContainsKey(first))
                    {
                        errors.Add(new ValidationIssue(path + ".path", "control '" + first + "' not found on form."));
                    }
                    break;
            }
        }

        private static KeyedObjectCollection<AxMethod> ResolveNodeMethodsCollection(
            AxForm form,
            IMetadataProvider provider,
            string rawPath,
            bool createFieldIfMissing,
            out string canonicalPath)
        {
            canonicalPath = rawPath;
            if (!TryParseNodePath(rawPath, out var kind, out string first, out string second, out _))
                return null;

            switch (kind)
            {
                case NodeKind.DataSource:
                    canonicalPath = "DataSources/" + first;
                    return (FindFormDataSource(form, first, out _) as AxFormDataSourceRoot)?.Methods;

                case NodeKind.DataSourceField:
                    canonicalPath = "DataSources/" + first + "/Fields/" + second;
                    var ds = FindFormDataSource(form, first, out _);
                    if (ds == null) return null;
                    var f = ds.Fields.FirstOrDefault(x => string.Equals(x.DataField ?? x.Name, second, StringComparison.OrdinalIgnoreCase));
                    if (f == null && createFieldIfMissing)
                    {
                        f = new AxFormDataSourceField { DataField = second };
                        ds.Fields.Add(f);
                    }
                    return f?.Methods;

                default:
                    canonicalPath = "Controls/" + first;
                    return FormAuthoringSupport.FindDesignControl(form.Design, first, out _)?.Methods;
            }
        }

        internal static AxFormDataSource FindFormDataSource(AxForm form, string name, out Action removeAction)
        {
            removeAction = null;
            if (form?.DataSources == null || string.IsNullOrWhiteSpace(name)) return null;
            foreach (var root in form.DataSources)
            {
                if (root == null) continue;
                if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    removeAction = () => form.DataSources.Remove(root);
                    return root;
                }
                var nested = SearchNested(root, name, out removeAction);
                if (nested != null) return nested;
            }
            return null;

            AxFormDataSource SearchNested(AxFormDataSource parent, string targetName, out Action rem)
            {
                rem = null;
                var derivedCol = (parent as AxFormDataSourceRoot)?.DerivedDataSources ?? (parent as AxFormDataSourceDerived)?.DerivedDataSources;
                if (derivedCol != null)
                {
                    foreach (var d in derivedCol)
                    {
                        if (d == null) continue;
                        if (string.Equals(d.Name, targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            rem = () => derivedCol.Remove(d);
                            return d;
                        }
                        var hit = SearchNested(d, targetName, out rem);
                        if (hit != null) return hit;
                    }
                }
                if (parent.ReferencedDataSources != null)
                {
                    foreach (var r in parent.ReferencedDataSources)
                    {
                        if (r == null) continue;
                        if (string.Equals(r.Name, targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            rem = () => parent.ReferencedDataSources.Remove(r);
                            return r;
                        }
                        var hit = SearchNested(r, targetName, out rem);
                        if (hit != null) return hit;
                    }
                }
                return null;
            }
        }

        internal static IEnumerable<AxFormDataSource> CollectAllDataSources(AxForm form)
        {
            if (form?.DataSources == null) yield break;
            foreach (var r in form.DataSources)
                foreach (var ds in WalkSubtree(r))
                    yield return ds;
        }

        private static IEnumerable<AxFormDataSource> WalkSubtree(AxFormDataSource ds)
        {
            if (ds == null) yield break;
            yield return ds;
            var derivedCol = (ds as AxFormDataSourceRoot)?.DerivedDataSources ?? (ds as AxFormDataSourceDerived)?.DerivedDataSources;
            if (derivedCol != null)
                foreach (var d in derivedCol)
                    foreach (var x in WalkSubtree(d))
                        yield return x;
            if (ds.ReferencedDataSources != null)
                foreach (var r in ds.ReferencedDataSources)
                    foreach (var x in WalkSubtree(r))
                        yield return x;
        }

        private static void CollectNodeNames(EffectiveControlNode node, HashSet<string> skip, HashSet<string> target)
        {
            if (node == null || skip.Contains(node.Name)) return;
            target.Add(node.Name);
            foreach (var c in node.Children)
                CollectNodeNames(c, skip, target);
        }

        private static void ParseParts(IReadOnlyDictionary<string, object> req, List<FormPartPatchEntry> target, List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "parts", "parts", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string pPath = "parts[" + i + "]";
                target.Add(new FormPartPatchEntry
                {
                    Name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim(),
                    MenuItemName = PatchJsonReader.ReadString(d, "menuItemName", "MenuItemName")?.Trim(),
                    MenuItemType = PatchJsonReader.ReadString(d, "menuItemType", "MenuItemType")?.Trim(),
                    DataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource")?.Trim(),
                    DataSourceRelation = PatchJsonReader.ReadString(d, "dataSourceRelation", "DataSourceRelation")?.Trim(),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", pPath, errors)
                });
            }
        }

        private static void ParseNodeMethods(IReadOnlyDictionary<string, object> req, List<FormNodeMethodPatchEntry> target, List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "nodeMethods", "nodeMethods", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string nPath = "nodeMethods[" + i + "]";
                var entry = new FormNodeMethodPatchEntry
                {
                    Path = PatchJsonReader.ReadString(d, "path", "Path")
                };
                var methods = PatchJsonReader.ReadStringArray(d, "methods", nPath + ".methods", errors);
                if (methods != null) entry.Methods.AddRange(methods);
                target.Add(entry);
            }
        }

        private static void ParseRemoveNodeMethods(IReadOnlyDictionary<string, object> req, List<FormNodeMethodRemovalPatchEntry> target, List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, "removeNodeMethods", "removeNodeMethods", errors);
            if (objs == null) return;
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string nPath = "removeNodeMethods[" + i + "]";
                var entry = new FormNodeMethodRemovalPatchEntry
                {
                    Path = PatchJsonReader.ReadString(d, "path", "Path")
                };
                var names = PatchJsonReader.ReadStringArray(d, "methodNames", nPath + ".methodNames", errors);
                if (names != null) entry.MethodNames.AddRange(names.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                target.Add(entry);
            }
        }

        private static void ReadRemovals(IReadOnlyDictionary<string, object> req, string key, List<string> target, List<ValidationIssue> errors)
        {
            var arr = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (arr == null) return;
            foreach (string s in arr)
                if (!string.IsNullOrWhiteSpace(s)) target.Add(s.Trim());
        }

        private static string ExtractMethodName(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            string name = ElementHandler<AxForm>.ExtractMethodName(source);
            return string.Equals(name, "unknownMethod", StringComparison.OrdinalIgnoreCase) ? null : name;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxForm"/> (<c>IMetadataProvider.Forms</c>).
    /// Integrates design property aliases, full atomic incremental editing, pattern auto-values,
    /// <c>AxFormPatternValidator</c> &amp; <c>AxFormValidator</c> via <see cref="IPlatformValidatorRunner"/>,
    /// and bounded <see cref="Read"/> omitting thousand-node <c>Design.Controls</c> subtrees while pointing to <c>xpp_get_form_layout</c>.
    /// </summary>
    public sealed class AxFormHandler : ElementHandler<AxForm>
    {
        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly FormAuthoringSupport _support;
        private readonly System.Threading.AsyncLocal<ElementWriteInput> _activeInput =
            new System.Threading.AsyncLocal<ElementWriteInput>();

        public AxFormHandler(
            Func<IMetadataProvider> providerAccessor,
            IMetadataSchemaProvider schemaProvider,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            FormAuthoringSupport support = null,
            FormIncrementalPatcher patcher = null,
            IElementTemplate<AxForm> template = null,
            IFormPatternApplier patternApplier = null,
            IReadOutputWriter readOutput = null)
            : base(
                "AxForm",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxForm>("AxForm"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new FormIncrementalPatcher(providerAccessor, schemaProvider, graphMapper, support ?? new FormAuthoringSupport(schemaProvider, graphMapper)),
                propertyAliasTargets: BuildDesignAliases())
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _support = support ?? new FormAuthoringSupport(schemaProvider, graphMapper);
            _patternApplier = patternApplier;
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
        }

        private readonly IReadOutputWriter _readOutput;

        public override MetaModelResult Create(ElementWriteInput input)
        {
            string guardErr = CheckTypedMetadataVsIncrementalGuard(stored: null, input);
            if (guardErr != null)
                return new MetaModelResult { Success = false, Message = guardErr + " Nothing was saved." };

            // A pattern is more than the Design property: its controls and versioned property values. Save the form without it,
            // then apply it with the pattern engine (as xpp_apply_form_pattern), so one call gives a form that passes the pattern check.
            string pattern = TakeDesignPattern(ref input, out string patternVersion);
            if (pattern != null)
            {
                string refusal = CheckPatternRequest(input.ObjectName, pattern, patternVersion);
                if (refusal != null)
                    return new MetaModelResult { Success = false, Message = refusal + " Nothing was saved." };
            }

            _activeInput.Value = input;
            MetaModelResult res;
            try { res = base.Create(input); }
            finally { _activeInput.Value = null; }

            if (res.Success)
            {
                AppendDesignAliasReport(input, res);
                if (pattern != null)
                {
                    string applied = ApplyRequestedPattern(input, pattern, patternVersion, res);
                    res.Message += "\n" + applied;
                }
            }
            return res;
        }

        /// <summary>The form pattern engine (null when the host has none, e.g. in unit tests).</summary>
        private readonly IFormPatternApplier _patternApplier;

        private static string TakeDesignPattern(ref ElementWriteInput input, out string version)
        {
            version = null;
            if (input?.Properties == null) return null;
            string patternKey = input.Properties.Keys.FirstOrDefault(k => string.Equals(k, "Pattern", StringComparison.OrdinalIgnoreCase));
            if (patternKey == null || string.IsNullOrWhiteSpace(input.Properties[patternKey])) return null;
            string pattern = input.Properties[patternKey].Trim();
            if (string.Equals(pattern, "Custom", StringComparison.OrdinalIgnoreCase)) return null;
            var rest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in input.Properties)
            {
                if (string.Equals(kv.Key, "PatternVersion", StringComparison.OrdinalIgnoreCase)) version = string.IsNullOrWhiteSpace(kv.Value) ? null : kv.Value.Trim();
                else if (!string.Equals(kv.Key, patternKey, StringComparison.Ordinal)) rest[kv.Key] = kv.Value;
            }
            input = new ElementWriteInput(input.ObjectType, input.ObjectName, input.RawJson, input.ParsedRequest, input.SaveInfo, input.TargetModel,
                input.TypedMetadataJson, rest, input.Declaration, input.Methods, input.RemoveMethodNames, input.FormatCode);
            return pattern;
        }

        private string CheckPatternRequest(string formName, string pattern, string version)
        {
            if (_patternApplier == null)
                return "'Pattern' cannot be set as a property: a pattern also needs its controls. Create the form without it, then apply the pattern with xpp_apply_form_pattern.";
            var json = new JavaScriptSerializer();
            var preview = json.DeserializeObject(_patternApplier.ApplyFormPatternJson(json.Serialize(new Dictionary<string, object>
            {
                ["objectName"] = formName, ["pattern"] = pattern, ["patternVersion"] = version, ["checkOnly"] = true,
            }))) as Dictionary<string, object>;
            return preview != null && preview.TryGetValue("success", out object ok) && ok is bool b && b ? null
                : "Pattern '" + pattern + (version == null ? "" : " " + version) + "': "
                  + ((preview?.TryGetValue("message", out object m) == true ? m as string : null) ?? "not a form pattern.")
                      .Replace("List the patterns with list_form_patterns.", "").Trim()
                  + " List the form patterns with xpp_apply_form_pattern (no objectName).";
        }

        private string ApplyRequestedPattern(ElementWriteInput input, string pattern, string version, MetaModelResult res)
        {
            string dataSource = input.Properties.FirstOrDefault(kv => string.Equals(kv.Key, "DataSource", StringComparison.OrdinalIgnoreCase)).Value;
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var body = new Dictionary<string, object> { ["objectName"] = input.ObjectName, ["pattern"] = pattern };
            if (version != null) body["patternVersion"] = version;
            if (!string.IsNullOrWhiteSpace(dataSource)) body["dataSource"] = dataSource;
            var result = json.DeserializeObject(_patternApplier.ApplyFormPatternJson(json.Serialize(body))) as Dictionary<string, object>;
            if (result == null || !(result.TryGetValue("success", out object ok) && ok is bool b && b))
                return "WARNING: the form was saved without its pattern: " + (result?.TryGetValue("message", out object m) == true ? m : "the pattern could not be applied")
                    + " Apply it with xpp_apply_form_pattern.";
            // The save before the pattern reported the design as having none; it has one now.
            res.Message = string.Join("\n", res.Message.Split('\n').Where(l => l.IndexOf("ErrorFormDesignPatternUnspecified", StringComparison.Ordinal) < 0));
            var sb = new System.Text.StringBuilder(result.TryGetValue("message", out object msg) ? msg as string : "Pattern applied.");
            if (result.TryGetValue("changes", out object changes) && changes is object[] list && list.Length > 0)
                sb.Append("\nPattern changes: ").Append(string.Join("; ", list.Take(40))).Append(list.Length > 40 ? "; ..." : "");
            if (result.TryGetValue("slots", out object slots) && slots is object[] slotList && slotList.Length > 0)
                sb.Append("\nField slots (bind fields with xpp_apply_form_pattern bindings, or add controls with parent = the slot): ")
                  .Append(string.Join(", ", slotList.OfType<Dictionary<string, object>>().Select(s => s["control"] + " (" + string.Join("/", (s["accepts"] as object[] ?? new object[0])) + ")")));
            if (result.TryGetValue("remaining", out object remaining) && remaining is object[] rem && rem.Length > 0)
                sb.Append("\nPattern check findings: ").Append(string.Join(" | ", rem.Take(5)));
            return sb.ToString();
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            var stored = provider?.Forms?.Read(input.ObjectName);
            if (stored != null)
            {
                string guardErr = CheckTypedMetadataVsIncrementalGuard(stored, input);
                if (guardErr != null)
                    return new MetaModelResult { Success = false, Message = guardErr + " Nothing was saved." };
            }

            string pattern = TakeDesignPattern(ref input, out string patternVersion);
            if (pattern != null && stored?.Design != null && string.Equals(stored.Design.Pattern, pattern, StringComparison.OrdinalIgnoreCase)
                && (patternVersion == null || string.Equals(stored.Design.PatternVersion, patternVersion, StringComparison.OrdinalIgnoreCase)))
                pattern = null;
            if (pattern != null)
            {
                string refusal = CheckPatternRequest(input.ObjectName, pattern, patternVersion);
                if (refusal != null)
                    return new MetaModelResult { Success = false, Message = refusal + " Nothing was saved." };
            }

            _activeInput.Value = input;
            MetaModelResult res;
            try { res = base.Update(input); }
            finally { _activeInput.Value = null; }

            if (res.Success)
            {
                AppendDesignAliasReport(input, res);
                if (pattern != null)
                {
                    string applied = ApplyRequestedPattern(input, pattern, patternVersion, res);
                    res.Message += "\n" + applied;
                }
            }
            return res;
        }

        private static Dictionary<string, string> NullIfEmpty(Dictionary<string, string> d) => d == null || d.Count == 0 ? null : d;

        private void AppendDesignAliasReport(ElementWriteInput input, MetaModelResult res)
        {
            if (input?.Properties == null || input.Properties.Count == 0 || res == null) return;
            var notes = new List<string>();
            foreach (var kv in input.Properties)
            {
                if (typeof(AxForm).GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) != null)
                    continue;
                string designProp = string.Equals(kv.Key, "Label", StringComparison.OrdinalIgnoreCase) ? "Caption" : kv.Key;
                var dp = typeof(AxFormDesign).GetProperty(designProp, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (dp != null && dp.CanWrite)
                    notes.Add("Design." + dp.Name + " = " + kv.Value);
            }
            if (notes.Count > 0)
                res.Message += "\nSet on Design: " + string.Join(", ", notes) + ".";
        }

        public override ReadObjectResult Read(string objectName)
        {
            var provider = _providerAccessor();
            if (provider == null)
                return new ReadObjectResult { Success = false, ObjectType = "AxForm", ObjectName = objectName, Message = "Metadata provider is not available." };

            AxForm form = provider.Forms.Read(objectName);
            if (form == null)
                return new ReadObjectResult { Success = false, ObjectType = "AxForm", ObjectName = objectName, Message = "AxForm '" + objectName + "' not found." };

            string modelName = provider.Forms.GetModelInfo(objectName)?.FirstOrDefault()?.Name;

            // Count total controls without serializing thousands of Design.Controls nodes into the summary response!
            int controlCount = 0;
            if (form.Design?.Controls != null)
            {
                foreach (var rootCtl in form.Design.Controls)
                    FormExtensionMerger.Collect(rootCtl, _ => controlCount++);
            }

            // Build a lightweight shallow copy whose Design omits Controls so ExtractGraph stays fast and bounded.
            var summaryCopy = new AxForm
            {
                Name = form.Name,
                AllowPreLoading = form.AllowPreLoading,
                AutoCacheUpdate = form.AutoCacheUpdate,
                DataSourceChangeGroupMode = form.DataSourceChangeGroupMode,
                DataSourceQuery = form.DataSourceQuery,
                FormTemplate = form.FormTemplate,
                InteractionClass = form.InteractionClass,
                IsObsolete = form.IsObsolete,
                Visibility = form.Visibility,
                Tags = form.Tags
            };
            foreach (var ds in form.DataSources)
            {
                // Summarize DataSources without copying thousands of auto-generated unmodified AxFormDataSourceField nodes.
                var dsSummary = new AxFormDataSourceRoot
                {
                    Name = ds.Name,
                    Table = ds.Table,
                    JoinSource = ds.JoinSource,
                    LinkType = ds.LinkType,
                    AllowEdit = ds.AllowEdit,
                    AllowCreate = ds.AllowCreate,
                    AllowDelete = ds.AllowDelete,
                    InsertAtEnd = ds.InsertAtEnd,
                    InsertIfEmpty = ds.InsertIfEmpty,
                    StartPosition = ds.StartPosition,
                    Index = ds.Index,
                    CounterField = ds.CounterField,
                    AutoSearch = ds.AutoSearch,
                    AutoNotify = ds.AutoNotify,
                    AutoQuery = ds.AutoQuery,
                    OnlyFetchActive = ds.OnlyFetchActive,
                    CrossCompanyAutoQuery = ds.CrossCompanyAutoQuery,
                    ValidTimeStateAutoQuery = ds.ValidTimeStateAutoQuery,
                    ValidTimeStateUpdate = ds.ValidTimeStateUpdate
                };
                summaryCopy.DataSources.Add(dsSummary);
            }
            foreach (var part in form.Parts)
                summaryCopy.Parts.Add(part);
            if (form.Design != null)
            {
                summaryCopy.Design = ObjectCloner.MakeCopy(form.Design);
                summaryCopy.Design.Controls.Clear();
            }

            var graph = _graphMapper.ExtractGraph(summaryCopy, GraphExtractionFormat.NonDefaultOnly);
            if (graph != null)
            {
                graph.Remove("Methods");
                graph.Remove("SourceCode");
                if (graph.TryGetValue("Design", out object designObj) && designObj is Dictionary<string, object> designDict)
                {
                    designDict.Remove("Controls");
                    designDict["ControlCount"] = controlCount;
                }
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
            string decl = form.Methods?.FirstOrDefault(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase))?.Source;
            if (string.IsNullOrEmpty(decl))
                decl = form.SourceCode?.Declaration;

            var props = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(form.Design?.Caption)) props["Caption"] = form.Design.Caption;
            if (!string.IsNullOrEmpty(form.Design?.Pattern)) props["Pattern"] = form.Design.Pattern;
            if (!string.IsNullOrEmpty(form.Design?.PatternVersion)) props["PatternVersion"] = form.Design.PatternVersion;
            if (form.Design != null && form.Design.Style != default) props["Style"] = form.Design.Style.ToString();
            if (!string.IsNullOrEmpty(form.Design?.TitleDataSource)) props["TitleDataSource"] = form.Design.TitleDataSource;
            if (!string.IsNullOrEmpty(form.Design?.DataSource)) props["DataSource"] = form.Design.DataSource;
            if (!string.IsNullOrEmpty(form.InteractionClass)) props["InteractionClass"] = form.InteractionClass;
            if (!string.IsNullOrEmpty(form.DataSourceQuery)) props["DataSourceQuery"] = form.DataSourceQuery;

            var res = new ReadObjectResult
            {
                Success = true,
                ObjectType = "AxForm",
                ObjectName = objectName,
                ModelName = modelName,
                Declaration = decl,
                Properties = props,
                DataSources = form.DataSources.Select(ds => new QueryDataSourceDto
                {
                    Name = ds.Name,
                    Table = ds.Table,
                    ParentDataSource = ds.JoinSource,
                    LinkType = string.IsNullOrEmpty(ds.JoinSource) ? null : ds.LinkType.ToString(),
                    Properties = NullIfEmpty(_readOutput.NonDefaultScalars(ds, "Name", "Type", "ElementPosition", "Table", "JoinSource", "LinkType"))
                }).ToList(),
                TypedMetadataJson = serializer.Serialize(graph),
                Message = "Form '" + objectName + "' has " + controlCount + " control(s). Design.Controls is omitted from read summary; call xpp_get_form_layout with formName='" + objectName + "' to inspect controls and design."
            };

            if (form.Methods != null)
            {
                foreach (var m in form.Methods)
                    res.Methods.Add(new XppVsCode.Server.MetaModel.MethodInfo { Name = m.Name, Source = m.Source });
            }

            EnrichReadResult(form, provider, res);
            return res;
        }

        protected override void EnrichReadResult(AxForm element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (element == null || result == null)
                return;

            // Include nested nodeMethods from DataSources, DataSource Fields, and Design Controls after top-level form methods.
            foreach (var ds in FormIncrementalPatcher.CollectAllDataSources(element))
            {
                if (ds == null || string.IsNullOrEmpty(ds.Name)) continue;

                if (ds is AxFormDataSourceRoot dsRoot && dsRoot.Methods != null)
                {
                    foreach (var m in dsRoot.Methods)
                    {
                        if (m != null && !string.IsNullOrEmpty(m.Name))
                        {
                            result.Methods.Add(new XppVsCode.Server.MetaModel.MethodInfo
                            {
                                Name = "DataSources/" + ds.Name + "." + m.Name,
                                Source = m.Source
                            });
                        }
                    }
                }

                if (ds.Fields != null)
                {
                    foreach (var fld in ds.Fields)
                    {
                        if (fld == null || fld.Methods == null || fld.Methods.Count == 0) continue;
                        string fieldName = !string.IsNullOrEmpty(fld.DataField) ? fld.DataField : fld.Name;
                        if (string.IsNullOrEmpty(fieldName)) continue;
                        foreach (var m in fld.Methods)
                        {
                            if (m != null && !string.IsNullOrEmpty(m.Name))
                            {
                                result.Methods.Add(new XppVsCode.Server.MetaModel.MethodInfo
                                {
                                    Name = "DataSources/" + ds.Name + "/Fields/" + fieldName + "." + m.Name,
                                    Source = m.Source
                                });
                            }
                        }
                    }
                }
            }

            if (element.Design?.Controls != null)
                AppendControlMethodsRecursive(element.Design.Controls, result);
        }

        private static void AppendControlMethodsRecursive(IEnumerable<AxFormControl> controls, ReadObjectResult result)
        {
            if (controls == null) return;
            foreach (var ctl in controls)
            {
                if (ctl == null) continue;
                if (!string.IsNullOrEmpty(ctl.Name) && ctl.Methods != null)
                {
                    foreach (var m in ctl.Methods)
                    {
                        if (m != null && !string.IsNullOrEmpty(m.Name))
                        {
                            result.Methods.Add(new XppVsCode.Server.MetaModel.MethodInfo
                            {
                                Name = "Controls/" + ctl.Name + "." + m.Name,
                                Source = m.Source
                            });
                        }
                    }
                }

                if (ctl.GetType().GetProperty("Controls")?.GetValue(ctl) is IEnumerable<AxFormControl> children)
                    AppendControlMethodsRecursive(children, result);
            }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxForm candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (candidate.Design == null)
                candidate.Design = new AxFormDesign { Name = "FormDesign" };
            else
                candidate.Design.Name = "FormDesign";

            var activeInput = _activeInput.Value;
            string explicitDecl = ResolveExplicitFormDeclaration(activeInput, candidate);
            var existingCd = candidate.Methods?.FirstOrDefault(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(explicitDecl))
            {
                string syncedDecl = NormalizeFormDeclaration(explicitDecl, activeInput?.FormatCode ?? false);
                if (existingCd != null)
                    existingCd.Source = syncedDecl;
                else
                    candidate.Methods?.Insert(0, new AxMethod { Name = "classDeclaration", Source = syncedDecl });
            }
            else if (existingCd == null && candidate.Methods != null)
            {
                if (!string.IsNullOrWhiteSpace(candidate.SourceCode?.Declaration))
                {
                    candidate.Methods.Insert(0, new AxMethod
                    {
                        Name = "classDeclaration",
                        Source = NormalizeFormDeclaration(candidate.SourceCode.Declaration, formatCode: false)
                    });
                }
                else
                {
                    candidate.Methods.Insert(0, new AxMethod
                    {
                        Name = "classDeclaration",
                        Source = "[Form]\npublic class " + candidate.Name + " extends FormRun\n{\n}\n"
                    });
                }
            }

            // Mirror Visual Studio & legacy EnsureDeclaration: keep Declaration exclusively in Methods["classDeclaration"].
            if (candidate.SourceCode != null)
                candidate.SourceCode.Declaration = null;

            // Apply pattern required auto-values on controls in candidate.Design before platform validation runs!
            var allControlNames = new List<string>();
            foreach (var rootCtl in candidate.Design.Controls)
                FormExtensionMerger.Collect(rootCtl, n => allControlNames.Add(n));
            if (allControlNames.Count > 0
                && !string.IsNullOrWhiteSpace(candidate.Design.Pattern)
                && !string.Equals(candidate.Design.Pattern, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                _support.ApplyPatternRequiredValues(
                    () => _support.BuildEffectiveForm(provider, candidate.Name, unsavedBase: candidate),
                    name => FormAuthoringSupport.FindDesignControl(candidate.Design, name, out _),
                    allControlNames,
                    null);
            }

            if (!string.IsNullOrWhiteSpace(candidate.DataSourceQuery) && !provider.Queries.Exists(candidate.DataSourceQuery))
                issues.Add(new ValidationIssue("DataSourceQuery", "Query '" + candidate.DataSourceQuery + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.InteractionClass) && !provider.Classes.Exists(candidate.InteractionClass))
                issues.Add(new ValidationIssue("InteractionClass", "Class '" + candidate.InteractionClass + "' not found."));

            var dsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in FormIncrementalPatcher.CollectAllDataSources(candidate))
            {
                if (string.IsNullOrEmpty(ds.Name)) continue;
                dsNames.Add(ds.Name);
                if (string.IsNullOrWhiteSpace(ds.Table) || !DataModelReferenceLookup.TableLikeExists(provider, ds.Table))
                {
                    issues.Add(new ValidationIssue("DataSources[" + ds.Name + "].Table", "Table '" + ds.Table + "' not found."));
                }
                else if (ds.Fields != null)
                {
                    // Populate any missing table fields on data sources added via typedMetadata (matching VS designer behavior).
                    var tableFields = _support.DataSourceFieldNames(provider, ds.Table);
                    if (tableFields != null)
                    {
                        var present = new HashSet<string>(
                            ds.Fields.Select(f => f.DataField ?? f.Name).Where(n => !string.IsNullOrEmpty(n)),
                            StringComparer.OrdinalIgnoreCase);
                        foreach (string tfName in tableFields)
                        {
                            if (present.Add(tfName))
                                ds.Fields.Add(new AxFormDataSourceField { DataField = tfName });
                        }
                    }
                }
            }

            foreach (var ds in FormIncrementalPatcher.CollectAllDataSources(candidate))
            {
                string joinSrc = (ds as AxFormDataSourceRoot)?.JoinSource ?? (ds as AxFormDataSourceReferenced)?.JoinSource;
                if (!string.IsNullOrWhiteSpace(joinSrc) && !dsNames.Contains(joinSrc))
                    issues.Add(new ValidationIssue("DataSources[" + ds.Name + "].JoinSource", "JoinSource '" + joinSrc + "' not found in form DataSources."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.Design.DataSource) && !dsNames.Contains(candidate.Design.DataSource))
                issues.Add(new ValidationIssue("Design.DataSource", "Design.DataSource '" + candidate.Design.DataSource + "' not found in form DataSources."));

            if (!string.IsNullOrWhiteSpace(candidate.Design.TitleDataSource) && !dsNames.Contains(candidate.Design.TitleDataSource))
                issues.Add(new ValidationIssue("Design.TitleDataSource", "Design.TitleDataSource '" + candidate.Design.TitleDataSource + "' not found in form DataSources."));

            if (!string.IsNullOrWhiteSpace(candidate.Design.WorkflowDataSource) && !dsNames.Contains(candidate.Design.WorkflowDataSource))
                issues.Add(new ValidationIssue("Design.WorkflowDataSource", "Design.WorkflowDataSource '" + candidate.Design.WorkflowDataSource + "' not found in form DataSources."));

            foreach (var part in candidate.Parts ?? Enumerable.Empty<AxFormPartReference>())
            {
                if (part == null) continue;
                if (string.IsNullOrWhiteSpace(part.MenuItemName) || !provider.MenuItemDisplays.Exists(part.MenuItemName))
                    issues.Add(new ValidationIssue("Parts[" + part.Name + "].MenuItemName", "Display menu item '" + part.MenuItemName + "' not found."));
                if (!string.IsNullOrWhiteSpace(part.DataSource) && !dsNames.Contains(part.DataSource))
                    issues.Add(new ValidationIssue("Parts[" + part.Name + "].DataSource", "DataSource '" + part.DataSource + "' not found in form DataSources."));
            }

            return issues;
        }

        private static string CheckTypedMetadataVsIncrementalGuard(AxForm stored, ElementWriteInput input)
        {
            if (input == null) return null;

            // Apply Declaration to SourceCode.Declaration if passed on input (handled via wrapper or ValidateReferences).
            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            if (tmNode == null) return null;

            var designNode = PatchJsonReader.TryGetRaw(tmNode, "Design", out object rawDesign) ? PatchJsonReader.AsDictionary(rawDesign) : null;
            bool replacesControls = designNode != null && PatchJsonReader.TryGetRaw(designNode, "Controls", out object rawCtls) && rawCtls != null;
            bool replacesDataSources = PatchJsonReader.TryGetRaw(tmNode, "DataSources", out object rawDs) && rawDs != null;
            bool replacesParts = PatchJsonReader.TryGetRaw(tmNode, "Parts", out object rawParts) && rawParts != null;

            bool hasControlEdits = input.ParsedRequest != null && new[] { "controls", "updateControls", "removeControls" }.Any(k => PatchJsonReader.HasKey(input.ParsedRequest, k));
            bool hasDsEdits = input.ParsedRequest != null && new[] { "dataSources", "updateDataSources", "removeDataSources" }.Any(k => PatchJsonReader.HasKey(input.ParsedRequest, k));
            bool hasPartEdits = input.ParsedRequest != null && new[] { "parts", "removeParts" }.Any(k => PatchJsonReader.HasKey(input.ParsedRequest, k));

            if ((replacesControls && hasControlEdits)
                || (replacesDataSources && hasDsEdits)
                || (replacesParts && hasPartEdits))
            {
                string section = replacesControls && hasControlEdits ? "Design.Controls" : replacesDataSources && hasDsEdits ? "DataSources" : "Parts";
                return "typedMetadata." + section + " replaces the entire subtree and cannot be combined with incremental form parameters.";
            }

            if (replacesControls && stored?.Design?.Controls != null && stored.Design.Controls.Count > 0)
            {
                if (PatchJsonReader.TryGetRaw(designNode, "Controls", out object cList)
                    && cList is System.Collections.IEnumerable seq
                    && !(cList is string)
                    && !seq.Cast<object>().Any())
                {
                    int existingCount = 0;
                    foreach (var c in stored.Design.Controls)
                        FormExtensionMerger.Collect(c, _ => existingCount++);
                    return "typedMetadata.Design.Controls is empty: that would delete all " + existingCount
                        + " existing controls on '" + stored.Name + "'. Use 'removeControls' instead.";
                }
            }

            return null;
        }

        internal static string NormalizeFormDeclaration(string rawDecl, bool formatCode)
        {
            string decl = PrepareMethodOrDeclSource(rawDecl, formatCode) ?? string.Empty;
            if (!System.Text.RegularExpressions.Regex.IsMatch(decl, @"\[\s*(?:[\w.]+\s*(?:\([^)]*\))?\s*,\s*)*Form(?:Attribute)?\b"))
                decl = "[Form]\n" + decl.TrimStart();
            return decl;
        }

        private static string ResolveExplicitFormDeclaration(ElementWriteInput input, AxForm candidate)
        {
            if (input == null)
                return null;
            if (!string.IsNullOrWhiteSpace(input.Declaration))
                return input.Declaration;
            string reqDecl = PatchJsonReader.ReadString(input.ParsedRequest, "declaration", "Declaration");
            if (!string.IsNullOrWhiteSpace(reqDecl))
                return reqDecl;

            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            if (tmNode != null && PatchJsonReader.TryGetRaw(tmNode, "SourceCode", out object scRaw))
            {
                var scDict = PatchJsonReader.AsDictionary(scRaw);
                string tmDecl = PatchJsonReader.ReadString(scDict, "Declaration", "declaration");
                if (!string.IsNullOrWhiteSpace(tmDecl))
                    return tmDecl;
            }
            return null;
        }

        private static IReadOnlyDictionary<string, Type> BuildDesignAliases()
        {
            var dict = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in typeof(AxFormDesign).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanWrite || p.Name == "Name") continue;
                Type u = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                if (u == typeof(string) || u.IsPrimitive || u.IsEnum)
                    dict[p.Name] = typeof(AxFormDesign);
            }
            dict["Label"] = typeof(AxFormDesign);
            return new ReadOnlyDictionary<string, Type>(dict);
        }
    }
}
