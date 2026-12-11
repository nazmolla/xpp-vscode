using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    /// <summary>The classes workflow elements name: document classes and the handler/provider classes the workflow runtime calls.</summary>
    public interface IWorkflowClassRules
    {
        /// <summary>Document: the class exists and extends WorkflowDocument.</summary>
        void ValidateDocumentClass(IMetadataProvider provider, string className, string propertyPath, List<ValidationIssue> issues);

        /// <summary>A handler/provider class property: the class exists and implements <paramref name="interfaceName"/>.</summary>
        void ValidateClassImplements(IMetadataProvider provider, string className, string interfaceName, string propertyPath, List<ValidationIssue> issues);

        /// <summary>True when the class is known to not implement the interface (unknown hierarchies count as implementing).</summary>
        bool KnownNotToImplement(IMetadataProvider provider, string className, string interfaceName);
    }

    public sealed class WorkflowClassRules : IWorkflowClassRules
    {
        internal const string WorkflowDocumentClass = "WorkflowDocument";

        private readonly IClassHierarchy _classes;

        public WorkflowClassRules(IClassHierarchy classes)
        {
            _classes = classes ?? throw new ArgumentNullException(nameof(classes));
        }

        /// <summary>Document: the class exists and extends WorkflowDocument (231/238 standard documents resolve to it).</summary>
        public void ValidateDocumentClass(IMetadataProvider provider, string className, string propertyPath, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(className)) return;
            if (!provider.Classes.Exists(className.Trim()))
            {
                issues.Add(new ValidationIssue(propertyPath, "AxClass '" + className + "' was not found in Classes."));
                return;
            }
            if (_classes.Extends(provider, className, WorkflowDocumentClass) == HierarchyAnswer.No)
            {
                issues.Add(new ValidationIssue(propertyPath,
                    "Document class '" + className.Trim() + "' does not extend WorkflowDocument. The workflow framework reads the document's query "
                    + "and fields through a WorkflowDocument subclass: use a class declared 'class " + className.Trim() + " extends WorkflowDocument' "
                    + "whose getQueryName() returns the document query (queryStr(...))."));
            }
        }

        /// <summary>A handler/provider class property: the class exists and implements the interface the workflow runtime calls.</summary>
        public void ValidateClassImplements(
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
            if (_classes.Implements(provider, className, interfaceName) == HierarchyAnswer.No)
            {
                issues.Add(new ValidationIssue(propertyPath,
                    "Class '" + className.Trim() + "' does not implement " + interfaceName + ", so the workflow runtime cannot call it. "
                    + "Add 'implements " + interfaceName + "' (with its methods) to the class declaration, or use a class that implements it."));
            }
        }

        /// <summary>True when the class is known to not implement the interface (unknown hierarchies count as implementing).</summary>
        public bool KnownNotToImplement(IMetadataProvider provider, string className, string interfaceName) =>
            !string.IsNullOrWhiteSpace(className) && provider.Classes.Exists(className.Trim())
            && _classes.Implements(provider, className, interfaceName) == HierarchyAnswer.No;
    }

    /// <summary>Outcomes of workflow approvals and tasks.</summary>
    public interface IWorkflowOutcomeRules
    {
        /// <summary>The interface an outcome's EventHandler must implement, by outcome type.</summary>
        string OutcomeHandlerInterface(WorkflowElementOutcomeType type);

        /// <summary>Name, type, enabled value, action menu item and event handler of an outcome.</summary>
        void ValidateOutcome(IMetadataProvider provider, AxWorkflowOutcome outcome, string path, List<ValidationIssue> issues);

        /// <summary>An enabled outcome needs an action menu item.</summary>
        void ValidateEnabledOutcomeHasMenuItem(AxWorkflowOutcome outcome, string path, List<ValidationIssue> issues);
    }

    public sealed class WorkflowOutcomeRules : IWorkflowOutcomeRules
    {
        private readonly IWorkflowClassRules _classRules;

        public WorkflowOutcomeRules(IWorkflowClassRules classRules)
        {
            _classRules = classRules ?? throw new ArgumentNullException(nameof(classRules));
        }

        /// <summary>The interface an outcome's EventHandler must implement, by outcome type.</summary>
        public string OutcomeHandlerInterface(WorkflowElementOutcomeType type)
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
        public void ValidateEnabledOutcomeHasMenuItem(AxWorkflowOutcome outcome, string path, List<ValidationIssue> issues)
        {
            if (outcome == null || outcome.Enabled != NoYes.Yes || !string.IsNullOrWhiteSpace(outcome.ActionMenuItem)) return;
            string name = string.IsNullOrWhiteSpace(outcome.Name) ? path : outcome.Name;
            issues.Add(new ValidationIssue(path + ".ActionMenuItem",
                "Outcome '" + name + "' is enabled but has no ActionMenuItem, so users cannot choose it. Pass outcomes: [{ name: '" + name
                + "', actionMenuItem: '<action menu item, Object WorkflowWorkItemActionManager>' }]"
                + (string.Equals(name, "Approve", StringComparison.OrdinalIgnoreCase) ? "." : ", or disable it with { name: '" + name + "', enabled: 'No' }.")));
        }

        public void ValidateOutcome(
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
            WorkflowReferenceHelpers.ValidateOptionalActionMenuItem(provider, outcome.ActionMenuItem, path + ".ActionMenuItem", issues);
            _classRules.ValidateClassImplements(provider, outcome.EventHandler, OutcomeHandlerInterface(outcome.Type), path + ".EventHandler", issues);
        }
    }

    /// <summary>The document of a workflow element: its query (through the WorkflowDocument class) and what refers to it.</summary>
    public interface IWorkflowDocumentRules
    {
        /// <summary>The document query of a WorkflowDocument class: getQueryName() returning queryStr(X), on the class or a base class.</summary>
        AxQuery ReadDocumentQuery(IMetadataProvider provider, string documentClass);

        /// <summary>DocumentPreviewFieldGroup: a field group of the document query's root table.</summary>
        void ValidatePreviewFieldGroup(IMetadataProvider provider, string document, string fieldGroup, string path, List<ValidationIssue> issues);

        /// <summary>LineItemWorkflowRelation names the line table: a data source of the document query or a table.</summary>
        void ValidateLineItemRelation(IMetadataProvider provider, string document, string relation, string path, List<ValidationIssue> issues);
    }

    public sealed class WorkflowDocumentRules : IWorkflowDocumentRules
    {
        private readonly IClassHierarchy _classes;

        public WorkflowDocumentRules(IClassHierarchy classes)
        {
            _classes = classes ?? throw new ArgumentNullException(nameof(classes));
        }

        /// <summary>The document query of a WorkflowDocument class: getQueryName() returning queryStr(X), on the class or a base class.</summary>
        public AxQuery ReadDocumentQuery(IMetadataProvider provider, string documentClass)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = documentClass?.Trim();
            while (!string.IsNullOrEmpty(current) && visited.Add(current)
                && !string.Equals(current, WorkflowClassRules.WorkflowDocumentClass, StringComparison.OrdinalIgnoreCase))
            {
                AxClass cls = provider.Classes.Read(current);
                if (cls == null) return null;
                AxMethod getQuery = cls.Methods?.FirstOrDefault(m => string.Equals(m.Name, "getQueryName", StringComparison.OrdinalIgnoreCase));
                if (getQuery != null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(getQuery.Source ?? "", @"queryStr\s*\(\s*(\w+)\s*\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    return m.Success ? provider.Queries.Read(m.Groups[1].Value) : null;
                }
                _classes.ReadHeritage(cls, out current, out _);
            }
            return null;
        }

        /// <summary>Data sources of a query (name, table), depth first, root first.</summary>
        private static List<KeyValuePair<string, string>> QueryDataSources(AxQuery query)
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
        private static HashSet<string> TableFieldGroups(IMetadataProvider provider, string table)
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
        public void ValidatePreviewFieldGroup(IMetadataProvider provider, string document, string fieldGroup, string path, List<ValidationIssue> issues)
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
        public void ValidateLineItemRelation(IMetadataProvider provider, string document, string relation, string path, List<ValidationIssue> issues)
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
    }
}
