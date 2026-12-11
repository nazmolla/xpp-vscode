using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    internal static class WorkflowReferenceHelpers
    {
        internal const string WorkflowDocumentClass = "WorkflowDocument";

        private enum HierarchyAnswer { Yes, No, Unknown }

        /// <summary>
        /// The base class and interfaces of a class as metadata knows them (the provider's Extends/Implements, else the
        /// declaration). Microsoft's platform validator only sees compiled classes, so it reports new classes as not
        /// extending/implementing anything; this reads the metadata instead.
        /// </summary>
        private static void ReadHeritage(AxClass cls, out string extends, out List<string> implements)
        {
            var parsed = XppSignature.ParseClassDeclaration(cls.Declaration);
            extends = !string.IsNullOrWhiteSpace(cls.Extends) ? cls.Extends.Trim() : parsed?.Extends;
            implements = new List<string>();
            if (cls.Implements != null) implements.AddRange(cls.Implements.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()));
            if (parsed?.Implements != null) implements.AddRange(parsed.Implements);
        }

        private static HierarchyAnswer ClassExtends(IMetadataProvider provider, string className, string baseName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = className?.Trim();
            while (!string.IsNullOrEmpty(current) && visited.Add(current))
            {
                if (string.Equals(current, baseName, StringComparison.OrdinalIgnoreCase)) return HierarchyAnswer.Yes;
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) return HierarchyAnswer.Unknown;
                ReadHeritage(cls, out current, out _);
            }
            return HierarchyAnswer.No;
        }

        private static HierarchyAnswer ClassImplements(IMetadataProvider provider, string className, string interfaceName)
        {
            bool unresolved = false;
            var visitedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedInterfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = className?.Trim();
            while (!string.IsNullOrEmpty(current) && visitedClasses.Add(current))
            {
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) { unresolved = true; break; }
                ReadHeritage(cls, out string extends, out List<string> implements);
                var queue = new Queue<string>(implements);
                while (queue.Count > 0)
                {
                    string iface = queue.Dequeue();
                    if (string.Equals(iface, interfaceName, StringComparison.OrdinalIgnoreCase)) return HierarchyAnswer.Yes;
                    if (!visitedInterfaces.Add(iface)) continue;
                    AxClass ifaceCls = provider.Classes.Read(iface);
                    if (ifaceCls == null) { unresolved = true; continue; }
                    ReadHeritage(ifaceCls, out string ifaceExtends, out List<string> ifaceImplements);
                    if (!string.IsNullOrEmpty(ifaceExtends)) queue.Enqueue(ifaceExtends);
                    foreach (string i in ifaceImplements) queue.Enqueue(i);
                }
                current = extends;
            }
            return unresolved ? HierarchyAnswer.Unknown : HierarchyAnswer.No;
        }

        /// <summary>Document: the class exists and extends WorkflowDocument (231/238 standard documents resolve to it).</summary>
        internal static void ValidateDocumentClass(IMetadataProvider provider, string className, string propertyPath, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(className)) return;
            if (!provider.Classes.Exists(className.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxClass '" + className + "' was not found in Classes."));
                return;
            }
            if (ClassExtends(provider, className, WorkflowDocumentClass) == HierarchyAnswer.No)
            {
                issues.Add(new ValidationIssue(propertyPath,
                    "Document class '" + className.Trim() + "' does not extend WorkflowDocument. The workflow framework reads the document's query "
                    + "and fields through a WorkflowDocument subclass: use a class declared 'class " + className.Trim() + " extends WorkflowDocument' "
                    + "whose getQueryName() returns the document query (queryStr(...))."));
            }
        }

        /// <summary>A handler/provider class property: the class exists and implements the interface the workflow runtime calls.</summary>
        internal static void ValidateClassImplements(
            IMetadataProvider provider,
            string className,
            string interfaceName,
            string propertyPath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(className)) return;
            if (!provider.Classes.Exists(className.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxClass '" + className + "' was not found in Classes."));
                return;
            }
            if (ClassImplements(provider, className, interfaceName) == HierarchyAnswer.No)
            {
                issues.Add(new ValidationIssue(propertyPath,
                    "Class '" + className.Trim() + "' does not implement " + interfaceName + ", so the workflow runtime cannot call it. "
                    + "Add 'implements " + interfaceName + "' (with its methods) to the class declaration, or use a class that implements it."));
            }
        }

        /// <summary>True when the class is known to not implement the interface (unknown hierarchies count as implementing).</summary>
        internal static bool KnownNotToImplement(IMetadataProvider provider, string className, string interfaceName) =>
            !string.IsNullOrWhiteSpace(className) && provider.Classes.Exists(className.Trim())
            && ClassImplements(provider, className, interfaceName) == HierarchyAnswer.No;

        /// <summary>The interface an outcome's EventHandler must implement, by outcome type.</summary>
        internal static string OutcomeHandlerInterface(WorkflowElementOutcomeType type)
        {
            switch (type)
            {
                case WorkflowElementOutcomeType.Deny: return "WorkflowElementDeniedEventHandler";
                case WorkflowElementOutcomeType.Return: return "WorkflowElementReturnedEventHandler";
                case WorkflowElementOutcomeType.RequestChange: return "WorkflowElemChangeRequestedEventHandler";
                default: return "WorkflowElementCompletedEventHandler";
            }
        }

        /// <summary>An enabled outcome without an action menu item can't be chosen by the user (0/116 standard approvals, 0/97 task outcomes).</summary>
        internal static void ValidateEnabledOutcomeHasMenuItem(AxWorkflowOutcome outcome, string path, List<ValidationIssue> issues)
        {
            if (outcome == null || outcome.Enabled != NoYes.Yes || !string.IsNullOrWhiteSpace(outcome.ActionMenuItem)) return;
            string name = string.IsNullOrWhiteSpace(outcome.Name) ? path : outcome.Name;
            issues.Add(new ValidationIssue(path + ".ActionMenuItem",
                "Outcome '" + name + "' is enabled but has no ActionMenuItem, so users cannot choose it. Pass outcomes: [{ name: '" + name
                + "', actionMenuItem: '<action menu item, Object WorkflowWorkItemActionManager>' }]"
                + (string.Equals(name, "Approve", StringComparison.OrdinalIgnoreCase) ? "." : ", or disable it with { name: '" + name + "', enabled: 'No' }.")));
        }

        /// <summary>The document query of a WorkflowDocument class: getQueryName() returning queryStr(X), on the class or a base class.</summary>
        internal static AxQuery ReadDocumentQuery(IMetadataProvider provider, string documentClass)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = documentClass?.Trim();
            while (!string.IsNullOrEmpty(current) && visited.Add(current)
                && !string.Equals(current, WorkflowDocumentClass, StringComparison.OrdinalIgnoreCase))
            {
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) return null;
                AxMethod getQuery = cls.Methods?.FirstOrDefault(m => string.Equals(m.Name, "getQueryName", StringComparison.OrdinalIgnoreCase));
                if (getQuery != null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(getQuery.Source ?? "", @"queryStr\s*\(\s*(\w+)\s*\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    return m.Success ? provider.Queries.Read(m.Groups[1].Value) : null;
                }
                ReadHeritage(cls, out current, out _);
            }
            return null;
        }

        /// <summary>Data sources of a query (name, table), depth first, root first.</summary>
        internal static List<KeyValuePair<string, string>> QueryDataSources(AxQuery query)
        {
            var result = new List<KeyValuePair<string, string>>();
            void Walk(object node, int depth)
            {
                if (node == null || depth > 20) return;
                if (!(node.GetType().GetProperty("DataSources")?.GetValue(node) is System.Collections.IEnumerable children)) return;
                foreach (object ds in children)
                {
                    if (ds == null) continue;
                    string name = ds.GetType().GetProperty("Name")?.GetValue(ds) as string;
                    string table = ds.GetType().GetProperty("Table")?.GetValue(ds) as string;
                    result.Add(new KeyValuePair<string, string>(name, table));
                    Walk(ds, depth + 1);
                }
            }
            Walk(query, 0);
            return result;
        }

        /// <summary>Field group names of a table and its extensions.</summary>
        internal static HashSet<string> TableFieldGroups(IMetadataProvider provider, string table)
        {
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AxTable axTable = provider.Tables.Read(table);
            if (axTable?.FieldGroups != null)
                foreach (var g in axTable.FieldGroups) if (!string.IsNullOrEmpty(g?.Name)) groups.Add(g.Name);
            foreach (string key in provider.TableExtensions?.GetPrimaryKeys() ?? Enumerable.Empty<string>())
            {
                if (!key.StartsWith(table + ".", StringComparison.OrdinalIgnoreCase)) continue;
                var ext = provider.TableExtensions.Read(key);
                if (ext?.FieldGroups != null)
                    foreach (var g in ext.FieldGroups) if (!string.IsNullOrEmpty(g?.Name)) groups.Add(g.Name);
            }
            return groups;
        }

        /// <summary>DocumentPreviewFieldGroup: a field group of the document query's root table (107/116 standard approvals).</summary>
        internal static void ValidatePreviewFieldGroup(IMetadataProvider provider, string document, string fieldGroup, string path, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(fieldGroup) || string.IsNullOrWhiteSpace(document)) return;
            AxQuery query = ReadDocumentQuery(provider, document);
            string root = query == null ? null : QueryDataSources(query).Select(d => d.Value).FirstOrDefault(t => !string.IsNullOrEmpty(t));
            if (string.IsNullOrEmpty(root) || !provider.Tables.Exists(root)) return;
            var groups = TableFieldGroups(provider, root);
            if (!groups.Contains(fieldGroup.Trim()))
            {
                issues.Add(new ValidationIssue(path,
                    "Field group '" + fieldGroup.Trim() + "' was not found on table '" + root + "', the root of the document query. The preview pane shows this field group of the document table.",
                    allowedValues: groups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList()));
            }
        }

        /// <summary>LineItemWorkflowRelation names the line table: a data source of the document query or a table (9/9 standard values).</summary>
        internal static void ValidateLineItemRelation(IMetadataProvider provider, string document, string relation, string path, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(relation)) return;
            string rel = relation.Trim();
            AxQuery query = string.IsNullOrWhiteSpace(document) ? null : ReadDocumentQuery(provider, document);
            var sources = query == null ? new List<KeyValuePair<string, string>>() : QueryDataSources(query);
            if (sources.Any(s => string.Equals(s.Key, rel, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Value, rel, StringComparison.OrdinalIgnoreCase))
                || provider.Tables.Exists(rel))
                return;
            issues.Add(new ValidationIssue(path,
                "LineItemWorkflowRelation '" + rel + "' is neither a data source of the document query nor a table. Name the line table of the document (as PurchLine for purchase orders).",
                allowedValues: sources.Skip(1).Select(s => s.Key).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        }

        internal static void ValidateOptionalClass(
            IMetadataProvider provider,
            string className,
            string propertyPath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(className)) return;
            if (!provider.Classes.Exists(className.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxClass '" + className + "' was not found in Classes."));
            }
        }

        internal static void ValidateOptionalDisplayMenuItem(
            IMetadataProvider provider,
            string menuItemName,
            string propertyPath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(menuItemName)) return;
            if (!provider.MenuItemDisplays.Exists(menuItemName.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxMenuItemDisplay '" + menuItemName + "' was not found in MenuItemDisplays."));
            }
        }

        internal static void ValidateOptionalActionMenuItem(
            IMetadataProvider provider,
            string menuItemName,
            string propertyPath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(menuItemName)) return;
            string trimmed = menuItemName.Trim();
            if (!provider.MenuItemActions.Exists(trimmed))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxMenuItemAction '" + trimmed + "' was not found in MenuItemActions."));
            }
        }

        internal static void ValidateOptionalConfigKey(
            IMetadataProvider provider,
            string configKeyName,
            string propertyPath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(configKeyName)) return;
            if (!provider.ConfigurationKeys.Exists(configKeyName.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxConfigurationKey '" + configKeyName + "' was not found in ConfigurationKeys."));
            }
        }

        internal static void ValidateWorkflowElementReference(
            IMetadataProvider provider,
            AxWorkflowElementReference elem,
            string path,
            List<ValidationIssue> issues)
        {
            if (elem == null || string.IsNullOrWhiteSpace(elem.Name))
            {
                issues.Add(new ValidationIssue(path + ".Name", "AxWorkflowElementReference requires a non-empty Name."));
                return;
            }

            if (string.IsNullOrWhiteSpace(elem.ElementName))
            {
                issues.Add(new ValidationIssue(path + ".ElementName", "Workflow element '" + elem.Name + "' requires ElementName."));
                return;
            }

            if (!Enum.IsDefined(typeof(WorkflowElementType), elem.Type))
            {
                issues.Add(new ValidationIssue(path + ".Type", "Invalid WorkflowElementType '" + elem.Type + "'.", allowedValues: Enum.GetNames(typeof(WorkflowElementType))));
                return;
            }

            string targetName = elem.ElementName.Trim();
            switch (elem.Type)
            {
                case WorkflowElementType.Approval:
                    if (!provider.WorkflowApprovals.Exists(targetName))
                        issues.Add(new ValidationIssue(path + ".ElementName", "AxWorkflowApproval '" + targetName + "' was not found in WorkflowApprovals."));
                    break;

                case WorkflowElementType.Task:
                    if (!provider.WorkflowTasks.Exists(targetName))
                        issues.Add(new ValidationIssue(path + ".ElementName", "AxWorkflowTask '" + targetName + "' was not found in WorkflowTasks."));
                    break;

                case WorkflowElementType.AutomatedTask:
                    if (!provider.WorkflowAutomatedTasks.Exists(targetName))
                        issues.Add(new ValidationIssue(path + ".ElementName", "AxWorkflowAutomatedTask '" + targetName + "' was not found in WorkflowAutomatedTasks."));
                    break;

                case WorkflowElementType.SubWorkflow:
                case WorkflowElementType.LineItemWorkflow:
                    if (!provider.WorkflowTemplates.Exists(targetName))
                        issues.Add(new ValidationIssue(path + ".ElementName", "AxWorkflowTemplate '" + targetName + "' was not found in WorkflowTemplates."));
                    break;
            }
        }

        internal static void ValidateLineItemWorkflow(
            IMetadataProvider provider,
            AxWorkflowLineItemWorkflow liw,
            string path,
            List<ValidationIssue> issues)
        {
            if (liw == null || string.IsNullOrWhiteSpace(liw.Name))
            {
                issues.Add(new ValidationIssue(path + ".Name", "AxWorkflowLineItemWorkflow requires a non-empty Name."));
                return;
            }

            ValidateOptionalActionMenuItem(provider, liw.CancelMenuItem, path + ".CancelMenuItem", issues);
            ValidateOptionalActionMenuItem(provider, liw.RecallMenuItem, path + ".RecallMenuItem", issues);
            ValidateOptionalClass(provider, liw.StartedEventHandler, path + ".StartedEventHandler", issues);
            ValidateOptionalClass(provider, liw.CompletedEventHandler, path + ".CompletedEventHandler", issues);
            ValidateOptionalClass(provider, liw.CanceledEventHandler, path + ".CanceledEventHandler", issues);

            if (liw.WorkflowTemplates != null)
            {
                foreach (var wt in liw.WorkflowTemplates)
                {
                    if (wt == null || string.IsNullOrWhiteSpace(wt.Name))
                    {
                        issues.Add(new ValidationIssue(path + ".WorkflowTemplates", "WorkflowTemplate reference requires Name."));
                        continue;
                    }
                    if (!provider.WorkflowTemplates.Exists(wt.Name))
                    {
                        issues.Add(new ValidationIssue(
                            path + ".WorkflowTemplates." + wt.Name,
                            "AxWorkflowTemplate '" + wt.Name + "' was not found in WorkflowTemplates."));
                    }
                }
            }
        }

        internal static void ValidateOutcome(
            IMetadataProvider provider,
            AxWorkflowOutcome outcome,
            string path,
            List<ValidationIssue> issues)
        {
            if (outcome == null) return;
            if (string.IsNullOrWhiteSpace(outcome.Name))
            {
                issues.Add(new ValidationIssue(path + ".Name", "AxWorkflowOutcome requires a non-empty Name."));
                return;
            }
            if (!Enum.IsDefined(typeof(WorkflowElementOutcomeType), outcome.Type))
            {
                issues.Add(new ValidationIssue(
                    path + ".Type",
                    "Invalid WorkflowElementOutcomeType '" + outcome.Type + "'.",
                    allowedValues: Enum.GetNames(typeof(WorkflowElementOutcomeType))));
            }
            if (!Enum.IsDefined(typeof(NoYes), outcome.Enabled))
            {
                issues.Add(new ValidationIssue(path + ".Enabled", "Invalid NoYes value '" + outcome.Enabled + "'."));
            }
            ValidateOptionalActionMenuItem(provider, outcome.ActionMenuItem, path + ".ActionMenuItem", issues);
            ValidateClassImplements(provider, outcome.EventHandler, OutcomeHandlerInterface(outcome.Type), path + ".EventHandler", issues);
        }

        internal static bool TryBindSupportedElement(
            IMetadataProvider provider,
            object rawItem,
            string path,
            List<ValidationIssue> errors,
            out AxWorkflowElementReference result)
        {
            result = null;
            if (rawItem is string simpleName)
            {
                string trimmed = simpleName.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    errors.Add(new ValidationIssue(path, "Supported element name cannot be empty."));
                    return false;
                }
                if (!TryInferElementType(provider, trimmed, out WorkflowElementType inferredType))
                {
                    errors.Add(new ValidationIssue(
                        path,
                        "Workflow element '" + trimmed + "' was not found in WorkflowApprovals, WorkflowTasks, or WorkflowAutomatedTasks."));
                    return false;
                }
                result = new AxWorkflowElementReference { Name = SupportedElementName(inferredType, trimmed), ElementName = trimmed, Type = inferredType };
                return true;
            }

            var dict = SchemaValidator.ToDictionary(rawItem);
            if (dict == null)
            {
                errors.Add(new ValidationIssue(path, "Supported element must be a string name or JSON object.", "object"));
                return false;
            }

            string elemName = SecurityGrantHelpers.ReadDictString(dict, "elementName", "element");
            string name = SecurityGrantHelpers.ReadDictString(dict, "name");
            string typeStr = SecurityGrantHelpers.ReadDictString(dict, "type");

            if (string.IsNullOrWhiteSpace(elemName) && !string.IsNullOrWhiteSpace(name))
                elemName = name;
            bool nameGiven = !string.IsNullOrWhiteSpace(name) && !string.Equals(name, elemName, StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(elemName))
            {
                errors.Add(new ValidationIssue(path + ".elementName", "Supported element requires 'elementName' (or 'name')."));
                return false;
            }

            WorkflowElementType wfType;
            if (!string.IsNullOrWhiteSpace(typeStr))
            {
                if (!Enum.TryParse(typeStr, ignoreCase: true, out wfType) || !Enum.IsDefined(typeof(WorkflowElementType), wfType))
                {
                    errors.Add(new ValidationIssue(path + ".type", "Invalid WorkflowElementType '" + typeStr + "'.", allowedValues: Enum.GetNames(typeof(WorkflowElementType))));
                    return false;
                }
            }
            else if (!TryInferElementType(provider, elemName, out wfType))
            {
                errors.Add(new ValidationIssue(
                    path + ".elementName",
                    "Workflow element '" + elemName + "' was not found in WorkflowApprovals, WorkflowTasks, or WorkflowAutomatedTasks (or pass explicit 'type')."));
                return false;
            }

            var elemRef = new AxWorkflowElementReference { Name = nameGiven ? name : SupportedElementName(wfType, elemName), ElementName = elemName, Type = wfType };
            ValidateWorkflowElementReference(provider, elemRef, path, errors);
            if (errors.Count > 0)
                return false;

            result = elemRef;
            return true;
        }

        /// <summary>The designer's name for a supported element: type + element (ApprovalPurchTableApproval; 151/194 standard).</summary>
        internal static string SupportedElementName(WorkflowElementType type, string elementName) => type.ToString() + elementName;

        private static bool TryInferElementType(IMetadataProvider provider, string elementName, out WorkflowElementType wfType)
        {
            if (provider.WorkflowApprovals.Exists(elementName))
            {
                wfType = WorkflowElementType.Approval;
                return true;
            }
            if (provider.WorkflowTasks.Exists(elementName))
            {
                wfType = WorkflowElementType.Task;
                return true;
            }
            if (provider.WorkflowAutomatedTasks.Exists(elementName))
            {
                wfType = WorkflowElementType.AutomatedTask;
                return true;
            }
            if (provider.WorkflowTemplates.Exists(elementName))
            {
                wfType = WorkflowElementType.SubWorkflow;
                return true;
            }

            wfType = WorkflowElementType.Approval;
            return false;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxWorkflowCategory"/> (replaces <c>CreateViaProvider</c>).
    /// Validates <c>Module</c> against <c>ModuleAxapta</c> (including <c>ModuleAxapta.*</c> enum extensions)
    /// and runs <c>AxWorkflowCategoryValidator</c>.
    /// </summary>
    public sealed class AxWorkflowCategoryHandler : ElementHandler<AxWorkflowCategory>
    {
        public AxWorkflowCategoryHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxWorkflowCategory",
                providerAccessor,
                new DelegateElementTemplate<AxWorkflowCategory>(VsTemplateDefaults.CreateWorkflowCategory),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        private static readonly Dictionary<string, string> LegacyModuleAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cust"] = "Customer",
            ["Vend"] = "Vendor",
            ["Invent"] = "Inventory",
            ["Proj"] = "Project",
            ["Purch"] = "PurchaseOrder",
            ["Sales"] = "SalesOrder",
        };

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxWorkflowCategory candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!string.IsNullOrWhiteSpace(candidate.Module))
            {
                string mod = candidate.Module.Trim();
                if (LegacyModuleAliases.TryGetValue(mod, out string mappedMod))
                {
                    candidate.Module = mappedMod;
                    mod = mappedMod;
                }

                var validModules = GetValidModuleAxaptaValues(provider);
                if (validModules.Count > 0 && !validModules.Contains(mod))
                {
                    issues.Add(new ValidationIssue(
                        "Module",
                        "Module '" + candidate.Module + "' is not a valid ModuleAxapta enum value.",
                        allowedValues: validModules.OrderBy(m => m, StringComparer.Ordinal).ToList()));
                }
            }

            return issues;
        }

        /// <summary>35/37 standard categories set Module: the module decides where the category's workflows are configured.</summary>
        protected override void OnAfterCommit(AxWorkflowCategory committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (string.IsNullOrWhiteSpace(committed.Module))
                reportLines.Add("WARNING: Module is empty: workflows of this category can't be configured from a module's workflow page. Set Module to a ModuleAxapta value (e.g. Customer, Vendor, Ledger).");
        }

        private static HashSet<string> GetValidModuleAxaptaValues(IMetadataProvider provider)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AxEnum modEnum = provider?.Enums?.Read("ModuleAxapta");
            if (modEnum?.EnumValues != null)
            {
                foreach (var v in modEnum.EnumValues)
                    if (!string.IsNullOrEmpty(v?.Name)) set.Add(v.Name);
            }

            if (provider?.EnumExtensions != null)
            {
                foreach (string extKey in provider.EnumExtensions.GetPrimaryKeys() ?? Enumerable.Empty<string>())
                {
                    if (!extKey.StartsWith("ModuleAxapta.", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var ext = provider.EnumExtensions.Read(extKey);
                    if (ext?.EnumValues != null)
                    {
                        foreach (var v in ext.EnumValues)
                            if (!string.IsNullOrEmpty(v?.Name)) set.Add(v.Name);
                    }
                }
            }

            return set;
        }
    }
}
