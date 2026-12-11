using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Patterns;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using Microsoft.Dynamics.AX.Metadata.Validation;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;
using FormControlType = Microsoft.Dynamics.AX.Metadata.Core.MetaModel.FormControlType;
using UiForms = XppVsCode.Server.ElementTypes.Handlers.UserInterface.FormAuthoringSupport;
using XppVsCode.Server.ElementTypes.Handlers.UserInterface;

namespace XppVsCode.Server.MetaModel
{
    // Form templates: a form pattern applied to a form creates the controls the pattern requires (nested patterns included),
    // sets the property values it requires with Microsoft's pattern analyzer, binds fields into the pattern's field slots and
    // reports what Microsoft's pattern validator (the build's check) still finds.
    public sealed partial class MetaModelBridge
    {
        private const string FieldSlotNode = "$Field";

        // Pattern parts whose usual control name differs from the part name.
        private static readonly Dictionary<string, string> PatternPartNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApplicationBar"] = "ActionPane",
        };

        private sealed class PatternBuild
        {
            public AxForm Form;
            public string DataSource;
            public HashSet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Changes = new List<string>();
            public List<Dictionary<string, object>> Slots = new List<Dictionary<string, object>>();
            public HashSet<string> SlotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<AxFormControl, object> Parents = new Dictionary<AxFormControl, object>();
            public Dictionary<AxFormControl, PatternNode> Analyzed;
            /// <summary>When set (re-applying the form's own pattern), the existing containers the pattern check reports as
            /// missing a child; other existing containers get nothing added.</summary>
            public HashSet<string> Incomplete;
            public string PatternName;
            /// <summary>Controls this apply created (only these get the data bindings standard forms give them).</summary>
            public HashSet<AxFormControl> Created = new HashSet<AxFormControl>();
            /// <summary>Pattern part name -> the control created for it, where the two differ (e.g. SimpleListGrid -> Grid).</summary>
            public Dictionary<string, string> PartControls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The form patterns (templates) a form design can use: latest active version of each.</summary>
        public string ListFormPatternsJson()
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var patterns = Patterns.AllPatterns
                .Where(p => p != null && p.Active && p.Root != null && string.Equals(p.Root.Type, "FormDesign", StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => LatestPattern(g.Key))
                .Where(p => p != null)
                .OrderBy(p => p.FriendlyName ?? p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new Dictionary<string, object>
                {
                    ["name"] = p.Name,
                    ["version"] = p.Version,
                    ["friendlyName"] = p.FriendlyName ?? p.Name,
                    ["structure"] = string.Join(", ", (p.Root.SubNodes ?? new List<PatternNode>()).Select(n => DescribePatternNode(n, 1))),
                }).ToList();
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["patterns"] = patterns });
        }

        /// <summary>
        /// Applies a form pattern to a form: body { objectName, pattern, patternVersion?, dataSource?, bindings?: [{ control, fields?, fieldGroups? }],
        /// checkOnly? }. Existing controls are kept and matched to the pattern; only missing required controls are added. With checkOnly
        /// nothing is saved (and the form need not exist yet): the result lists the changes, the field slots and the remaining findings.
        /// </summary>
        public string ApplyFormPatternJson(string body)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var request = json.DeserializeObject(body ?? "{}") as Dictionary<string, object> ?? new Dictionary<string, object>();
            string formName = request.TryGetValue("objectName", out object n) ? n as string : null;
            string patternName = request.TryGetValue("pattern", out object pn) ? pn as string : null;
            string version = request.TryGetValue("patternVersion", out object pv) ? pv as string : null;
            string dataSource = request.TryGetValue("dataSource", out object ds) ? ds as string : null;
            bool preview = request.TryGetValue("checkOnly", out object co) && co is bool b && b;
            if (string.IsNullOrWhiteSpace(formName))
                return json.Serialize(Failure("objectName (the form) is required."));

            _elementCacheKey = null;
            var form = ReadViaMetadataProvider("AxForm", formName, out string model) as AxForm;
            if (form != null) form = ObjectCloner.MakeCopy(form);
            // Without a pattern: the form's own pattern, to add what it is missing.
            if (string.IsNullOrWhiteSpace(patternName) && !string.IsNullOrEmpty(form?.Design?.Pattern))
            {
                patternName = form.Design.Pattern;
                version = string.IsNullOrWhiteSpace(version) ? form.Design.PatternVersion : version;
            }
            if (string.IsNullOrWhiteSpace(patternName))
                return json.Serialize(Failure("pattern is required: the form has none. List the patterns with list_form_patterns."));

            Pattern pattern = null;
            try { pattern = string.IsNullOrWhiteSpace(version) ? LatestPattern(patternName) : Patterns.GetPatternByName(patternName, version, false); }
            catch { }
            if (pattern == null) pattern = LatestPattern(patternName);
            if (pattern == null || pattern.Root == null || !string.Equals(pattern.Root.Type, "FormDesign", StringComparison.OrdinalIgnoreCase))
                return json.Serialize(Failure("'" + patternName + (string.IsNullOrWhiteSpace(version) ? "" : " " + version)
                    + "' is not a form pattern. List the patterns with list_form_patterns."));

            if (form == null && !preview)
                return json.Serialize(Failure("Form '" + formName + "' not found. Create it first (xpp_create_object), then apply the pattern."));
            if (form != null && !preview && !IsCustomModel(model))
                return json.Serialize(Failure("Form '" + formName + "' belongs to " + (model ?? "a standard model") + ", which you can't change."));
            if (form == null) form = new AxForm { Name = formName };
            if (form.Design == null) form.Design = new AxFormDesign();

            var build = new PatternBuild { Form = form, PatternName = pattern.Name };
            string error = ResolvePatternDataSource(build, dataSource);
            if (error != null) return json.Serialize(Failure(error));
            CollectControlNames(form.Design.Controls, build.Names);

            var design = form.Design;
            bool newPattern = !string.Equals(design.Pattern, pattern.Name, StringComparison.OrdinalIgnoreCase);
            // Re-applying the form's own pattern adds only what the build's check reports missing: an existing container that
            // passes it is left alone (the analyzer cannot tell every intended structure apart, e.g. on CustTable).
            if (string.Equals(design.Pattern, pattern.Name, StringComparison.OrdinalIgnoreCase) && design.Controls.Count > 0)
                build.Incomplete = IncompleteContainers(form);
            if (!string.Equals(design.Pattern, pattern.Name, StringComparison.OrdinalIgnoreCase) || design.PatternVersion != pattern.Version)
                build.Changes.Add("Design.Pattern = " + pattern.Name + " " + pattern.Version);
            design.Pattern = pattern.Name;
            design.PatternVersion = pattern.Version;
            if (build.DataSource != null && string.IsNullOrEmpty(design.DataSource)) { design.DataSource = build.DataSource; build.Changes.Add("Design.DataSource = " + build.DataSource); }
            if (build.DataSource != null && string.IsNullOrEmpty(design.TitleDataSource)) design.TitleDataSource = build.DataSource;

            build.Analyzed = AnalyzePatternMatches(form);
            BuildPatternChildren(build, design, DesignRootName, pattern.Root, 0, false);

            var errors = new List<string>();
            foreach (var binding in ToObjectArray(request.TryGetValue("bindings", out object bs) ? bs : null) ?? new object[0])
                if (binding is Dictionary<string, object> bind) BindPatternSlot(build, bind, errors);
            if (errors.Count > 0)
                return json.Serialize(Failure("Pattern not applied, nothing was saved:\n  - " + string.Join("\n  - ", errors)));

            ConnectQuickFilters(build);
            FixPatternProperties(build, pattern);
            if (newPattern) ApplyPatternDataSourceDefaults(build);
            BindTitleFields(build);
            var remaining = ValidateFormPattern(form);

            if (!preview)
            {
                var saveInfo = GetModelSaveInfo(model);
                if (saveInfo == null) return json.Serialize(Failure("Cannot resolve model '" + model + "'."));
                if (!UpdateViaMetadataProvider("AxForm", form, saveInfo, out error)) return json.Serialize(Failure(error));
                _host.Reset();
                InvalidateCaches();
            }

            int added = build.Changes.Count(c => c.StartsWith("+ ", StringComparison.Ordinal));
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["message"] = (preview ? "Preview (nothing saved): " : "Applied ") + (pattern.FriendlyName ?? pattern.Name) + " " + pattern.Version
                    + " to " + formName + ": " + added + " control(s) added, " + (build.Changes.Count - added) + " other change(s)"
                    + (remaining.Count == 0 ? "; the pattern check passes." : "; the pattern check still reports " + remaining.Count + " finding(s)."),
                ["pattern"] = pattern.Name,
                ["version"] = pattern.Version,
                ["dataSource"] = build.DataSource,
                ["dataSourceTable"] = form.DataSources.FirstOrDefault(d => string.Equals(d.Name, build.DataSource, StringComparison.OrdinalIgnoreCase))?.Table,
                ["changes"] = build.Changes,
                ["slots"] = build.Slots,
                ["remaining"] = remaining,
                ["saved"] = !preview,
            });
        }

        private string ResolvePatternDataSource(PatternBuild build, string dataSource)
        {
            var form = build.Form;
            if (string.IsNullOrWhiteSpace(dataSource))
            {
                build.DataSource = form.DataSources.FirstOrDefault()?.Name;
                return null;
            }
            dataSource = dataSource.Trim();
            var existing = form.DataSources.FirstOrDefault(d => string.Equals(d.Name, dataSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.Table, dataSource, StringComparison.OrdinalIgnoreCase));
            if (existing != null) { build.DataSource = existing.Name; return null; }
            var fields = GetEffectiveTableFields(dataSource);
            if (fields == null) return "dataSource '" + dataSource + "' is neither a data source of the form nor a table.";
            var table = MetaService.GetTable(dataSource);
            var root = new AxFormDataSourceRoot { Name = table?.Name ?? dataSource, Table = table?.Name ?? dataSource };
            foreach (string field in _formFields.DataSourceFieldNames(MetadataProvider, root.Table) ?? fields.Keys.ToList())
                root.Fields.Add(new AxFormDataSourceField { DataField = field });
            form.DataSources.Add(root);
            build.DataSource = root.Name;
            build.Changes.Add("+ data source " + root.Name + " (table " + root.Table + ")");
            return null;
        }

        private static void CollectControlNames(KeyedObjectCollection<AxFormControl> controls, HashSet<string> names)
        {
            if (controls == null) return;
            foreach (AxFormControl c in controls)
            {
                names.Add(c.Name);
                CollectControlNames(ChildControls(c), names);
            }
        }

        private static KeyedObjectCollection<AxFormControl> ChildControls(object container) =>
            container is AxFormDesign d ? d.Controls
            : container?.GetType().GetProperty("Controls")?.GetValue(container) as KeyedObjectCollection<AxFormControl>;

        /// <summary>Matches the container's children to the node's sub-nodes and adds the required ones that are missing. Required
        /// nodes are matched before optional ones, so an optional node never takes the control a later required node needs.
        /// fresh: the container was just created or just got its pattern, so everything its pattern requires is added.</summary>
        private void BuildPatternChildren(PatternBuild build, object container, string containerName, PatternNode node, int depth, bool fresh)
        {
            var children = ChildControls(container);
            if (children == null || depth > 20) return;
            RecordPatternSlot(build, container, containerName, node);
            var existing = children.Cast<AxFormControl>().ToList();
            var used = new HashSet<AxFormControl>();
            // Where the analyzer matched some children, the ones it left out are extra controls: never match them by type.
            bool analyzed = build.Analyzed != null && existing.Any(c => build.Analyzed.ContainsKey(c));
            bool Matches(AxFormControl c, PatternNode o) => NodeMatches(build, c, o, analyzed);
            bool mayAdd = fresh || build.Incomplete == null || build.Incomplete.Contains(containerName);

            var resolved = new List<PatternNode>();
            foreach (var sub in node.SubNodes ?? new List<PatternNode>())
            {
                if (!sub.IsOneOf) { resolved.Add(sub); continue; }
                var options = sub.SubNodes ?? new List<PatternNode>();
                var option = options.FirstOrDefault(o => existing.Any(c => Matches(c, o))) ?? (sub.RequireOne ? PreferredOption(options) : null);
                resolved.Add(option);
            }

            var assigned = resolved.Select(_ => new List<AxFormControl>()).ToList();
            bool IsRequired(int i) => resolved[i] != null && (resolved[i].RequireOne || (node.SubNodes[i].IsOneOf && node.SubNodes[i].RequireOne));
            foreach (bool requiredPass in new[] { true, false })
                for (int i = 0; i < resolved.Count; i++)
                {
                    var option = resolved[i];
                    if (option == null || IsSlotNode(option) || IsRequired(i) != requiredPass) continue;
                    foreach (var c in existing.Where(c => !used.Contains(c) && Matches(c, option)).OrderBy(c => PatternFitRank(build, c, option)))
                    {
                        assigned[i].Add(c);
                        used.Add(c);
                        if (!option.AllowMany) break;
                    }
                }

            int cursor = 0;
            for (int i = 0; i < resolved.Count; i++)
            {
                var option = resolved[i];
                if (option == null || IsSlotNode(option)) continue;
                var matches = assigned[i];
                bool created = false;
                if (matches.Count == 0 && mayAdd && (IsRequired(i) || NeedsFirstPage(container, option, children)))
                {
                    var control = CreatePatternControl(build, option);
                    if (control == null) continue;
                    children.Insert(Math.Min(cursor, children.Count), control);
                    build.Created.Add(control);
                    build.Changes.Add("+ " + control.Name + " [" + DescribeControlType(control) + "] in " + containerName + PartNote(option));
                    matches.Add(control);
                    created = true;
                }
                foreach (var match in matches)
                {
                    build.Parents[match] = container;
                    cursor = Math.Max(cursor, children.IndexOf(match) + 1);
                    BuildPatternControl(build, match, option, depth + 1, created);
                }
            }
        }

        /// <summary>Which pattern node Microsoft's analyzer matched each existing control to, in its parent's pattern.</summary>
        private static Dictionary<AxFormControl, PatternNode> AnalyzePatternMatches(AxForm form)
        {
            var map = new Dictionary<AxFormControl, PatternNode>();
            var patterned = new List<IPatternable> { form.Design };
            patterned.AddRange(AllControls(form.Design.Controls).OfType<IPatternable>()
                .Where(p => !string.IsNullOrEmpty(p.Pattern) && !string.Equals(p.Pattern, "Custom", StringComparison.OrdinalIgnoreCase)));
            foreach (var p in patterned)
            {
                try
                {
                    var pattern = Patterns.GetPatternByName(p.Pattern, p.PatternVersion, false) ?? LatestPattern(p.Pattern);
                    if (pattern == null) continue;
                    MapAnalyzedNodes(new PatternAnalyzer().TestPattern(p, pattern, null), map, new HashSet<object>(), 0);
                }
                catch { }
            }
            return map;
        }

        private static void MapAnalyzedNodes(PatternResult result, Dictionary<AxFormControl, PatternNode> map, HashSet<object> visited, int depth)
        {
            if (result == null || depth > 30 || !visited.Add(result)) return;
            if (depth > 0 && result.Control is AxFormControl c && result.Node != null && !map.ContainsKey(c)) map[c] = result.Node;
            if (result.ChildResults == null) return;
            foreach (var list in result.ChildResults.Values)
                foreach (var child in list)
                    MapAnalyzedNodes(child, map, visited, depth + 1);
        }

        /// <summary>The containers the build's pattern check reports as missing a child ("Design" for the design).</summary>
        private HashSet<string> IncompleteContainers(AxForm form)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string finding in ValidateFormPattern(form).Where(f => f.IndexOf("Missing", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var path = System.Text.RegularExpressions.Regex.Match(finding, "'AxForm/[^/']+/(Design[^']*)'");
                if (path.Success) names.Add(path.Groups[1].Value.Split('/').Last());
            }
            return names;
        }

        private static bool NodeMatches(PatternBuild build, AxFormControl control, PatternNode node, bool containerAnalyzed)
        {
            if (build.Analyzed != null && build.Analyzed.TryGetValue(control, out var mapped))
                return ReferenceEquals(mapped, node) || (mapped.Identity != null && mapped.Identity.Equals(node.Identity));
            return !containerAnalyzed && MatchesPatternNode(control, node);
        }

        private void BuildPatternControl(PatternBuild build, AxFormControl control, PatternNode node, int depth, bool fresh)
        {
            if (build.DataSource != null && control is AxFormGridControl grid && string.IsNullOrEmpty(grid.DataSource))
                grid.DataSource = build.DataSource;
            var subPatterns = node.SubPatterns?.Where(p => !string.IsNullOrEmpty(p) && !string.Equals(p, "Custom", StringComparison.OrdinalIgnoreCase)).ToList();
            if (control is IPatternable patternable && subPatterns != null && subPatterns.Count > 0)
            {
                Pattern sub = null;
                if (!string.IsNullOrEmpty(patternable.Pattern))
                {
                    try { sub = Patterns.GetPatternByName(patternable.Pattern, patternable.PatternVersion, false); } catch { }
                    sub = sub ?? LatestPattern(patternable.Pattern);
                }
                if (sub == null)
                {
                    sub = BestSubPattern(patternable, subPatterns);
                    if (sub != null)
                    {
                        patternable.Pattern = sub.Name;
                        patternable.PatternVersion = sub.Version;
                        build.Changes.Add(control.Name + ".Pattern = " + sub.Name + " " + sub.Version);
                        fresh = true;
                    }
                }
                if (sub?.Root != null)
                {
                    BuildPatternChildren(build, control, control.Name, sub.Root, depth, fresh);
                    return;
                }
            }
            BuildPatternChildren(build, control, control.Name, node, depth, fresh);
        }
        // A new tab gets its first page, so a tab whose pages are optional (Table of contents) has somewhere to put fields.
        private static bool NeedsFirstPage(object container, PatternNode node, KeyedObjectCollection<AxFormControl> children) =>
            container is AxFormTabControl && string.Equals(node.Type, "TabPage", StringComparison.OrdinalIgnoreCase) && children.Count == 0;

        private static PatternNode PreferredOption(IList<PatternNode> options) =>
            options.FirstOrDefault(o => o.SubPatterns?.Any(p => string.Equals(p, "FieldsFieldGroups", StringComparison.OrdinalIgnoreCase)) == true)
            ?? options.FirstOrDefault(o => !IsSlotNode(o));

        private static bool IsSlotNode(PatternNode node) =>
            string.Equals(node.Type, FieldSlotNode, StringComparison.OrdinalIgnoreCase) || (node.Type ?? "").Contains(",");

        // Containers that hold fields: grids, containers whose node takes $Field children or field groups, and free containers.
        private static void RecordPatternSlot(PatternBuild build, object container, string name, PatternNode node)
        {
            if (container is AxFormDesign || !(container is AxFormControl control) || build.SlotNames.Contains(name)) return;
            var subs = (node.SubNodes ?? new List<PatternNode>()).SelectMany(s => s.IsOneOf ? (IEnumerable<PatternNode>)s.SubNodes : new[] { s }).ToList();
            bool fields = control is AxFormGridControl || subs.Any(IsSlotNode);
            bool groups = !(control is AxFormGridControl) && subs.Any(s => string.Equals(s.Type, "Group", StringComparison.OrdinalIgnoreCase)
                && s.AllowMany && (s.SubNodes ?? new List<PatternNode>()).Any(IsSlotNode));
            bool free = subs.Count == 0 && (node.SubPatterns == null || !node.SubPatterns.Any()) && IsContainerControl(control)
                && (control is AxFormGroupControl || control is AxFormTabPageControl) && !IsSplitterNode(node);
            if (!fields && !groups && !free) return;
            if (control is AxFormActionPaneControl || control is AxFormButtonGroupControl) return;
            build.SlotNames.Add(name);
            var accepts = new List<string>();
            if (fields || free) accepts.Add("fields");
            if (groups || free) accepts.Add("fieldGroups");
            build.Slots.Add(new Dictionary<string, object>
            {
                ["control"] = name,
                ["type"] = control.Type.ToString(),
                ["part"] = NodeLabel(node),
                ["accepts"] = accepts,
                ["bound"] = (ChildControls(control) ?? new KeyedObjectCollection<AxFormControl>()).Cast<AxFormControl>().Select(c => c.Name).ToList(),
            });
        }

        private static string PartNote(PatternNode node) =>
            NodeLabel(node) == "" ? "" : " (" + NodeLabel(node) + ")";

        // The node's friendly name, else its part, else (a pattern's root) the pattern's name.
        private static string NodeLabel(PatternNode node) =>
            !string.IsNullOrEmpty(node.FriendlyName) ? node.FriendlyName : !string.IsNullOrEmpty(node.Part) ? node.Part
            : node.Pattern?.FriendlyName ?? node.Pattern?.Name ?? "";

        private static bool IsSplitterNode(PatternNode node) =>
            (node.Part ?? "").IndexOf("Splitter", StringComparison.OrdinalIgnoreCase) >= 0
            || (node.FriendlyName ?? "").IndexOf("Splitter", StringComparison.OrdinalIgnoreCase) >= 0
            || node.RestrictedProperties?.Any(r => string.Equals(r.Name, "Style", StringComparison.OrdinalIgnoreCase)
                && (r.ExpectedValue ?? "").IndexOf("Splitter", StringComparison.OrdinalIgnoreCase) >= 0) == true;

        /// <summary>"WorkspaceSections" -> "Workspace sections": a readable placeholder for a caption the pattern requires.</summary>
        private static string Humanize(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var words = System.Text.RegularExpressions.Regex.Replace(name.TrimStart('$'), "(?<=[a-z0-9])(?=[A-Z])", " ").Split(' ');
            return string.Join(" ", words.Select((w, i) => i == 0 ? w : w.ToLowerInvariant()));
        }

        private static string DescribeControlType(AxFormControl control) =>
            control.FormControlExtension != null && !string.IsNullOrEmpty(control.FormControlExtension.Name)
                ? control.Type + " " + control.FormControlExtension.Name : control.Type.ToString();

        private static bool MatchesPatternNode(AxFormControl control, PatternNode node)
        {
            string type = node.Type ?? "";
            switch (type)
            {
                case "$Button": return control.GetType().Name.Contains("Button");
                case "$Container":
                case "$ContainerOrDesign": return IsContainerControl(control);
                case "$List": return control is AxFormGridControl || control is AxFormListViewControl || control is AxFormTreeControl;
            }
            if (FormControlTypeNames.Contains(type))
            {
                if (!string.Equals(control.Type.ToString(), type, StringComparison.OrdinalIgnoreCase)) return false;
                var subs = node.SubPatterns?.Where(p => !string.IsNullOrEmpty(p)).ToList();
                string own = (control as IPatternable)?.Pattern;
                return subs == null || subs.Count == 0 || string.IsNullOrEmpty(own) || subs.Contains(own, StringComparer.OrdinalIgnoreCase);
            }
            return string.Equals(control.FormControlExtension?.Name, type, StringComparison.OrdinalIgnoreCase);
        }

        // A control the analyzer matched, or one that already carries one of the node's sub-patterns, is the better match.
        private static int PatternFitRank(PatternBuild build, AxFormControl control, PatternNode node) =>
            build.Analyzed != null && build.Analyzed.ContainsKey(control) ? 0
            : node.SubPatterns != null && !string.IsNullOrEmpty((control as IPatternable)?.Pattern) ? 1 : 2;

        private AxFormControl CreatePatternControl(PatternBuild build, PatternNode node)
        {
            string type = node.Type ?? "";
            AxFormControl control;
            if (type == "$Button")
                control = node.RestrictedProperties?.Any(r => string.Equals(r.Name, "Command", StringComparison.OrdinalIgnoreCase)) == true
                    ? (AxFormControl)new AxFormCommandButtonControl() : new AxFormButtonControl();
            else if (type == "$Container" || type == "$ContainerOrDesign")
                control = new AxFormGroupControl();
            else if (type == "$List")
                control = new AxFormGridControl();
            else if (FormControlClasses.TryGetValue(type, out Type cls))
                control = (AxFormControl)Activator.CreateInstance(cls);
            else if (FormControlTypeNames.Contains(type))
                return null;   // a control type without a metadata class
            else
            {
                control = _formFields.TryGetCustomControlKernel(type, out Type kernel) ? (AxFormControl)Activator.CreateInstance(kernel) : new AxFormControl();
                control.FormControlExtension = new AxFormControlExtension { Name = type };
            }

            string baseName = !string.IsNullOrEmpty(node.Part) ? node.Part : type.TrimStart('$');
            if (PatternPartNames.TryGetValue(baseName, out string usual)) baseName = usual;
            // Standard SimpleList and SimpleListDetails grids are named Grid (1,481 of 1,942 and most SimpleListDetails).
            if (control is AxFormGridControl && (build.PatternName ?? "").StartsWith("SimpleList", StringComparison.OrdinalIgnoreCase)
                && !build.Names.Contains("Grid"))
                baseName = "Grid";
            string name = baseName;
            for (int i = 2; build.Names.Contains(name); i++) name = baseName + i;
            build.Names.Add(name);
            control.Name = name;
            if (!string.IsNullOrEmpty(node.Part) && !string.Equals(node.Part, name, StringComparison.OrdinalIgnoreCase))
                build.PartControls[node.Part] = name;
            return control;
        }

        /// <summary>Adds bound controls to a slot: one per field, or a group per field group with one control per field.</summary>
        private void BindPatternSlot(PatternBuild build, Dictionary<string, object> binding, List<string> errors)
        {
            string slot = binding.TryGetValue("control", out object c) ? c as string : null;
            var target = FindPatternControl(build.Form.Design.Controls, slot) ?? FindPatternPart(build, slot);
            var children = target != null ? ChildControls(target) : null;
            if (children == null) { errors.Add("bindings: '" + slot + "' is not a container on the form (see slots)."); return; }
            slot = target.Name;
            string dsName = GetStringProperty(target, "DataSource");
            if (string.IsNullOrEmpty(dsName)) dsName = build.DataSource;
            var ds = build.Form.DataSources.FirstOrDefault(d => string.Equals(d.Name, dsName, StringComparison.OrdinalIgnoreCase));
            if (ds == null) { errors.Add("bindings '" + slot + "': no data source to bind to; give dataSource."); return; }
            var fields = GetEffectiveTableFields(ds.Table);
            if (fields == null) { errors.Add("bindings '" + slot + "': table '" + ds.Table + "' not found."); return; }

            foreach (string field in ToObjectArray(binding.TryGetValue("fields", out object f) ? f : null)?.OfType<string>() ?? Enumerable.Empty<string>())
            {
                var bound = CreateBoundControl(build, slot, ds.Name, ds.Table, field, fields, errors);
                if (bound == null) continue;
                children.Add(bound);
                build.Changes.Add("+ " + bound.Name + " [" + bound.Type + "] " + ds.Name + "." + field + " in " + slot);
            }
            if (target is AxFormGridControl && (ToObjectArray(binding.TryGetValue("fieldGroups", out object gg) ? gg : null)?.Length ?? 0) > 0)
                errors.Add("bindings '" + slot + "': a grid takes fields, not field groups.");
            else
                foreach (string group in ToObjectArray(binding.TryGetValue("fieldGroups", out object g) ? g : null)?.OfType<string>() ?? Enumerable.Empty<string>())
                {
                    var groupFields = GetEffectiveFieldGroupFields(ds.Table, group);
                    if (groupFields == null) { errors.Add("bindings '" + slot + "': field group '" + group + "' not found on " + ds.Table + "."); continue; }
                    string baseName = slot + "_" + group, name = baseName;
                    for (int i = 2; build.Names.Contains(name); i++) name = baseName + i;
                    build.Names.Add(name);
                    var groupControl = new AxFormGroupControl { Name = name, DataSource = ds.Name, DataGroup = group };
                    foreach (string field in groupFields)
                    {
                        var bound = CreateBoundControl(build, name, ds.Name, ds.Table, field, fields, errors);
                        if (bound != null) groupControl.Controls.Add(bound);
                    }
                    children.Add(groupControl);
                    build.Changes.Add("+ " + name + " [Group] " + ds.Name + " field group " + group + " (" + groupFields.Count + " fields) in " + slot);
                }
        }

        private AxFormControl CreateBoundControl(PatternBuild build, string prefix, string dataSource, string table, string field,
            Dictionary<string, AxTableField> fields, List<string> errors)
        {
            if (!fields.TryGetValue(field, out var tableField)) { errors.Add("field '" + field + "' not found on the data source " + dataSource + "."); return null; }
            // As standard forms: a RecId foreign key shows as a ReferenceGroup, financial dimensions get the dimension controls.
            var kind = _formFields.ClassifyBoundField(MetadataProvider, table, tableField);
            if (kind == BoundFieldKind.DimensionSet || kind == BoundFieldKind.LedgerDimension)
            {
                errors.Add(_formFields.DimensionHint(kind, dataSource, tableField.Name));
                return null;
            }
            string type = kind == BoundFieldKind.RecIdReference ? "ReferenceGroup" : InferControlType(tableField) ?? "String";
            var control = (AxFormControl)Activator.CreateInstance(FormControlClasses[type]);
            string baseName = prefix + "_" + tableField.Name, name = baseName;
            for (int i = 2; build.Names.Contains(name); i++) name = baseName + i;
            build.Names.Add(name);
            control.Name = name;
            ApplyProperties(control, new Dictionary<string, string> { ["DataSource"] = dataSource, [type == "ReferenceGroup" ? "ReferenceField" : "DataField"] = tableField.Name });
            return control;
        }

        /// <summary>The control the pattern created (or the analyzer matched) for a pattern part, e.g. SimpleListGrid -> Grid.</summary>
        private static AxFormControl FindPatternPart(PatternBuild build, string part)
        {
            if (string.IsNullOrEmpty(part)) return null;
            if (build.PartControls.TryGetValue(part, out string name)) return FindPatternControl(build.Form.Design.Controls, name);
            var matched = build.Analyzed?.Where(kv => string.Equals(kv.Value?.Part, part, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();
            return matched?.Count == 1 ? matched[0] : null;
        }

        /// <summary>
        /// The data behaviour standard forms of the pattern give the root data source (only when the pattern is newly applied,
        /// reported in the changes): no empty record inserted on SimpleList 1,227/1,942, SimpleListDetails 707/946 and
        /// DetailsMaster 142/184; list pages read only (AllowEdit No 140/185, AllowCreate No 128/185).
        /// </summary>
        private static void ApplyPatternDataSourceDefaults(PatternBuild build)
        {
            var ds = build.Form.DataSources.FirstOrDefault(d => string.Equals(d.Name, build.DataSource, StringComparison.OrdinalIgnoreCase));
            if (ds == null) return;
            string pattern = build.PatternName ?? "";
            void Set(string property, NoYes value, NoYes current, Action<NoYes> setter)
            {
                if (current == value) return;
                setter(value);
                build.Changes.Add(ds.Name + "." + property + " = " + value + " (as standard " + pattern + " forms)");
            }
            if (pattern == "SimpleList" || pattern == "SimpleListDetails" || pattern == "DetailsMaster")
                Set("InsertIfEmpty", NoYes.No, ds.InsertIfEmpty, v => ds.InsertIfEmpty = v);
            if (pattern == "ListPage")
            {
                Set("AllowEdit", NoYes.No, ds.AllowEdit, v => ds.AllowEdit = v);
                Set("AllowCreate", NoYes.No, ds.AllowCreate, v => ds.AllowCreate = v);
            }
        }

        /// <summary>The title control a details pattern creates (Style TitleField, e.g. HeaderTitle) shows the record's title field:
        /// standard DetailsMaster forms bind it on 159 of 185 (DetailsTransaction 72 of 101). Bound to the table's TitleField1.</summary>
        private void BindTitleFields(PatternBuild build)
        {
            var ds = build.Form.DataSources.FirstOrDefault(d => string.Equals(d.Name, build.DataSource, StringComparison.OrdinalIgnoreCase));
            if (ds == null) return;
            foreach (var title in build.Created.OfType<AxFormStringControl>()
                         .Where(c => c.Style.ToString() == "TitleField" && string.IsNullOrEmpty(c.DataField) && string.IsNullOrEmpty(c.DataMethod)))
            {
                string field = MetaService.GetTable(ds.Table)?.TitleField1;
                if (string.IsNullOrEmpty(field)) continue;
                var tableField = GetEffectiveTableFields(ds.Table);
                if (tableField == null || !tableField.TryGetValue(field, out var tf) || !(tf is AxTableFieldString)) continue;
                title.DataSource = ds.Name;
                title.DataField = tf.Name;
                build.Changes.Add(title.Name + " bound to " + ds.Name + "." + tf.Name + " (the table's TitleField1)");
            }
        }

        private static AxFormControl FindPatternControl(KeyedObjectCollection<AxFormControl> controls, string name)
        {
            if (controls == null || string.IsNullOrEmpty(name)) return null;
            foreach (AxFormControl c in controls)
            {
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
                var found = FindPatternControl(ChildControls(c), name);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>A quick filter filters the nearest grid: the first grid found walking up from it. Missing extension properties are added.</summary>
        private static void ConnectQuickFilters(PatternBuild build)
        {
            foreach (var quick in AllControls(build.Form.Design.Controls).Where(c => c.Type == FormControlType.Custom
                && string.Equals(c.FormControlExtension?.Name, "QuickFilterControl", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var props = quick.FormControlExtension.ExtensionProperties;
                string target = props.Cast<AxFormControlExtensionProperty>().FirstOrDefault(p => p.Name == "targetControlName")?.Value;
                AxFormGridControl grid = null;
                for (object scope = ParentOf(build, quick); scope != null && grid == null; scope = scope is AxFormControl sc ? ParentOf(build, sc) : null)
                    grid = AllControls(ChildControls(scope)).OfType<AxFormGridControl>().FirstOrDefault();
                if (grid == null) continue;
                string firstColumn = grid.Controls.Cast<AxFormControl>().FirstOrDefault()?.Name ?? "";
                SetExtensionProperty(build, quick, "targetControlName", grid.Name, string.IsNullOrEmpty(target));
                SetExtensionProperty(build, quick, "placeholderText", "", false);
                SetExtensionProperty(build, quick, "defaultColumnName", firstColumn, !string.IsNullOrEmpty(firstColumn));
            }
        }

        private static object ParentOf(PatternBuild build, AxFormControl control)
        {
            if (build.Parents.TryGetValue(control, out object parent)) return parent;
            return FindParent(build.Form.Design, control);
        }

        private static object FindParent(object container, AxFormControl control)
        {
            var children = ChildControls(container);
            if (children == null) return null;
            foreach (AxFormControl c in children)
            {
                if (ReferenceEquals(c, control)) return container;
                var found = FindParent(c, control);
                if (found != null) return found;
            }
            return null;
        }

        private static void SetExtensionProperty(PatternBuild build, AxFormControl control, string name, string value, bool overwriteEmpty)
        {
            var props = control.FormControlExtension.ExtensionProperties;
            var existing = props.Cast<AxFormControlExtensionProperty>().FirstOrDefault(p => p.Name == name);
            if (existing == null)
            {
                props.Add(new AxFormControlExtensionProperty { Name = name, Type = CompilerBaseType.String, Value = value });
                if (!string.IsNullOrEmpty(value)) build.Changes.Add(control.Name + "." + name + " = " + value);
            }
            else if (overwriteEmpty && string.IsNullOrEmpty(existing.Value) && !string.IsNullOrEmpty(value))
            {
                existing.Value = value;
                build.Changes.Add(control.Name + "." + name + " = " + value);
            }
        }

        private static IEnumerable<AxFormControl> AllControls(KeyedObjectCollection<AxFormControl> controls)
        {
            if (controls == null) yield break;
            foreach (AxFormControl c in controls)
            {
                yield return c;
                foreach (var d in AllControls(ChildControls(c))) yield return d;
            }
        }

        /// <summary>Sets the property values the form's patterns require (Microsoft's analyzer reports them), a few passes until stable.</summary>
        private static void FixPatternProperties(PatternBuild build, Pattern pattern)
        {
            var settled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int pass = 0; pass < 4; pass++)
            {
                var fixes = new List<Tuple<object, string, string>>();
                var visited = new HashSet<object>();
                var patterned = new List<IPatternable> { build.Form.Design };
                patterned.AddRange(AllControls(build.Form.Design.Controls).OfType<IPatternable>()
                    .Where(p => !string.IsNullOrEmpty(p.Pattern) && !string.Equals(p.Pattern, "Custom", StringComparison.OrdinalIgnoreCase)));
                foreach (var p in patterned)
                {
                    Pattern own;
                    try { own = Patterns.GetPatternByName(p.Pattern, p.PatternVersion, false); } catch { continue; }
                    if (own == null) continue;
                    PatternResult result;
                    try { result = new PatternAnalyzer().TestPattern(p, own, null); } catch { continue; }
                    CollectPatternFixes(build, result, fixes, visited, 0);
                }
                bool changed = false;
                foreach (var fix in fixes)
                {
                    string name = fix.Item1 is AxFormControl fc ? fc.Name : DesignRootName;
                    if (!settled.Add(name + "|" + fix.Item2)) continue;
                    var prop = FindProperty(fix.Item1.GetType(), fix.Item2);
                    if (prop == null || !prop.CanWrite) continue;
                    string before = Convert.ToString(prop.GetValue(fix.Item1));
                    ApplyProperties(fix.Item1, new Dictionary<string, string> { { prop.Name, fix.Item3 } });
                    string after = Convert.ToString(prop.GetValue(fix.Item1));
                    if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) continue;
                    build.Changes.Add(name + "." + prop.Name + " = " + (fix.Item3 == "" ? "(empty)" : fix.Item3));
                    changed = true;
                }
                if (!changed) break;
            }
        }

        private static void CollectPatternFixes(PatternBuild build, PatternResult result, List<Tuple<object, string, string>> fixes,
            HashSet<object> visited, int depth)
        {
            if (result == null || depth > 30 || !visited.Add(result)) return;
            if (result.Control != null && result.Violations != null)
                foreach (var v in result.Violations)
                {
                    if (v.Op == PropertyViolation.Operator.Equals)
                        fixes.Add(Tuple.Create((object)result.Control, v.PropertyName, v.PatternValue ?? ""));
                    // "DefaultAction must not be empty": the grid's default action is its details view button (DetailsMaster).
                    else if (v.Op == PropertyViolation.Operator.Not && string.IsNullOrEmpty(v.PatternValue)
                        && string.Equals(v.PropertyName, "DefaultAction", StringComparison.OrdinalIgnoreCase) && result.Control is AxFormControl grid)
                    {
                        var siblings = ChildControls(ParentOf(build, grid));
                        var button = siblings?.Cast<AxFormControl>().OfType<AxFormCommandButtonControl>().FirstOrDefault();
                        if (button != null) fixes.Add(Tuple.Create((object)grid, "DefaultAction", button.Name));
                    }
                    // A caption the pattern requires gets the control's name as text, to be replaced with a label.
                    else if (v.Op == PropertyViolation.Operator.Not && string.IsNullOrEmpty(v.PatternValue)
                        && string.Equals(v.PropertyName, "Caption", StringComparison.OrdinalIgnoreCase))
                        fixes.Add(Tuple.Create((object)result.Control, v.PropertyName,
                            Humanize(result.Control is AxFormControl named ? named.Name : build.Form.Name)));
                }
            if (result.ChildResults == null) return;
            foreach (var list in result.ChildResults.Values)
                foreach (var child in list)
                    CollectPatternFixes(build, child, fixes, visited, depth + 1);
        }

        /// <summary>What the build's pattern check reports for the form (Microsoft's AxFormPatternValidator).</summary>
        private List<string> ValidateFormPattern(AxForm form)
        {
            var diagnostics = RunFormPatternValidator(form, out string error);
            if (error != null) return new List<string> { error };
            return diagnostics.Select(FormatDiagnostic).Distinct().Take(30).ToList();
        }

        private List<DiagnosticItem> RunFormPatternValidator(AxForm form, out string error)
        {
            error = null;
            var sink = new DiagnosticsHandler();
            try
            {
                var validator = new AxFormPatternValidator();
                validator.Initialize(MetadataProvider);
                validator.Validate(ObjectCloner.MakeCopy(form), new Uri("dynamics://Metadata/AxForm/" + Uri.EscapeDataString(form.Name)),
                    MetadataProvider, sink, null, ModelCustomizationLevel.Allow);
            }
            catch (Exception ex)
            {
                error = "The pattern check could not run: " + (ex.InnerException ?? ex).Message;
                return new List<DiagnosticItem>();
            }
            return sink.Diagnostics().Where(d => !d.Ignored).ToList();
        }
    }
}
