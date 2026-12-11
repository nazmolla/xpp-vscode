using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class MenuElementPatchNode
    {
        public string Name { get; set; }
        public string ElementKind { get; set; } // MenuItem | SubMenu | Tile | MenuReference | Separator
        public string Label { get; set; }
        public MenuItemType MenuItemType { get; set; } = MenuItemType.Display;
        public string MenuItemName { get; set; }
        public string Tile { get; set; }
        public string MenuName { get; set; }
        public string Parent { get; set; }
        public string Position { get; set; }
        public string PreviousSibling { get; set; }
        public bool ExplicitPlacement => !string.IsNullOrWhiteSpace(Position) || !string.IsNullOrWhiteSpace(PreviousSibling);
        public Dictionary<string, string> Properties { get; set; }
        public List<MenuElementPatchNode> Elements { get; } = new List<MenuElementPatchNode>();
    }

    public sealed class MenuPatch
    {
        public List<MenuElementPatchNode> MenuElements { get; } = new List<MenuElementPatchNode>();
        public List<string> RemoveMenuElements { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxMenu"/> supporting <c>menuElements</c> and <c>removeMenuElements</c>
    /// across all 5 concrete <see cref="AxMenuElement"/> subtypes (<c>MenuItem</c>, <c>SubMenu</c>, <c>Tile</c>,
    /// <c>MenuReference</c>, <c>Separator</c>).
    /// </summary>
    public sealed class MenuIncrementalPatcher : IncrementalPatcherBase<AxMenu, MenuPatch>
    {
        private static readonly string[] CreateKeys = { "menuElements" };
        private static readonly string[] UpdateKeys = { "menuElements", "removeMenuElements" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;

        public MenuIncrementalPatcher(Func<IMetadataProvider> providerAccessor, IMetadataGraphMapper graphMapper)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
        }

        public override PatchPlan<MenuPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxMenu current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new MenuPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<MenuPatch>(patch, errors, warnings);

            var provider = _providerAccessor();

            var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeMenuElements", "removeMenuElements", errors);
            if (removals != null)
                patch.RemoveMenuElements.AddRange(removals.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            ParseMenuElementNodes(rawRequest, "menuElements", "menuElements", patch.MenuElements, provider, errors);
            RejectDuplicateNames(patch.MenuElements, "menuElements", errors);

            if (errors.Count == 0 && patch.MenuElements.Count > 0)
            {
                var removedNames = new HashSet<string>(patch.RemoveMenuElements, StringComparer.OrdinalIgnoreCase);
                var knownSubmenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectSurvivingSubMenuNames(current?.Elements, removedNames, knownSubmenus);

                for (int i = 0; i < patch.MenuElements.Count; i++)
                {
                    var node = patch.MenuElements[i];
                    string itemPath = "menuElements[" + i + "]";
                    if (!string.IsNullOrWhiteSpace(node.Parent) && !knownSubmenus.Contains(node.Parent))
                    {
                        errors.Add(new ValidationIssue(
                            itemPath + ".parent",
                            "Parent submenu '" + node.Parent + "' was not found on menu '" + (current?.Name ?? "") + "'.",
                            allowedValues: knownSubmenus.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                    }
                    IndexPatchSubMenuNames(node, knownSubmenus);
                }
            }

            return new PatchPlan<MenuPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxMenu target, MenuPatch patch)
        {
            var report = new List<string>();

            foreach (string rm in patch.RemoveMenuElements)
            {
                if (RemoveMenuElementRecursive(target.Elements, rm))
                    report.Add("Menu element removed: " + rm);
            }

            foreach (var node in patch.MenuElements)
            {
                KeyedObjectCollection<AxMenuElement> container = target.Elements;
                AxMenuElementSubMenu existingSubAnywhere = null;

                if (!string.IsNullOrWhiteSpace(node.Parent))
                {
                    var parentSub = FindSubMenuRecursive(target.Elements, node.Parent);
                    if (parentSub == null)
                        throw new InvalidOperationException("Parent submenu '" + node.Parent + "' was not found on menu '" + target.Name + "'.");
                    container = parentSub.Elements;
                }
                else if (node.ElementKind == "SubMenu")
                {
                    existingSubAnywhere = FindSubMenuWithContainerRecursive(target.Elements, node.Name, out var foundContainer);
                    if (existingSubAnywhere != null && foundContainer != null)
                        container = foundContainer;
                }

                ApplyOrMergeMenuElementInCollection(container, node, _graphMapper, existingSubAnywhere);
                report.Add("Menu element applied: " + node.Name + " (" + node.ElementKind + ")");
            }

            return report;
        }

        /// <summary>
        /// Two elements with the same name in one container of a request would collapse into one (menu element names are
        /// keys of their container); reject them instead of reporting both as applied.
        /// </summary>
        internal static void RejectDuplicateNames(List<MenuElementPatchNode> nodes, string path, List<ValidationIssue> errors)
        {
            foreach (var group in nodes.Where(n => !string.IsNullOrWhiteSpace(n.Name))
                         .GroupBy(n => (n.Parent ?? "") + "/" + n.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                var first = group.First();
                errors.Add(new ValidationIssue(path, "Menu element name '" + first.Name + "' appears " + group.Count() + " times"
                    + (string.IsNullOrWhiteSpace(first.Parent) ? "" : " under '" + first.Parent + "'")
                    + "; names are unique within a menu or submenu. Give each element its own name (the menu item stays in menuItemName)."));
            }
            for (int i = 0; i < nodes.Count; i++)
                if (nodes[i].Elements.Count > 0)
                    RejectDuplicateNames(nodes[i].Elements, path + "[" + i + "].elements", errors);
        }

        internal static void ParseMenuElementNodes(
            IReadOnlyDictionary<string, object> parent,
            string key,
            string path,
            List<MenuElementPatchNode> target,
            IMetadataProvider provider,
            List<ValidationIssue> errors)
        {
            var objs = PatchJsonReader.ReadObjectArray(parent, key, path, errors);
            if (objs == null) return;

            for (int i = 0; i < objs.Count; i++)
            {
                var d = objs[i];
                string itemPath = path + "[" + i + "]";

                string rawKind = PatchJsonReader.ReadString(d, "elementType", "ElementType", "$type")?.Trim();
                string miName = PatchJsonReader.ReadString(d, "menuItemName", "MenuItemName")?.Trim();
                string tileName = PatchJsonReader.ReadString(d, "tile", "Tile")?.Trim();
                string menuRefName = PatchJsonReader.ReadString(d, "menuName", "MenuName")?.Trim();
                string label = PatchJsonReader.ReadString(d, "label", "Label");
                string rawMiType = PatchJsonReader.ReadString(d, "menuItemType", "MenuItemType")?.Trim();
                bool hasChildren = PatchJsonReader.HasKey(d, "elements") || PatchJsonReader.HasKey(d, "Elements");

                string resolvedKind = NormalizeMenuElementKind(rawKind, miName, rawMiType, tileName, menuRefName, label, hasChildren);
                if (resolvedKind == null)
                {
                    errors.Add(new ValidationIssue(
                        itemPath + ".elementType",
                        "Unknown menu elementType '" + rawKind + "'.",
                        allowedValues: new[] { "MenuItem", "SubMenu", "Tile", "MenuReference", "Separator" }));
                    continue;
                }

                string name = PatchJsonReader.ReadString(d, "name", "Name")?.Trim()
                              ?? miName ?? tileName ?? menuRefName
                              ?? (resolvedKind == "Separator" ? "Separator_" + (i + 1) : null);

                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add(new ValidationIssue(itemPath + ".name", "Menu element 'name' is required."));
                    continue;
                }

                MenuItemType miType = MenuItemType.Display;
                if (!string.IsNullOrWhiteSpace(rawMiType))
                {
                    string cleanType = rawMiType.StartsWith("MenuItem", StringComparison.OrdinalIgnoreCase)
                        ? rawMiType.Substring("MenuItem".Length)
                        : rawMiType;
                    if (!Enum.TryParse(cleanType, ignoreCase: true, out miType) || !Enum.IsDefined(typeof(MenuItemType), miType))
                    {
                        errors.Add(new ValidationIssue(itemPath + ".menuItemType", "Invalid MenuItemType '" + rawMiType + "'.", allowedValues: Enum.GetNames(typeof(MenuItemType))));
                        continue;
                    }
                }

                if (resolvedKind == "MenuItem" && string.IsNullOrWhiteSpace(miName))
                    miName = name;
                if (resolvedKind == "Tile" && string.IsNullOrWhiteSpace(tileName))
                    tileName = name;
                if (resolvedKind == "MenuReference" && string.IsNullOrWhiteSpace(menuRefName))
                    menuRefName = name;

                if (provider != null)
                {
                    if (resolvedKind == "MenuItem" && !DataModelReferenceLookup.MenuItemExistsForType(provider, miType, miName))
                        errors.Add(new ValidationIssue(itemPath + ".menuItemName", "MenuItem" + miType + " '" + miName + "' does not exist."));
                    else if (resolvedKind == "Tile" && !provider.Tiles.Exists(tileName))
                        errors.Add(new ValidationIssue(itemPath + ".tile", "AxTile '" + tileName + "' does not exist."));
                    else if (resolvedKind == "MenuReference" && !provider.Menus.Exists(menuRefName))
                        errors.Add(new ValidationIssue(itemPath + ".menuName", "AxMenu '" + menuRefName + "' does not exist."));
                }

                string pos = PatchJsonReader.ReadString(d, "position", "Position")?.Trim();
                if (!string.IsNullOrWhiteSpace(pos)
                    && !pos.Equals("end", StringComparison.OrdinalIgnoreCase)
                    && !pos.Equals("begin", StringComparison.OrdinalIgnoreCase)
                    && !pos.Equals("after", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(itemPath + ".position", "Position must be 'begin', 'end', or 'after'.", allowedValues: new[] { "begin", "end", "after" }));
                }

                var node = new MenuElementPatchNode
                {
                    Name = name,
                    ElementKind = resolvedKind,
                    Label = label,
                    MenuItemType = miType,
                    MenuItemName = miName,
                    Tile = tileName,
                    MenuName = menuRefName,
                    Parent = PatchJsonReader.ReadString(d, "parent", "Parent")?.Trim(),
                    Position = pos,
                    PreviousSibling = PatchJsonReader.ReadString(d, "previousSibling", "PreviousSibling")?.Trim(),
                    Properties = PatchJsonReader.ReadStringDictionary(d, "properties", itemPath, errors)
                };

                if (hasChildren)
                {
                    string cKey = PatchJsonReader.HasKey(d, "elements") ? "elements" : "Elements";
                    ParseMenuElementNodes(d, cKey, itemPath + "." + cKey, node.Elements, provider, errors);
                }

                target.Add(node);
            }
        }

        internal static AxMenuElement InstantiateMenuElement(MenuElementPatchNode node, IMetadataGraphMapper mapper)
        {
            AxMenuElement element;
            switch (node.ElementKind)
            {
                case "SubMenu":
                    var sub = new AxMenuElementSubMenu { Name = node.Name };
                    if (node.Label != null) sub.Label = node.Label;
                    foreach (var child in node.Elements)
                        sub.Elements.Add(InstantiateMenuElement(child, mapper));
                    element = sub;
                    break;

                case "Tile":
                    element = new AxMenuElementTile { Name = node.Name, Tile = node.Tile };
                    break;

                case "MenuReference":
                    element = new AxMenuElementMenuReference { Name = node.Name, MenuName = node.MenuName };
                    break;

                case "Separator":
                    element = new AxMenuElementSeparator { Name = node.Name };
                    break;

                default:
                    element = new AxMenuElementMenuItem
                    {
                        Name = node.Name,
                        MenuItemType = node.MenuItemType,
                        MenuItemName = node.MenuItemName
                    };
                    break;
            }

            if (node.Properties != null && node.Properties.Count > 0)
                mapper.ApplyScalarProperties(element, node.Properties);

            return element;
        }

        internal static AxMenuElement ApplyOrMergeMenuElementInCollection(
            KeyedObjectCollection<AxMenuElement> collection,
            MenuElementPatchNode node,
            IMetadataGraphMapper mapper,
            AxMenuElementSubMenu existingSubOverride = null)
        {
            if (node.ElementKind == "SubMenu")
            {
                var existingSub = existingSubOverride
                    ?? (collection.FirstOrDefault(x => string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase)) as AxMenuElementSubMenu);

                if (existingSub != null)
                {
                    MutateSubMenuInPlace(existingSub, node, mapper);
                    bool inCollection = collection.Any(x => ReferenceEquals(x, existingSub));
                    if (!inCollection || node.ExplicitPlacement)
                        PlaceInMenuCollection(collection, existingSub, node.Position, node.PreviousSibling);
                    return existingSub;
                }
            }

            var axEl = InstantiateMenuElement(node, mapper);
            PlaceInMenuCollection(collection, axEl, node.Position, node.PreviousSibling);
            return axEl;
        }

        internal static void MutateSubMenuInPlace(
            AxMenuElementSubMenu targetSub,
            MenuElementPatchNode node,
            IMetadataGraphMapper mapper)
        {
            if (node.Label != null)
                targetSub.Label = node.Label;
            if (node.Properties != null && node.Properties.Count > 0)
                mapper.ApplyScalarProperties(targetSub, node.Properties);

            foreach (var childNode in node.Elements)
                ApplyOrMergeMenuElementInCollection(targetSub.Elements, childNode, mapper);
        }

        private static void CollectSurvivingSubMenuNames(
            IEnumerable<AxMenuElement> elements,
            HashSet<string> removedNames,
            HashSet<string> knownSubmenus)
        {
            if (elements == null) return;
            foreach (var el in elements)
            {
                if (el is AxMenuElementSubMenu sub && !string.IsNullOrEmpty(sub.Name) && !removedNames.Contains(sub.Name))
                {
                    knownSubmenus.Add(sub.Name);
                    CollectSurvivingSubMenuNames(sub.Elements, removedNames, knownSubmenus);
                }
            }
        }

        private static void IndexPatchSubMenuNames(MenuElementPatchNode node, HashSet<string> knownSubmenus)
        {
            if (node == null) return;
            if (node.ElementKind == "SubMenu" && !string.IsNullOrWhiteSpace(node.Name))
                knownSubmenus.Add(node.Name);
            foreach (var child in node.Elements)
                IndexPatchSubMenuNames(child, knownSubmenus);
        }

        private static AxMenuElementSubMenu FindSubMenuWithContainerRecursive(
            KeyedObjectCollection<AxMenuElement> elements,
            string name,
            out KeyedObjectCollection<AxMenuElement> container)
        {
            container = null;
            if (elements == null) return null;
            foreach (var el in elements)
            {
                if (el is AxMenuElementSubMenu sub)
                {
                    if (string.Equals(sub.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        container = elements;
                        return sub;
                    }
                    var nested = FindSubMenuWithContainerRecursive(sub.Elements, name, out container);
                    if (nested != null)
                        return nested;
                }
            }
            return null;
        }

        internal static void PlaceInMenuCollection(
            KeyedObjectCollection<AxMenuElement> collection,
            AxMenuElement element,
            string position,
            string previousSibling)
        {
            var existing = collection.FirstOrDefault(x => string.Equals(x.Name, element.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
                collection.Remove(existing);

            if (string.Equals(position, "begin", StringComparison.OrdinalIgnoreCase))
            {
                collection.Insert(0, element);
            }
            else if (string.Equals(position, "after", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(previousSibling))
            {
                int idx = -1;
                for (int i = 0; i < collection.Count; i++)
                {
                    if (string.Equals(collection[i].Name, previousSibling, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx >= 0) collection.Insert(idx + 1, element);
                else collection.Add(element);
            }
            else
            {
                collection.Add(element);
            }
        }

        private static string NormalizeMenuElementKind(
            string rawKind,
            string miName,
            string rawMiType,
            string tileName,
            string menuRefName,
            string label,
            bool hasChildren)
        {
            if (!string.IsNullOrWhiteSpace(rawKind))
            {
                string k = rawKind;
                if (k.StartsWith("AxMenuElement", StringComparison.OrdinalIgnoreCase))
                    k = k.Substring("AxMenuElement".Length);
                switch (k.ToLowerInvariant())
                {
                    case "menuitem": return "MenuItem";
                    case "submenu": return "SubMenu";
                    case "tile": return "Tile";
                    case "menureference": return "MenuReference";
                    case "separator": return "Separator";
                    default: return null;
                }
            }

            if (!string.IsNullOrWhiteSpace(tileName)) return "Tile";
            if (!string.IsNullOrWhiteSpace(menuRefName)) return "MenuReference";
            if (hasChildren || (!string.IsNullOrEmpty(label) && string.IsNullOrEmpty(miName) && string.IsNullOrEmpty(rawMiType)))
                return "SubMenu";
            return "MenuItem";
        }

        private static AxMenuElementSubMenu FindSubMenuRecursive(IEnumerable<AxMenuElement> elements, string name)
        {
            if (elements == null) return null;
            foreach (var el in elements)
            {
                if (el is AxMenuElementSubMenu sub)
                {
                    if (string.Equals(sub.Name, name, StringComparison.OrdinalIgnoreCase))
                        return sub;
                    var nested = FindSubMenuRecursive(sub.Elements, name);
                    if (nested != null) return nested;
                }
            }
            return null;
        }

        private static bool RemoveMenuElementRecursive(KeyedObjectCollection<AxMenuElement> elements, string name)
        {
            if (elements == null) return false;
            var hit = elements.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                return elements.Remove(hit);

            foreach (var sub in elements.OfType<AxMenuElementSubMenu>())
            {
                if (RemoveMenuElementRecursive(sub.Elements, name))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxMenu"/> (<c>IMetadataProvider.Menus</c>).
    /// Validates all 5 <see cref="AxMenuElement"/> subtypes recursively against <c>MenuItem*</c>, <c>Tiles</c>, and <c>Menus</c>.
    /// </summary>
    public sealed class AxMenuHandler : ElementHandler<AxMenu>
    {
        public AxMenuHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            MenuIncrementalPatcher patcher = null,
            IElementTemplate<AxMenu> template = null)
            : base(
                "AxMenu",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxMenu>("AxMenu"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new MenuIncrementalPatcher(providerAccessor, graphMapper))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxMenu candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));

            if (!string.IsNullOrWhiteSpace(candidate.MenuItemName)
                && !DataModelReferenceLookup.MenuItemExistsForType(provider, candidate.MenuItemType, candidate.MenuItemName))
            {
                issues.Add(new ValidationIssue("MenuItemName", "MenuItem" + candidate.MenuItemType + " '" + candidate.MenuItemName + "' not found."));
            }

            ValidateMenuElementsTree(candidate.Elements, candidate.Name, "Elements", provider, issues);
            return issues;
        }

        internal static void ValidateMenuElementsTree(
            IEnumerable<AxMenuElement> elements,
            string ownerMenuName,
            string pathPrefix,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (elements == null) return;

            foreach (var el in elements)
            {
                if (el == null) continue;
                string ePath = pathPrefix + "[" + el.Name + "]";

                switch (el)
                {
                    case AxMenuElementMenuItem mi:
                        string miTarget = !string.IsNullOrWhiteSpace(mi.MenuItemName) ? mi.MenuItemName : mi.Name;
                        if (string.IsNullOrWhiteSpace(miTarget)
                            || !DataModelReferenceLookup.MenuItemExistsForType(provider, mi.MenuItemType, miTarget))
                        {
                            issues.Add(new ValidationIssue(ePath + ".MenuItemName", "MenuItem" + mi.MenuItemType + " '" + miTarget + "' not found."));
                        }
                        break;

                    case AxMenuElementTile tileEl:
                        string tileTarget = !string.IsNullOrWhiteSpace(tileEl.Tile) ? tileEl.Tile : tileEl.Name;
                        if (string.IsNullOrWhiteSpace(tileTarget) || !provider.Tiles.Exists(tileTarget))
                            issues.Add(new ValidationIssue(ePath + ".Tile", "AxTile '" + tileTarget + "' not found."));
                        break;

                    case AxMenuElementMenuReference menuRef:
                        string refMenu = !string.IsNullOrWhiteSpace(menuRef.MenuName) ? menuRef.MenuName : menuRef.Name;
                        if (string.IsNullOrWhiteSpace(refMenu))
                            issues.Add(new ValidationIssue(ePath + ".MenuName", "MenuReference requires MenuName."));
                        else if (string.Equals(refMenu, ownerMenuName, StringComparison.OrdinalIgnoreCase))
                            issues.Add(new ValidationIssue(ePath + ".MenuName", "Menu '" + ownerMenuName + "' cannot reference itself."));
                        else if (!provider.Menus.Exists(refMenu))
                            issues.Add(new ValidationIssue(ePath + ".MenuName", "Referenced AxMenu '" + refMenu + "' not found."));
                        break;

                    case AxMenuElementSubMenu sub:
                        if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, sub.ConfigurationKey))
                            issues.Add(new ValidationIssue(ePath + ".ConfigurationKey", "ConfigurationKey '" + sub.ConfigurationKey + "' not found."));
                        if (!string.IsNullOrWhiteSpace(sub.MenuItemName)
                            && !DataModelReferenceLookup.MenuItemExistsForType(provider, sub.MenuItemType, sub.MenuItemName))
                        {
                            issues.Add(new ValidationIssue(ePath + ".MenuItemName", "MenuItem" + sub.MenuItemType + " '" + sub.MenuItemName + "' not found."));
                        }
                        ValidateMenuElementsTree(sub.Elements, ownerMenuName, ePath + ".Elements", provider, issues);
                        break;

                    case AxMenuElementSeparator _:
                        break;
                }
            }
        }
    }
}
