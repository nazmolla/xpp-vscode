using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class ViewExtensionPatch
    {
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<ViewFieldPatchEntry> Fields { get; } = new List<ViewFieldPatchEntry>();
        public List<string> RemoveFields { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<string> RemoveRanges { get; } = new List<string>();
        public List<TableFieldGroupPatchEntry> FieldGroups { get; } = new List<TableFieldGroupPatchEntry>();
        public List<string> RemoveFieldGroups { get; } = new List<string>();
        public Dictionary<string, string> PropertyModifications { get; set; }
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxViewExtension"/> supporting <c>dataSources</c>, <c>fields</c>,
    /// <c>ranges</c>, <c>fieldGroups</c>, and <c>propertyModifications</c>.
    /// </summary>
    public sealed class ViewExtensionPatcher : IncrementalPatcherBase<AxViewExtension, ViewExtensionPatch>
    {
        private static readonly string[] CreateKeys = { "dataSources", "fields", "ranges", "fieldGroups", "propertyModifications" };
        private static readonly string[] UpdateKeys =
        {
            "dataSources", "removeDataSources",
            "fields", "removeFields",
            "ranges", "removeRanges",
            "fieldGroups", "removeFieldGroups",
            "propertyModifications"
        };

        private readonly IMetadataGraphMapper _graphMapper;

        public ViewExtensionPatcher(IMetadataGraphMapper graphMapper)
            : base(CreateKeys, UpdateKeys)
        {
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override PatchPlan<ViewExtensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxViewExtension current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new ViewExtensionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ViewExtensionPatch>(patch, errors, warnings);

            ReadRemovals(rawRequest, "removeDataSources", patch.RemoveDataSources, errors);
            ReadRemovals(rawRequest, "removeFields", patch.RemoveFields, errors);
            ReadRemovals(rawRequest, "removeRanges", patch.RemoveRanges, errors);
            ReadRemovals(rawRequest, "removeFieldGroups", patch.RemoveFieldGroups, errors);

            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            foreach (var ds in patch.DataSources)
            {
                if (string.IsNullOrWhiteSpace(ds.ParentDataSource))
                    errors.Add(new ValidationIssue("dataSources[" + ds.Name + "].parentDataSource", "AxViewExtension embedded data source '" + ds.Name + "' requires 'parentDataSource' naming an existing data source on the view."));
            }

            ViewIncrementalPatcher.ParseViewFields(rawRequest, "fields", patch.Fields, errors);
            ViewIncrementalPatcher.ParseViewRanges(rawRequest, "ranges", patch.Ranges, errors);
            foreach (var r in patch.Ranges)
            {
                if (string.IsNullOrWhiteSpace(r.DataSource))
                    errors.Add(new ValidationIssue("ranges.dataSource", "AxViewExtension range '" + (r.Name ?? r.Field) + "' requires 'dataSource' (or 'parent') naming the target data source."));
            }

            var fgObjs = PatchJsonReader.ReadObjectArray(rawRequest, "fieldGroups", "fieldGroups", errors);
            if (fgObjs != null)
            {
                for (int i = 0; i < fgObjs.Count; i++)
                {
                    var d = fgObjs[i];
                    string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        errors.Add(new ValidationIssue("fieldGroups[" + i + "].name", "Field group 'name' is required."));
                        continue;
                    }
                    var fg = new TableFieldGroupPatchEntry { Name = name, Label = PatchJsonReader.ReadString(d, "label", "Label") };
                    var fList = PatchJsonReader.ReadStringArray(d, "fields", "fieldGroups[" + i + "].fields", errors);
                    if (fList != null) fg.Fields.AddRange(fList.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                    patch.FieldGroups.Add(fg);
                }
            }

            patch.PropertyModifications = PatchJsonReader.ReadStringDictionary(rawRequest, "propertyModifications", "root", errors);

            return new PatchPlan<ViewExtensionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxViewExtension target, ViewExtensionPatch patch)
        {
            var report = new List<string>();

            foreach (string rds in patch.RemoveDataSources)
            {
                var hit = target.DataSources.FirstOrDefault(d => string.Equals(d.Name, rds, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.DataSources.Remove(hit.Name))
                    report.Add("Data source removed: " + hit.Name);
            }

            foreach (var ds in patch.DataSources)
            {
                var prev = target.DataSources.FirstOrDefault(d => string.Equals(d.Name, ds.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.DataSources.Remove(prev.Name);
                var embedded = QueryMetadataBuilder.BuildEmbeddedDataSource(ds);
                target.DataSources.Add(new AxQueryExtensionEmbeddedDataSource
                {
                    DataSource = embedded,
                    Name = ds.Name,
                    Parent = ds.ParentDataSource
                });
                report.Add("Embedded data source added: " + ds.Name + " under " + ds.ParentDataSource);
            }

            foreach (string rf in patch.RemoveFields)
            {
                var hit = target.Fields.FirstOrDefault(f => string.Equals(f.Name, rf, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Fields.Remove(hit.Name))
                    report.Add("View extension field removed: " + hit.Name);
            }

            foreach (var vf in patch.Fields)
            {
                var prev = target.Fields.FirstOrDefault(f => string.Equals(f.Name, vf.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Fields.Remove(prev.Name);
                target.Fields.Add(ViewIncrementalPatcher.InstantiateViewField(vf, _graphMapper));
                report.Add("View extension field added: " + vf.Name);
            }

            foreach (string rr in patch.RemoveRanges)
            {
                var hit = target.Ranges.FirstOrDefault(r => string.Equals(r.Name, rr, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Ranges.Remove(hit.Name))
                    report.Add("Range removed: " + hit.Name);
            }

            foreach (var r in patch.Ranges)
            {
                string rName = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : r.Field;
                var prev = target.Ranges.FirstOrDefault(x => string.Equals(x.Name, rName, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Ranges.Remove(prev.Name);
                var axRange = new AxQuerySimpleDataSourceRange { Name = rName, Field = r.Field };
                if (r.Value != null) axRange.Value = r.Value;
                target.Ranges.Add(new AxQueryExtensionQueryDataSourceRange
                {
                    QueryDataSourceRange = axRange,
                    Name = rName,
                    Parent = r.DataSource
                });
                report.Add("Range added: " + rName + " on " + r.DataSource);
            }

            foreach (string rfg in patch.RemoveFieldGroups)
            {
                var hit = target.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, rfg, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.FieldGroups.Remove(hit.Name))
                    report.Add("Field group removed: " + hit.Name);
            }

            foreach (var fg in patch.FieldGroups)
            {
                var prev = target.FieldGroups.FirstOrDefault(g => string.Equals(g.Name, fg.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.FieldGroups.Remove(prev.Name);
                var axFg = new AxTableFieldGroup { Name = fg.Name };
                if (!string.IsNullOrEmpty(fg.Label)) axFg.Label = fg.Label;
                foreach (string fn in fg.Fields)
                    axFg.Fields.Add(new AxTableFieldGroupField { Name = fn, DataField = fn });
                target.FieldGroups.Add(axFg);
                report.Add("Field group added: " + fg.Name);
            }

            if (patch.PropertyModifications != null)
            {
                foreach (var kv in patch.PropertyModifications)
                {
                    var existing = target.PropertyModifications.FirstOrDefault(m => string.Equals(m.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (existing != null) existing.Value = kv.Value;
                    else target.PropertyModifications.Add(new AxPropertyModification { Name = kv.Key, Value = kv.Value });
                }
            }

            return report;
        }

        private static void ReadRemovals(IReadOnlyDictionary<string, object> req, string key, List<string> target, List<ValidationIssue> errors)
        {
            var arr = PatchJsonReader.ReadStringArray(req, key, key, errors);
            if (arr == null) return;
            foreach (string s in arr)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    target.Add(s.Trim());
            }
        }
    }

    /// <summary>
    /// Extension rule set for <see cref="AxViewExtension"/> validating base <see cref="AxView"/> + existing
    /// <c>ViewExtensions</c> and <see cref="ExtensionModificationCatalog"/>.
    /// </summary>
    public sealed class ViewExtensionRuleSet : IExtensionRuleSet<AxViewExtension, AxView>
    {
        private readonly ExtensionModificationCatalog _catalog;

        private readonly IComputedFieldRules _computedFields;

        public ViewExtensionRuleSet(IComputedFieldRules computedFields, ExtensionModificationCatalog catalog = null)
        {
            _computedFields = computedFields ?? throw new ArgumentNullException(nameof(computedFields));
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        /// <summary>The computed column of an extension field: a static method of a class ('Class::method') or of the base view.</summary>
        internal static ComputedColumnReference ComputedColumn(AxView baseView, AxViewFieldComputed comp) => new ComputedColumnReference
        {
            IsEntity = false,
            IsExtension = true,
            ElementName = baseView.Name,
            FieldName = comp.Name,
            Path = "Fields[" + comp.Name + "]." + (string.IsNullOrWhiteSpace(comp.ViewMethod) ? "Method" : "ViewMethod"),
            Method = !string.IsNullOrWhiteSpace(comp.ViewMethod) ? comp.ViewMethod : comp.Method,
            ElementMethods = baseView.Methods,
        };

        public string ExtensionObjectType => "AxViewExtension";
        public string BaseObjectType => "AxView";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxViewExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxViewExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxViewExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxViewExtension name must be '<BaseView>.<Suffix>' (e.g. 'CustTableCube.MyExtension')."));
                return issues;
            }

            AxView baseView = provider?.Views?.Read(baseName);
            if (baseView == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxView '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseView, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxViewExtension candidate, AxView baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            var dsTables = DataModelReferenceLookup.CollectQueryDataSourcesMap(baseElement.ViewMetadata?.DataSources);
            if (!string.IsNullOrWhiteSpace(baseElement.Query))
            {
                foreach (var kv in DataModelReferenceLookup.CollectQueryElementDataSourcesMap(provider, baseElement.Query))
                    if (!dsTables.ContainsKey(kv.Key)) dsTables[kv.Key] = kv.Value;
            }

            var takenFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in baseElement.Fields ?? Enumerable.Empty<AxViewField>())
                if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "base view '" + baseElement.Name + "'";

            var takenDataSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dsName in dsTables.Keys)
                takenDataSources[dsName] = "base view '" + baseElement.Name + "'";

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.ViewExtensions.GetPrimaryKeys(), baseElement.Name))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var other = provider.ViewExtensions.Read(extKey);
                if (other == null) continue;

                DataModelReferenceLookup.MergeExtensionDataSources(other.DataSources, dsTables);
                foreach (var d in other.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
                {
                    if (d?.DataSource != null && !string.IsNullOrEmpty(d.DataSource.Name))
                        takenDataSources[d.DataSource.Name] = "extension '" + extKey + "'";
                }
                foreach (var f in other.Fields ?? Enumerable.Empty<AxViewField>())
                    if (f != null && !string.IsNullOrEmpty(f.Name)) takenFields[f.Name] = "extension '" + extKey + "'";
            }

            // Validate embedded dataSources added by candidate
            foreach (var eds in candidate.DataSources ?? Enumerable.Empty<AxQueryExtensionEmbeddedDataSource>())
            {
                if (eds?.DataSource == null) continue;
                string dsName = eds.DataSource.Name ?? eds.Name;
                if (takenDataSources.TryGetValue(dsName, out string dsOwner))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "]", "DataSource '" + dsName + "' already exists on " + dsOwner + "."));

                if (string.IsNullOrWhiteSpace(eds.Parent) || !dsTables.ContainsKey(eds.Parent))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Parent", "Parent data source '" + eds.Parent + "' not found on view '" + baseElement.Name + "' or its extensions."));

                if (string.IsNullOrWhiteSpace(eds.DataSource.Table) || !DataModelReferenceLookup.QuerySourceExists(provider, eds.DataSource.Table))
                    issues.Add(new ValidationIssue("DataSources[" + dsName + "].Table", "Table '" + eds.DataSource.Table + "' not found."));
                else
                    DataModelReferenceLookup.MergeExtensionDataSources(new[] { eds }, dsTables);
            }

            // Validate fields added by candidate
            foreach (var f in candidate.Fields ?? Enumerable.Empty<AxViewField>())
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Name)) continue;
                if (takenFields.TryGetValue(f.Name, out string owner))
                {
                    issues.Add(new ValidationIssue("Fields[" + f.Name + "]", "Field '" + f.Name + "' already exists on " + owner + "."));
                    continue;
                }

                if (f is AxViewFieldBound bound)
                {
                    if (string.IsNullOrWhiteSpace(bound.DataSource) || !dsTables.TryGetValue(bound.DataSource, out string dsTbl))
                    {
                        issues.Add(new ValidationIssue("Fields[" + f.Name + "].DataSource", "DataSource '" + bound.DataSource + "' not found on view '" + baseElement.Name + "' or its extensions."));
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(bound.DataField)
                        || !DataModelReferenceLookup.TableOrViewHasField(provider, dsTbl, bound.DataField, out _))
                    {
                        issues.Add(new ValidationIssue("Fields[" + f.Name + "].DataField", "DataField '" + bound.DataField + "' not found on '" + dsTbl + "' or its extensions."));
                    }
                }
                else if (f is AxViewFieldComputed comp)
                {
                    issues.AddRange(_computedFields.CheckComputedColumn(provider, ComputedColumn(baseElement, comp)).Errors);
                }
            }

            // Validate ranges
            foreach (var r in candidate.Ranges ?? Enumerable.Empty<AxQueryExtensionQueryDataSourceRange>())
            {
                if (r?.QueryDataSourceRange == null) continue;
                string rName = r.Name ?? r.QueryDataSourceRange.Name;
                if (string.IsNullOrWhiteSpace(r.Parent) || !dsTables.TryGetValue(r.Parent, out string pTable))
                {
                    issues.Add(new ValidationIssue("Ranges[" + rName + "].Parent", "Parent data source '" + r.Parent + "' not found on view '" + baseElement.Name + "' or its extensions."));
                    continue;
                }
                string fld = r.QueryDataSourceRange.Field;
                if (!string.IsNullOrWhiteSpace(fld) && !DataModelReferenceLookup.TableOrViewHasField(provider, pTable, fld, out _))
                    issues.Add(new ValidationIssue("Ranges[" + rName + "].Field", "Range field '" + fld + "' not found on '" + pTable + "' or its extensions."));
            }

            // Validate allowed PropertyModifications & FieldModifications
            var allowedRoot = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod != null && !string.IsNullOrWhiteSpace(mod.Name) && !allowedRoot.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by AxViewExtension.",
                        allowedValues: allowedRoot.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }

            var allowedFieldMods = new HashSet<string>(_catalog.ViewFieldModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var fm in candidate.FieldModifications ?? Enumerable.Empty<AxExtensionModification>())
            {
                if (fm == null || string.IsNullOrWhiteSpace(fm.Name)) continue;
                if (!takenFields.ContainsKey(fm.Name))
                {
                    issues.Add(new ValidationIssue("FieldModifications[" + fm.Name + "]", "Field '" + fm.Name + "' not found on view '" + baseElement.Name + "' or its extensions."));
                    continue;
                }
                foreach (var pm in fm.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
                {
                    if (pm != null && !string.IsNullOrWhiteSpace(pm.Name) && !allowedFieldMods.Contains(pm.Name))
                    {
                        issues.Add(new ValidationIssue(
                            "FieldModifications[" + fm.Name + "]." + pm.Name,
                            "Field property '" + pm.Name + "' cannot be modified by AxViewExtension.",
                            allowedValues: allowedFieldMods.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                }
            }

            return issues;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxViewExtension"/> (<c>IMetadataProvider.ViewExtensions</c>).
    /// </summary>
    public sealed class AxViewExtensionHandler : ElementHandler<AxViewExtension>
    {
        private readonly IComputedFieldRules _computedFields;
        private readonly IReadOutputWriter _readOutput;
        private readonly IDataModelReadShapes _readShapes;

        public AxViewExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IComputedFieldRules computedFields,
            IReadOutputWriter readOutput,
            IDataModelReadShapes readShapes,
            ExtensionModificationCatalog extensionCatalog = null,
            ViewExtensionPatcher patcher = null,
            ViewExtensionRuleSet ruleSet = null,
            IElementTemplate<AxViewExtension> template = null)
            : base(
                "AxViewExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxViewExtension>("AxViewExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new ViewExtensionPatcher(graphMapper),
                extensionRules: ruleSet ?? new ViewExtensionRuleSet(computedFields, extensionCatalog))
        {
            _computedFields = computedFields ?? throw new ArgumentNullException(nameof(computedFields));
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
            _readShapes = readShapes ?? throw new ArgumentNullException(nameof(readShapes));
        }

        protected override void OnAfterCommit(AxViewExtension committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (!DataModelReferenceLookup.TrySplitExtensionName(committed.Name, out string baseName, out _)) return;
            AxView baseView;
            try { baseView = provider.Views.Read(baseName); } catch { baseView = null; }
            if (baseView == null) return;
            foreach (var comp in (committed.Fields ?? Enumerable.Empty<AxViewField>()).OfType<AxViewFieldComputed>())
                foreach (string w in _computedFields.CheckComputedColumn(provider, ViewExtensionRuleSet.ComputedColumn(baseView, comp)).Warnings)
                    reportLines.Add("WARNING: " + w);
        }

        protected override void EnrichReadResult(AxViewExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
            _readOutput.AddReadArray(result, "fields", _readShapes.ViewFieldsForRead(element.Fields));
        }
    }
}
