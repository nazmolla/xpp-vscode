using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class CompositeEntityRefPatchNode
    {
        public string Name { get; set; }
        public string DataEntity { get; set; }
        public string Relation { get; set; }
        public List<CompositeEntityRefPatchNode> EmbeddedDataEntities { get; } = new List<CompositeEntityRefPatchNode>();
    }

    public sealed class CompositeEntityPatch
    {
        public List<CompositeEntityRefPatchNode> RootDataEntities { get; } = new List<CompositeEntityRefPatchNode>();
        public List<string> RemoveRootDataEntities { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxCompositeDataEntityView"/> supporting <c>rootDataEntities</c>
    /// (with nested <c>embeddedDataEntities</c>) and <c>removeRootDataEntities</c>.
    /// </summary>
    public sealed class CompositeEntityPatcher : IncrementalPatcherBase<AxCompositeDataEntityView, CompositeEntityPatch>
    {
        private static readonly string[] CreateKeys = { "rootDataEntities" };
        private static readonly string[] UpdateKeys = { "rootDataEntities", "removeRootDataEntities" };

        public CompositeEntityPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<CompositeEntityPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxCompositeDataEntityView current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new CompositeEntityPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<CompositeEntityPatch>(patch, errors, warnings);

            var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeRootDataEntities", "removeRootDataEntities", errors);
            if (removals != null)
                patch.RemoveRootDataEntities.AddRange(removals.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            var rootObjs = PatchJsonReader.ReadObjectArray(rawRequest, "rootDataEntities", "rootDataEntities", errors);
            if (rootObjs != null)
            {
                for (int i = 0; i < rootObjs.Count; i++)
                {
                    var node = ParseNode(rootObjs[i], "rootDataEntities[" + i + "]", isEmbedded: false, errors);
                    if (node != null) patch.RootDataEntities.Add(node);
                }
            }

            return new PatchPlan<CompositeEntityPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxCompositeDataEntityView target, CompositeEntityPatch patch)
        {
            var report = new List<string>();

            foreach (string rm in patch.RemoveRootDataEntities)
            {
                var hit = target.RootDataEntities.FirstOrDefault(r => string.Equals(r.Name, rm, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.RootDataEntities.Remove(hit.Name))
                    report.Add("Root data entity reference removed: " + hit.Name);
            }

            foreach (var root in patch.RootDataEntities)
            {
                var prev = target.RootDataEntities.FirstOrDefault(r => string.Equals(r.Name, root.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.RootDataEntities.Remove(prev.Name);
                var axRoot = new AxDataEntityViewReferenceRoot
                {
                    Name = root.Name,
                    DataEntity = root.DataEntity
                };
                PopulateEmbedded(axRoot, root.EmbeddedDataEntities);
                target.RootDataEntities.Add(axRoot);
                report.Add("Root data entity reference set: " + root.Name + " (" + root.DataEntity + ")");
            }

            return report;
        }

        private static void PopulateEmbedded(AxDataEntityViewReference parent, List<CompositeEntityRefPatchNode> children)
        {
            foreach (var child in children)
            {
                var axEmb = new AxDataEntityViewReferenceEmbedded
                {
                    Name = child.Name,
                    DataEntity = child.DataEntity,
                    Relation = child.Relation
                };
                PopulateEmbedded(axEmb, child.EmbeddedDataEntities);
                parent.EmbeddedDataEntities.Add(axEmb);
            }
        }

        private static CompositeEntityRefPatchNode ParseNode(
            IReadOnlyDictionary<string, object> d,
            string path,
            bool isEmbedded,
            List<ValidationIssue> errors)
        {
            string entity = PatchJsonReader.ReadString(d, "dataEntity", "DataEntity")?.Trim();
            string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? entity;
            string rel = PatchJsonReader.ReadString(d, "relation", "Relation")?.Trim();

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(entity))
            {
                errors.Add(new ValidationIssue(path, "Composite data entity reference requires 'name' and 'dataEntity'."));
                return null;
            }
            if (isEmbedded && string.IsNullOrWhiteSpace(rel))
            {
                errors.Add(new ValidationIssue(path + ".relation", "Embedded data entity reference '" + name + "' requires 'relation'."));
                return null;
            }

            var node = new CompositeEntityRefPatchNode
            {
                Name = name,
                DataEntity = entity,
                Relation = rel
            };

            var embObjs = PatchJsonReader.ReadObjectArray(d, "embeddedDataEntities", path + ".embeddedDataEntities", errors);
            if (embObjs != null)
            {
                for (int i = 0; i < embObjs.Count; i++)
                {
                    var child = ParseNode(embObjs[i], path + ".embeddedDataEntities[" + i + "]", isEmbedded: true, errors);
                    if (child != null) node.EmbeddedDataEntities.Add(child);
                }
            }

            return node;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxCompositeDataEntityView"/> (<c>IMetadataProvider.CompositeDataEntityViews</c>).
    /// </summary>
    public sealed class AxCompositeDataEntityViewHandler : ElementHandler<AxCompositeDataEntityView>
    {
        public AxCompositeDataEntityViewHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            CompositeEntityPatcher patcher = null,
            IElementTemplate<AxCompositeDataEntityView> template = null)
            : base(
                "AxCompositeDataEntityView",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxCompositeDataEntityView>("AxCompositeDataEntityView"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new CompositeEntityPatcher())
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxCompositeDataEntityView candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            // None of the 66 standard composite entities sets these: a composite is imported/exported by data management as one
            // XML document through its member entities, and OData does not serve composite entities.
            if (candidate.IsPublic == NoYes.Yes)
                issues.Add(new ValidationIssue("IsPublic", "IsPublic=Yes is not used on composite entities (0 of 66 standard composites): OData does not "
                    + "serve composite entities. Leave IsPublic at No and make the member data entities public instead."));
            if (candidate.DataManagementEnabled == NoYes.Yes)
                issues.Add(new ValidationIssue("DataManagementEnabled", "DataManagementEnabled=Yes is not used on composite entities (0 of 66 standard composites): "
                    + "data management imports and exports a composite through its member entities, which must be DataManagementEnabled with their own "
                    + "staging tables. Leave it at No here and enable data management on the member data entities."));

            var roots = (candidate.RootDataEntities ?? Enumerable.Empty<AxDataEntityViewReferenceRoot>()).ToList();
            if (roots.Count > 1)
                issues.Add(new ValidationIssue("RootDataEntities", "AxCompositeDataEntityView allows at most one root data entity reference (found " + roots.Count + ")."));

            for (int i = 0; i < roots.Count; i++)
                ValidateReferenceRecursive(roots[i], parentRef: null, "RootDataEntities[" + i + "]", provider, issues);

            return issues;
        }

        private static void ValidateReferenceRecursive(
            AxDataEntityViewReference node,
            AxDataEntityViewReference parentRef,
            string path,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (node == null) return;

            if (string.IsNullOrWhiteSpace(node.Name))
                issues.Add(new ValidationIssue(path + ".Name", "Data entity reference Name is required."));

            if (string.IsNullOrWhiteSpace(node.DataEntity) || !provider.DataEntityViews.Exists(node.DataEntity))
            {
                issues.Add(new ValidationIssue(path + ".DataEntity", "AxDataEntityView '" + node.DataEntity + "' not found."));
                return;
            }

            if (parentRef != null && node is AxDataEntityViewReferenceEmbedded embedded)
            {
                if (string.IsNullOrWhiteSpace(embedded.Relation))
                {
                    issues.Add(new ValidationIssue(
                        path + ".Relation",
                        "Embedded reference '" + embedded.Name + "' requires Relation naming a relation on '" + embedded.DataEntity + "' pointing to '" + parentRef.DataEntity + "'."));
                }
                else
                {
                    var allRels = GetEffectiveEntityRelations(provider, embedded.DataEntity).ToList();
                    var matched = allRels.FirstOrDefault(r => string.Equals(r.Name, embedded.Relation, StringComparison.OrdinalIgnoreCase));
                    var validRelNames = allRels
                        .Where(r => string.Equals(r.RelatedDataEntity, parentRef.DataEntity, StringComparison.OrdinalIgnoreCase))
                        .Select(r => r.Name)
                        .ToList();

                    if (matched == null)
                    {
                        issues.Add(new ValidationIssue(
                            path + ".Relation",
                            "Relation '" + embedded.Relation + "' not found on entity '" + embedded.DataEntity + "' (including extensions).",
                            allowedValues: validRelNames));
                    }
                    else if (!string.Equals(matched.RelatedDataEntity, parentRef.DataEntity, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new ValidationIssue(
                            path + ".Relation",
                            "Relation '" + matched.Name + "' on '" + embedded.DataEntity + "' points to '" + matched.RelatedDataEntity
                            + "' rather than parent entity '" + parentRef.DataEntity + "'.",
                            allowedValues: validRelNames));
                    }
                }
            }

            if (node.EmbeddedDataEntities != null)
            {
                for (int i = 0; i < node.EmbeddedDataEntities.Count; i++)
                    ValidateReferenceRecursive(node.EmbeddedDataEntities[i], node, path + ".EmbeddedDataEntities[" + i + "]", provider, issues);
            }
        }

        private static IEnumerable<AxDataEntityViewRelation> GetEffectiveEntityRelations(IMetadataProvider provider, string entityName)
        {
            var entity = provider.DataEntityViews.Read(entityName);
            if (entity?.Relations != null)
            {
                foreach (var r in entity.Relations)
                    if (r != null) yield return r;
            }

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.DataEntityViewExtensions.GetPrimaryKeys(), entityName))
            {
                var ext = provider.DataEntityViewExtensions.Read(extKey);
                if (ext?.Relations == null) continue;
                foreach (var r in ext.Relations)
                    if (r != null) yield return r;
            }
        }
    }
}
