using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class InfoPartFieldPatchEntry
    {
        public string Name { get; set; }
        public string DataSource { get; set; }
        public string DataField { get; set; }
        public string DataMethod { get; set; }
        public string Label { get; set; }
    }

    public sealed class InfoPartGroupPatchEntry
    {
        public string Name { get; set; }
        public string Caption { get; set; }
        public string DataSource { get; set; }
        public string DataGroup { get; set; }
        public string Repeating { get; set; }
        public List<InfoPartFieldPatchEntry> Fields { get; } = new List<InfoPartFieldPatchEntry>();
    }

    public sealed class InfoPartActionPatchEntry
    {
        public string Name { get; set; }
        public MenuItemType MenuItemType { get; set; } = MenuItemType.Display;
        public string MenuItemName { get; set; }
    }

    public sealed class InfoPartPatch
    {
        public List<InfoPartGroupPatchEntry> LayoutGroups { get; } = new List<InfoPartGroupPatchEntry>();
        public List<string> RemoveLayoutGroups { get; } = new List<string>();
        public List<InfoPartActionPatchEntry> Actions { get; } = new List<InfoPartActionPatchEntry>();
        public List<string> RemoveActions { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxInfoPart"/> supporting <c>layoutGroups</c> / <c>removeLayoutGroups</c>
    /// and <c>actions</c> / <c>removeActions</c>.
    /// </summary>
    public sealed class InfoPartPatcher : IncrementalPatcherBase<AxInfoPart, InfoPartPatch>
    {
        private static readonly string[] CreateKeys = { "layoutGroups", "actions" };
        private static readonly string[] UpdateKeys = { "layoutGroups", "removeLayoutGroups", "actions", "removeActions" };

        public InfoPartPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<InfoPartPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxInfoPart current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new InfoPartPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<InfoPartPatch>(patch, errors, warnings);

            var rmGroups = PatchJsonReader.ReadStringArray(rawRequest, "removeLayoutGroups", "removeLayoutGroups", errors);
            if (rmGroups != null) patch.RemoveLayoutGroups.AddRange(rmGroups.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            var rmActions = PatchJsonReader.ReadStringArray(rawRequest, "removeActions", "removeActions", errors);
            if (rmActions != null) patch.RemoveActions.AddRange(rmActions.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            var grpObjs = PatchJsonReader.ReadObjectArray(rawRequest, "layoutGroups", "layoutGroups", errors);
            if (grpObjs != null)
            {
                for (int i = 0; i < grpObjs.Count; i++)
                {
                    var d = grpObjs[i];
                    string gPath = "layoutGroups[" + i + "]";
                    string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        errors.Add(new ValidationIssue(gPath + ".name", "Layout group 'name' is required."));
                        continue;
                    }

                    var grp = new InfoPartGroupPatchEntry
                    {
                        Name = name,
                        Caption = PatchJsonReader.ReadString(d, "caption", "Caption", "label", "Label"),
                        DataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource")?.Trim(),
                        DataGroup = PatchJsonReader.ReadString(d, "dataGroup", "DataGroup")?.Trim(),
                        Repeating = PatchJsonReader.ReadString(d, "repeating", "Repeating")?.Trim()
                    };
                    if (!string.IsNullOrEmpty(grp.Repeating) && !Enum.TryParse(grp.Repeating, ignoreCase: true, out NoYes _))
                        errors.Add(new ValidationIssue(gPath + ".repeating", "Invalid value '" + grp.Repeating + "'.", allowedValues: new[] { "Yes", "No" }));

                    var fObjs = PatchJsonReader.ReadObjectArray(d, "fields", gPath + ".fields", errors);
                    if (fObjs != null)
                    {
                        for (int fIdx = 0; fIdx < fObjs.Count; fIdx++)
                        {
                            var fd = fObjs[fIdx];
                            string df = PatchJsonReader.ReadString(fd, "dataField", "DataField")?.Trim();
                            string dm = PatchJsonReader.ReadString(fd, "dataMethod", "DataMethod")?.Trim();
                            string fn = PatchJsonReader.ReadString(fd, "name", "Name")?.Trim() ?? df ?? dm;
                            if (string.IsNullOrWhiteSpace(fn))
                            {
                                errors.Add(new ValidationIssue(gPath + ".fields[" + fIdx + "].name", "InfoPart field requires 'name' (or 'dataField')."));
                                continue;
                            }
                            grp.Fields.Add(new InfoPartFieldPatchEntry
                            {
                                Name = fn,
                                DataSource = PatchJsonReader.ReadString(fd, "dataSource", "DataSource")?.Trim() ?? grp.DataSource,
                                DataField = df,
                                DataMethod = dm,
                                Label = PatchJsonReader.ReadString(fd, "label", "Label")
                            });
                        }
                    }
                    patch.LayoutGroups.Add(grp);
                }
            }

            var actObjs = PatchJsonReader.ReadObjectArray(rawRequest, "actions", "actions", errors);
            if (actObjs != null)
            {
                for (int i = 0; i < actObjs.Count; i++)
                {
                    var d = actObjs[i];
                    string aPath = "actions[" + i + "]";
                    string miName = PatchJsonReader.ReadString(d, "menuItemName", "MenuItemName")?.Trim();
                    string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? miName;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(miName))
                    {
                        errors.Add(new ValidationIssue(aPath, "InfoPart action requires 'name' and 'menuItemName'."));
                        continue;
                    }

                    MenuItemType miType = MenuItemType.Display;
                    string rawMiType = PatchJsonReader.ReadString(d, "menuItemType", "MenuItemType")?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawMiType))
                    {
                        if (rawMiType.StartsWith("MenuItem", StringComparison.OrdinalIgnoreCase))
                            rawMiType = rawMiType.Substring("MenuItem".Length);
                        if (!Enum.TryParse(rawMiType, ignoreCase: true, out miType) || !Enum.IsDefined(typeof(MenuItemType), miType))
                        {
                            errors.Add(new ValidationIssue(aPath + ".menuItemType", "Invalid MenuItemType '" + rawMiType + "'.", allowedValues: Enum.GetNames(typeof(MenuItemType))));
                            continue;
                        }
                    }

                    patch.Actions.Add(new InfoPartActionPatchEntry
                    {
                        Name = name,
                        MenuItemType = miType,
                        MenuItemName = miName
                    });
                }
            }

            return new PatchPlan<InfoPartPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxInfoPart target, InfoPartPatch patch)
        {
            var report = new List<string>();

            foreach (string rg in patch.RemoveLayoutGroups)
            {
                var hit = target.LayoutGroups.FirstOrDefault(g => string.Equals(g.Name, rg, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.LayoutGroups.Remove(hit.Name))
                    report.Add("Layout group removed: " + hit.Name);
            }

            foreach (var grp in patch.LayoutGroups)
            {
                var prev = target.LayoutGroups.FirstOrDefault(g => string.Equals(g.Name, grp.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.LayoutGroups.Remove(prev.Name);
                // Standard layout groups show their labels with vertical spacing and 5 rows when small (ShowLabels 7/7,
                // VerticalSpacing 6/7, RowCountWhenSmall 5 6/7); the class defaults (No, No, 0) hide the labels.
                var axGrp = new AxInfoPartLayoutGroup
                {
                    Name = grp.Name,
                    Caption = grp.Caption,
                    DataSource = grp.DataSource,
                    DataGroup = grp.DataGroup,
                    ShowLabels = prev?.ShowLabels ?? NoYes.Yes,
                    VerticalSpacing = prev?.VerticalSpacing ?? NoYes.Yes,
                    RowCountWhenSmall = prev?.RowCountWhenSmall ?? 5,
                    Repeating = !string.IsNullOrEmpty(grp.Repeating) && Enum.TryParse(grp.Repeating, true, out NoYes rep) ? rep : prev?.Repeating ?? NoYes.No
                };
                foreach (var f in grp.Fields)
                {
                    axGrp.Fields.Add(new AxInfoPartLayoutGroupField
                    {
                        Name = f.Name,
                        DataSource = f.DataSource,
                        DataField = f.DataField,
                        DataMethod = f.DataMethod,
                        Label = f.Label
                    });
                }
                target.LayoutGroups.Add(axGrp);
                report.Add((prev != null ? "Layout group replaced: " : "Layout group added: ") + grp.Name);
            }

            foreach (string ra in patch.RemoveActions)
            {
                var hit = target.Actions.FirstOrDefault(a => string.Equals(a.Name, ra, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Actions.Remove(hit.Name))
                    report.Add("Action removed: " + hit.Name);
            }

            foreach (var act in patch.Actions)
            {
                var prev = target.Actions.FirstOrDefault(a => string.Equals(a.Name, act.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Actions.Remove(prev.Name);
                target.Actions.Add(new AxInfoPartAction
                {
                    Name = act.Name,
                    MenuItemType = act.MenuItemType,
                    MenuItemName = act.MenuItemName
                });
                report.Add((prev != null ? "Action replaced: " : "Action added: ") + act.Name);
            }

            return report;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxInfoPart"/> (<c>IMetadataProvider.InfoParts</c>).
    /// Validates <c>Query</c>, layout group &amp; field bindings against query data sources/fields, and action menu items.
    /// </summary>
    public sealed class AxInfoPartHandler : ElementHandler<AxInfoPart>
    {
        public AxInfoPartHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            InfoPartPatcher patcher = null,
            IElementTemplate<AxInfoPart> template = null)
            : base(
                "AxInfoPart",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxInfoPart>("AxInfoPart"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new InfoPartPatcher())
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxInfoPart candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            Dictionary<string, string> queryDsTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(candidate.Query))
            {
                if (!provider.Queries.Exists(candidate.Query))
                {
                    issues.Add(new ValidationIssue("Query", "Query '" + candidate.Query + "' not found in IMetadataProvider.Queries."));
                }
                else
                {
                    queryDsTables = DataModelReferenceLookup.CollectQueryElementDataSourcesMap(provider, candidate.Query);
                }
            }
            else if ((candidate.LayoutGroups?.Count ?? 0) > 0)
            {
                issues.Add(new ValidationIssue("Query", "AxInfoPart '" + candidate.Name + "' has LayoutGroups and therefore requires 'Query'."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.ShowMoreDataSource)
                && queryDsTables.Count > 0
                && !queryDsTables.ContainsKey(candidate.ShowMoreDataSource))
            {
                issues.Add(new ValidationIssue("ShowMoreDataSource", "DataSource '" + candidate.ShowMoreDataSource + "' not found on query '" + candidate.Query + "'."));
            }

            if (candidate.LayoutGroups != null)
            {
                foreach (var grp in candidate.LayoutGroups)
                {
                    if (grp == null) continue;
                    string gPath = "LayoutGroups[" + grp.Name + "]";

                    if (!string.IsNullOrWhiteSpace(grp.DataSource)
                        && queryDsTables.Count > 0
                        && !queryDsTables.ContainsKey(grp.DataSource))
                    {
                        issues.Add(new ValidationIssue(gPath + ".DataSource", "DataSource '" + grp.DataSource + "' not found on query '" + candidate.Query + "'."));
                    }

                    if (grp.Fields == null) continue;
                    foreach (var f in grp.Fields)
                    {
                        if (f == null) continue;
                        string fPath = gPath + ".Fields[" + f.Name + "]";
                        string effectiveDs = !string.IsNullOrWhiteSpace(f.DataSource) ? f.DataSource : grp.DataSource;

                        if (string.IsNullOrWhiteSpace(effectiveDs) && !string.IsNullOrWhiteSpace(f.DataField))
                        {
                            issues.Add(new ValidationIssue(fPath + ".DataSource", "Field '" + f.DataField + "' has no data source: give 'dataSource' (a data source of query '"
                                + candidate.Query + "'" + (queryDsTables.Count > 0 ? ": " + string.Join(", ", queryDsTables.Keys.Take(10)) : "") + ") on the layout group or the field."));
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(effectiveDs) && queryDsTables.Count > 0)
                        {
                            if (!queryDsTables.TryGetValue(effectiveDs, out string dsTable))
                            {
                                issues.Add(new ValidationIssue(fPath + ".DataSource", "DataSource '" + effectiveDs + "' not found on query '" + candidate.Query + "'."));
                            }
                            else if (!string.IsNullOrWhiteSpace(f.DataField)
                                     && !DataModelReferenceLookup.TableOrViewHasField(provider, dsTable, f.DataField, out _))
                            {
                                issues.Add(new ValidationIssue(fPath + ".DataField", "Field '" + f.DataField + "' not found on '" + dsTable + "' or its extensions."));
                            }
                        }
                    }
                }
            }

            if (candidate.Actions != null)
            {
                foreach (var act in candidate.Actions)
                {
                    if (act == null) continue;
                    string aPath = "Actions[" + act.Name + "]";
                    if (string.IsNullOrWhiteSpace(act.MenuItemName)
                        || !DataModelReferenceLookup.MenuItemExistsForType(provider, act.MenuItemType, act.MenuItemName))
                    {
                        issues.Add(new ValidationIssue(
                            aPath + ".MenuItemName",
                            "MenuItem" + act.MenuItemType + " '" + act.MenuItemName + "' not found."));
                    }
                }
            }

            return issues;
        }
    }
}
