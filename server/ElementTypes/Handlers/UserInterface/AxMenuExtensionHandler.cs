using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class MenuExtensionPatch
    {
        public List<MenuElementPatchNode> MenuElements { get; } = new List<MenuElementPatchNode>();
        public List<string> RemoveMenuElements { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxMenuExtension"/> supporting <c>menuElements</c> (all 5 <see cref="AxMenuElement"/>
    /// subtypes, nesting inside same-extension submenus, and <c>parent</c>/<c>position</c>/<c>previousSibling</c> anchoring)
    /// and <c>removeMenuElements</c>.
    /// </summary>
    public sealed class MenuExtensionPatcher : IncrementalPatcherBase<AxMenuExtension, MenuExtensionPatch>
    {
        private static readonly string[] CreateKeys = { "menuElements" };
        private static readonly string[] UpdateKeys = { "menuElements", "removeMenuElements" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;

        public MenuExtensionPatcher(Func<IMetadataProvider> providerAccessor, IMetadataGraphMapper graphMapper)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override PatchPlan<MenuExtensionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxMenuExtension current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new MenuExtensionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<MenuExtensionPatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeMenuElements", "removeMenuElements", errors);
            if (removals != null)
                patch.RemoveMenuElements.AddRange(removals.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            MenuIncrementalPatcher.ParseMenuElementNodes(rawRequest, "menuElements", "menuElements", patch.MenuElements, provider, errors);
            MenuIncrementalPatcher.RejectDuplicateNames(patch.MenuElements, "menuElements", errors);

            return new PatchPlan<MenuExtensionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxMenuExtension target, MenuExtensionPatch patch)
        {
            var report = new List<string>();

            foreach (string rm in patch.RemoveMenuElements)
            {
                if (RemoveExtensionElement(target, rm))
                    report.Add("Menu extension element removed: " + rm);
            }

            var ownSubmenus = new Dictionary<string, AxMenuElementSubMenu>(StringComparer.OrdinalIgnoreCase);
            CollectOwnSubmenus(target, ownSubmenus);

            foreach (var node in patch.MenuElements)
            {
                if (!string.IsNullOrWhiteSpace(node.Parent) && ownSubmenus.TryGetValue(node.Parent, out var parentSub))
                {
                    // Nesting inside a submenu defined by THIS extension (same rule as AxFormExtension containers).
                    AxMenuElementSubMenu movedTopSub = null;
                    var existingTop = target.Elements.FirstOrDefault(x => string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase));
                    if (existingTop != null)
                    {
                        movedTopSub = existingTop.MenuElement as AxMenuElementSubMenu;
                        target.Elements.Remove(existingTop);
                    }

                    var appliedNested = MenuIncrementalPatcher.ApplyOrMergeMenuElementInCollection(
                        parentSub.Elements,
                        node,
                        _graphMapper,
                        node.ElementKind == "SubMenu" ? movedTopSub : null);

                    if (appliedNested is AxMenuElementSubMenu nestedSub)
                        IndexSubmenusRecursive(nestedSub, ownSubmenus);

                    report.Add("Menu element nested in " + parentSub.Name + ": " + appliedNested.Name);
                }
                else
                {
                    var existingWrapper = target.Elements.FirstOrDefault(x => string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase));
                    if (node.ElementKind == "SubMenu" && existingWrapper?.MenuElement is AxMenuElementSubMenu existingTopSub)
                    {
                        MenuIncrementalPatcher.MutateSubMenuInPlace(existingTopSub, node, _graphMapper);
                        if (node.Parent != null)
                            existingWrapper.Parent = node.Parent;
                        if (node.ExplicitPlacement)
                        {
                            var updatedPos = string.Equals(node.Position, "after", StringComparison.OrdinalIgnoreCase)
                                ? ExtensionItemPositionType.AfterItem
                                : string.Equals(node.Position, "begin", StringComparison.OrdinalIgnoreCase)
                                    ? ExtensionItemPositionType.Begin
                                    : ExtensionItemPositionType.End;
                            existingWrapper.PositionType = updatedPos;
                            existingWrapper.PreviousSibling = updatedPos == ExtensionItemPositionType.AfterItem ? (node.PreviousSibling ?? "") : "";
                        }
                        IndexSubmenusRecursive(existingTopSub, ownSubmenus);
                        report.Add("Menu extension submenu updated in place: " + existingTopSub.Name);
                    }
                    else if (node.ElementKind == "SubMenu"
                        && string.IsNullOrWhiteSpace(node.Parent)
                        && existingWrapper == null
                        && ownSubmenus.TryGetValue(node.Name, out var existingNestedOwnSub))
                    {
                        MenuIncrementalPatcher.MutateSubMenuInPlace(existingNestedOwnSub, node, _graphMapper);
                        if (node.ExplicitPlacement && FindSubMenuOwnerCollection(target, existingNestedOwnSub.Name) is var ownerCol && ownerCol != null)
                            MenuIncrementalPatcher.PlaceInMenuCollection(ownerCol, existingNestedOwnSub, node.Position, node.PreviousSibling);
                        IndexSubmenusRecursive(existingNestedOwnSub, ownSubmenus);
                        report.Add("Menu extension nested submenu updated in place: " + existingNestedOwnSub.Name);
                    }
                    else
                    {
                        var axEl = MenuIncrementalPatcher.InstantiateMenuElement(node, _graphMapper);
                        if (axEl is AxMenuElementSubMenu newSub)
                            IndexSubmenusRecursive(newSub, ownSubmenus);

                        var pos = string.Equals(node.Position, "after", StringComparison.OrdinalIgnoreCase)
                            ? ExtensionItemPositionType.AfterItem
                            : string.Equals(node.Position, "begin", StringComparison.OrdinalIgnoreCase)
                                ? ExtensionItemPositionType.Begin
                                : ExtensionItemPositionType.End;

                        RemoveTopLevel(target, node.Name);
                        var wrapper = new AxMenuExtensionElement
                        {
                            MenuElement = axEl,
                            Name = axEl.Name,
                            Parent = node.Parent ?? "",
                            PositionType = pos,
                            PreviousSibling = pos == ExtensionItemPositionType.AfterItem ? (node.PreviousSibling ?? "") : ""
                        };
                        target.Elements.Add(wrapper);
                        report.Add("Menu extension element added: " + axEl.Name + " (" + pos + ")");
                    }
                }
            }

            return report;
        }

        private static Microsoft.Dynamics.AX.Metadata.Core.Collections.KeyedObjectCollection<AxMenuElement> FindSubMenuOwnerCollection(
            AxMenuExtension ext,
            string subMenuName)
        {
            foreach (var top in ext.Elements)
            {
                if (top?.MenuElement is AxMenuElementSubMenu rootSub)
                {
                    var found = Search(rootSub);
                    if (found != null) return found;
                }
            }
            return null;

            Microsoft.Dynamics.AX.Metadata.Core.Collections.KeyedObjectCollection<AxMenuElement> Search(AxMenuElementSubMenu cur)
            {
                foreach (var child in cur.Elements.OfType<AxMenuElementSubMenu>())
                {
                    if (string.Equals(child.Name, subMenuName, StringComparison.OrdinalIgnoreCase))
                        return cur.Elements;
                    var deeper = Search(child);
                    if (deeper != null) return deeper;
                }
                return null;
            }
        }

        private static void CollectOwnSubmenus(AxMenuExtension ext, Dictionary<string, AxMenuElementSubMenu> map)
        {
            foreach (var top in ext.Elements)
            {
                if (top?.MenuElement is AxMenuElementSubMenu sub)
                    IndexSubmenusRecursive(sub, map);
            }
        }

        private static void IndexSubmenusRecursive(AxMenuElementSubMenu sub, Dictionary<string, AxMenuElementSubMenu> map)
        {
            if (sub == null || string.IsNullOrEmpty(sub.Name)) return;
            map[sub.Name] = sub;
            foreach (var child in sub.Elements.OfType<AxMenuElementSubMenu>())
                IndexSubmenusRecursive(child, map);
        }

        private static void RemoveTopLevel(AxMenuExtension ext, string name)
        {
            var existing = ext.Elements.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) ext.Elements.Remove(existing);
        }

        private static bool RemoveExtensionElement(AxMenuExtension ext, string name)
        {
            var top = ext.Elements.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (top != null) return ext.Elements.Remove(top);

            foreach (var item in ext.Elements)
            {
                if (item?.MenuElement is AxMenuElementSubMenu sub && RemoveFromSubmenu(sub, name))
                    return true;
            }
            return false;

            bool RemoveFromSubmenu(AxMenuElementSubMenu sm, string targetName)
            {
                var hit = sm.Elements.FirstOrDefault(e => string.Equals(e.Name, targetName, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return sm.Elements.Remove(hit);
                foreach (var child in sm.Elements.OfType<AxMenuElementSubMenu>())
                    if (RemoveFromSubmenu(child, targetName)) return true;
                return false;
            }
        }
    }

    /// <summary>
    /// Extension rule set for <see cref="AxMenuExtension"/> validating placement (<c>Parent</c>, <c>PositionType</c>,
    /// <c>PreviousSibling</c>) against base <see cref="AxMenu"/> + existing <c>MenuExtensions</c> and
    /// <see cref="ExtensionModificationCatalog"/> modifications.
    /// </summary>
    public sealed class MenuExtensionRuleSet : IExtensionRuleSet<AxMenuExtension, AxMenu>
    {
        private readonly ExtensionModificationCatalog _catalog;

        public MenuExtensionRuleSet(ExtensionModificationCatalog catalog = null)
        {
            _catalog = catalog ?? new ExtensionModificationCatalog();
        }

        public string ExtensionObjectType => "AxMenuExtension";
        public string BaseObjectType => "AxMenu";
        public IReadOnlyCollection<string> AllowedPropertyModifications => _catalog.GetAllowedRootModifications("AxMenuExtension");

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxMenuExtension candidate, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null)
            {
                issues.Add(new ValidationIssue("objectName", "AxMenuExtension candidate cannot be null."));
                return issues;
            }

            if (!DataModelReferenceLookup.TrySplitExtensionName(candidate.Name, out string baseName, out _))
            {
                issues.Add(new ValidationIssue("objectName", "AxMenuExtension name must be '<BaseMenu>.<Suffix>' (e.g. 'AccountsReceivable.MyExtension')."));
                return issues;
            }

            AxMenu baseMenu = provider?.Menus?.Read(baseName);
            if (baseMenu == null)
            {
                issues.Add(new ValidationIssue("objectName", "Base AxMenu '" + baseName + "' not found."));
                return issues;
            }

            return ValidateExtension(candidate, baseMenu, provider);
        }

        public IReadOnlyList<ValidationIssue> ValidateExtension(AxMenuExtension candidate, AxMenu baseElement, IMetadataProvider provider)
        {
            var issues = new List<ValidationIssue>();
            if (candidate == null || baseElement == null || provider == null)
                return issues;

            // Map every container ("" for root menu, or SubMenu/MenuReference name) -> direct child element names
            // across base AxMenu + all OTHER MenuExtensions.
            var childrenByContainer = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [""] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            };

            IndexBaseMenuTree(baseElement.Elements, "", childrenByContainer);

            foreach (string extKey in DataModelReferenceLookup.GetExtensionKeys(provider.MenuExtensions.GetPrimaryKeys(), baseElement.Name))
            {
                if (string.Equals(extKey, candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var other = provider.MenuExtensions.Read(extKey);
                if (other?.Elements == null) continue;
                foreach (var extEl in other.Elements)
                {
                    if (extEl?.MenuElement == null) continue;
                    string parentKey = extEl.Parent ?? "";
                    if (!childrenByContainer.TryGetValue(parentKey, out var sibs))
                        childrenByContainer[parentKey] = sibs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    sibs.Add(extEl.MenuElement.Name);
                    if (extEl.MenuElement is AxMenuElementSubMenu sub)
                        IndexSubmenu(sub, childrenByContainer);
                }
            }

            foreach (var extEl in candidate.Elements ?? Enumerable.Empty<AxMenuExtensionElement>())
            {
                if (extEl?.MenuElement == null) continue;
                string elName = extEl.MenuElement.Name ?? extEl.Name;
                string ePath = "Elements[" + elName + "]";
                string parentKey = extEl.Parent ?? "";

                if (!string.IsNullOrEmpty(parentKey) && !childrenByContainer.ContainsKey(parentKey))
                {
                    var knownSubmenus = childrenByContainer.Keys.Where(k => k.Length > 0).OrderBy(k => k, StringComparer.Ordinal).ToList();
                    issues.Add(new ValidationIssue(
                        ePath + ".Parent",
                        "Parent submenu '" + parentKey + "' not found on menu '" + baseElement.Name + "' or its extensions.",
                        allowedValues: knownSubmenus));
                }
                else if (extEl.PositionType == ExtensionItemPositionType.AfterItem)
                {
                    if (string.IsNullOrWhiteSpace(extEl.PreviousSibling))
                    {
                        issues.Add(new ValidationIssue(ePath + ".PreviousSibling", "AfterItem position requires PreviousSibling."));
                    }
                    else if (childrenByContainer.TryGetValue(parentKey, out var sibs) && !sibs.Contains(extEl.PreviousSibling))
                    {
                        issues.Add(new ValidationIssue(
                            ePath + ".PreviousSibling",
                            "PreviousSibling '" + extEl.PreviousSibling + "' is not a direct child of '"
                            + (string.IsNullOrEmpty(parentKey) ? baseElement.Name : parentKey) + "'."));
                    }
                }

                // Register this item into childrenByContainer so subsequent items in the same extension can anchor after it!
                if (!childrenByContainer.TryGetValue(parentKey, out var ownSibs))
                    childrenByContainer[parentKey] = ownSibs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(elName))
                    ownSibs.Add(elName);
                if (extEl.MenuElement is AxMenuElementSubMenu addedSub)
                    IndexSubmenu(addedSub, childrenByContainer);

                AxMenuHandler.ValidateMenuElementsTree(new[] { extEl.MenuElement }, baseElement.Name, ePath, provider, issues);
            }

            var allowed = new HashSet<string>(AllowedPropertyModifications, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in candidate.PropertyModifications ?? Enumerable.Empty<AxPropertyModification>())
            {
                if (mod != null && !string.IsNullOrWhiteSpace(mod.Name) && !allowed.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications[" + mod.Name + "]",
                        "Property '" + mod.Name + "' cannot be modified by AxMenuExtension.",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }

            return issues;
        }

        private static void IndexBaseMenuTree(
            IEnumerable<AxMenuElement> elements,
            string containerKey,
            Dictionary<string, HashSet<string>> childrenByContainer)
        {
            if (elements == null) return;
            if (!childrenByContainer.TryGetValue(containerKey, out var set))
                childrenByContainer[containerKey] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var el in elements)
            {
                if (el == null) continue;
                if (!string.IsNullOrEmpty(el.Name))
                    set.Add(el.Name);
                if (el is AxMenuElementSubMenu sub)
                    IndexSubmenu(sub, childrenByContainer);
                else if (el is AxMenuElementMenuReference mr && !string.IsNullOrEmpty(mr.Name) && !childrenByContainer.ContainsKey(mr.Name))
                    childrenByContainer[mr.Name] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void IndexSubmenu(AxMenuElementSubMenu sub, Dictionary<string, HashSet<string>> childrenByContainer)
        {
            if (sub == null || string.IsNullOrEmpty(sub.Name)) return;
            if (!childrenByContainer.ContainsKey(sub.Name))
                childrenByContainer[sub.Name] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IndexBaseMenuTree(sub.Elements, sub.Name, childrenByContainer);
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxMenuExtension"/> (<c>IMetadataProvider.MenuExtensions</c>)
    /// with full <c>Create</c>, <c>Update</c>, and <c>Read</c> support (closing the missing <c>Read</c> gap).
    /// </summary>
    public sealed class AxMenuExtensionHandler : ElementHandler<AxMenuExtension>
    {
        public AxMenuExtensionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ExtensionModificationCatalog extensionCatalog = null,
            MenuExtensionPatcher patcher = null,
            MenuExtensionRuleSet ruleSet = null,
            IElementTemplate<AxMenuExtension> template = null)
            : base(
                "AxMenuExtension",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxMenuExtension>("AxMenuExtension"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new MenuExtensionPatcher(providerAccessor, graphMapper),
                extensionRules: ruleSet ?? new MenuExtensionRuleSet(extensionCatalog))
        {
        }

        protected override void EnrichReadResult(AxMenuExtension element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.Properties = DataModelReferenceLookup.ExtractPropertyModifications(element.PropertyModifications);
        }
    }
}
