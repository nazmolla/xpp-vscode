using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;
using Microsoft.Dynamics.AX.Metadata.Storage;

namespace XppVsCode.Server.MetaModel
{
    // Form extensions: effective-form survey, placement validation, and AxFormExtension writes.
    public sealed partial class MetaModelBridge
    {
        private const string DesignRootName = "Design";
        private const int DefaultLayoutDepth = 4;
        private const int MaxLayoutDepth = 12;
        private const int MaxLayoutNodes = 400;

        // Control Type -> metadata class, read from the metadata assembly so every type with a class is supported
        // (Custom = AxFormControl, e.g. a quick filter: Type Custom with FormControlExtension QuickFilterControl).
        private static readonly Dictionary<string, Type> FormControlClasses = BuildFormControlClasses();

        private static Dictionary<string, Type> BuildFormControlClasses()
        {
            var byType = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (Type type in typeof(AxFormControl).Assembly.GetTypes())
            {
                if (type.IsAbstract || !typeof(AxFormControl).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) == null) continue;
                string controlType;
                try { controlType = ((AxFormControl)Activator.CreateInstance(type)).Type.ToString(); }
                catch { continue; }
                // Several classes share a Type (AxFormControl/AxFormControlWithChildren): the base class is the plain one.
                if (!byType.TryGetValue(controlType, out Type existing) || type.Name.Length < existing.Name.Length)
                    byType[controlType] = type;
            }
            return byType.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        }

        private sealed class FormControlNode
        {
            public string Name;
            public object Control;
            public FormControlNode Parent;
            public List<FormControlNode> Children = new List<FormControlNode>();
            public string AddedBy;
            public bool IsContainer;
        }

        private sealed class EffectiveForm
        {
            public AxForm Form;
            public FormControlNode Root;
            public Dictionary<string, FormControlNode> ByName =
                new Dictionary<string, FormControlNode>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> DataSourceAddedBy =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Extensions = new List<string>();
            public List<string> Warnings = new List<string>();
        }

        // ── Survey ──

        public FormLayoutResult GetFormLayout(string formName, string rootControl, int maxDepth)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MetaService == null || MetadataProvider == null)
                return new FormLayoutResult { Message = "MetaModel service not available." };
            if (string.IsNullOrWhiteSpace(formName))
                return new FormLayoutResult { Message = "formName is required." };

            if (maxDepth <= 0) maxDepth = DefaultLayoutDepth;
            if (maxDepth > MaxLayoutDepth) maxDepth = MaxLayoutDepth;

            try
            {
                var effective = BuildEffectiveForm(formName.Trim());
                if (effective == null)
                    return new FormLayoutResult { Message = "Form '" + formName + "' not found." };

                FormControlNode start = effective.Root;
                if (!string.IsNullOrWhiteSpace(rootControl)
                    && !effective.ByName.TryGetValue(rootControl.Trim(), out start))
                    return new FormLayoutResult { Message = "Control '" + rootControl + "' not found on form '" + formName + "'." };

                var sb = new StringBuilder();
                sb.AppendLine("Form: " + formName + "  Model: " + (GetObjectModelName("AxForm", formName) ?? "?")
                    + "  Pattern: " + (effective.Form.Design?.Pattern ?? "-"));
                if (start == effective.Root)
                {
                    sb.AppendLine("Extensions applied (" + effective.Extensions.Count + "): "
                        + (effective.Extensions.Count == 0 ? "none" : string.Join(", ", effective.Extensions)));
                    foreach (string w in effective.Warnings)
                        sb.AppendLine("WARNING: " + w);

                    sb.AppendLine();
                    sb.AppendLine("Data sources:");
                    foreach (var ds in effective.Form.DataSources)
                    {
                        sb.Append("  " + ds.Name + "  table=" + ds.Table);
                        if (!string.IsNullOrEmpty(ds.JoinSource))
                            sb.Append("  joinSource=" + ds.JoinSource + "  linkType=" + ds.LinkType);
                        if (effective.DataSourceAddedBy.TryGetValue(ds.Name, out string dsOrigin))
                            sb.Append("  {added by " + dsOrigin + "}");
                        sb.AppendLine();
                    }
                }
                else
                {
                    // A subtree survey only needs the data sources that subtree binds to.
                    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    CollectDataSources(start, used);
                    sb.AppendLine("Data sources used here: " + (used.Count == 0 ? "none" : string.Join(", ",
                        effective.Form.DataSources.Where(d => used.Contains(d.Name)).Select(d => d.Name + " (table " + d.Table + ")"))));
                }

                sb.AppendLine();
                sb.AppendLine("Controls" + (start == effective.Root ? "" : " under '" + start.Name + "'")
                    + " (depth " + maxDepth + "; [Type] ds.field; {added by extension}):");
                int count = 0;
                bool truncated = false;
                RenderLayoutNode(start, 0, maxDepth, sb, ref count, ref truncated);
                if (truncated)
                    sb.AppendLine("... stopped after " + MaxLayoutNodes + " controls. Call again with rootControl set to the container you need.");

                var expected = DescribeExpectedChildren(effective, start);
                if (expected.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Pattern guidance: children each container's pattern expects (Type* = many; required property values are set automatically on new controls; a request that still breaks the pattern is refused):");
                    foreach (string line in expected) sb.AppendLine("  " + line);
                }

                sb.AppendLine();
                sb.Append("Placement: a new top-level control needs parent=<container above>, position=end|begin|after; "
                    + "with after, previousSibling must be a DIRECT child of that parent. "
                    + "Containers whose children are hidden show (+N children) \u2014 call again with rootControl to expand.");

                return new FormLayoutResult { Success = true, Layout = sb.ToString() };
            }
            catch (Exception ex)
            {
                return new FormLayoutResult { Message = "Form layout failed: " + Cause(ex) };
            }
        }

        private static void RenderLayoutNode(FormControlNode node, int depth, int maxDepth,
            StringBuilder sb, ref int count, ref bool truncated)
        {
            if (truncated) return;
            if (++count > MaxLayoutNodes) { truncated = true; return; }

            sb.Append(new string(' ', depth * 2) + node.Name);
            if (node.Control is AxFormControl ctl)
            {
                sb.Append(" [" + ctl.Type + "]");
                if (!string.IsNullOrEmpty(ctl.FormControlExtension?.Name))
                {
                    sb.Append(" extension=" + ctl.FormControlExtension.Name);
                    var properties = ctl.FormControlExtension.ExtensionProperties;
                    if (properties != null)
                    {
                        foreach (var property in properties.Take(10))
                        {
                            string value = (property.Value ?? "").Replace("\r", " ").Replace("\n", " ");
                            if (value.Length > 120) value = value.Substring(0, 120) + "...";
                            sb.Append(" " + property.Name + ":" + property.Type + "=" + value);
                        }
                        if (properties.Count > 10) sb.Append(" ...");
                    }
                    var components = ctl.FormControlExtension.ExtensionComponents;
                    if (components != null && components.Count > 0)
                    {
                        sb.Append(" components=" + string.Join(",", components.Take(10).Select(c => c.Name)));
                        if (components.Count > 10) sb.Append(",...");
                    }
                }
                string ds = GetStringProperty(ctl, "DataSource");
                string field = GetStringProperty(ctl, "DataField");
                string group = GetStringProperty(ctl, "DataGroup");
                if (!string.IsNullOrEmpty(field)) sb.Append(" " + (ds ?? "?") + "." + field);
                else if (!string.IsNullOrEmpty(group)) sb.Append(" " + (ds ?? "?") + " group=" + group);
                else if (!string.IsNullOrEmpty(ds)) sb.Append(" ds=" + ds);
            }
            if (node.AddedBy != null) sb.Append("  {added by " + node.AddedBy + "}");

            if (node.Children.Count > 0 && depth >= maxDepth)
            {
                sb.AppendLine("  (+" + node.Children.Count + " children)");
                return;
            }
            sb.AppendLine();

            foreach (var child in node.Children)
                RenderLayoutNode(child, depth + 1, maxDepth, sb, ref count, ref truncated);
        }

        // unsavedBase: the form's own changes not saved yet (checked against the extensions before saving).
        private EffectiveForm BuildEffectiveForm(string formName, AxFormExtension pending = null, AxForm unsavedBase = null)
        {
            var baseForm = unsavedBase ?? MetaService.GetForm(formName);
            // After MetaService: the warm-up must not be the one loading the metadata.
            WarmFormExtensionValidator();
            if (baseForm == null) return null;

            // Work on copies so merging extensions never mutates the instances VS has cached.
            var effective = new EffectiveForm { Form = ObjectCloner.MakeCopy(baseForm) };
            var extensions = new List<KeyValuePair<string, AxFormExtension>>();

            var names = GetExtensionNames(MetadataProvider.FormExtensions.GetPrimaryKeys(), formName).ToList();
            if (pending != null && !names.Contains(pending.Name, StringComparer.OrdinalIgnoreCase)) names.Add(pending.Name);
            foreach (string extName in names)
            {
                try
                {
                    // An unsaved extension (pending) replaces its stored version: used to check changes before saving.
                    var ext = pending != null && string.Equals(extName, pending.Name, StringComparison.OrdinalIgnoreCase)
                        ? pending : MetadataProvider.FormExtensions.Read(extName);
                    if (ext == null) continue;
                    extensions.Add(new KeyValuePair<string, AxFormExtension>(extName, ObjectCloner.MakeCopy(ext)));
                    effective.Extensions.Add(extName);
                }
                catch (Exception ex)
                {
                    effective.Warnings.Add("Could not read " + extName + ": " + ex.Message);
                }
            }

            var merged = FormExtensionMerger.Merge(effective.Form, extensions);
            effective.DataSourceAddedBy = merged.DataSourceAddedBy;
            effective.Warnings.AddRange(merged.Warnings);
            var controlOrigin = merged.ControlAddedBy;

            effective.Root = new FormControlNode { Name = DesignRootName, Control = effective.Form.Design, IsContainer = true };
            foreach (var child in GetChildControls(effective.Form.Design))
                AddControlNode(child, effective.Root, controlOrigin, effective.ByName);
            return effective;
        }

        private static void AddControlNode(AxFormControl control, FormControlNode parent,
            Dictionary<string, string> controlOrigin, Dictionary<string, FormControlNode> byName)
        {
            if (control == null || string.IsNullOrEmpty(control.Name)) return;

            var node = new FormControlNode
            {
                Name = control.Name,
                Control = control,
                Parent = parent,
                IsContainer = IsContainerControl(control)
            };
            controlOrigin.TryGetValue(control.Name, out node.AddedBy);
            parent.Children.Add(node);
            byName[control.Name] = node;

            foreach (var child in GetChildControls(control))
                AddControlNode(child, node, controlOrigin, byName);
        }

        internal static IEnumerable<string> GetExtensionNames(System.Collections.IEnumerable primaryKeys, string baseName)
        {
            string prefix = baseName + ".";
            foreach (object key in primaryKeys)
            {
                string name = key?.ToString();
                if (name != null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    yield return name;
            }
        }

        private static IEnumerable<AxFormControl> GetChildControls(object control) =>
            FormExtensionMerger.ChildrenOf(control);

        private static void CollectDataSources(FormControlNode node, HashSet<string> names)
        {
            string ds = GetStringProperty(node.Control, "DataSource");
            if (!string.IsNullOrEmpty(ds)) names.Add(ds);
            foreach (var child in node.Children) CollectDataSources(child, names);
        }

        private static bool IsContainerControl(object control) =>
            control?.GetType().GetProperty("Controls")?.PropertyType == typeof(KeyedObjectCollection<AxFormControl>);

        internal static string GetStringProperty(object target, string propertyName) =>
            target?.GetType().GetProperty(propertyName)?.GetValue(target) as string;

        // Base table fields plus fields added by every table extension.
        private Dictionary<string, AxTableField> GetEffectiveTableFields(string tableName)
        {
            var fields = new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);
            var table = MetaService.GetTable(tableName);
            if (table == null) return null;

            foreach (var f in table.Fields)
                fields[f.Name] = f;
            foreach (string extName in GetExtensionNames(MetadataProvider.TableExtensions.GetPrimaryKeys(), tableName))
            {
                var ext = MetadataProvider.TableExtensions.Read(extName);
                if (ext == null) continue;
                foreach (var f in ext.Fields)
                    fields[f.Name] = f;
            }
            return fields;
        }

        // ── Create / update ──

        private MetaModelResult CreateFormExtension(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string error = ValidateNewExtension(req, "AxForm",
                baseName => MetaService.GetForm(baseName) != null,
                () => MetadataProvider.FormExtensions.Exists(req.ObjectName));
            if (error != null) return Fail(error);

            // Reject bad placement before anything is written.
            string baseForm = req.ObjectName.Substring(0, req.ObjectName.IndexOf('.'));
            var errors = ValidateFormExtensionRequest(BuildEffectiveForm(baseForm), req.ToUpdateRequest());
            if ((req.NodeMethods?.Count ?? 0) > 0)
                errors.Add("nodeMethods is for custom forms (AxForm). On a form extension, wrap methods with a Chain of Command class ([ExtensionOf(formDataSourceStr / formDataFieldStr / formControlStr(...))]) or use an event handler.");
            if ((req.Parts?.Count ?? 0) > 0)
                errors.Add("parts is for custom forms (AxForm).");
            if (errors.Count > 0) return Fail(FormatPlacementErrors(errors));

            MetadataProvider.FormExtensions.Create(new AxFormExtension { Name = req.ObjectName }, saveInfo);
            return Ok("Created AxFormExtension '" + req.ObjectName + "'.");
        }

        private MetaModelResult UpdateFormExtension(UpdateObjectRequest req)
        {
            var ext = MetaService.GetFormExtension(req.ObjectName);
            if (ext == null)
                return Fail("FormExtension '" + req.ObjectName + "' not found.");

            var saveInfo = GetExtensionSaveInfo("AxFormExtension", req.ObjectName, out string error);
            if (saveInfo == null) return Fail(error);

            string baseForm = req.ObjectName.Substring(0, req.ObjectName.IndexOf('.'));
            var phase = System.Diagnostics.Stopwatch.StartNew();
            void Phase(string what) { BridgeLogStatic("update form extension " + req.ObjectName + ": " + what + " " + phase.ElapsedMilliseconds + " ms"); phase.Restart(); }
            var before = BuildEffectiveForm(baseForm);
            if (before == null)
                return Fail("Base form '" + baseForm + "' not found.");
            Phase("effective form");

            var errors = ValidateFormExtensionRequest(before, req);
            // Moves may target containers this request adds: their placement is checked against the form with those added.
            var placementView = before;
            if (errors.Count == 0 && req.Controls != null && req.Controls.Count > 0 && (req.UpdateControls ?? new List<FormControlDto>()).Any(WantsMove))
            {
                var pending = ObjectCloner.MakeCopy(ext);
                foreach (var dto in req.Controls) pending.Controls.Add(BuildExtensionControl(dto));
                placementView = BuildEffectiveForm(baseForm, pending) ?? before;
            }
            ValidateOwnControlChanges(ext, before, req, errors, placementView);
            if (errors.Count > 0) return Fail(FormatPlacementErrors(errors));
            Phase("request checks");

            var original = ObjectCloner.MakeCopy(ext);
            // Other extensions whose controls this request changes (their pattern checks can break too).
            var touched = (req.ControlModifications ?? new List<ControlModificationDto>())
                .Select(m => before.ByName.TryGetValue(m.Name ?? "", out var n) ? n.AddedBy : null).Where(n => n != null).ToList();
            // Errors the build already reports for this form, so only errors this request introduces block it.
            var errorsBefore = new HashSet<string>(RunFormExtensionValidators(ext, touched).Where(IsErrorSeverity).Select(FormatDiagnostic));
            Phase("validators before");
            ApplyTypedMetadata(ext, req);
            ApplyFormExtensionDataSources(ext, req.DataSources);
            // New controls first: moves may go into them.
            if (req.Controls != null)
                foreach (var dto in req.Controls)
                    PlaceExtensionControl(ext, BuildFormControl(dto), dto);
            var ownReport = ApplyOwnControlChanges(ext, before, req, out var moved);
            ApplyControlModifications(ext, req.ControlModifications);

            // Property values the form's patterns require for the new controls (a result that still breaks a pattern is
            // refused below with the build's own message, so a wrong guess is never saved).
            var newControlNames = new Dictionary<string, FormControlDto>(StringComparer.OrdinalIgnoreCase);
            FlattenControls(req.Controls ?? new List<FormControlDto>(), newControlNames);
            // Own controls changed by updateControls get the values their (possibly new) pattern requires too.
            var patternApplied = ApplyPatternRequiredProperties(baseForm, ext, newControlNames.Keys.ToList(),
                (req.UpdateControls ?? new List<FormControlDto>()).Select(u => u.Name).Where(n => !string.IsNullOrEmpty(n)).ToList());
            Phase("pattern values");

            MetadataProvider.FormExtensions.Update(ext, saveInfo);
            Phase("save");

            // The compiler's form extension checks read the saved metadata; errors this request introduces (directly or by
            // changing a container's contents) restore the previous version, so the build is never left broken.
            var diagnostics = RunFormExtensionValidators(MetadataProvider.FormExtensions.Read(req.ObjectName) ?? ext, touched);
            var blocking = diagnostics.Where(d => IsErrorSeverity(d) && !errorsBefore.Contains(FormatDiagnostic(d))).ToList();
            Phase("validators after");
            if (blocking.Count > 0)
            {
                MetadataProvider.FormExtensions.Update(original, saveInfo);
                return Fail("Form extension not saved (previous version kept): with this change the build would report:\n  - "
                    + string.Join("\n  - ", blocking.Select(FormatDiagnostic).Distinct())
                    + "\nCall xpp_get_form_layout on the parent to see what its pattern expects, adjust the request and retry.");
            }
            var otherDiagnostics = diagnostics.Where(IsErrorSeverity).Select(FormatDiagnostic).Distinct().ToList();

            var toVerify = new List<FormControlDto>(req.Controls ?? new List<FormControlDto>());
            toVerify.AddRange(moved);
            var placement = VerifyFormPlacement(baseForm, toVerify, before, null,
                new HashSet<string>(req.RemoveControls ?? new List<string>(), StringComparer.OrdinalIgnoreCase));
            Phase("placement");
            if (req.RemoveControls != null && req.RemoveControls.Count > 0)
            {
                var after = BuildEffectiveForm(baseForm);
                foreach (string name in req.RemoveControls.Where(n => after.ByName.ContainsKey(n)))
                    placement.Errors.Add("'" + name + "' is still on the form after removal.");
            }
            if (placement.Errors.Count > 0)
                return Fail("Saved AxFormExtension '" + req.ObjectName + "', but the placement check failed:\n  - "
                    + string.Join("\n  - ", placement.Errors));

            return Ok("Updated AxFormExtension '" + req.ObjectName + "'."
                + (ownReport.Count > 0 ? "\n" + string.Join("\n", ownReport) : "")
                + (patternApplied.Count > 0 ? "\nSet as the form pattern requires:\n  - " + string.Join("\n  - ", patternApplied) : "")
                + (placement.Placed.Count > 0 ? "\nPlacement verified:\n  - " + string.Join("\n  - ", placement.Placed) : "")
                + (otherDiagnostics.Count > 0 ? "\nErrors the build already reported for this form before this change (not caused by it):\n  - " + string.Join("\n  - ", otherDiagnostics) : ""));
        }

        private static string FormatPlacementErrors(List<string> errors) =>
            "Form extension not saved. Fix these and retry (call xpp_get_form_layout to see valid parents and siblings):\n  - "
            + string.Join("\n  - ", errors);

        // ── Validation (before save) ──

        private List<string> ValidateFormExtensionRequest(EffectiveForm effective, UpdateObjectRequest req)
        {
            var errors = new List<string>();
            if (effective == null)
            {
                errors.Add("Base form not found.");
                return errors;
            }

            // Data source name -> table, including data sources added by this request.
            var dataSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in effective.Form.DataSources)
                dataSources[ds.Name] = ds.Table;

            var linkTypeProp = typeof(AxFormDataSourceRoot).GetProperty("LinkType");
            if (req.DataSources != null)
            {
                foreach (var ds in req.DataSources)
                {
                    if (dataSources.ContainsKey(ds.Name))
                        errors.Add("Data source '" + ds.Name + "' already exists on the form.");
                    else if (string.IsNullOrEmpty(ds.Table) || MetaService.GetTable(ds.Table) == null)
                        errors.Add("Data source '" + ds.Name + "': table '" + ds.Table + "' not found.");
                    else
                        dataSources[ds.Name] = ds.Table;
                }
                foreach (var ds in req.DataSources)
                {
                    if (!string.IsNullOrEmpty(ds.ParentDataSource) && !dataSources.ContainsKey(ds.ParentDataSource))
                        errors.Add("Data source '" + ds.Name + "': parentDataSource '" + ds.ParentDataSource + "' is not a data source on the form.");
                    if (!string.IsNullOrEmpty(ds.LinkType)
                        && (!linkTypeProp.PropertyType.IsEnum
                            || !Enum.GetNames(linkTypeProp.PropertyType).Contains(ds.LinkType, StringComparer.OrdinalIgnoreCase)))
                        errors.Add("Data source '" + ds.Name + "': linkType '" + ds.LinkType + "' is invalid. Valid: "
                            + (linkTypeProp.PropertyType.IsEnum ? string.Join(", ", Enum.GetNames(linkTypeProp.PropertyType)) : "?"));
                }
            }

            var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tableFieldCache = new Dictionary<string, Dictionary<string, AxTableField>>(StringComparer.OrdinalIgnoreCase);

            if (req.Controls != null)
            {
                foreach (var dto in req.Controls)
                {
                    FormControlNode parentNode = ResolvePlacement(effective, dto, errors);
                    string inheritedDs = parentNode?.Control != null ? GetStringProperty(parentNode.Control, "DataSource") : null;
                    ValidateControlDefinition(dto, inheritedDs, effective, dataSources, tableFieldCache, newNames, errors);
                }
            }

            ValidateControlModifications(effective, req, errors);

            return errors;
        }

        // Normalizes dto.Parent/Position/PreviousSibling and returns the parent node, or null on error.
        private static FormControlNode ResolvePlacement(EffectiveForm effective, FormControlDto dto, List<string> errors)
        {
            string label = "Control '" + dto.Name + "'";
            string position = string.IsNullOrWhiteSpace(dto.Position) ? "end" : dto.Position.Trim().ToLowerInvariant();
            if (position != "end" && position != "begin" && position != "after")
            {
                errors.Add(label + ": position must be 'end', 'begin' or 'after' (got '" + dto.Position + "').");
                return null;
            }
            dto.Position = position;

            FormControlNode parentNode = null;
            bool parentGiven = !string.IsNullOrWhiteSpace(dto.Parent);
            if (parentGiven && !string.Equals(dto.Parent.Trim(), DesignRootName, StringComparison.OrdinalIgnoreCase))
            {
                if (!effective.ByName.TryGetValue(dto.Parent.Trim(), out parentNode))
                {
                    errors.Add(label + ": parent '" + dto.Parent + "' not found on the form.");
                    return null;
                }
            }

            if (position == "after")
            {
                if (string.IsNullOrWhiteSpace(dto.PreviousSibling))
                {
                    errors.Add(label + ": position 'after' requires previousSibling.");
                    return null;
                }
                if (!effective.ByName.TryGetValue(dto.PreviousSibling.Trim(), out var sibling))
                {
                    errors.Add(label + ": previousSibling '" + dto.PreviousSibling + "' not found on the form.");
                    return null;
                }
                if (!parentGiven)
                    parentNode = sibling.Parent == effective.Root ? null : sibling.Parent;
                else if (sibling.Parent != (parentNode ?? effective.Root))
                {
                    errors.Add(label + ": previousSibling '" + sibling.Name + "' is not a direct child of '"
                        + (parentNode?.Name ?? DesignRootName) + "' (its parent is '" + sibling.Parent.Name + "').");
                    return null;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(dto.PreviousSibling))
                {
                    errors.Add(label + ": previousSibling is only valid with position 'after'.");
                    return null;
                }
                if (!parentGiven)
                {
                    errors.Add(label + ": parent is required for position '" + position
                        + "' (use 'Design' for the top level of the form).");
                    return null;
                }
            }

            var resolvedParent = parentNode ?? effective.Root;
            if (!resolvedParent.IsContainer)
            {
                errors.Add(label + ": parent '" + resolvedParent.Name + "' is a "
                    + ((resolvedParent.Control as AxFormControl)?.Type.ToString() ?? "control") + " and cannot contain controls.");
                return null;
            }

            dto.Parent = parentNode?.Name ?? DesignRootName;
            dto.PreviousSibling = dto.PreviousSibling?.Trim();
            return resolvedParent;
        }

        private static bool IsDesignRoot(string name) =>
            string.IsNullOrEmpty(name) || string.Equals(name, DesignRootName, StringComparison.OrdinalIgnoreCase);

        private void ValidateControlDefinition(FormControlDto dto, string inheritedDataSource, EffectiveForm effective,
            Dictionary<string, string> dataSources, Dictionary<string, Dictionary<string, AxTableField>> tableFieldCache,
            HashSet<string> newNames, List<string> errors)
        {
            string label = "Control '" + dto.Name + "'";
            if (string.IsNullOrWhiteSpace(dto.Name))
            {
                errors.Add("Every control needs a name.");
                return;
            }
            if (effective.ByName.ContainsKey(dto.Name))
                errors.Add(label + ": a control with this name already exists on the form.");
            if (!newNames.Add(dto.Name))
                errors.Add(label + ": name is used more than once in this request.");

            if (string.IsNullOrEmpty(dto.DataSource) && !string.IsNullOrEmpty(dto.DataField))
                dto.DataSource = inheritedDataSource;

            // A group bound to a field group gets one control per field, as Visual Studio's designer creates them.
            if (!string.IsNullOrEmpty(dto.DataGroup))
            {
                if (string.IsNullOrEmpty(dto.DataSource)) dto.DataSource = inheritedDataSource;
                if (string.IsNullOrWhiteSpace(dto.ControlType)) dto.ControlType = "Group";
                if (dto.DataSource != null && dataSources.TryGetValue(dto.DataSource, out string groupTable))
                {
                    var groupFields = GetEffectiveFieldGroupFields(groupTable, dto.DataGroup);
                    if (groupFields == null)
                        errors.Add(label + ": field group '" + dto.DataGroup + "' not found on table '" + groupTable + "' or its extensions.");
                    else if (dto.Controls.Count == 0)
                        foreach (string field in groupFields)
                            dto.Controls.Add(new FormControlDto { Name = dto.Name + "_" + field, DataSource = dto.DataSource, DataField = field });
                }
            }

            AxTableField boundField = null;
            if (!string.IsNullOrEmpty(dto.DataSource))
            {
                if (!dataSources.TryGetValue(dto.DataSource, out string table))
                    errors.Add(label + ": dataSource '" + dto.DataSource + "' is not a data source on the form.");
                else if (!string.IsNullOrEmpty(dto.DataField))
                {
                    if (!tableFieldCache.TryGetValue(table, out var fields))
                        tableFieldCache[table] = fields = GetEffectiveTableFields(table);
                    if (fields == null || !fields.TryGetValue(dto.DataField, out boundField))
                        errors.Add(label + ": field '" + dto.DataField + "' not found on table '" + table
                            + "' (data source '" + dto.DataSource + "'), including its table extensions.");
                }
            }
            else if (!string.IsNullOrEmpty(dto.DataField))
                errors.Add(label + ": dataField '" + dto.DataField + "' needs a dataSource (none given or inherited from the parent).");

            if (string.IsNullOrWhiteSpace(dto.ControlType))
                dto.ControlType = InferControlType(boundField);
            if (string.IsNullOrWhiteSpace(dto.ControlType))
                errors.Add(label + ": controlType is required (it can only be inferred for controls bound to a dataField).");
            else if (!FormControlClasses.ContainsKey(dto.ControlType))
                errors.Add(label + ": controlType '" + dto.ControlType + "' is not supported. Supported: "
                    + string.Join(", ", FormControlClasses.Keys));
            else if (dto.Controls.Count > 0 && !IsContainerControl(Activator.CreateInstance(FormControlClasses[dto.ControlType])))
                errors.Add(label + ": a " + dto.ControlType + " control cannot contain child controls.");
            bool isCustom = string.Equals(dto.ControlType, "Custom", StringComparison.OrdinalIgnoreCase);
            if (isCustom && string.IsNullOrWhiteSpace(dto.Extension))
                errors.Add(label + ": a Custom control needs extension, the control extension class (e.g. QuickFilterControl).");
            else if (!isCustom && (!string.IsNullOrWhiteSpace(dto.Extension) || dto.ExtensionProperties?.Count > 0
                || dto.ExtensionPropertyTypes?.Count > 0 || dto.ExtensionComponents?.Count > 0))
                errors.Add(label + ": extension, extensionProperties, extensionPropertyTypes and extensionComponents are only for controlType Custom.");
            ValidateExtensionSettings(dto, errors);

            foreach (var child in dto.Controls)
            {
                if (!string.IsNullOrWhiteSpace(child.Parent) || !string.IsNullOrWhiteSpace(child.Position)
                    || !string.IsNullOrWhiteSpace(child.PreviousSibling))
                    errors.Add("Control '" + child.Name + "': nested controls are placed inside '" + dto.Name
                        + "' in list order; do not set parent/position/previousSibling on them.");
                ValidateControlDefinition(child, dto.DataSource ?? inheritedDataSource, effective,
                    dataSources, tableFieldCache, newNames, errors);
            }
        }

        private List<string> GetEffectiveFieldGroupFields(string tableName, string groupName)
        {
            var table = MetaService.GetTable(tableName);
            if (table == null) return null;
            var group = table.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
            var fields = group?.Fields.Select(f => f.DataField).ToList();
            foreach (string extName in NamesForType("AxTableExtension") ?? Enumerable.Empty<string>())
            {
                if (!extName.StartsWith(tableName + ".", StringComparison.OrdinalIgnoreCase)) continue;
                var extGroup = MetaService.GetTableExtension(extName)?.FieldGroups
                    .FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
                if (extGroup == null) continue;
                fields = fields ?? new List<string>();
                fields.AddRange(extGroup.Fields.Select(f => f.DataField));
            }
            return fields;
        }

        private static string InferControlType(AxTableField field)
        {
            switch (field)
            {
                case null: return null;
                case AxTableFieldEnum e:
                    return string.Equals(e.EnumType, "NoYes", StringComparison.OrdinalIgnoreCase) ? "CheckBox" : "ComboBox";
                case AxTableFieldString _: return "String";
                case AxTableFieldInt _: return "Integer";
                case AxTableFieldInt64 _: return "Int64";
                case AxTableFieldReal _: return "Real";
                case AxTableFieldDate _: return "Date";
                case AxTableFieldUtcDateTime _: return "DateTime";
                case AxTableFieldTime _: return "Time";
                case AxTableFieldGuid _: return "Guid";
                default: return null;
            }
        }

        // ── Apply ──

        private static void ValidateExtensionSettings(FormControlDto dto, List<string> errors)
        {
            foreach (var type in dto.ExtensionPropertyTypes ?? new Dictionary<string, string>())
            {
                if (!(dto.ExtensionProperties?.Keys.Any(k => string.Equals(k, type.Key, StringComparison.OrdinalIgnoreCase)) ?? false))
                    errors.Add("Control '" + dto.Name + "': extensionPropertyTypes names a property not present in extensionProperties: " + type.Key + ".");
                if (!Enum.GetNames(typeof(CompilerBaseType)).Any(n => string.Equals(n, type.Value, StringComparison.OrdinalIgnoreCase)))
                    errors.Add("Control '" + dto.Name + "': invalid extension property type '" + type.Value + "' for " + type.Key + ".");
            }
            var components = dto.ExtensionComponents ?? new List<string>();
            if (components.Any(string.IsNullOrWhiteSpace) || components.Distinct(StringComparer.OrdinalIgnoreCase).Count() != components.Count)
                errors.Add("Control '" + dto.Name + "': extensionComponents must have unique, non-empty names.");
        }

        private AxFormExtensionControl BuildExtensionControl(FormControlDto dto)
        {
            var position = dto.Position == "after" ? ExtensionItemPositionType.AfterItem
                : dto.Position == "begin" ? ExtensionItemPositionType.Begin
                : ExtensionItemPositionType.End;

            return new AxFormExtensionControl
            {
                Name = dto.Name,
                FormControl = BuildFormControl(dto),
                Parent = IsDesignRoot(dto.Parent) ? null : dto.Parent,
                PositionType = position,
                PreviousSibling = position == ExtensionItemPositionType.AfterItem ? dto.PreviousSibling : null
            };
        }

        private static AxFormControl BuildFormControl(FormControlDto dto)
        {
            var control = (AxFormControl)Activator.CreateInstance(FormControlClasses[dto.ControlType]);
            control.Name = dto.Name;

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(dto.DataSource)) props["DataSource"] = dto.DataSource;
            if (!string.IsNullOrEmpty(dto.DataField)) props["DataField"] = dto.DataField;
            if (!string.IsNullOrEmpty(dto.DataGroup)) props["DataGroup"] = dto.DataGroup;
            if (!string.IsNullOrEmpty(dto.Label))
                props[control.GetType().GetProperty("Label") != null ? "Label" : "Caption"] = dto.Label;
            if (dto.Properties != null)
                foreach (var kv in dto.Properties)
                    props[kv.Key] = kv.Value;
            ApplyProperties(control, props);

            if (!string.IsNullOrWhiteSpace(dto.Extension))
            {
                var extension = new AxFormControlExtension { Name = dto.Extension };
                foreach (var kv in dto.ExtensionProperties ?? new Dictionary<string, string>())
                {
                    string type = dto.ExtensionPropertyTypes?.FirstOrDefault(p => string.Equals(p.Key, kv.Key, StringComparison.OrdinalIgnoreCase)).Value;
                    extension.ExtensionProperties.Add(new AxFormControlExtensionProperty
                    {
                        Name = kv.Key, Type = string.IsNullOrEmpty(type) ? CompilerBaseType.String : (CompilerBaseType)Enum.Parse(typeof(CompilerBaseType), type, true), Value = kv.Value
                    });
                }
                foreach (string name in dto.ExtensionComponents ?? new List<string>())
                    extension.ExtensionComponents.Add(new AxFormControlExtensionComponent { Name = name });
                control.FormControlExtension = extension;
            }
            if (control.GetType().GetProperty("Controls")?.GetValue(control) is KeyedObjectCollection<AxFormControl> children)
                foreach (var child in dto.Controls)
                    children.Add(BuildFormControl(child));
            return control;
        }

        private void ApplyFormExtensionDataSources(AxFormExtension ext, List<QueryDataSourceDto> dataSources)
        {
            if (dataSources == null) return;
            foreach (var dto in dataSources)
                ext.DataSources.Add(BuildFormDataSource(dto));
        }

        private AxFormDataSourceRoot BuildFormDataSource(QueryDataSourceDto dto)
        {
            var ds = new AxFormDataSourceRoot { Name = dto.Name, Table = dto.Table };
            if (!string.IsNullOrEmpty(dto.ParentDataSource))
                ds.JoinSource = dto.ParentDataSource;
            if (!string.IsNullOrEmpty(dto.LinkType))
                ApplyProperties(ds, new Dictionary<string, string> { { "LinkType", dto.LinkType } });

            // The designer lists every table field on a new data source; mirror that.
            var fields = GetEffectiveTableFields(dto.Table);
            if (fields != null)
                foreach (string fieldName in fields.Keys)
                    ds.Fields.Add(new AxFormDataSourceField { DataField = fieldName });
            return ds;
        }

        private static void ApplyControlModifications(AxFormExtension ext, List<ControlModificationDto> mods)
        {
            if (mods == null) return;
            foreach (var mod in mods)
            {
                var target = ext.ControlModifications.FirstOrDefault(m =>
                    string.Equals(m.Name, mod.Name, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    target = new AxExtensionModification { Name = mod.Name };
                    ext.ControlModifications.Add(target);
                }
                foreach (var kv in mod.Properties)
                {
                    var existing = target.PropertyModifications.FirstOrDefault(p =>
                        string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                        existing.Value = kv.Value;
                    else
                        target.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                }
            }
        }

        // ── Verification (after save) ──

        private sealed class PlacementReport
        {
            public List<string> Placed = new List<string>();
            public List<string> Errors = new List<string>();
        }

        // Re-applies all extensions with D365FO's own applier and checks each control landed where requested.
        private PlacementReport VerifyFormPlacement(string formName, List<FormControlDto> controls, EffectiveForm before, AxForm savedBase = null,
            ICollection<string> removedNow = null)
        {
            var report = new PlacementReport();
            if (controls == null || controls.Count == 0) return report;

            var after = BuildEffectiveForm(formName, null, savedBase);
            foreach (string w in after.Warnings)
                report.Errors.Add(w);
            // Controls placed by this request (added or moved) are not the parent's original controls.
            var placedNow = new HashSet<string>(controls.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

            foreach (var dto in controls)
            {
                if (!after.ByName.TryGetValue(dto.Name, out var node))
                {
                    report.Errors.Add("'" + dto.Name + "' is not on the form after applying extensions.");
                    continue;
                }

                string expectedParent = IsDesignRoot(dto.Parent) ? DesignRootName : dto.Parent;
                if (!string.Equals(node.Parent.Name, expectedParent, StringComparison.OrdinalIgnoreCase))
                {
                    report.Errors.Add("'" + dto.Name + "' landed under '" + node.Parent.Name + "', expected '" + expectedParent + "'.");
                    continue;
                }

                var siblings = node.Parent.Children;
                int index = siblings.IndexOf(node);
                // Begin/end are relative to the base form's controls; order among several extensions' begin/end controls depends on load order.
                // A parent added by the same request had no controls before.
                var parentBefore = IsDesignRoot(dto.Parent) ? before.Root : before.ByName.TryGetValue(dto.Parent, out var p) ? p : null;
                var originalNames = new HashSet<string>(
                    (parentBefore?.Children ?? new List<FormControlNode>())
                        .Where(c => c.AddedBy == null && !placedNow.Contains(c.Name)).Select(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);
                var originalIndexes = siblings.Where(s => originalNames.Contains(s.Name)).Select(s => siblings.IndexOf(s)).ToList();

                bool ok;
                string where;
                switch (dto.Position)
                {
                    case "after":
                        int siblingIndex = siblings.FindIndex(s => string.Equals(s.Name, dto.PreviousSibling, StringComparison.OrdinalIgnoreCase));
                        // The sibling removed by the same request (a container replaced by a new one): the control takes its place.
                        bool siblingRemoved = siblingIndex < 0 && removedNow != null && removedNow.Contains(dto.PreviousSibling);
                        ok = siblingRemoved || (siblingIndex >= 0 && siblingIndex < index);
                        where = siblingRemoved ? "where '" + dto.PreviousSibling + "' was" : "after '" + dto.PreviousSibling + "'";
                        break;
                    case "begin":
                        ok = originalIndexes.All(i => i > index);
                        where = "at the beginning (before the form's own controls)";
                        break;
                    default:
                        ok = originalIndexes.All(i => i < index);
                        where = "at the end (after the form's own controls)";
                        break;
                }

                string summary = "'" + dto.Name + "' in '" + expectedParent + "' " + where
                    + " (position " + (index + 1) + " of " + siblings.Count + ")";
                if (ok) report.Placed.Add(summary);
                else report.Errors.Add("expected " + summary + ", but the order does not match.");

                VerifyNestedControls(dto, node, report);
            }
            return report;
        }

        private static void VerifyNestedControls(FormControlDto dto, FormControlNode node, PlacementReport report)
        {
            foreach (var child in dto.Controls)
            {
                var childNode = node.Children.FirstOrDefault(c => string.Equals(c.Name, child.Name, StringComparison.OrdinalIgnoreCase));
                if (childNode == null)
                {
                    report.Errors.Add("'" + child.Name + "' is not inside '" + dto.Name + "'.");
                    continue;
                }
                VerifyNestedControls(child, childNode, report);
            }
        }

        // ── Read ──

        private static void FlattenControls(IEnumerable<FormControlDto> controls, Dictionary<string, FormControlDto> target)
        {
            if (controls == null) return;
            foreach (var c in controls)
            {
                if (string.IsNullOrEmpty(c.Name)) continue;
                target[c.Name] = c;
                FlattenControls(c.Controls, target);
            }
        }

        private static List<FormControlDto> ExtractFormExtensionControls(AxFormExtension ext)
        {
            var result = new List<FormControlDto>();
            foreach (var c in ext.Controls)
            {
                var dto = ExtractFormControl(c.FormControl);
                if (dto == null) continue;
                dto.Parent = c.Parent;
                dto.Position = c.PositionType == ExtensionItemPositionType.AfterItem ? "after"
                    : c.PositionType == ExtensionItemPositionType.Begin ? "begin" : "end";
                dto.PreviousSibling = c.PreviousSibling;
                result.Add(dto);
            }
            return result;
        }

        private static FormControlDto ExtractFormControl(AxFormControl control)
        {
            if (control == null) return null;
            var dto = new FormControlDto
            {
                Name = control.Name,
                ControlType = control.Type.ToString(),
                DataSource = GetStringProperty(control, "DataSource"),
                DataField = GetStringProperty(control, "DataField"),
                DataGroup = GetStringProperty(control, "DataGroup"),
                Label = GetStringProperty(control, "Label") ?? GetStringProperty(control, "Caption")
            };
            foreach (var child in GetChildControls(control))
            {
                var childDto = ExtractFormControl(child);
                if (childDto != null) dto.Controls.Add(childDto);
            }
            return dto;
        }

        private static List<ControlModificationDto> ExtractControlModifications(AxFormExtension ext)
        {
            return ext.ControlModifications.Select(m => new ControlModificationDto
            {
                Name = m.Name,
                Properties = ExtractPropertyModifications(m.PropertyModifications)
            }).ToList();
        }

        private static List<QueryDataSourceDto> ExtractFormExtensionDataSources(AxFormExtension ext)
        {
            return ext.DataSources.Select(ds => new QueryDataSourceDto
            {
                Name = ds.Name,
                Table = ds.Table,
                ParentDataSource = ds.JoinSource,
                LinkType = string.IsNullOrEmpty(ds.JoinSource) ? null : ds.LinkType.ToString()
            }).ToList();
        }
    }
}
