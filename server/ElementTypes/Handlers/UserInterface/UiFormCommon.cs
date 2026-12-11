using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Patterns;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class FormControlPatchNode
    {
        public string Name { get; set; }
        public string ControlType { get; set; }
        public string Parent { get; set; }
        public string Position { get; set; }
        public string PreviousSibling { get; set; }
        public string DataSource { get; set; }
        public string DataField { get; set; }
        public string DataGroup { get; set; }
        public string Label { get; set; }
        public Dictionary<string, string> Properties { get; set; }
        public string Extension { get; set; }
        public Dictionary<string, string> ExtensionProperties { get; set; }
        public Dictionary<string, string> ExtensionPropertyTypes { get; set; }
        public List<string> ExtensionComponents { get; set; }
        public List<FormControlPatchNode> Controls { get; set; } = new List<FormControlPatchNode>();
    }

    public sealed class FormDataSourcePatchEntry
    {
        public string Name { get; set; }
        public string Table { get; set; }
        public string ParentDataSource { get; set; }
        public string LinkType { get; set; }
        public Dictionary<string, string> Properties { get; set; }
    }

    public sealed class FormPartPatchEntry
    {
        public string Name { get; set; }
        public string MenuItemName { get; set; }
        public string MenuItemType { get; set; }
        public string DataSource { get; set; }
        public string DataSourceRelation { get; set; }
        public Dictionary<string, string> Properties { get; set; }
    }

    public sealed class FormNodeMethodPatchEntry
    {
        public string Path { get; set; }
        public List<string> Methods { get; set; } = new List<string>();
    }

    public sealed class FormNodeMethodRemovalPatchEntry
    {
        public string Path { get; set; }
        public List<string> MethodNames { get; set; } = new List<string>();
    }

    public sealed class FormControlModificationPatchEntry
    {
        public string Name { get; set; }
        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class EffectiveControlNode
    {
        public string Name;
        public object Control;
        public EffectiveControlNode Parent;
        public List<EffectiveControlNode> Children = new List<EffectiveControlNode>();
        public string AddedByExtension;
        public bool IsContainer;
    }

    internal sealed class EffectiveFormView
    {
        public AxForm Form;
        public EffectiveControlNode Root;
        public Dictionary<string, EffectiveControlNode> ByName =
            new Dictionary<string, EffectiveControlNode>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> DataSourceAddedBy =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> ExtensionNames = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    /// <summary>
    /// Instance-scoped form synthesis, placement resolution, control construction, and pattern auto-property helper
    /// shared by <see cref="AxFormHandler"/> and <see cref="AxFormExtensionHandler"/> (zero static mutable state).
    /// </summary>
    public sealed class FormAuthoringSupport
    {
        internal const string DesignRootName = "Design";

        private static readonly string[] PreferredSubPatterns =
            { "FieldsFieldGroups", "ToolbarFields", "SimpleListDetailsGrid", "TabularFields" };

        private static readonly string[] FastTabFallbackPatterns =
            { "FieldsFieldGroups", "ToolbarFields", "ToolbarList", "FillText", "TabularFields" };

        private readonly IMetadataSchemaProvider _schemaProvider;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly Lazy<PatternFactory> _patternFactory = new Lazy<PatternFactory>(() => new PatternFactory(true));

        public FormAuthoringSupport(IMetadataSchemaProvider schemaProvider, IMetadataGraphMapper graphMapper)
        {
            _schemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public IReadOnlyDictionary<string, Type> ControlClasses => _schemaProvider.FormControlClasses;

        internal EffectiveFormView BuildEffectiveForm(
            IMetadataProvider provider,
            string baseFormName,
            AxForm unsavedBase = null,
            AxFormExtension unsavedExtension = null)
        {
            AxForm baseForm = unsavedBase ?? provider?.Forms?.Read(baseFormName);
            if (baseForm == null) return null;

            var view = new EffectiveFormView { Form = ObjectCloner.MakeCopy(baseForm) };
            if (view.Form.Design == null)
                view.Form.Design = new AxFormDesign { Name = "FormDesign" };

            var extPairs = new List<KeyValuePair<string, AxFormExtension>>();
            if (provider?.FormExtensions != null)
            {
                var names = DataModelReferenceLookup.GetExtensionKeys(provider.FormExtensions.GetPrimaryKeys(), baseFormName).ToList();
                if (unsavedExtension != null && !names.Contains(unsavedExtension.Name, StringComparer.OrdinalIgnoreCase))
                    names.Add(unsavedExtension.Name);

                foreach (string extName in names)
                {
                    var ext = unsavedExtension != null && string.Equals(extName, unsavedExtension.Name, StringComparison.OrdinalIgnoreCase)
                        ? unsavedExtension
                        : provider.FormExtensions.Read(extName);
                    if (ext == null) continue;
                    extPairs.Add(new KeyValuePair<string, AxFormExtension>(extName, ObjectCloner.MakeCopy(ext)));
                    view.ExtensionNames.Add(extName);
                }
            }

            var merged = FormExtensionMerger.Merge(view.Form, extPairs);
            view.DataSourceAddedBy = merged.DataSourceAddedBy;
            view.Warnings.AddRange(merged.Warnings);

            view.Root = new EffectiveControlNode
            {
                Name = DesignRootName,
                Control = view.Form.Design,
                IsContainer = true
            };

            foreach (var ctl in FormExtensionMerger.ChildrenOf(view.Form.Design))
                IndexControlSubtree(ctl, view.Root, merged.ControlAddedBy, view.ByName);

            return view;
        }

        private static void IndexControlSubtree(
            AxFormControl ctl,
            EffectiveControlNode parent,
            Dictionary<string, string> controlAddedBy,
            Dictionary<string, EffectiveControlNode> byName)
        {
            if (ctl == null || string.IsNullOrEmpty(ctl.Name)) return;
            var node = new EffectiveControlNode
            {
                Name = ctl.Name,
                Control = ctl,
                Parent = parent,
                IsContainer = IsContainerControlInstance(ctl)
            };
            controlAddedBy.TryGetValue(ctl.Name, out node.AddedByExtension);
            parent.Children.Add(node);
            byName[ctl.Name] = node;

            foreach (var child in FormExtensionMerger.ChildrenOf(ctl))
                IndexControlSubtree(child, node, controlAddedBy, byName);
        }

        public static bool IsDesignRoot(string name) =>
            string.IsNullOrWhiteSpace(name) || string.Equals(name.Trim(), DesignRootName, StringComparison.OrdinalIgnoreCase);

        public static bool IsContainerControlInstance(object control) =>
            control?.GetType().GetProperty("Controls")?.PropertyType == typeof(KeyedObjectCollection<AxFormControl>);

        public static bool WantsMove(FormControlPatchNode dto) =>
            !string.IsNullOrWhiteSpace(dto?.Parent)
            || !string.IsNullOrWhiteSpace(dto?.Position)
            || !string.IsNullOrWhiteSpace(dto?.PreviousSibling);

        internal EffectiveControlNode ResolvePlacement(
            EffectiveFormView effective,
            FormControlPatchNode dto,
            string path,
            List<ValidationIssue> issues)
        {
            string position = string.IsNullOrWhiteSpace(dto.Position) ? "end" : dto.Position.Trim().ToLowerInvariant();
            if (position != "end" && position != "begin" && position != "after")
            {
                issues.Add(new ValidationIssue(path + ".position", "Position must be 'end', 'begin', or 'after' (got '" + dto.Position + "').",
                    allowedValues: new[] { "end", "begin", "after" }));
                return null;
            }
            dto.Position = position;

            EffectiveControlNode parentNode = null;
            bool parentGiven = !string.IsNullOrWhiteSpace(dto.Parent);
            if (parentGiven && !IsDesignRoot(dto.Parent))
            {
                if (!effective.ByName.TryGetValue(dto.Parent.Trim(), out parentNode))
                {
                    issues.Add(new ValidationIssue(path + ".parent", "Parent control '" + dto.Parent + "' not found on form."));
                    return null;
                }
            }

            if (position == "after")
            {
                if (string.IsNullOrWhiteSpace(dto.PreviousSibling))
                {
                    issues.Add(new ValidationIssue(path + ".previousSibling", "Position 'after' requires 'previousSibling'."));
                    return null;
                }
                if (!effective.ByName.TryGetValue(dto.PreviousSibling.Trim(), out var sibling))
                {
                    issues.Add(new ValidationIssue(path + ".previousSibling", "PreviousSibling '" + dto.PreviousSibling + "' not found on form."));
                    return null;
                }
                if (!parentGiven)
                {
                    parentNode = sibling.Parent == effective.Root ? null : sibling.Parent;
                }
                else if (sibling.Parent != (parentNode ?? effective.Root))
                {
                    issues.Add(new ValidationIssue(
                        path + ".previousSibling",
                        "PreviousSibling '" + sibling.Name + "' is not a direct child of '" + (parentNode?.Name ?? DesignRootName)
                        + "' (its parent is '" + sibling.Parent?.Name + "')."));
                    return null;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(dto.PreviousSibling))
                {
                    issues.Add(new ValidationIssue(path + ".previousSibling", "'previousSibling' is only valid when position='after'."));
                    return null;
                }
                if (!parentGiven)
                {
                    issues.Add(new ValidationIssue(path + ".parent", "Parent container is required for position '" + position + "' (use 'Design' for root)."));
                    return null;
                }
            }

            var resolvedParent = parentNode ?? effective.Root;
            if (!resolvedParent.IsContainer)
            {
                issues.Add(new ValidationIssue(
                    path + ".parent",
                    "Control '" + resolvedParent.Name + "' is not a container control and cannot hold child controls."));
                return null;
            }

            dto.Parent = parentNode?.Name ?? DesignRootName;
            dto.PreviousSibling = dto.PreviousSibling?.Trim();
            return resolvedParent;
        }

        internal void ValidateControlDefinition(
            FormControlPatchNode dto,
            string inheritedDataSource,
            EffectiveFormView effective,
            Dictionary<string, string> dataSourceTables,
            IMetadataProvider provider,
            HashSet<string> requestControlNames,
            string path,
            List<ValidationIssue> issues,
            List<string> warnings = null)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.Name))
            {
                issues.Add(new ValidationIssue(path + ".name", "Control 'name' is required."));
                return;
            }

            if (effective.ByName.ContainsKey(dto.Name))
                issues.Add(new ValidationIssue(path + ".name", "Control '" + dto.Name + "' already exists on the form."));
            if (!requestControlNames.Add(dto.Name))
                issues.Add(new ValidationIssue(path + ".name", "Duplicate control name '" + dto.Name + "' in request."));

            if (string.IsNullOrEmpty(dto.DataSource) && !string.IsNullOrEmpty(dto.DataField))
                dto.DataSource = inheritedDataSource;

            // A ReferenceGroup binds ReferenceField, not DataField: accept dataField for it, and the container's data source.
            bool isReferenceGroup = string.Equals(dto.ControlType, "ReferenceGroup", StringComparison.OrdinalIgnoreCase);
            string referenceField = isReferenceGroup ? TakeProperty(dto, "ReferenceField") : null;
            if (isReferenceGroup && !string.IsNullOrEmpty(dto.DataField))
            {
                referenceField = dto.DataField;
                dto.DataField = null;
            }
            if (isReferenceGroup && string.IsNullOrEmpty(dto.DataSource) && !string.IsNullOrEmpty(referenceField))
                dto.DataSource = inheritedDataSource;

            if (!string.IsNullOrEmpty(dto.DataGroup))
            {
                if (string.IsNullOrEmpty(dto.DataSource)) dto.DataSource = inheritedDataSource;
                if (string.IsNullOrWhiteSpace(dto.ControlType)) dto.ControlType = "Group";

                if (!string.IsNullOrEmpty(dto.DataSource) && dataSourceTables.TryGetValue(dto.DataSource, out string groupTable))
                {
                    var groupFields = GetEffectiveFieldGroupFields(provider, groupTable, dto.DataGroup);
                    if (groupFields == null)
                    {
                        issues.Add(new ValidationIssue(path + ".dataGroup", "Field group '" + dto.DataGroup + "' not found on '" + groupTable + "' or its extensions."));
                    }
                    else if (dto.Controls.Count == 0)
                    {
                        var tableFields = DataModelReferenceLookup.GetEffectiveTableFields(provider, groupTable);
                        foreach (string gf in groupFields)
                        {
                            AxTableField tf = null;
                            tableFields?.TryGetValue(gf, out tf);
                            var kind = ClassifyBoundField(provider, groupTable, tf);
                            if (kind == BoundFieldKind.DimensionSet || kind == BoundFieldKind.LedgerDimension)
                            {
                                warnings?.Add(path + ": field " + gf + " of field group " + dto.DataGroup + " left out: " + DimensionHint(kind, dto.DataSource, gf));
                                continue;
                            }
                            dto.Controls.Add(new FormControlPatchNode
                            {
                                Name = dto.Name + "_" + gf,
                                DataSource = dto.DataSource,
                                DataField = gf
                            });
                        }
                    }
                }
            }

            AxTableField boundTableField = null;
            string boundTable = null;
            if (!string.IsNullOrEmpty(dto.DataSource))
            {
                if (!dataSourceTables.TryGetValue(dto.DataSource, out string dsTable))
                {
                    issues.Add(new ValidationIssue(path + ".dataSource", "DataSource '" + dto.DataSource + "' not found on the form."));
                }
                else if (!string.IsNullOrEmpty(dto.DataField))
                {
                    var res = DataModelReferenceLookup.ResolveSourceField(provider, dsTable, dto.DataField);
                    if (!res.Found && !DataModelReferenceLookup.TableOrViewHasField(provider, dsTable, dto.DataField, out _))
                    {
                        issues.Add(new ValidationIssue(
                            path + ".dataField",
                            "Field '" + dto.DataField + "' not found on '" + dsTable + "' (dataSource '" + dto.DataSource + "') or its extensions."));
                    }
                    boundTableField = res.UnderlyingTableField;
                    boundTable = dsTable;
                }
                else if (isReferenceGroup && !string.IsNullOrEmpty(referenceField))
                {
                    var res = DataModelReferenceLookup.ResolveSourceField(provider, dsTable, referenceField);
                    if (!res.Found)
                        issues.Add(new ValidationIssue(path + ".dataField", "Field '" + referenceField + "' not found on '" + dsTable + "' (dataSource '" + dto.DataSource + "') or its extensions."));
                    else if (res.UnderlyingTableField != null && ClassifyBoundField(provider, dsTable, res.UnderlyingTableField) != BoundFieldKind.RecIdReference)
                        issues.Add(new ValidationIssue(path + ".dataField", "A ReferenceGroup shows a RecId foreign key (an Int64 field with a relation to the RecId of another table); '"
                            + dsTable + "." + referenceField + "' is not one. Bind it with a control of its own type instead (omit controlType and give dataField; e.g. a String control for a natural key)."));
                }
            }
            else if (!string.IsNullOrEmpty(dto.DataField))
            {
                issues.Add(new ValidationIssue(path + ".dataField", "Control '" + dto.Name + "' specifies 'dataField' without a 'dataSource'."));
            }
            else if (isReferenceGroup && !string.IsNullOrEmpty(referenceField))
            {
                issues.Add(new ValidationIssue(path + ".dataSource", "ReferenceGroup '" + dto.Name + "' needs a data source: give 'dataSource' or place it in a container (e.g. a grid) that has one."));
            }

            if (string.IsNullOrWhiteSpace(dto.ControlType) && boundTableField != null)
            {
                // Standard forms show RecId foreign keys as a ReferenceGroup (the referenced record's natural key), and edit
                // financial dimensions with the dimension controls, never as a raw Int64.
                var kind = ClassifyBoundField(provider, boundTable, boundTableField);
                if (kind == BoundFieldKind.DimensionSet || kind == BoundFieldKind.LedgerDimension)
                {
                    issues.Add(new ValidationIssue(path + ".dataField", DimensionHint(kind, dto.DataSource, dto.DataField)));
                    return;
                }
                if (kind == BoundFieldKind.RecIdReference)
                {
                    dto.ControlType = "ReferenceGroup";
                    isReferenceGroup = true;
                    referenceField = dto.DataField;
                    dto.DataField = null;
                }
            }

            if (isReferenceGroup && !string.IsNullOrEmpty(referenceField))
            {
                dto.Properties = dto.Properties ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                dto.Properties["ReferenceField"] = referenceField;
            }

            if (string.IsNullOrWhiteSpace(dto.ControlType))
                dto.ControlType = InferControlType(boundTableField);

            if (string.IsNullOrWhiteSpace(dto.ControlType))
            {
                issues.Add(new ValidationIssue(path + ".controlType", "Control '" + dto.Name + "' requires 'controlType' (inferred automatically only when bound to a table field)."));
                return;
            }

            if (!ControlClasses.TryGetValue(dto.ControlType, out Type ctlClass))
            {
                issues.Add(new ValidationIssue(
                    path + ".controlType",
                    "Unsupported controlType '" + dto.ControlType + "'.",
                    allowedValues: ControlClasses.Keys.ToList()));
                return;
            }

            if (dto.Controls.Count > 0 && !IsContainerControlInstance(Activator.CreateInstance(ctlClass)))
                issues.Add(new ValidationIssue(path + ".controls", "Control of type '" + dto.ControlType + "' cannot contain child controls."));

            bool isCustom = string.Equals(dto.ControlType, "Custom", StringComparison.OrdinalIgnoreCase);
            if (isCustom && string.IsNullOrWhiteSpace(dto.Extension))
                issues.Add(new ValidationIssue(path + ".extension", "Custom control '" + dto.Name + "' requires 'extension' (e.g. 'QuickFilterControl')."));
            else if (!isCustom && (!string.IsNullOrWhiteSpace(dto.Extension)
                                   || (dto.ExtensionProperties?.Count ?? 0) > 0
                                   || (dto.ExtensionPropertyTypes?.Count ?? 0) > 0
                                   || (dto.ExtensionComponents?.Count ?? 0) > 0))
                issues.Add(new ValidationIssue(path + ".extension", "Extension settings are only valid on controlType='Custom'."));

            ValidateScalarPropsOnClrType(ctlClass, dto.Properties, path + ".properties", issues);

            for (int i = 0; i < dto.Controls.Count; i++)
            {
                var child = dto.Controls[i];
                string cPath = path + ".controls[" + i + "]";
                if (WantsMove(child))
                    issues.Add(new ValidationIssue(cPath, "Nested child control '" + child.Name + "' is placed inside '" + dto.Name + "' in array order; omit parent/position/previousSibling."));
                ValidateControlDefinition(child, dto.DataSource ?? inheritedDataSource, effective, dataSourceTables, provider, requestControlNames, cPath, issues, warnings);
            }
        }

        internal static void ValidateScalarPropsOnClrType(
            Type clrType,
            Dictionary<string, string> props,
            string path,
            List<ValidationIssue> issues,
            bool forbidName = true)
        {
            if (props == null || props.Count == 0) return;
            foreach (var kv in props)
            {
                if (forbidName && string.Equals(kv.Key, "Name", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(path + ".Name", "renaming 'Name' via properties is not supported here."));
                    continue;
                }

                var prop = clrType.GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop == null || !prop.CanWrite)
                {
                    issues.Add(new ValidationIssue(path + "." + kv.Key, clrType.Name + " has no property '" + kv.Key + "' (or it is read-only)."));
                    continue;
                }

                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                bool isNullable = Nullable.GetUnderlyingType(prop.PropertyType) != null || !prop.PropertyType.IsValueType;
                if (isNullable && string.IsNullOrEmpty(kv.Value) && underlying != typeof(string))
                    continue;

                if (!MetadataGraphMapper.TryConvertScalarOrEnum(kv.Value, underlying, out _, out string convErr))
                    issues.Add(new ValidationIssue(path + "." + kv.Key, "invalid value '" + kv.Value + "' for " + prop.Name + ": " + convErr, underlying.Name));
            }
        }

        internal static string ResolveLabelPropertyName(Type controlType)
        {
            if (controlType == null) return null;
            if (controlType.GetProperty("Label") != null) return "Label";
            if (controlType.GetProperty("Caption") != null) return "Caption";
            if (controlType.GetProperty("Text") != null) return "Text";
            return null;
        }

        internal void RegisterValidatedControlInView(
            EffectiveFormView view,
            EffectiveControlNode parentNode,
            FormControlPatchNode dto,
            string addedByExtension = null)
        {
            if (view == null || dto == null || string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.ControlType))
                return;
            if (!ControlClasses.TryGetValue(dto.ControlType, out Type ctlClass))
                return;

            var targetParent = parentNode ?? view.Root;
            if (targetParent == null || view.ByName.ContainsKey(dto.Name))
                return;

            var ctl = (AxFormControl)Activator.CreateInstance(ctlClass);
            ctl.Name = dto.Name;
            if (!string.IsNullOrEmpty(dto.DataSource) && ctlClass.GetProperty("DataSource") is PropertyInfo dsProp && dsProp.CanWrite)
                dsProp.SetValue(ctl, dto.DataSource);

            var node = new EffectiveControlNode
            {
                Name = dto.Name,
                Control = ctl,
                Parent = targetParent,
                AddedByExtension = addedByExtension,
                IsContainer = IsContainerControlInstance(ctl)
            };

            if (string.Equals(dto.Position, "begin", StringComparison.OrdinalIgnoreCase))
            {
                targetParent.Children.Insert(0, node);
            }
            else if (string.Equals(dto.Position, "after", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dto.PreviousSibling))
            {
                int idx = targetParent.Children.FindIndex(c => string.Equals(c.Name, dto.PreviousSibling, StringComparison.OrdinalIgnoreCase));
                targetParent.Children.Insert(idx >= 0 ? idx + 1 : targetParent.Children.Count, node);
            }
            else
            {
                targetParent.Children.Add(node);
            }

            view.ByName[dto.Name] = node;
            foreach (var child in dto.Controls)
                RegisterValidatedControlInView(view, node, child, addedByExtension);
        }

        public AxFormControl BuildFormControl(FormControlPatchNode dto)
        {
            var control = string.Equals(dto.ControlType, "Custom", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(dto.Extension) && CustomControlKernels.TryGetValue(dto.Extension.Trim(), out Type kernel)
                ? (AxFormControl)Activator.CreateInstance(kernel)
                : (AxFormControl)Activator.CreateInstance(ControlClasses[dto.ControlType]);
            control.Name = dto.Name;

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(dto.DataSource)) props["DataSource"] = dto.DataSource;
            if (!string.IsNullOrEmpty(dto.DataField)) props["DataField"] = dto.DataField;
            if (!string.IsNullOrEmpty(dto.DataGroup)) props["DataGroup"] = dto.DataGroup;
            if (!string.IsNullOrEmpty(dto.Label) && ResolveLabelPropertyName(control.GetType()) is string lblProp)
                props[lblProp] = dto.Label;
            if (dto.Properties != null)
                foreach (var kv in dto.Properties) props[kv.Key] = kv.Value;

            if (props.Count > 0)
                _graphMapper.ApplyScalarProperties(control, props);

            if (!string.IsNullOrWhiteSpace(dto.Extension))
            {
                var ext = new AxFormControlExtension { Name = dto.Extension };
                if (dto.ExtensionProperties != null)
                {
                    foreach (var kv in dto.ExtensionProperties)
                    {
                        string tName = dto.ExtensionPropertyTypes != null && dto.ExtensionPropertyTypes.TryGetValue(kv.Key, out string et) ? et : null;
                        CompilerBaseType cbType = CompilerBaseType.String;
                        if (!string.IsNullOrEmpty(tName))
                            Enum.TryParse(tName, ignoreCase: true, out cbType);
                        ext.ExtensionProperties.Add(new AxFormControlExtensionProperty
                        {
                            Name = kv.Key,
                            Type = cbType,
                            Value = kv.Value
                        });
                    }
                }
                if (dto.ExtensionComponents != null)
                {
                    foreach (string comp in dto.ExtensionComponents.Where(s => !string.IsNullOrWhiteSpace(s)))
                        ext.ExtensionComponents.Add(new AxFormControlExtensionComponent { Name = comp.Trim() });
                }
                control.FormControlExtension = ext;
            }

            if (control.GetType().GetProperty("Controls")?.GetValue(control) is KeyedObjectCollection<AxFormControl> children)
            {
                foreach (var child in dto.Controls)
                    children.Add(BuildFormControl(child));
            }

            return control;
        }

        public AxFormDataSourceRoot BuildFormDataSource(FormDataSourcePatchEntry dto, IMetadataProvider provider)
        {
            var ds = new AxFormDataSourceRoot
            {
                Name = dto.Name,
                Table = dto.Table
            };
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (dto.Properties != null)
                foreach (var kv in dto.Properties) props[kv.Key] = kv.Value;
            if (!string.IsNullOrEmpty(dto.ParentDataSource))
                props["JoinSource"] = dto.ParentDataSource;
            if (!string.IsNullOrEmpty(dto.LinkType))
                props["LinkType"] = dto.LinkType;
            if (props.Count > 0)
                _graphMapper.ApplyScalarProperties(ds, props);

            var fieldNames = DataSourceFieldNames(provider, dto.Table);
            if (fieldNames != null)
            {
                foreach (string fName in fieldNames)
                    ds.Fields.Add(new AxFormDataSourceField { DataField = fName });
            }
            return ds;
        }

        public static bool PlaceInDesign(
            AxForm form,
            AxFormControl control,
            FormControlPatchNode placement,
            Dictionary<string, List<string>> anchored)
        {
            if (form.Design == null) form.Design = new AxFormDesign { Name = "FormDesign" };
            IList<AxFormControl> siblings = IsDesignRoot(placement.Parent)
                ? form.Design.Controls
                : FindDesignControl(form.Design, placement.Parent, out _)?.GetType().GetProperty("Controls")?.GetValue(FindDesignControl(form.Design, placement.Parent, out _)) as IList<AxFormControl>;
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
                    if (!anchored.TryGetValue(placement.PreviousSibling, out var same))
                        anchored[placement.PreviousSibling] = same = new List<string>();
                    while (index + 1 < siblings.Count && same.Contains(siblings[index + 1].Name, StringComparer.OrdinalIgnoreCase))
                        index++;
                    siblings.Insert(index + 1, control);
                    same.Add(control.Name);
                    return true;
                default:
                    siblings.Add(control);
                    return true;
            }
        }

        public static AxFormControl FindDesignControl(AxFormDesign design, string name, out IList<AxFormControl> parentSiblings)
        {
            parentSiblings = null;
            if (design?.Controls == null || string.IsNullOrWhiteSpace(name)) return null;
            return Search(design.Controls, name, out parentSiblings);

            AxFormControl Search(IList<AxFormControl> list, string targetName, out IList<AxFormControl> foundSiblings)
            {
                foundSiblings = null;
                if (list == null) return null;
                foreach (var c in list)
                {
                    if (c == null) continue;
                    if (string.Equals(c.Name, targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        foundSiblings = list;
                        return c;
                    }
                    if (c.GetType().GetProperty("Controls")?.GetValue(c) is IList<AxFormControl> sub)
                    {
                        var hit = Search(sub, targetName, out foundSiblings);
                        if (hit != null) return hit;
                    }
                }
                return null;
            }
        }

        // ── Pattern Required Property Auto-Resolution ──

        internal IReadOnlyList<string> ApplyPatternRequiredValues(
            Func<EffectiveFormView> buildPreview,
            Func<string, AxFormControl> findMutableControl,
            ICollection<string> addedControls,
            ICollection<string> updatedControls)
        {
            var applied = new List<string>();
            var addedSet = new HashSet<string>(addedControls ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var targetSet = new HashSet<string>(addedSet.Concat(updatedControls ?? Array.Empty<string>()), StringComparer.OrdinalIgnoreCase);
            if (targetSet.Count == 0)
                return applied;

            var patterns = _patternFactory.Value;

            foreach (string name in targetSet)
            {
                if (!(findMutableControl(name) is IPatternable p) || string.IsNullOrEmpty(p.Pattern)
                    || string.Equals(p.Pattern, "Custom", StringComparison.OrdinalIgnoreCase))
                    continue;

                Pattern exact = null;
                try { exact = string.IsNullOrEmpty(p.PatternVersion) ? null : patterns.GetPatternByName(p.Pattern, p.PatternVersion, false); }
                catch { }
                if (exact != null) continue;

                Pattern latest = GetLatestPattern(patterns, p.Pattern);
                if (latest == null) continue;
                p.PatternVersion = latest.Version;
                applied.Add(name + ".PatternVersion = " + latest.Version + " (pattern " + p.Pattern + ")");
            }

            var settled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int round = 0; round < 2; round++)
            {
                RunPatternFixPasses(patterns, buildPreview, findMutableControl, targetSet, addedSet, settled, applied);
                if (round > 0 || !AssignFallbackFastTabPatterns(patterns, buildPreview, findMutableControl, addedSet, applied))
                    break;
            }

            return applied;
        }

        private void RunPatternFixPasses(
            PatternFactory patterns,
            Func<EffectiveFormView> buildPreview,
            Func<string, AxFormControl> findMutableControl,
            HashSet<string> wanted,
            HashSet<string> added,
            HashSet<string> settled,
            List<string> applied)
        {
            for (int pass = 0; pass < 3; pass++)
            {
                var preview = buildPreview();
                if (preview == null) break;

                var fixes = new List<Tuple<string, string, string, string>>();
                var visited = new HashSet<object>();

                foreach (var patterned in EnumeratePatternedNodes(preview))
                {
                    Pattern pattern;
                    try { pattern = patterns.GetPatternByName(patterned.Pattern, patterned.PatternVersion, false); }
                    catch { continue; }
                    if (pattern == null) continue;

                    PatternResult res;
                    try { res = new PatternAnalyzer().TestPattern(patterned, pattern, null); }
                    catch { continue; }
                    CollectEqualsViolations(patterns, res, pattern, wanted, added, fixes, visited, 0);
                }

                bool changed = false;
                foreach (var fix in fixes.GroupBy(f => f.Item1 + "|" + f.Item2, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                {
                    if (!settled.Add(fix.Item1 + "|" + fix.Item2)) continue;
                    var ctl = findMutableControl(fix.Item1);
                    if (ctl == null) continue;
                    var prop = ctl.GetType().GetProperty(fix.Item2, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop == null || !prop.CanWrite) continue;

                    string before = Convert.ToString(prop.GetValue(ctl), CultureInfo.InvariantCulture);
                    try
                    {
                        _graphMapper.ApplyScalarProperties(ctl, new Dictionary<string, string> { [prop.Name] = fix.Item3 });
                    }
                    catch
                    {
                        continue;
                    }
                    string after = Convert.ToString(prop.GetValue(ctl), CultureInfo.InvariantCulture);
                    if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
                    {
                        applied.Add(fix.Item1 + "." + prop.Name + " = " + (string.IsNullOrEmpty(fix.Item3) ? "(empty)" : fix.Item3) + " (pattern " + fix.Item4 + ")");
                        changed = true;
                    }
                }

                if (!changed) break;
            }
        }

        private static bool AssignFallbackFastTabPatterns(
            PatternFactory patterns,
            Func<EffectiveFormView> buildPreview,
            Func<string, AxFormControl> findMutableControl,
            HashSet<string> added,
            List<string> applied)
        {
            var preview = buildPreview();
            if (preview == null) return false;
            bool any = false;

            foreach (string name in added)
            {
                if (!preview.ByName.TryGetValue(name, out var node)
                    || !(node.Control is AxFormTabPageControl)
                    || !(node.Parent?.Control is AxFormTabControl tab))
                    continue;

                bool siblingsPatterned = node.Parent.Children.Any(c =>
                    c != node && c.Control is AxFormTabPageControl sp
                    && !string.IsNullOrEmpty(sp.Pattern)
                    && !string.Equals(sp.Pattern, "Custom", StringComparison.OrdinalIgnoreCase));

                if (tab.Style != TabStyle.FastTabs && !siblingsPatterned) continue;
                if (!(findMutableControl(name) is AxFormTabPageControl page) || !string.IsNullOrEmpty(page.Pattern))
                    continue;

                var best = SelectBestSubPattern(patterns, page, FastTabFallbackPatterns);
                if (best == null) continue;
                page.Pattern = best.Name;
                page.PatternVersion = best.Version;
                applied.Add(name + ".Pattern = " + best.Name + " (FastTab default)");
                applied.Add(name + ".PatternVersion = " + best.Version + " (FastTab default)");
                any = true;
            }
            return any;
        }

        private static void CollectEqualsViolations(
            PatternFactory patterns,
            PatternResult result,
            Pattern pattern,
            HashSet<string> wanted,
            HashSet<string> added,
            List<Tuple<string, string, string, string>> fixes,
            HashSet<object> visited,
            int depth)
        {
            if (result == null || depth > 30 || !visited.Add(result)) return;
            string name = (result.Control as AxFormControl)?.Name;
            if (name != null && wanted.Contains(name) && result.Violations != null)
            {
                foreach (var v in result.Violations.Where(v => v.Op == PropertyViolation.Operator.Equals))
                    fixes.Add(Tuple.Create(name, v.PropertyName, v.PatternValue ?? "", pattern.FriendlyName ?? pattern.Name));
            }

            if (name != null && added.Contains(name)
                && result.Control is IPatternable patternable
                && string.IsNullOrEmpty(patternable.Pattern)
                && depth > 0
                && result.Node?.SubPatterns != null)
            {
                var best = SelectBestSubPattern(patterns, patternable, result.Node.SubPatterns);
                if (best != null)
                {
                    fixes.Add(Tuple.Create(name, "Pattern", best.Name, pattern.FriendlyName ?? pattern.Name));
                    fixes.Add(Tuple.Create(name, "PatternVersion", best.Version, pattern.FriendlyName ?? pattern.Name));
                }
            }

            if (result.ChildResults == null) return;
            foreach (var list in result.ChildResults.Values)
                foreach (var child in list)
                    CollectEqualsViolations(patterns, child, pattern, wanted, added, fixes, visited, depth + 1);
        }

        private static Pattern SelectBestSubPattern(PatternFactory patterns, IPatternable control, IEnumerable<string> allowed)
        {
            var candidates = allowed
                .Where(p => !string.IsNullOrEmpty(p) && !string.Equals(p, "Custom", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((p, idx) => new { Pattern = GetLatestPattern(patterns, p), Order = idx })
                .Where(x => x.Pattern != null)
                .ToList();
            if (candidates.Count == 0) return null;

            string savedPat = control.Pattern;
            string savedVer = control.PatternVersion;
            try
            {
                return candidates.Select(c =>
                {
                    bool fits = false;
                    try
                    {
                        control.Pattern = c.Pattern.Name;
                        control.PatternVersion = c.Pattern.Version;
                        var r = new PatternAnalyzer().TestPattern(control, c.Pattern, null);
                        fits = r != null && r.AllDescendantNodesMatched && !r.ExtraDescendants;
                    }
                    catch { }
                    int pref = Array.FindIndex(PreferredSubPatterns, x => string.Equals(x, c.Pattern.Name, StringComparison.OrdinalIgnoreCase));
                    return new { c.Pattern, Score = (fits ? 0 : 1000) + (pref >= 0 ? pref : 100) * 10 + c.Order };
                }).OrderBy(x => x.Score).First().Pattern;
            }
            finally
            {
                control.Pattern = savedPat;
                control.PatternVersion = savedVer;
            }
        }

        private static Pattern GetLatestPattern(PatternFactory patterns, string name)
        {
            try
            {
                return patterns.GetPatternsByName(name, false)?
                    .Where(p => p != null && p.Active)
                    .OrderByDescending(p => Version.TryParse(p.Version, out var v) ? v : new Version(0, 0))
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<IPatternable> EnumeratePatternedNodes(EffectiveFormView view)
        {
            if (view.Form.Design is IPatternable d && !string.IsNullOrEmpty(d.Pattern))
                yield return d;
            foreach (var n in view.ByName.Values)
            {
                if (n.Control is IPatternable p && !string.IsNullOrEmpty(p.Pattern) && !string.Equals(p.Pattern, "Custom", StringComparison.OrdinalIgnoreCase))
                    yield return p;
            }
        }

        // ── Parsing & Lookup Helpers ──

        internal static List<FormControlPatchNode> ParseControlsList(
            IReadOnlyDictionary<string, object> req,
            string key,
            string path,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, path, errors);
            if (objs == null) return new List<FormControlPatchNode>();

            var list = new List<FormControlPatchNode>(objs.Count);
            for (int i = 0; i < objs.Count; i++)
                list.Add(ParseSingleControl(objs[i], path + "[" + i + "]", errors));
            return list;
        }

        private static FormControlPatchNode ParseSingleControl(
            IReadOnlyDictionary<string, object> d,
            string path,
            List<ValidationIssue> errors)
        {
            var node = new FormControlPatchNode
            {
                Name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim(),
                ControlType = PatchJsonReader.ReadString(d, "controlType", "ControlType", "type", "Type")?.Trim(),
                Parent = PatchJsonReader.ReadString(d, "parent", "Parent")?.Trim(),
                Position = PatchJsonReader.ReadString(d, "position", "Position")?.Trim(),
                PreviousSibling = PatchJsonReader.ReadString(d, "previousSibling", "PreviousSibling")?.Trim(),
                DataSource = PatchJsonReader.ReadString(d, "dataSource", "DataSource")?.Trim(),
                DataField = PatchJsonReader.ReadString(d, "dataField", "DataField")?.Trim(),
                DataGroup = PatchJsonReader.ReadString(d, "dataGroup", "DataGroup")?.Trim(),
                Label = PatchJsonReader.ReadString(d, "label", "Label"),
                Properties = PatchJsonReader.ReadStringDictionary(d, "properties", path, errors),
                Extension = PatchJsonReader.ReadString(d, "extension", "Extension")?.Trim(),
                ExtensionProperties = PatchJsonReader.ReadStringDictionary(d, "extensionProperties", path, errors),
                ExtensionPropertyTypes = PatchJsonReader.ReadStringDictionary(d, "extensionPropertyTypes", path, errors),
                ExtensionComponents = PatchJsonReader.ReadStringArray(d, "extensionComponents", path + ".extensionComponents", errors)
            };

            if (PatchJsonReader.HasKey(d, "controls"))
                node.Controls = ParseControlsList(d, "controls", path + ".controls", errors);

            return node;
        }

        internal static List<FormDataSourcePatchEntry> ParseFormDataSources(
            IReadOnlyDictionary<string, object> req,
            string key,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(req, key, key, errors);
            if (objs == null) return new List<FormDataSourcePatchEntry>();

            var list = new List<FormDataSourcePatchEntry>(objs.Count);
            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = key + "[" + i + "]";
                list.Add(new FormDataSourcePatchEntry
                {
                    Name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim(),
                    Table = PatchJsonReader.ReadString(d, "table", "Table")?.Trim(),
                    ParentDataSource = PatchJsonReader.ReadString(d, "parentDataSource", "ParentDataSource", "joinSource", "JoinSource")?.Trim(),
                    LinkType = PatchJsonReader.ReadString(d, "linkType", "LinkType")?.Trim(),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                });
            }
            return list;
        }

        internal static void FlattenControlNodes(IEnumerable<FormControlPatchNode> controls, Dictionary<string, FormControlPatchNode> target)
        {
            if (controls == null) return;
            foreach (var c in controls)
            {
                if (c == null) continue;
                if (!string.IsNullOrEmpty(c.Name))
                    target[c.Name] = c;
                FlattenControlNodes(c.Controls, target);
            }
        }

        private static List<string> GetEffectiveFieldGroupFields(IMetadataProvider provider, string tableName, string groupName)
        {
            var table = provider?.Tables?.Read(tableName);
            if (table == null) return null;

            List<string> fields = table.FieldGroups
                .FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase))
                ?.Fields.Select(f => f.DataField ?? f.Name).ToList();

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), tableName))
            {
                var ext = provider.TableExtensions.Read(extKey);
                var extGrp = ext?.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
                if (extGrp != null)
                {
                    fields = fields ?? new List<string>();
                    fields.AddRange(extGrp.Fields.Select(f => f.DataField ?? f.Name));
                }
                var extGrpExt = ext?.FieldGroupExtensions.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
                if (extGrpExt != null)
                {
                    fields = fields ?? new List<string>();
                    fields.AddRange(extGrpExt.Fields.Select(f => f.DataField ?? f.Name));
                }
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

        // ── Standard binding rules ──

        /// <summary>Extension controls whose kernel control is not the plain form control (as standard forms declare them).</summary>
        internal static readonly IReadOnlyDictionary<string, Type> CustomControlKernels = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            ["FormPartControl"] = typeof(AxFormContainerControl),
            ["SysChart"] = typeof(AxFormContainerControl),
            ["DimensionEntryControl"] = typeof(AxFormContainerControl),
            ["DimensionExpressionBuilder"] = typeof(AxFormContainerControl),
            ["TileButtonControl"] = typeof(AxFormMenuFunctionButtonControl),
        };

        internal enum BoundFieldKind { Plain, RecIdReference, DimensionSet, LedgerDimension }

        private const string DimensionSetTable = "DimensionAttributeValueSet";
        private const string LedgerDimensionTable = "DimensionAttributeValueCombination";

        /// <summary>
        /// How standard forms show an Int64 field: a RecId foreign key (relation to another table's RecId) as a ReferenceGroup,
        /// a default dimension (DimensionAttributeValueSet) with a DimensionEntryControl, a ledger dimension
        /// (DimensionAttributeValueCombination) with a segmented entry control. Anything else is Plain.
        /// </summary>
        internal static BoundFieldKind ClassifyBoundField(IMetadataProvider provider, string tableName, AxTableField field)
        {
            if (!(field is AxTableFieldInt64) || provider == null) return BoundFieldKind.Plain;
            var targets = new List<string>();
            foreach (var table in TableChain(provider, tableName))
            {
                var relations = table.Relations.Cast<AxTableRelation>().ToList();
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), table.Name))
                    relations.AddRange(provider.TableExtensions.Read(extKey)?.Relations?.Cast<AxTableRelation>() ?? Enumerable.Empty<AxTableRelation>());
                foreach (var rel in relations.Where(r => r != null))
                {
                    var constraint = rel.Constraints.OfType<AxTableRelationConstraintField>()
                        .FirstOrDefault(c => string.Equals(c.Field, field.Name, StringComparison.OrdinalIgnoreCase));
                    if (constraint != null && string.Equals(constraint.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase))
                        targets.Add(rel.RelatedTable);
                }
            }
            string edtName = field.ExtendedDataType;
            for (int depth = 0; depth < 12 && !string.IsNullOrEmpty(edtName); depth++)
            {
                var edt = provider.Edts.Read(edtName);
                if (edt == null) break;
                if (!string.IsNullOrEmpty(edt.ReferenceTable)) targets.Add(edt.ReferenceTable);
                targets.AddRange(edt.TableReferences.Cast<AxEdtTableReference>()
                    .Where(r => string.Equals(r.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase)).Select(r => r.Table));
                targets.AddRange(edt.Relations.Cast<AxEdtRelation>()
                    .Where(r => string.Equals(r.RelatedField, "RecId", StringComparison.OrdinalIgnoreCase)).Select(r => r.Table));
                edtName = edt.Extends;
            }
            if (targets.Contains(DimensionSetTable, StringComparer.OrdinalIgnoreCase)) return BoundFieldKind.DimensionSet;
            if (targets.Contains(LedgerDimensionTable, StringComparer.OrdinalIgnoreCase)) return BoundFieldKind.LedgerDimension;
            return targets.Count > 0 && provider.Tables.Exists(tableName) ? BoundFieldKind.RecIdReference : BoundFieldKind.Plain;
        }

        internal static string DimensionHint(BoundFieldKind kind, string dataSource, string field) =>
            kind == BoundFieldKind.DimensionSet
                ? "'" + field + "' is a financial dimension set (DimensionAttributeValueSet); standard forms never show it as a field. Edit it with a "
                  + "DimensionEntryControl on its own tab page: {\"name\":\"TabFinancialDimensions\",\"controlType\":\"TabPage\",\"label\":\"@SYS101181\","
                  + "\"properties\":{\"Pattern\":\"DimensionEntryControl\"},\"controls\":[{\"name\":\"DimensionEntryControl\",\"controlType\":\"Custom\","
                  + "\"extension\":\"DimensionEntryControl\",\"extensionProperties\":{\"parmDataSourceName\":\"" + dataSource + "\",\"parmValueSetReferenceField\":\""
                  + field + "\",\"parmControlLabelText\":\"@SYS138487\"}}]}."
                : "'" + field + "' is a ledger dimension (DimensionAttributeValueCombination); standard forms edit it with a segmented entry control "
                  + "(controlType 'Custom', extension 'SegmentedEntryControl'), never as a raw Int64. Copy the control from a standard form that shows the same EDT (xpp_find_examples).";

        private static IEnumerable<AxTable> TableChain(IMetadataProvider provider, string tableName)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var table = string.IsNullOrEmpty(tableName) ? null : provider.Tables.Read(tableName);
                 table != null && seen.Add(table.Name) && seen.Count <= 12;
                 table = string.IsNullOrEmpty(table.Extends) ? null : provider.Tables.Read(table.Extends))
                yield return table;
        }

        /// <summary>
        /// The field list Visual Studio writes on a new form data source: the table's own fields (and its base tables') plus
        /// the system fields it carries, sorted by name (standard: RecId listed on 1,938 of 1,942 SimpleList data sources).
        /// Fields that other models add through table extensions are left out. Null when the source is not a table.
        /// </summary>
        internal static List<string> DataSourceFieldNames(IMetadataProvider provider, string tableName)
        {
            if (provider == null || string.IsNullOrWhiteSpace(tableName)) return null;
            var chain = TableChain(provider, tableName.Trim()).ToList();
            if (chain.Count == 0) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in chain)
                foreach (var f in table.Fields.Cast<AxTableField>())
                    if (!string.IsNullOrEmpty(f?.Name)) names.Add(f.Name);
            var top = chain[chain.Count - 1];
            names.Add("RecId");
            names.Add("TableId");
            if (top.SaveDataPerPartition != NoYes.No) names.Add("Partition");
            if (top.SaveDataPerCompany != NoYes.No) names.Add("dataAreaId");
            if (top.CreatedBy == NoYes.Yes) names.Add("CreatedBy");
            if (top.CreatedDateTime == NoYes.Yes) names.Add("CreatedDateTime");
            if (top.ModifiedBy == NoYes.Yes) names.Add("ModifiedBy");
            if (top.ModifiedDateTime == NoYes.Yes) names.Add("ModifiedDateTime");
            return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Whether a relation joins the two tables (either direction, table or EDT relation, base tables included).
        /// True when either is not a table (views and entities are not checked).</summary>
        internal static bool TablesRelated(IMetadataProvider provider, string first, string second)
        {
            if (provider == null || !provider.Tables.Exists(first ?? "") || !provider.Tables.Exists(second ?? "")) return true;
            return HasRelationTo(provider, first, second) || HasRelationTo(provider, second, first);
        }

        private static bool HasRelationTo(IMetadataProvider provider, string from, string to)
        {
            var targets = new HashSet<string>(TableChain(provider, to).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var table in TableChain(provider, from))
            {
                if (table.Relations.Cast<AxTableRelation>().Any(r => r != null && targets.Contains(r.RelatedTable ?? ""))) return true;
                foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.TableExtensions.GetPrimaryKeys(), table.Name))
                    if (provider.TableExtensions.Read(extKey)?.Relations?.Cast<AxTableRelation>().Any(r => r != null && targets.Contains(r.RelatedTable ?? "")) == true)
                        return true;
                foreach (var f in table.Fields.Cast<AxTableField>())
                {
                    string edtName = f?.ExtendedDataType;
                    for (int depth = 0; depth < 12 && !string.IsNullOrEmpty(edtName); depth++)
                    {
                        var edt = provider.Edts.Read(edtName);
                        if (edt == null) break;
                        if (targets.Contains(edt.ReferenceTable ?? "")
                            || edt.TableReferences.Cast<AxEdtTableReference>().Any(r => targets.Contains(r.Table ?? ""))
                            || edt.Relations.Cast<AxEdtRelation>().Any(r => targets.Contains(r.Table ?? "")))
                            return true;
                        edtName = edt.Extends;
                    }
                }
            }
            return false;
        }

        /// <summary>A quick filter filters a list (standard: always a grid of the form): targetControlName must name one, and
        /// defaultColumnName one of its columns. Checked after all added controls are in the view (the grid may follow the filter).</summary>
        internal static void ValidateQuickFilterTargets(
            IEnumerable<FormControlPatchNode> added,
            EffectiveFormView view,
            string path,
            List<ValidationIssue> issues,
            List<string> warnings)
        {
            var all = new Dictionary<string, FormControlPatchNode>(StringComparer.OrdinalIgnoreCase);
            FlattenControlNodes(added, all);
            foreach (var dto in all.Values.Where(d => string.Equals(d.Extension, "QuickFilterControl", StringComparison.OrdinalIgnoreCase)))
            {
                string Prop(string key) => dto.ExtensionProperties?.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
                string target = Prop("targetControlName");
                if (string.IsNullOrWhiteSpace(target))
                {
                    warnings?.Add(path + ": quick filter '" + dto.Name + "' has no targetControlName, so it filters nothing: set extensionProperties.targetControlName to the grid it filters "
                        + "(xpp_apply_form_pattern connects quick filters for you).");
                    continue;
                }
                if (view == null || !view.ByName.TryGetValue(target.Trim(), out var grid)
                    || !(grid.Control is AxFormGridControl || grid.Control is AxFormListViewControl || grid.Control is AxFormTreeControl))
                {
                    var grids = view?.ByName.Values.Where(n => n.Control is AxFormGridControl).Select(n => n.Name).ToList() ?? new List<string>();
                    issues.Add(new ValidationIssue(path + "[" + dto.Name + "].extensionProperties.targetControlName",
                        "Quick filter '" + dto.Name + "' targets '" + target + "', which is not a grid of the form. Name the grid it filters"
                        + (grids.Count > 0 ? " (" + string.Join(", ", grids.Take(10)) + ")" : "; add the grid in the same call") + "."));
                    continue;
                }
                string column = Prop("defaultColumnName");
                if (!string.IsNullOrWhiteSpace(column)
                    && (!view.ByName.TryGetValue(column.Trim(), out var col) || !IsInside(col, grid)))
                    issues.Add(new ValidationIssue(path + "[" + dto.Name + "].extensionProperties.defaultColumnName",
                        "Quick filter '" + dto.Name + "': defaultColumnName '" + column + "' is not a column of grid '" + grid.Name + "'"
                        + (grid.Children.Count > 0 ? " (" + string.Join(", ", grid.Children.Take(10).Select(c => c.Name)) + ")" : "") + "."));
            }

            bool IsInside(EffectiveControlNode node, EffectiveControlNode container)
            {
                for (var p = node?.Parent; p != null; p = p.Parent)
                    if (p == container) return true;
                return false;
            }
        }

        /// <summary>Scalar properties whose value differs from a new instance's (what an agent set), for read output that round-trips.</summary>
        internal static Dictionary<string, string> NonDefaultScalarProperties(object node, params string[] skip)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (node == null) return dict;
            object blank = null;
            try { blank = Activator.CreateInstance(node.GetType()); } catch { }
            var skipped = new HashSet<string>(skip ?? new string[0], StringComparer.OrdinalIgnoreCase) { "Name", "Type", "ElementPosition" };
            foreach (var prop in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0 || skipped.Contains(prop.Name)) continue;
                Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (pt != typeof(string) && !pt.IsPrimitive && !pt.IsEnum) continue;
                object val;
                try { val = prop.GetValue(node); } catch { continue; }
                if (val == null || (val is string s && s.Length == 0)) continue;
                if (blank != null && Equals(val, prop.GetValue(blank))) continue;
                dict[prop.Name] = Convert.ToString(val, CultureInfo.InvariantCulture);
            }
            return dict;
        }

        private static string TakeProperty(FormControlPatchNode dto, string name)
        {
            if (dto.Properties == null) return null;
            string key = dto.Properties.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key == null) return null;
            string value = dto.Properties[key];
            dto.Properties.Remove(key);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }
}
