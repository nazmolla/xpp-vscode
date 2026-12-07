using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Analytics
{
    public sealed class AggregateDimensionPatch
    {
        public List<AxDimensionAttribute> Attributes { get; } = new List<AxDimensionAttribute>();
        public List<string> RemoveAttributes { get; } = new List<string>();
        public List<AxDimensionHierarchyBase> Hierarchies { get; } = new List<AxDimensionHierarchyBase>();
        public List<string> RemoveHierarchies { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxAggregateDimension"/> supporting <c>attributes</c>,
    /// <c>removeAttributes</c>, <c>hierarchies</c>, and <c>removeHierarchies</c>.
    /// </summary>
    public sealed class AggregateDimensionPatcher : IncrementalPatcherBase<AxAggregateDimension, AggregateDimensionPatch>
    {
        private static readonly string[] CreateKeys = { "attributes", "hierarchies" };
        private static readonly string[] UpdateKeys = { "attributes", "removeAttributes", "hierarchies", "removeHierarchies" };

        public AggregateDimensionPatcher() : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<AggregateDimensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxAggregateDimension current,
            bool isCreate)
        {
            var patch = new AggregateDimensionPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<AggregateDimensionPatch>(patch);

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "attributes", out object attrRaw) && attrRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(attrRaw, out var attrList))
                {
                    errors.Add(new ValidationIssue("attributes", "'attributes' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < attrList.Count; i++)
                    {
                        string path = "attributes[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(attrList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Dimension attribute entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        string singleField = SecurityGrantHelpers.ReadDictString(dict, "field", "dimensionField");
                        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(singleField))
                            name = singleField;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Dimension attribute requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate dimension attribute '" + name + "' in request."));
                            continue;
                        }

                        var attr = new AxDimensionAttribute
                        {
                            Name = name,
                            NameField = SecurityGrantHelpers.ReadDictString(dict, "nameField"),
                            ValueField = SecurityGrantHelpers.ReadDictString(dict, "valueField"),
                            Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                            HelpText = SecurityGrantHelpers.ReadDictString(dict, "helpText"),
                        };

                        string usageStr = SecurityGrantHelpers.ReadDictString(dict, "usage");
                        if (!string.IsNullOrWhiteSpace(usageStr))
                        {
                            if (!Enum.TryParse(usageStr, ignoreCase: true, out AggregateUsage usageVal) || !Enum.IsDefined(typeof(AggregateUsage), usageVal))
                            {
                                errors.Add(new ValidationIssue(path + ".usage", "Invalid AggregateUsage '" + usageStr + "'.", allowedValues: Enum.GetNames(typeof(AggregateUsage))));
                                continue;
                            }
                            attr.Usage = usageVal;
                        }

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "keyFields", out object kfRaw) && kfRaw != null
                            && SchemaValidator.TryToObjectList(kfRaw, out var kfList))
                        {
                            foreach (object kfItem in kfList)
                            {
                                string kfName = kfItem is string ks
                                    ? ks.Trim()
                                    : SecurityGrantHelpers.ReadDictString(SchemaValidator.ToDictionary(kfItem), "dimensionField", "field", "name");
                                if (!string.IsNullOrWhiteSpace(kfName))
                                    attr.KeyFields.Add(new AxDimensionFieldReference { Name = kfName, DimensionField = kfName });
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(singleField))
                        {
                            attr.KeyFields.Add(new AxDimensionFieldReference { Name = singleField, DimensionField = singleField });
                        }

                        if (string.IsNullOrWhiteSpace(attr.NameField) && attr.KeyFields.Count > 0)
                            attr.NameField = attr.KeyFields[0].DimensionField ?? attr.KeyFields[0].Name;

                        patch.Attributes.Add(attr);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "hierarchies", out object hierRaw) && hierRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(hierRaw, out var hierList))
                {
                    errors.Add(new ValidationIssue("hierarchies", "'hierarchies' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < hierList.Count; i++)
                    {
                        string path = "hierarchies[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(hierList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Hierarchy entry must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Dimension hierarchy requires 'name'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate hierarchy '" + name + "' in request."));
                            continue;
                        }

                        string parentAttr = SecurityGrantHelpers.ReadDictString(dict, "parentAttribute");
                        if (!string.IsNullOrWhiteSpace(parentAttr))
                        {
                            patch.Hierarchies.Add(new AxDimensionParentChildHierarchy
                            {
                                Name = name,
                                ParentAttribute = parentAttr,
                                Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                            });
                        }
                        else
                        {
                            var attrHier = new AxDimensionAttributeHierarchy
                            {
                                Name = name,
                                Label = SecurityGrantHelpers.ReadDictString(dict, "label"),
                            };
                            if (SecurityGrantHelpers.TryGetRequestValue(dict, "levels", out object lvlsRaw) && lvlsRaw != null
                                && SchemaValidator.TryToObjectList(lvlsRaw, out var lvlList))
                            {
                                foreach (object lvlItem in lvlList)
                                {
                                    if (lvlItem is string ls && !string.IsNullOrWhiteSpace(ls))
                                    {
                                        string trimmed = ls.Trim();
                                        attrHier.Levels.Add(new AxDimensionHierarchyLevel { Name = trimmed, SourceAttribute = trimmed });
                                    }
                                    else if (SchemaValidator.ToDictionary(lvlItem) is IReadOnlyDictionary<string, object> lDict)
                                    {
                                        string srcAttr = SecurityGrantHelpers.ReadDictString(lDict, "sourceAttribute", "attribute", "name");
                                        string lName = SecurityGrantHelpers.ReadDictString(lDict, "name") ?? srcAttr;
                                        if (!string.IsNullOrWhiteSpace(lName))
                                            attrHier.Levels.Add(new AxDimensionHierarchyLevel { Name = lName, SourceAttribute = srcAttr ?? lName });
                                    }
                                }
                            }
                            patch.Hierarchies.Add(attrHier);
                        }
                    }
                }
            }

            ReadRemovals(rawRequest, "removeAttributes", patch.RemoveAttributes, errors);
            ReadRemovals(rawRequest, "removeHierarchies", patch.RemoveHierarchies, errors);

            return new PatchPlan<AggregateDimensionPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxAggregateDimension target, AggregateDimensionPatch patch)
        {
            var lines = new List<string>();

            foreach (string rm in patch.RemoveAttributes)
                SecurityGrantHelpers.RemoveNamed(target.Attributes, rm);
            if (patch.RemoveAttributes.Count > 0)
                lines.Add("Removed " + patch.RemoveAttributes.Count + " dimension attribute(s).");

            foreach (var attr in patch.Attributes)
            {
                var ex = target.Attributes.FirstOrDefault(a => string.Equals(a.Name, attr.Name, StringComparison.OrdinalIgnoreCase));
                if (ex != null) target.Attributes.Remove(ex);
                target.Attributes.Add(attr);
            }
            if (patch.Attributes.Count > 0)
                lines.Add("Applied " + patch.Attributes.Count + " dimension attribute(s).");

            foreach (string rm in patch.RemoveHierarchies)
                SecurityGrantHelpers.RemoveNamed(target.Hierarchies, rm);
            if (patch.RemoveHierarchies.Count > 0)
                lines.Add("Removed " + patch.RemoveHierarchies.Count + " dimension hierarchy/hierarchies.");

            foreach (var h in patch.Hierarchies)
            {
                var ex = target.Hierarchies.FirstOrDefault(x => string.Equals(x.Name, h.Name, StringComparison.OrdinalIgnoreCase));
                if (ex != null) target.Hierarchies.Remove(ex);
                target.Hierarchies.Add(h);
            }
            if (patch.Hierarchies.Count > 0)
                lines.Add("Applied " + patch.Hierarchies.Count + " dimension hierarchy/hierarchies.");

            return lines;
        }

        private static void ReadRemovals(
            IReadOnlyDictionary<string, object> rawRequest,
            string key,
            List<string> target,
            List<ValidationIssue> errors)
        {
            if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, key, out object raw) || raw == null)
                return;
            if (!SchemaValidator.TryToObjectList(raw, out var items))
            {
                errors.Add(new ValidationIssue(key, "'" + key + "' must be an array of strings.", "array"));
                return;
            }
            foreach (object item in items)
            {
                string s = item?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(s)) target.Add(s);
            }
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxAggregateDimension"/>.
    /// Validates <c>Table</c> (table/view/entity), attribute key/name/value fields, hierarchy source attributes,
    /// and runs <c>AxAggregateDimensionValidator</c>.
    /// </summary>
    public sealed class AxAggregateDimensionHandler : ElementHandler<AxAggregateDimension>
    {
        public AxAggregateDimensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxAggregateDimension",
                providerAccessor,
                new DelegateElementTemplate<AxAggregateDimension>(VsTemplateDefaults.CreateAggregateDimension),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new AggregateDimensionPatcher())
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxAggregateDimension candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            HashSet<string> tableFields = null;
            if (!string.IsNullOrWhiteSpace(candidate.Table))
            {
                if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, candidate.Table.Trim(), out tableFields))
                {
                    issues.Add(new ValidationIssue(
                        "Table",
                        "Table, view, or entity '" + candidate.Table + "' was not found."));
                    tableFields = null;
                }
            }

            var attrNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidate.Attributes != null)
            {
                for (int i = 0; i < candidate.Attributes.Count; i++)
                {
                    var attr = candidate.Attributes[i];
                    string aPath = "Attributes[" + i + "]";
                    if (attr == null || string.IsNullOrWhiteSpace(attr.Name))
                    {
                        issues.Add(new ValidationIssue(aPath + ".Name", "AxDimensionAttribute requires a non-empty Name."));
                        continue;
                    }

                    if (!attrNames.Add(attr.Name))
                        issues.Add(new ValidationIssue(aPath + ".Name", "Duplicate dimension attribute '" + attr.Name + "'."));

                    if (tableFields != null)
                    {
                        if (!string.IsNullOrWhiteSpace(attr.NameField) && !tableFields.Contains(attr.NameField.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                aPath + ".NameField",
                                "NameField '" + attr.NameField + "' was not found on '" + candidate.Table + "'."));
                        }
                        if (!string.IsNullOrWhiteSpace(attr.ValueField) && !tableFields.Contains(attr.ValueField.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                aPath + ".ValueField",
                                "ValueField '" + attr.ValueField + "' was not found on '" + candidate.Table + "'."));
                        }
                        if (attr.KeyFields != null)
                        {
                            for (int j = 0; j < attr.KeyFields.Count; j++)
                            {
                                var kf = attr.KeyFields[j];
                                string fieldName = !string.IsNullOrWhiteSpace(kf?.DimensionField) ? kf.DimensionField.Trim() : kf?.Name?.Trim();
                                if (string.IsNullOrEmpty(fieldName))
                                {
                                    issues.Add(new ValidationIssue(aPath + ".KeyFields[" + j + "]", "KeyField requires DimensionField (or Name)."));
                                }
                                else if (!tableFields.Contains(fieldName))
                                {
                                    issues.Add(new ValidationIssue(
                                        aPath + ".KeyFields[" + j + "]",
                                        "KeyField '" + fieldName + "' was not found on '" + candidate.Table + "'."));
                                }
                            }
                        }
                    }
                }
            }

            if (candidate.Hierarchies != null)
            {
                for (int i = 0; i < candidate.Hierarchies.Count; i++)
                {
                    var h = candidate.Hierarchies[i];
                    string hPath = "Hierarchies[" + i + "]";
                    if (h == null || string.IsNullOrWhiteSpace(h.Name))
                    {
                        issues.Add(new ValidationIssue(hPath + ".Name", "Dimension hierarchy requires a non-empty Name."));
                        continue;
                    }

                    if (h is AxDimensionAttributeHierarchy attrHier && attrHier.Levels != null)
                    {
                        for (int j = 0; j < attrHier.Levels.Count; j++)
                        {
                            var lvl = attrHier.Levels[j];
                            if (!string.IsNullOrWhiteSpace(lvl?.SourceAttribute) && !attrNames.Contains(lvl.SourceAttribute.Trim()))
                            {
                                issues.Add(new ValidationIssue(
                                    hPath + ".Levels[" + j + "].SourceAttribute",
                                    "Hierarchy level SourceAttribute '" + lvl.SourceAttribute + "' does not exist in Attributes."));
                            }
                        }
                    }
                    else if (h is AxDimensionParentChildHierarchy pcHier
                        && !string.IsNullOrWhiteSpace(pcHier.ParentAttribute)
                        && !attrNames.Contains(pcHier.ParentAttribute.Trim()))
                    {
                        issues.Add(new ValidationIssue(
                            hPath + ".ParentAttribute",
                            "ParentAttribute '" + pcHier.ParentAttribute + "' does not exist in Attributes."));
                    }
                }
            }

            return issues;
        }
    }
}
