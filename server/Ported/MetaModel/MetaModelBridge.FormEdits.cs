using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Extensions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Storage;

namespace XppVsCode.Server.MetaModel
{
    // A form's own design, data sources, parts and nested node methods, changed step by step (#19):
    // 1. additions (dataSources, parts, controls)
    // 2. updates & moves (updateDataSources, updateControls — including moves into new containers)
    // 3. nested X++ methods (nodeMethods, removeNodeMethods on DataSources/<Ds>, DataSources/<Ds>/Fields/<Field>, Controls/<Control>)
    // 4. removals (removeControls, removeDataSources, removeParts)
    public sealed partial class MetaModelBridge
    {
        private static bool HasFormEdits(UpdateObjectRequest req) =>
            (req.Controls?.Count ?? 0) > 0 || (req.UpdateControls?.Count ?? 0) > 0 || (req.RemoveControls?.Count ?? 0) > 0
            || (req.DataSources?.Count ?? 0) > 0 || (req.UpdateDataSources?.Count ?? 0) > 0 || (req.RemoveDataSources?.Count ?? 0) > 0
            || (req.Parts?.Count ?? 0) > 0 || (req.RemoveParts?.Count ?? 0) > 0
            || (req.NodeMethods?.Count ?? 0) > 0 || (req.RemoveNodeMethods?.Count ?? 0) > 0;

        private sealed class DesignHit
        {
            public AxFormControl Control;
            public IList<AxFormControl> Siblings;
        }

        private sealed class FormDataSourceHit
        {
            public AxFormDataSource DataSource;
            public AxFormDataSourceRoot Root;
            public Action Remove;
        }

        private enum FormNodeKind
        {
            DataSource,
            DataSourceField,
            Control
        }

        private static DesignHit FindDesignControl(AxFormDesign design, string name)
        {
            if (design == null || string.IsNullOrEmpty(name)) return null;
            return FindIn(design.Controls, name);

            DesignHit FindIn(IList<AxFormControl> controls, string n)
            {
                if (controls == null) return null;
                foreach (var c in controls)
                {
                    if (string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)) return new DesignHit { Control = c, Siblings = controls };
                    var hit = FindIn(c.GetType().GetProperty("Controls")?.GetValue(c) as IList<AxFormControl>, n);
                    if (hit != null) return hit;
                }
                return null;
            }
        }

        private static FormDataSourceHit FindFormDataSource(AxForm form, string name)
        {
            if (form?.DataSources == null || string.IsNullOrEmpty(name)) return null;
            foreach (var root in form.DataSources)
            {
                if (root == null) continue;
                if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase))
                    return new FormDataSourceHit { DataSource = root, Root = root, Remove = () => form.DataSources.Remove(root) };
                var nested = FindNestedDataSource(root, root, name);
                if (nested != null) return nested;
            }
            return null;
        }

        private static FormDataSourceHit FindNestedDataSource(AxFormDataSource parent, AxFormDataSourceRoot root, string name)
        {
            KeyedObjectCollection<AxFormDataSourceDerived> derivedList =
                (parent as AxFormDataSourceRoot)?.DerivedDataSources ?? (parent as AxFormDataSourceDerived)?.DerivedDataSources;
            if (derivedList != null)
            {
                foreach (var derived in derivedList)
                {
                    if (derived == null) continue;
                    if (string.Equals(derived.Name, name, StringComparison.OrdinalIgnoreCase))
                        return new FormDataSourceHit { DataSource = derived, Root = root, Remove = () => derivedList.Remove(derived) };
                    var hit = FindNestedDataSource(derived, root, name);
                    if (hit != null) return hit;
                }
            }
            if (parent.ReferencedDataSources != null)
            {
                foreach (var referenced in parent.ReferencedDataSources)
                {
                    if (referenced == null) continue;
                    if (string.Equals(referenced.Name, name, StringComparison.OrdinalIgnoreCase))
                        return new FormDataSourceHit { DataSource = referenced, Root = root, Remove = () => parent.ReferencedDataSources.Remove(referenced) };
                    var hit = FindNestedDataSource(referenced, root, name);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        private static IEnumerable<AxFormDataSource> CollectAllFormDataSources(AxForm form)
        {
            if (form?.DataSources == null) yield break;
            foreach (var root in form.DataSources)
                foreach (var ds in WalkDataSourceSubtree(root))
                    yield return ds;
        }

        private static IEnumerable<AxFormDataSource> WalkDataSourceSubtree(AxFormDataSource ds)
        {
            if (ds == null) yield break;
            yield return ds;
            KeyedObjectCollection<AxFormDataSourceDerived> derivedList =
                (ds as AxFormDataSourceRoot)?.DerivedDataSources ?? (ds as AxFormDataSourceDerived)?.DerivedDataSources;
            if (derivedList != null)
                foreach (var d in derivedList)
                    foreach (var item in WalkDataSourceSubtree(d))
                        yield return item;
            if (ds.ReferencedDataSources != null)
                foreach (var r in ds.ReferencedDataSources)
                    foreach (var item in WalkDataSourceSubtree(r))
                        yield return item;
        }

        private static void CollectSubtreeDataSourceNames(AxFormDataSource ds, HashSet<string> target)
        {
            foreach (var item in WalkDataSourceSubtree(ds))
                if (!string.IsNullOrEmpty(item.Name))
                    target.Add(item.Name);
        }

        private bool TableLikeExists(string name) =>
            !string.IsNullOrWhiteSpace(name) && (MetaService.GetTable(name) != null
                || MetaService.GetView(name) != null
                || MetadataProvider?.Maps?.Exists(name) == true
                || MetaService.GetDataEntityView(name) != null);

        private static IList<AxFormControl> ChildList(AxForm form, string parent)
        {
            if (IsDesignRoot(parent)) return form.Design.Controls;
            var container = FindDesignControl(form.Design, parent)?.Control;
            return container?.GetType().GetProperty("Controls")?.GetValue(container) as IList<AxFormControl>;
        }

        // Places a control like the extension merger: begin, end, or after a sibling (several after the same one keep their order).
        private static bool PlaceInDesign(AxForm form, AxFormControl control, FormControlDto placement, Dictionary<string, List<string>> anchored)
        {
            var siblings = ChildList(form, placement.Parent);
            if (siblings == null) return false;
            switch (placement.Position)
            {
                case "begin":
                    siblings.Insert(0, control);
                    return true;
                case "after":
                    int index = -1;
                    for (int i = 0; i < siblings.Count; i++)
                        if (string.Equals(siblings[i].Name, placement.PreviousSibling, StringComparison.OrdinalIgnoreCase)) index = i;
                    if (index < 0) return false;
                    if (!anchored.TryGetValue(placement.PreviousSibling, out var same)) anchored[placement.PreviousSibling] = same = new List<string>();
                    while (index + 1 < siblings.Count && same.Contains(siblings[index + 1].Name, StringComparer.OrdinalIgnoreCase)) index++;
                    siblings.Insert(index + 1, control);
                    same.Add(control.Name);
                    return true;
                default:
                    siblings.Add(control);
                    return true;
            }
        }

        private static IEnumerable<string> NodeNames(FormControlNode node, ICollection<string> skip = null)
        {
            if (skip != null && skip.Contains(node.Name)) yield break;
            yield return node.Name;
            foreach (var child in node.Children)
                foreach (string n in NodeNames(child, skip))
                    yield return n;
        }

        /// <summary>Properties of the form's design given on the form (e.g. Caption, Pattern; Label means Caption): the design's property name, or null.</summary>
        internal static string FormDesignPropertyName(string key)
        {
            if (string.IsNullOrEmpty(key) || typeof(AxForm).GetProperty(key) != null) return null;
            string name = string.Equals(key, "Label", StringComparison.OrdinalIgnoreCase) ? "Caption" : key;
            var prop = typeof(AxFormDesign).GetProperty(name);
            return prop != null && prop.CanWrite ? prop.Name : null;
        }

        private static string GetCaseInsensitive(Dictionary<string, string> dict, string key)
        {
            if (dict == null || string.IsNullOrEmpty(key)) return null;
            foreach (var kv in dict)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            return null;
        }

        private static bool HasCaseInsensitive(Dictionary<string, string> dict, string key)
        {
            if (dict == null || string.IsNullOrEmpty(key)) return false;
            return dict.Keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Validates that every key in rawProps is a writable scalar property on targetType (forbidding Name rename when requested)
        /// and that enum/bool/int/long values parse cleanly before saving. Returns a dictionary keyed by exact CLR property names.
        /// </summary>
        private static Dictionary<string, string> ValidateAndNormalizeScalarProperties(Type targetType, Dictionary<string, string> rawProps,
            string label, List<string> errors, bool forbidName = true, string renameHint = null)
        {
            var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rawProps == null || rawProps.Count == 0) return normalized;

            if (forbidName && HasCaseInsensitive(rawProps, "Name"))
            {
                errors.Add(label + ": " + (renameHint ?? "renaming is not done here (references use the name)."));
                return normalized;
            }

            var unknown = new List<string>();
            foreach (var kv in rawProps)
            {
                var prop = FindProperty(targetType, kv.Key);
                if (prop == null || !prop.CanWrite || !IsSimpleType(prop.PropertyType))
                {
                    unknown.Add(kv.Key);
                    continue;
                }

                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType);
                Type scalarType = underlying ?? prop.PropertyType;
                string val = kv.Value ?? "";
                if (underlying != null && string.IsNullOrEmpty(val))
                {
                    normalized[prop.Name] = val;
                    continue;
                }

                if (scalarType == typeof(string))
                {
                    normalized[prop.Name] = val;
                }
                else if (scalarType == typeof(bool))
                {
                    if (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase)
                        || val == "1" || val == "0"
                        || val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("no", StringComparison.OrdinalIgnoreCase))
                        normalized[prop.Name] = val;
                    else
                        errors.Add(label + ": invalid boolean value '" + val + "' for " + prop.Name + " (use Yes/No or true/false).");
                }
                else if (scalarType == typeof(int))
                {
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        normalized[prop.Name] = val;
                    else
                        errors.Add(label + ": invalid integer value '" + val + "' for " + prop.Name + ".");
                }
                else if (scalarType == typeof(long))
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        normalized[prop.Name] = val;
                    else
                        errors.Add(label + ": invalid integer value '" + val + "' for " + prop.Name + ".");
                }
                else if (scalarType.IsEnum)
                {
                    string enumCandidate = BoolToNoYes(scalarType, val);
                    if (Enum.GetNames(scalarType).Contains(enumCandidate, StringComparer.OrdinalIgnoreCase))
                        normalized[prop.Name] = val;
                    else
                        errors.Add(label + ": invalid value '" + val + "' for " + prop.Name + " (valid: "
                            + string.Join(", ", Enum.GetNames(scalarType)) + ").");
                }
                else
                {
                    normalized[prop.Name] = val;
                }
            }

            if (unknown.Count > 0)
                errors.Add(label + ": " + targetType.Name + " has no property " + string.Join(", ", unknown) + ".");

            return normalized;
        }

        private static bool TryParseFormNodePath(string rawPath, out FormNodeKind kind, out string firstName, out string secondName,
            out string canonicalPath, out string parseError)
        {
            kind = FormNodeKind.Control;
            firstName = null;
            secondName = null;
            canonicalPath = null;
            parseError = null;

            string cleaned = (rawPath ?? "").Trim().Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(cleaned))
            {
                parseError = "node path is required ('DataSources/<DataSource>', 'DataSources/<DataSource>/Fields/<Field>', or 'Controls/<Control>').";
                return false;
            }

            var rawSegments = cleaned.Split('/');
            if (rawSegments.Any(string.IsNullOrWhiteSpace))
            {
                parseError = "invalid node path '" + rawPath + "'. Expected 'DataSources/<DataSource>', 'DataSources/<DataSource>/Fields/<Field>', or 'Controls/<Control>'.";
                return false;
            }

            var segments = rawSegments.Select(s => s.Trim()).ToList();
            if (segments.Count > 2 && string.Equals(segments[segments.Count - 1], "Methods", StringComparison.OrdinalIgnoreCase))
                segments.RemoveAt(segments.Count - 1);

            if (segments.Count == 2 && (string.Equals(segments[0], "DataSources", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[0], "DataSource", StringComparison.OrdinalIgnoreCase)))
            {
                kind = FormNodeKind.DataSource;
                firstName = segments[1];
                canonicalPath = "DataSources/" + firstName;
                return true;
            }

            if (segments.Count == 4
                && (string.Equals(segments[0], "DataSources", StringComparison.OrdinalIgnoreCase) || string.Equals(segments[0], "DataSource", StringComparison.OrdinalIgnoreCase))
                && (string.Equals(segments[2], "Fields", StringComparison.OrdinalIgnoreCase) || string.Equals(segments[2], "Field", StringComparison.OrdinalIgnoreCase)))
            {
                kind = FormNodeKind.DataSourceField;
                firstName = segments[1];
                secondName = segments[3];
                canonicalPath = "DataSources/" + firstName + "/Fields/" + secondName;
                return true;
            }

            if (segments.Count == 2 && (string.Equals(segments[0], "Controls", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[0], "Control", StringComparison.OrdinalIgnoreCase)))
            {
                kind = FormNodeKind.Control;
                firstName = segments[1];
                canonicalPath = "Controls/" + firstName;
                return true;
            }

            if (segments.Count == 3 && string.Equals(segments[0], "Design", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(segments[1], "Controls", StringComparison.OrdinalIgnoreCase) || string.Equals(segments[1], "Control", StringComparison.OrdinalIgnoreCase)))
            {
                kind = FormNodeKind.Control;
                firstName = segments[2];
                canonicalPath = "Controls/" + firstName;
                return true;
            }

            parseError = "invalid node path '" + rawPath + "'. Expected 'DataSources/<DataSource>', 'DataSources/<DataSource>/Fields/<Field>', or 'Controls/<Control>'.";
            return false;
        }

        private static bool IsFormattedMarkup(string source)
        {
            if (string.IsNullOrEmpty(source)) return false;
            string t = source.TrimStart();
            return t.StartsWith("<![CDATA[", StringComparison.Ordinal)
                || t.StartsWith("<?", StringComparison.Ordinal)
                || t.StartsWith("<Ax", StringComparison.Ordinal)
                || t.StartsWith("<Method", StringComparison.Ordinal);
        }

        // ── Request checks that need no form state ──

        /// <summary>typedMetadata next to step-by-step edits, an empty Design.Controls, control modifications: refused here. Adds notes.</summary>
        private static string CheckFormRequest(AxForm stored, UpdateObjectRequest req, List<string> notes)
        {
            if ((req.ControlModifications?.Count ?? 0) > 0 || (req.RemoveControlModifications?.Count ?? 0) > 0)
                return "controlModifications and removeControlModifications are for form extensions. On your own form change the control itself: "
                    + "updateControls: [{ \"name\": \"<control>\", \"properties\": { ... } }]. Nothing was saved.";

            if (string.IsNullOrWhiteSpace(req.TypedMetadataJson)) return null;
            Dictionary<string, object> graph;
            try { graph = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }.DeserializeObject(req.TypedMetadataJson) as Dictionary<string, object>; }
            catch { return null; }   // the typed metadata apply reports the parse error
            if (graph == null) return null;
            var design = ToDictionary(GetNodeValue(graph, "Design", "design"));
            object controlsNode = design == null ? null : GetNodeValue(design, "Controls", "controls");
            bool replacesControls = controlsNode != null;
            bool replacesDataSources = GetNodeValue(graph, "DataSources", "dataSources") != null;
            bool replacesParts = GetNodeValue(graph, "Parts", "parts") != null;

            if (HasFormEdits(req) && (replacesControls || replacesDataSources || replacesParts))
            {
                string section = replacesControls ? "Design.Controls" : replacesDataSources ? "DataSources" : "Parts";
                string what = replacesControls ? "control tree" : replacesDataSources ? "data source list" : "parts list";
                return "typedMetadata " + section + " replaces the whole " + what
                    + " and cannot be combined with controls, updateControls, removeControls, dataSources, updateDataSources, removeDataSources, parts, removeParts, nodeMethods or removeNodeMethods. "
                    + "Use the step-by-step parameters only (recommended), or send the complete tree in typedMetadata. Nothing was saved.";
            }

            if (replacesControls)
            {
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in stored.Design?.Controls ?? Enumerable.Empty<AxFormControl>())
                    FormExtensionMerger.Collect(c, n => existing.Add(n));
                var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectNodeNames(ToObjectArray(controlsNode), sent);
                if (sent.Count == 0 && existing.Count > 0)
                    return "typedMetadata Design.Controls is empty: that would delete all " + existing.Count + " controls of the form. "
                        + "Remove controls with removeControls: [\"<name>\", ...] instead. Nothing was saved.";
                var dropped = existing.Where(n => !sent.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                if (dropped.Count > 0)
                    notes.Add("WARNING: typedMetadata Design.Controls replaced the control tree; " + dropped.Count + " control(s) not in it were removed: "
                        + string.Join(", ", dropped.Take(30)) + (dropped.Count > 30 ? ", ..." : "") + ".");
            }
            return null;
        }

        private static void CollectNodeNames(object[] nodes, HashSet<string> names)
        {
            foreach (object entry in nodes ?? new object[0])
            {
                if (!(ToDictionary(entry) is Dictionary<string, object> node)) continue;
                string name = Convert.ToString(GetNodeValue(node, "Name", "name"));
                if (!string.IsNullOrEmpty(name)) names.Add(name);
                CollectNodeNames(ToObjectArray(GetNodeValue(node, "Controls", "controls")), names);
            }
        }

        private static void ValidateControlPropertiesRecursive(IEnumerable<FormControlDto> controls, List<string> errors)
        {
            if (controls == null) return;
            foreach (var dto in controls)
            {
                if (dto == null) continue;
                if (!string.IsNullOrWhiteSpace(dto.ControlType) && FormControlClasses.TryGetValue(dto.ControlType, out Type ctlType) && dto.Properties != null)
                    ValidateAndNormalizeScalarProperties(ctlType, dto.Properties, "Control '" + dto.Name + "'", errors);
                ValidateControlPropertiesRecursive(dto.Controls, errors);
            }
        }

        // ── Validation against the form and its extensions (before anything is saved) ──

        /// <summary>Checks the step-by-step edits. Returns all validation errors (empty when valid).</summary>
        private List<string> ValidateFormEdits(AxForm stored, EffectiveForm before, UpdateObjectRequest req)
        {
            // New top-level controls without a parent go to the design, as the designer adds them.
            foreach (var dto in req.Controls ?? new List<FormControlDto>())
                if (string.IsNullOrWhiteSpace(dto.Parent) && !string.Equals(dto.Position?.Trim(), "after", StringComparison.OrdinalIgnoreCase))
                    dto.Parent = DesignRootName;

            var errors = ValidateFormExtensionRequest(before, req);
            string Owner(FormControlNode n) => n?.AddedBy == null ? null : n.AddedBy;
            foreach (var dto in req.Controls ?? new List<FormControlDto>())
            {
                if (!IsDesignRoot(dto.Parent) && before.ByName.TryGetValue(dto.Parent, out var parent) && Owner(parent) != null)
                    errors.Add("Control '" + dto.Name + "': parent '" + parent.Name + "' is added by extension " + parent.AddedBy + "; the form's own controls go into its own containers.");
                if (!string.IsNullOrEmpty(dto.PreviousSibling) && before.ByName.TryGetValue(dto.PreviousSibling, out var sibling) && Owner(sibling) != null)
                    errors.Add("Control '" + dto.Name + "': previousSibling '" + sibling.Name + "' is added by extension " + sibling.AddedBy + ".");
            }
            foreach (var ds in req.DataSources ?? new List<QueryDataSourceDto>())
            {
                if (!string.IsNullOrEmpty(ds?.ParentDataSource) && before.DataSourceAddedBy.TryGetValue(ds.ParentDataSource, out string dsOwner))
                    errors.Add("Data source '" + ds.Name + "': parentDataSource '" + ds.ParentDataSource + "' is added by extension " + dsOwner + "; a base-form data source cannot join to an extension data source.");
            }
            ValidateControlPropertiesRecursive(req.Controls, errors);
            if (errors.Count > 0) return errors;

            // The form with this request's data sources and controls: moves may go into the new containers.
            var preview = before;
            var addedNow = new Dictionary<string, FormControlDto>(StringComparer.OrdinalIgnoreCase);
            FlattenControls(req.Controls, addedNow);
            if (addedNow.Count > 0 && (req.UpdateControls ?? new List<FormControlDto>()).Any(WantsMove))
            {
                var work = ObjectCloner.MakeCopy(stored);
                var anchored = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var dto in req.DataSources ?? new List<QueryDataSourceDto>()) work.DataSources.Add(BuildFormDataSource(dto));
                foreach (var dto in req.Controls) PlaceInDesign(work, BuildFormControl(dto), dto, anchored);
                preview = BuildEffectiveForm(stored.Name, null, work) ?? before;
            }

            // 1. Validate removeDataSources & updateDataSources so surviving data sources and tables are known.
            var addedDsByName = new Dictionary<string, QueryDataSourceDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in req.DataSources ?? new List<QueryDataSourceDto>())
                if (!string.IsNullOrEmpty(ds?.Name)) addedDsByName[ds.Name] = ds;

            var removingDs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawName in req.RemoveDataSources ?? new List<string>())
            {
                string name = (rawName ?? "").Trim();
                if (string.IsNullOrEmpty(name)) { errors.Add("removeDataSources: data source name cannot be empty."); continue; }
                if (addedDsByName.ContainsKey(name)) { errors.Add("removeDataSources '" + name + "': the data source is added by this request."); continue; }
                if (before.DataSourceAddedBy.TryGetValue(name, out string dsExtOwner))
                {
                    errors.Add("removeDataSources '" + name + "': the data source belongs to extension " + dsExtOwner + "; remove it there.");
                    continue;
                }
                var dsHit = FindFormDataSource(stored, name);
                if (dsHit == null) { errors.Add("removeDataSources '" + name + "': data source not found on the form."); continue; }
                CollectSubtreeDataSourceNames(dsHit.DataSource, removingDs);
            }

            var updatedJoinSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var updatedTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dto in req.UpdateDataSources ?? new List<FormDataSourceUpdateDto>())
            {
                if (dto == null || string.IsNullOrWhiteSpace(dto.Name))
                {
                    errors.Add("updateDataSources: every entry needs a name.");
                    continue;
                }
                string label = "updateDataSources '" + dto.Name + "'";
                if (addedDsByName.ContainsKey(dto.Name))
                {
                    errors.Add(label + ": the data source is added by this request; set its properties in dataSources.");
                    continue;
                }
                if (before.DataSourceAddedBy.TryGetValue(dto.Name, out string dsExtOwner))
                {
                    errors.Add(label + ": the data source belongs to extension " + dsExtOwner + "; change it there.");
                    continue;
                }
                var dsHit = FindFormDataSource(stored, dto.Name);
                if (dsHit == null)
                {
                    errors.Add(label + ": data source not found on the form.");
                    continue;
                }
                if (removingDs.Contains(dto.Name))
                {
                    errors.Add(label + ": the data source is being removed by removeDataSources.");
                    continue;
                }

                var rawProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (dto.Properties != null)
                    foreach (var kv in dto.Properties) rawProps[kv.Key] = kv.Value;
                if (!string.IsNullOrEmpty(dto.Table)) rawProps["Table"] = dto.Table;
                if (dto.ParentDataSource != null) rawProps["JoinSource"] = dto.ParentDataSource;
                if (!string.IsNullOrEmpty(dto.LinkType)) rawProps["LinkType"] = dto.LinkType;

                if (rawProps.Count == 0)
                {
                    errors.Add(label + ": no properties, table, parentDataSource or linkType given to update.");
                    continue;
                }

                var normalized = ValidateAndNormalizeScalarProperties(dsHit.DataSource.GetType(), rawProps, label, errors,
                    forbidName: true, renameHint: "renaming a data source is not supported here (controls and code refer to its name).");

                if (normalized.TryGetValue("Table", out string newTable) && !string.IsNullOrEmpty(newTable))
                {
                    if (!TableLikeExists(newTable))
                        errors.Add(label + ": table '" + newTable + "' not found.");
                    else
                        updatedTables[dsHit.DataSource.Name] = newTable;
                }

                if (HasCaseInsensitive(rawProps, "JoinSource"))
                {
                    string js = (GetCaseInsensitive(rawProps, "JoinSource") ?? "").Trim();
                    updatedJoinSources[dsHit.DataSource.Name] = js;
                    if (!string.IsNullOrEmpty(js))
                    {
                        if (string.Equals(js, dsHit.DataSource.Name, StringComparison.OrdinalIgnoreCase))
                            errors.Add(label + ": parentDataSource/joinSource cannot be the data source itself.");
                        else if (before.DataSourceAddedBy.TryGetValue(js, out string jsExt))
                            errors.Add(label + ": parentDataSource '" + js + "' is added by extension " + jsExt + "; a base-form data source cannot join to an extension data source.");
                        else if (removingDs.Contains(js))
                            errors.Add(label + ": parentDataSource '" + js + "' is being removed by removeDataSources.");
                        else if (FindFormDataSource(stored, js) == null && !addedDsByName.ContainsKey(js))
                            errors.Add(label + ": parentDataSource '" + js + "' is not a data source on the form.");
                    }
                }
            }

            var baseDataSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in CollectAllFormDataSources(stored))
                if (!string.IsNullOrEmpty(ds.Name) && !removingDs.Contains(ds.Name))
                    baseDataSources[ds.Name] = updatedTables.TryGetValue(ds.Name, out string updT) ? updT : ds.Table;
            foreach (var ds in req.DataSources ?? new List<QueryDataSourceDto>())
                if (!string.IsNullOrEmpty(ds?.Name) && !removingDs.Contains(ds.Name))
                    baseDataSources[ds.Name] = ds.Table;

            // 2. Validate removeControls & updateControls.
            var movedOut = new HashSet<string>((req.UpdateControls ?? new List<FormControlDto>()).Where(WantsMove).Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
            var removing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in req.RemoveControls ?? new List<string>())
            {
                if (!before.ByName.TryGetValue(name ?? "", out var node))
                {
                    errors.Add("removeControls '" + name + "': " + (addedNow.ContainsKey(name ?? "") ? "the control is added by this request." : "control not found on the form."));
                    continue;
                }
                if (node.AddedBy != null)
                {
                    errors.Add("removeControls '" + name + "': the control belongs to extension " + node.AddedBy + "; remove it there.");
                    continue;
                }
                foreach (var n in NodeNames(node, movedOut)) removing.Add(n);
                foreach (var inner in node.Children.SelectMany(c => Flatten(c)).Where(c => c.AddedBy != null && !movedOut.Contains(c.Name)))
                    errors.Add("removeControls '" + name + "': extension " + inner.AddedBy + " places '" + inner.Name + "' inside it; change that extension first.");
            }
            if (removing.Count > 0)
            {
                foreach (string extName in before.Extensions)
                {
                    var ext = MetadataProvider.FormExtensions.Read(extName);
                    foreach (var top in ext?.Controls ?? Enumerable.Empty<AxFormExtensionControl>())
                        if (removing.Contains(top.Parent ?? "") || removing.Contains(top.PreviousSibling ?? ""))
                            errors.Add("removeControls: extension " + extName + " places '" + top.FormControl?.Name + "' in or after '"
                                + (removing.Contains(top.Parent ?? "") ? top.Parent : top.PreviousSibling) + "'; change that extension first.");
                    foreach (var mod in ext?.ControlModifications ?? Enumerable.Empty<AxExtensionModification>())
                        if (removing.Contains(mod.Name ?? ""))
                            errors.Add("removeControls: extension " + extName + " modifies '" + mod.Name + "'; change that extension first.");
                }
            }

            var updatedControlByName = new Dictionary<string, FormControlDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var dto in req.UpdateControls ?? new List<FormControlDto>())
            {
                string label = "updateControls '" + dto.Name + "'";
                if (addedNow.ContainsKey(dto.Name ?? "")) { errors.Add(label + ": the control is added by this request; put its properties in controls."); continue; }
                if (!before.ByName.TryGetValue(dto.Name ?? "", out var node)) { errors.Add(label + ": control not found on the form."); continue; }
                if (node.AddedBy != null)
                {
                    errors.Add(label + ": the control belongs to extension " + node.AddedBy + "; change it there (xpp_update_object on " + node.AddedBy + " with updateControls).");
                    continue;
                }
                if (removing.Contains(dto.Name)) { errors.Add(label + ": the control is being removed" + ((req.RemoveControls ?? new List<string>()).Contains(dto.Name, StringComparer.OrdinalIgnoreCase) ? "." : " with its parent; move it out (parent/position) or drop the update.")); continue; }
                updatedControlByName[dto.Name] = dto;

                var control = (AxFormControl)node.Control;
                if (!string.IsNullOrWhiteSpace(dto.ControlType) && FormControlClasses.ContainsKey(dto.ControlType)
                    && !string.Equals(control.Type.ToString(), dto.ControlType, StringComparison.OrdinalIgnoreCase))
                    errors.Add(label + ": the control type cannot be changed (" + control.Type + " -> " + dto.ControlType + "); add a new control, move the children over and remove this one.");
                if (dto.Controls != null && dto.Controls.Count > 0)
                    errors.Add(label + ": to add child controls use controls with parent '" + dto.Name + "'.");

                ValidateAndNormalizeScalarProperties(control.GetType(), dto.Properties, label, errors,
                    forbidName: true, renameHint: "renaming is not done here (code refers to the name); keep the name, or add a new control and move the children over.");

                string requestedDs = dto.DataSource ?? GetCaseInsensitive(dto.Properties, "DataSource");
                string ds = requestedDs ?? GetStringProperty(control, "DataSource");
                if (!string.IsNullOrEmpty(requestedDs))
                {
                    if (before.DataSourceAddedBy.TryGetValue(requestedDs, out string reqDsExt))
                        errors.Add(label + ": data source '" + requestedDs + "' belongs to extension " + reqDsExt + "; a base-form control cannot bind to an extension data source.");
                    else if (removingDs.Contains(requestedDs))
                        errors.Add(label + ": data source '" + requestedDs + "' is being removed by removeDataSources.");
                    else if (!baseDataSources.ContainsKey(requestedDs))
                        errors.Add(label + ": data source '" + requestedDs + "' is not on the form.");
                }
                if (!string.IsNullOrEmpty(dto.DataField) && ds != null && baseDataSources.TryGetValue(ds, out string table))
                {
                    var fields = GetEffectiveTableFields(table);
                    if (fields != null && !fields.ContainsKey(dto.DataField))
                        errors.Add(label + ": field '" + dto.DataField + "' not found on " + table + " (data source " + ds + ").");
                }

                if (!WantsMove(dto)) continue;
                var target = ResolvePlacement(preview, dto, errors);
                if (target == null) continue;
                if (target.AddedBy != null)
                    errors.Add(label + ": '" + target.Name + "' is added by extension " + target.AddedBy + "; the form's own controls stay in its own containers.");
                else if (removing.Contains(target.Name))
                    errors.Add(label + ": its new parent '" + target.Name + "' is being removed.");
                else if (preview.ByName.TryGetValue(dto.Name, out var moving) && NodeNames(moving).Contains(target.Name, StringComparer.OrdinalIgnoreCase))
                    errors.Add(label + ": cannot move a control into itself or one of its children.");
                if (string.Equals(dto.PreviousSibling, dto.Name, StringComparison.OrdinalIgnoreCase))
                    errors.Add(label + ": previousSibling cannot be the control itself.");
            }

            // 3. Check all references to removed data sources across controls, Design properties, JoinSource, extensions and parts.
            if (removingDs.Count > 0)
            {
                foreach (var newCtl in addedNow.Values)
                {
                    string newCtlDs = newCtl.DataSource ?? GetCaseInsensitive(newCtl.Properties, "DataSource");
                    if (!string.IsNullOrEmpty(newCtlDs) && removingDs.Contains(newCtlDs))
                        errors.Add("removeDataSources '" + newCtlDs + "': new control '" + newCtl.Name + "' binds to data source '" + newCtlDs + "'.");
                }

                foreach (var node in before.ByName.Values)
                {
                    if (removing.Contains(node.Name)) continue;
                    updatedControlByName.TryGetValue(node.Name, out var upd);
                    foreach (string dsProp in new[] { "DataSource", "FilterDataSource", "HyperLinkDataSource" })
                    {
                        string val = (dsProp == "DataSource" && upd?.DataSource != null)
                            ? upd.DataSource
                            : (upd != null && HasCaseInsensitive(upd.Properties, dsProp)
                                ? GetCaseInsensitive(upd.Properties, dsProp)
                                : GetStringProperty(node.Control, dsProp));
                        if (!string.IsNullOrEmpty(val) && removingDs.Contains(val))
                            errors.Add("removeDataSources '" + val + "': control '" + node.Name + "'"
                                + (node.AddedBy != null ? " (added by extension " + node.AddedBy + ")" : "")
                                + " has " + dsProp + "='" + val + "'; rebind or remove that control first.");
                    }
                }

                foreach (string designProp in new[] { "DataSource", "TitleDataSource", "WorkflowDataSource" })
                {
                    string val = HasCaseInsensitive(req.Properties, designProp)
                        ? GetCaseInsensitive(req.Properties, designProp)
                        : GetStringProperty(stored.Design, designProp);
                    if (!string.IsNullOrEmpty(val) && removingDs.Contains(val))
                        errors.Add("removeDataSources '" + val + "': Design." + designProp + " references data source '" + val
                            + "'; clear or change Design." + designProp + " first.");
                }

                foreach (var ds in CollectAllFormDataSources(before.Form))
                {
                    if (string.IsNullOrEmpty(ds.Name) || removingDs.Contains(ds.Name)) continue;
                    string js = updatedJoinSources.TryGetValue(ds.Name, out string updJs) ? updJs : GetStringProperty(ds, "JoinSource");
                    if (!string.IsNullOrEmpty(js) && removingDs.Contains(js))
                        errors.Add("removeDataSources '" + js + "': data source '" + ds.Name + "'"
                            + (before.DataSourceAddedBy.TryGetValue(ds.Name, out string extOrigin) ? " (added by extension " + extOrigin + ")" : "")
                            + " has JoinSource='" + js + "'; update or remove '" + ds.Name + "' first.");
                }
                foreach (var ds in req.DataSources ?? new List<QueryDataSourceDto>())
                {
                    if (!string.IsNullOrEmpty(ds?.ParentDataSource) && removingDs.Contains(ds.ParentDataSource))
                        errors.Add("removeDataSources '" + ds.ParentDataSource + "': new data source '" + ds.Name + "' joins to '" + ds.ParentDataSource + "'.");
                }

                foreach (string extName in before.Extensions)
                {
                    var ext = MetadataProvider.FormExtensions.Read(extName);
                    foreach (var mod in ext?.DataSourceModifications ?? Enumerable.Empty<AxExtensionModification>())
                        if (removingDs.Contains(mod.Name ?? ""))
                            errors.Add("removeDataSources '" + mod.Name + "': extension " + extName + " modifies data source '" + mod.Name + "'; change that extension first.");
                    foreach (var dsRef in ext?.DataSourceReferences ?? Enumerable.Empty<AxFormExtensionDataSourceReference>())
                        if (removingDs.Contains(dsRef.Parent ?? ""))
                            errors.Add("removeDataSources '" + dsRef.Parent + "': extension " + extName + " adds a data source reference under '" + dsRef.Parent + "'; change that extension first.");
                    foreach (var extPart in ext?.Parts ?? Enumerable.Empty<AxFormExtensionPartReference>())
                    {
                        string extPartDs = GetStringProperty(extPart, "DataSource") ?? GetStringProperty(extPart?.GetType().GetProperty("FormPartReference")?.GetValue(extPart), "DataSource");
                        if (!string.IsNullOrEmpty(extPartDs) && removingDs.Contains(extPartDs))
                            errors.Add("removeDataSources '" + extPartDs + "': extension " + extName + " has a form part bound to '" + extPartDs + "'; change that extension first.");
                    }
                }
            }

            // 4. Validate parts & removeParts.
            var removingParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPart in req.RemoveParts ?? new List<string>())
            {
                string partName = (rawPart ?? "").Trim();
                if (string.IsNullOrEmpty(partName)) { errors.Add("removeParts: part name cannot be empty."); continue; }
                bool onBase = stored.Parts.Any(p => string.Equals(p.Name, partName, StringComparison.OrdinalIgnoreCase));
                if (!onBase)
                {
                    bool onEffective = before.Form.Parts.Any(p => string.Equals(p.Name, partName, StringComparison.OrdinalIgnoreCase));
                    errors.Add("removeParts '" + partName + "': " + (onEffective ? "the part belongs to a form extension; remove it there." : "part not found on the form."));
                    continue;
                }
                removingParts.Add(partName);
            }

            var seenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var partsByName = new Dictionary<string, FormPartRefDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var dto in req.Parts ?? new List<FormPartRefDto>())
            {
                if (dto == null || string.IsNullOrWhiteSpace(dto.Name))
                {
                    errors.Add("parts: every form part needs a name.");
                    continue;
                }
                string label = "parts '" + dto.Name + "'";
                if (!seenParts.Add(dto.Name))
                {
                    errors.Add(label + ": part name appears more than once in this request.");
                    continue;
                }
                if (removingParts.Contains(dto.Name))
                {
                    errors.Add(label + ": the part is also in removeParts.");
                    continue;
                }
                partsByName[dto.Name] = dto;

                var existingPart = stored.Parts.FirstOrDefault(p => string.Equals(p.Name, dto.Name, StringComparison.OrdinalIgnoreCase));
                if (existingPart == null && before.Form.Parts.Any(p => string.Equals(p.Name, dto.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add(label + ": a part with this name is already added by a form extension.");
                    continue;
                }

                string menuItemType = (dto.MenuItemType ?? "").Trim();
                if (!string.IsNullOrEmpty(menuItemType)
                    && !string.Equals(menuItemType, "Display", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(menuItemType, "MenuItemDisplay", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(menuItemType, "AxMenuItemDisplay", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(label + ": AxFormPartReference requires a Display menu item (got menuItemType '" + menuItemType + "').");
                }

                string menuItemName = !string.IsNullOrWhiteSpace(dto.MenuItemName)
                    ? dto.MenuItemName.Trim()
                    : (GetCaseInsensitive(dto.Properties, "MenuItemName") ?? existingPart?.MenuItemName ?? dto.Name);
                if (string.IsNullOrWhiteSpace(menuItemName) || MetaService.GetMenuItemDisplay(menuItemName) == null)
                    errors.Add(label + ": display menu item '" + menuItemName + "' not found.");

                string partDs = dto.DataSource != null
                    ? dto.DataSource.Trim()
                    : (HasCaseInsensitive(dto.Properties, "DataSource") ? (GetCaseInsensitive(dto.Properties, "DataSource") ?? "").Trim() : existingPart?.DataSource);
                if (!string.IsNullOrEmpty(partDs))
                {
                    if (before.DataSourceAddedBy.TryGetValue(partDs, out string partDsExt))
                        errors.Add(label + ": dataSource '" + partDs + "' belongs to extension " + partDsExt + "; a base-form part cannot bind to an extension data source.");
                    else if (removingDs.Contains(partDs))
                        errors.Add(label + ": dataSource '" + partDs + "' is being removed by removeDataSources.");
                    else if (!baseDataSources.ContainsKey(partDs))
                        errors.Add(label + ": dataSource '" + partDs + "' is not a data source on the form.");
                }

                string partRel = dto.DataSourceRelation != null
                    ? dto.DataSourceRelation.Trim()
                    : (HasCaseInsensitive(dto.Properties, "DataSourceRelation") ? (GetCaseInsensitive(dto.Properties, "DataSourceRelation") ?? "").Trim() : existingPart?.DataSourceRelation);
                if (!string.IsNullOrEmpty(partRel) && string.IsNullOrEmpty(partDs))
                    errors.Add(label + ": dataSourceRelation '" + partRel + "' requires dataSource to be set.");

                ValidateAndNormalizeScalarProperties(typeof(AxFormPartReference), dto.Properties, label, errors,
                    forbidName: true, renameHint: "renaming a form part is not supported here.");
            }

            if (removingDs.Count > 0)
            {
                foreach (var part in stored.Parts)
                {
                    if (part == null || removingParts.Contains(part.Name ?? "")) continue;
                    string effectivePartDs = partsByName.TryGetValue(part.Name ?? "", out var updPart) && updPart.DataSource != null
                        ? updPart.DataSource
                        : part.DataSource;
                    if (!string.IsNullOrEmpty(effectivePartDs) && removingDs.Contains(effectivePartDs))
                        errors.Add("removeDataSources '" + effectivePartDs + "': form part '" + part.Name + "' references data source '" + effectivePartDs + "'; update or remove that part first.");
                }
            }

            if (removingParts.Count > 0)
            {
                foreach (var node in before.ByName.Values)
                {
                    if (removing.Contains(node.Name)) continue;
                    updatedControlByName.TryGetValue(node.Name, out var upd);
                    string previewRef = upd != null && HasCaseInsensitive(upd.Properties, "PreviewPartRef")
                        ? GetCaseInsensitive(upd.Properties, "PreviewPartRef")
                        : GetStringProperty(node.Control, "PreviewPartRef");
                    if (!string.IsNullOrEmpty(previewRef) && removingParts.Contains(previewRef))
                        errors.Add("removeParts '" + previewRef + "': control '" + node.Name + "'"
                            + (node.AddedBy != null ? " (added by extension " + node.AddedBy + ")" : "")
                            + " has PreviewPartRef='" + previewRef + "'; clear PreviewPartRef first.");
                }
            }

            // 5. Validate nodeMethods & removeNodeMethods.
            var upsertedNodeMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dto in req.NodeMethods ?? new List<FormNodeMethodDto>())
            {
                if (!TryParseFormNodePath(dto?.Path, out var kind, out string first, out string second, out string canonical, out string pathErr))
                {
                    errors.Add("nodeMethods: " + pathErr);
                    continue;
                }
                string label = "nodeMethods '" + canonical + "'";
                ValidateFormMethodTarget(stored, before, kind, first, second, canonical, label, allowAddedInRequest: true,
                    addedDsByName, addedNow, removingDs, removing, baseDataSources, errors, out _);

                if (dto.Methods == null || dto.Methods.Count == 0)
                {
                    errors.Add(label + ": methods list cannot be empty.");
                    continue;
                }
                foreach (string src in dto.Methods)
                {
                    if (string.IsNullOrWhiteSpace(src))
                    {
                        errors.Add(label + ": method source cannot be empty.");
                        continue;
                    }
                    if (IsFormattedMarkup(src))
                    {
                        errors.Add(label + ": formatted XML/CDATA markup is not supported; pass plain X++ method source.");
                        continue;
                    }
                    string mName = ExtractMethodName(src);
                    if (string.IsNullOrEmpty(mName)
                        || string.Equals(mName, "unknownMethod", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mName, "classDeclaration", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(label + ": could not parse a valid X++ method signature from source (pass full X++ method source, e.g. 'public void clicked()\\n{\\n    super();\\n}').");
                        continue;
                    }
                    upsertedNodeMethods.Add(canonical + "::" + mName);
                }
            }

            foreach (var dto in req.RemoveNodeMethods ?? new List<FormNodeMethodRemovalDto>())
            {
                if (!TryParseFormNodePath(dto?.Path, out var kind, out string first, out string second, out string canonical, out string pathErr))
                {
                    errors.Add("removeNodeMethods: " + pathErr);
                    continue;
                }
                string label = "removeNodeMethods '" + canonical + "'";
                if (!ValidateFormMethodTarget(stored, before, kind, first, second, canonical, label, allowAddedInRequest: false,
                    addedDsByName, addedNow, removingDs, removing, baseDataSources, errors, out var existingMethods))
                    continue;

                if (dto.MethodNames == null || dto.MethodNames.Count == 0 || dto.MethodNames.Any(string.IsNullOrWhiteSpace))
                {
                    errors.Add(label + ": methodNames must contain one or more non-empty method names.");
                    continue;
                }
                foreach (string rawMethod in dto.MethodNames)
                {
                    string mName = rawMethod.Trim();
                    if (upsertedNodeMethods.Contains(canonical + "::" + mName))
                        errors.Add(label + ": method '" + mName + "' is in both nodeMethods and removeNodeMethods.");
                    else if (existingMethods == null || !existingMethods.Any(m => string.Equals(m.Name, mName, StringComparison.OrdinalIgnoreCase)))
                        errors.Add(label + ": method '" + mName + "' not found on " + canonical + ".");
                }
            }

            return errors;
        }

        private bool ValidateFormMethodTarget(AxForm stored, EffectiveForm before, FormNodeKind kind, string firstName, string secondName,
            string canonicalPath, string label, bool allowAddedInRequest,
            Dictionary<string, QueryDataSourceDto> addedDsByName, Dictionary<string, FormControlDto> addedControlsByName,
            HashSet<string> removingDs, HashSet<string> removingControls, Dictionary<string, string> baseDataSources,
            List<string> errors, out KeyedObjectCollection<AxMethod> existingMethods)
        {
            existingMethods = null;
            switch (kind)
            {
                case FormNodeKind.DataSource:
                {
                    if (removingDs.Contains(firstName))
                    {
                        errors.Add(label + ": data source '" + firstName + "' is being removed by removeDataSources.");
                        return false;
                    }
                    if (before.DataSourceAddedBy.TryGetValue(firstName, out string dsExt))
                    {
                        errors.Add(label + ": data source '" + firstName + "' belongs to extension " + dsExt + "; wrap its methods with [ExtensionOf(formDataSourceStr(" + stored.Name + ", " + firstName + "))].");
                        return false;
                    }
                    var hit = FindFormDataSource(stored, firstName);
                    if (hit != null)
                    {
                        if (!(hit.DataSource is AxFormDataSourceRoot rootDs))
                        {
                            errors.Add(label + ": " + hit.DataSource.GetType().Name + " does not support direct methods; add methods on root data source '" + (hit.Root?.Name ?? "?") + "'.");
                            return false;
                        }
                        existingMethods = rootDs.Methods;
                        return true;
                    }
                    if (allowAddedInRequest && addedDsByName.ContainsKey(firstName))
                        return true;
                    errors.Add(label + ": data source '" + firstName + "' not found on the form.");
                    return false;
                }

                case FormNodeKind.DataSourceField:
                {
                    if (removingDs.Contains(firstName))
                    {
                        errors.Add(label + ": data source '" + firstName + "' is being removed by removeDataSources.");
                        return false;
                    }
                    if (before.DataSourceAddedBy.TryGetValue(firstName, out string dsExt))
                    {
                        errors.Add(label + ": data source '" + firstName + "' belongs to extension " + dsExt + "; wrap field methods with [ExtensionOf(formDataFieldStr(" + stored.Name + ", " + firstName + ", " + secondName + "))].");
                        return false;
                    }
                    var hit = FindFormDataSource(stored, firstName);
                    bool addedDs = allowAddedInRequest && addedDsByName.ContainsKey(firstName);
                    if (hit == null && !addedDs)
                    {
                        errors.Add(label + ": data source '" + firstName + "' not found on the form.");
                        return false;
                    }
                    var fieldObj = hit?.DataSource.Fields?.FirstOrDefault(f =>
                        string.Equals(f.DataField, secondName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.Name, secondName, StringComparison.OrdinalIgnoreCase));
                    if (fieldObj != null)
                    {
                        existingMethods = fieldObj.Methods;
                        return true;
                    }
                    if (baseDataSources.TryGetValue(firstName, out string tableName) && !string.IsNullOrEmpty(tableName))
                    {
                        var tableFields = GetEffectiveTableFields(tableName);
                        if (tableFields != null && tableFields.ContainsKey(secondName))
                        {
                            if (!allowAddedInRequest)
                                errors.Add(label + ": field '" + secondName + "' has no method overrides on data source '" + firstName + "'.");
                            return allowAddedInRequest;
                        }
                    }
                    errors.Add(label + ": field '" + secondName + "' not found on data source '" + firstName + "'.");
                    return false;
                }

                default:
                {
                    if (removingControls.Contains(firstName))
                    {
                        errors.Add(label + ": control '" + firstName + "' is being removed by removeControls.");
                        return false;
                    }
                    if (before.ByName.TryGetValue(firstName, out var ctlNode))
                    {
                        if (ctlNode.AddedBy != null)
                        {
                            errors.Add(label + ": control '" + firstName + "' belongs to extension " + ctlNode.AddedBy + "; wrap its methods with [ExtensionOf(formControlStr(" + stored.Name + ", " + firstName + "))].");
                            return false;
                        }
                        existingMethods = (ctlNode.Control as AxFormControl)?.Methods;
                        return true;
                    }
                    if (allowAddedInRequest && addedControlsByName.ContainsKey(firstName))
                        return true;
                    errors.Add(label + ": control '" + firstName + "' not found on the form.");
                    return false;
                }
            }
        }

        private KeyedObjectCollection<AxMethod> ResolveFormNodeMethods(AxForm form, string rawPath, bool createFieldIfMissing, out string canonicalPath)
        {
            canonicalPath = rawPath;
            if (!TryParseFormNodePath(rawPath, out var kind, out string first, out string second, out canonicalPath, out _))
                return null;

            switch (kind)
            {
                case FormNodeKind.DataSource:
                    return (FindFormDataSource(form, first)?.DataSource as AxFormDataSourceRoot)?.Methods;

                case FormNodeKind.DataSourceField:
                {
                    var ds = FindFormDataSource(form, first)?.DataSource;
                    if (ds == null) return null;
                    var field = ds.Fields.FirstOrDefault(f =>
                        string.Equals(f.DataField, second, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.Name, second, StringComparison.OrdinalIgnoreCase));
                    if (field == null && createFieldIfMissing)
                    {
                        string canonicalField = second;
                        if (!string.IsNullOrEmpty(ds.Table) && GetEffectiveTableFields(ds.Table) is Dictionary<string, AxTableField> tf
                            && tf.TryGetValue(second, out var axField) && !string.IsNullOrEmpty(axField?.Name))
                            canonicalField = axField.Name;
                        field = new AxFormDataSourceField { DataField = canonicalField };
                        ds.Fields.Add(field);
                    }
                    return field?.Methods;
                }

                default:
                    return FindDesignControl(form.Design, first)?.Control?.Methods;
            }
        }

        private static IEnumerable<FormControlNode> Flatten(FormControlNode node) =>
            new[] { node }.Concat(node.Children.SelectMany(Flatten));

        // ── Apply (on the unsaved copy) ──

        private List<string> ApplyFormEdits(AxForm form, UpdateObjectRequest req, out List<FormControlDto> moved)
        {
            var report = new List<string>();
            moved = new List<FormControlDto>();
            var anchored = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (form.Design == null) form.Design = new AxFormDesign();

            // Phase 1: Additions (dataSources, parts, controls)
            foreach (var dto in req.DataSources ?? new List<QueryDataSourceDto>())
                form.DataSources.Add(BuildFormDataSource(dto));
            if ((req.DataSources?.Count ?? 0) > 0)
                report.Add("Data sources added: " + string.Join(", ", req.DataSources.Select(d => d.Name + " (" + d.Table + ")")));

            var partsAdded = new List<string>();
            var partsUpdated = new List<string>();
            foreach (var dto in req.Parts ?? new List<FormPartRefDto>())
            {
                var part = form.Parts.FirstOrDefault(p => string.Equals(p.Name, dto.Name, StringComparison.OrdinalIgnoreCase));
                bool isNew = part == null;
                if (isNew)
                {
                    part = new AxFormPartReference
                    {
                        Name = dto.Name,
                        MenuItemName = !string.IsNullOrWhiteSpace(dto.MenuItemName) ? dto.MenuItemName.Trim() : dto.Name
                    };
                    form.Parts.Add(part);
                }

                var rawProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (dto.Properties != null)
                    foreach (var kv in dto.Properties) rawProps[kv.Key] = kv.Value;
                if (!string.IsNullOrWhiteSpace(dto.MenuItemName)) rawProps["MenuItemName"] = dto.MenuItemName.Trim();
                if (dto.DataSource != null) rawProps["DataSource"] = dto.DataSource.Trim();
                if (dto.DataSourceRelation != null) rawProps["DataSourceRelation"] = dto.DataSourceRelation.Trim();

                var normalized = ValidateAndNormalizeScalarProperties(typeof(AxFormPartReference), rawProps, "parts", new List<string>(), forbidName: true);
                if (normalized.Count > 0)
                    ApplyProperties(part, normalized);

                if (isNew) partsAdded.Add(part.Name + " (" + part.MenuItemName + ")");
                else partsUpdated.Add(part.Name + " (" + string.Join(", ", normalized.Select(kv => kv.Key + "=" + kv.Value)) + ")");
            }
            if (partsAdded.Count > 0) report.Add("Parts added: " + string.Join(", ", partsAdded));
            if (partsUpdated.Count > 0) report.Add("Parts updated: " + string.Join("; ", partsUpdated));

            foreach (var dto in req.Controls ?? new List<FormControlDto>())
                PlaceInDesign(form, BuildFormControl(dto), dto, anchored);
            if ((req.Controls?.Count ?? 0) > 0)
            {
                var all = new Dictionary<string, FormControlDto>(StringComparer.OrdinalIgnoreCase);
                FlattenControls(req.Controls, all);
                report.Add("Controls added: " + string.Join(", ", all.Keys));
            }

            // Phase 2: Updates & moves (updateDataSources, updateControls)
            var dsUpdated = new List<string>();
            foreach (var dto in req.UpdateDataSources ?? new List<FormDataSourceUpdateDto>())
            {
                var hit = FindFormDataSource(form, dto.Name);
                if (hit == null) continue;

                var rawProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (dto.Properties != null)
                    foreach (var kv in dto.Properties) rawProps[kv.Key] = kv.Value;
                if (!string.IsNullOrEmpty(dto.Table)) rawProps["Table"] = dto.Table;
                if (dto.ParentDataSource != null) rawProps["JoinSource"] = dto.ParentDataSource;
                if (!string.IsNullOrEmpty(dto.LinkType)) rawProps["LinkType"] = dto.LinkType;

                var normalized = ValidateAndNormalizeScalarProperties(hit.DataSource.GetType(), rawProps, "updateDataSources", new List<string>(), forbidName: true);
                if (normalized.Count > 0)
                {
                    ApplyProperties(hit.DataSource, normalized);
                    if (normalized.TryGetValue("Table", out string newTable) && !string.IsNullOrEmpty(newTable)
                        && GetEffectiveTableFields(newTable) is Dictionary<string, AxTableField> tableFields)
                    {
                        var existingFields = new HashSet<string>(
                            hit.DataSource.Fields.Select(f => f.DataField ?? f.Name).Where(n => !string.IsNullOrEmpty(n)),
                            StringComparer.OrdinalIgnoreCase);
                        foreach (string fName in tableFields.Keys)
                            if (existingFields.Add(fName))
                                hit.DataSource.Fields.Add(new AxFormDataSourceField { DataField = fName });
                    }
                    dsUpdated.Add(dto.Name + " (" + string.Join(", ", normalized.Select(kv => kv.Key + "=" + kv.Value)) + ")");
                }
            }
            if (dsUpdated.Count > 0) report.Add("Data sources updated: " + string.Join("; ", dsUpdated));

            var updated = new List<string>();
            foreach (var dto in req.UpdateControls ?? new List<FormControlDto>())
            {
                var hit = FindDesignControl(form.Design, dto.Name);
                if (hit == null) continue;
                var rawProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(dto.DataSource)) rawProps["DataSource"] = dto.DataSource;
                if (!string.IsNullOrEmpty(dto.DataField)) rawProps["DataField"] = dto.DataField;
                if (!string.IsNullOrEmpty(dto.DataGroup)) rawProps["DataGroup"] = dto.DataGroup;
                if (!string.IsNullOrEmpty(dto.Label))
                    rawProps[hit.Control.GetType().GetProperty("Label") != null ? "Label" : "Caption"] = dto.Label;
                if (dto.Properties != null) foreach (var kv in dto.Properties) rawProps[kv.Key] = kv.Value;
                var props = ValidateAndNormalizeScalarProperties(hit.Control.GetType(), rawProps, "updateControls", new List<string>(), forbidName: true);
                if (props.Count > 0)
                {
                    ApplyProperties(hit.Control, props);
                    updated.Add(dto.Name + " (" + string.Join(", ", props.Select(kv => kv.Key + "=" + kv.Value)) + ")");
                }
                if (!WantsMove(dto)) continue;
                hit.Siblings.Remove(hit.Control);
                PlaceInDesign(form, hit.Control, dto, anchored);
                moved.Add(new FormControlDto { Name = dto.Name, Parent = dto.Parent, Position = dto.Position, PreviousSibling = dto.PreviousSibling });
            }
            if (updated.Count > 0) report.Add("Controls updated: " + string.Join("; ", updated));
            if (moved.Count > 0)
                report.Add("Controls moved: " + string.Join("; ", moved.Select(m => m.Name + " -> " + m.Parent + " (" + m.Position
                    + (m.Position == "after" ? " " + m.PreviousSibling : "") + ")")));

            // Phase 3: Nested methods (nodeMethods, removeNodeMethods)
            var nodeMethodsUpdated = new List<string>();
            foreach (var dto in req.NodeMethods ?? new List<FormNodeMethodDto>())
            {
                var targetMethods = ResolveFormNodeMethods(form, dto.Path, createFieldIfMissing: true, out string canonicalPath);
                if (targetMethods == null || dto.Methods == null || dto.Methods.Count == 0) continue;
                UpdateMethods(targetMethods, dto.Methods.ToArray(), null, req.FormatCode);
                nodeMethodsUpdated.Add(canonicalPath + " (" + string.Join(", ", dto.Methods.Select(ExtractMethodName)) + ")");
            }
            if (nodeMethodsUpdated.Count > 0) report.Add("Node methods updated: " + string.Join("; ", nodeMethodsUpdated));

            var nodeMethodsRemoved = new List<string>();
            foreach (var dto in req.RemoveNodeMethods ?? new List<FormNodeMethodRemovalDto>())
            {
                var targetMethods = ResolveFormNodeMethods(form, dto.Path, createFieldIfMissing: false, out string canonicalPath);
                if (targetMethods == null || dto.MethodNames == null || dto.MethodNames.Count == 0) continue;
                UpdateMethods(targetMethods, null, dto.MethodNames.Select(m => m.Trim()).ToArray(), req.FormatCode);
                nodeMethodsRemoved.Add(canonicalPath + " (" + string.Join(", ", dto.MethodNames.Select(m => m.Trim())) + ")");
            }
            if (nodeMethodsRemoved.Count > 0) report.Add("Node methods removed: " + string.Join("; ", nodeMethodsRemoved));

            // Phase 4: Removals (removeControls, removeDataSources, removeParts)
            var removed = new List<string>();
            foreach (string name in req.RemoveControls ?? new List<string>())
            {
                var hit = FindDesignControl(form.Design, name);
                if (hit == null) continue;
                int count = 0;
                FormExtensionMerger.Collect(hit.Control, _ => count++);
                hit.Siblings.Remove(hit.Control);
                removed.Add(name + (count > 1 ? " (with " + (count - 1) + " child control(s))" : ""));
            }
            if (removed.Count > 0) report.Add("Controls removed: " + string.Join(", ", removed));

            var dsRemoved = new List<string>();
            foreach (string rawName in req.RemoveDataSources ?? new List<string>())
            {
                var hit = FindFormDataSource(form, (rawName ?? "").Trim());
                if (hit == null) continue;
                hit.Remove();
                dsRemoved.Add(hit.DataSource.Name);
            }
            if (dsRemoved.Count > 0) report.Add("Data sources removed: " + string.Join(", ", dsRemoved));

            var partsRemoved = new List<string>();
            foreach (string rawName in req.RemoveParts ?? new List<string>())
            {
                var part = form.Parts.FirstOrDefault(p => string.Equals(p.Name, (rawName ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (part == null) continue;
                form.Parts.Remove(part);
                partsRemoved.Add(part.Name);
            }
            if (partsRemoved.Count > 0) report.Add("Parts removed: " + string.Join(", ", partsRemoved));

            return report;
        }

        // AutoDeclaration controls the form's remaining code still names: the build fails if the code really uses them.
        private static List<string> RemovedControlsInCode(AxForm stored, AxForm updatedForm, IEnumerable<string> removed)
        {
            var notes = new List<string>();
            string source;
            try { source = (updatedForm ?? stored).GetCompleteSource(); } catch { return notes; }
            foreach (string name in removed)
            {
                var hit = FindDesignControl(stored.Design, name);
                if (hit == null) continue;
                var declared = new List<string>();
                FormExtensionMerger.Collect(hit.Control, n =>
                {
                    var c = FindDesignControl(stored.Design, n)?.Control;
                    if (c != null && string.Equals(Convert.ToString(c.GetType().GetProperty("AutoDeclaration")?.GetValue(c)), "Yes", StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(source, @"\b" + Regex.Escape(n) + @"\b"))
                        declared.Add(n);
                });
                if (declared.Count > 0)
                    notes.Add("WARNING: removed control(s) " + string.Join(", ", declared) + " have AutoDeclaration=Yes and are named in the form's code; "
                        + "build the model and remove those uses if it reports them.");
            }
            return notes;
        }
    }
}
