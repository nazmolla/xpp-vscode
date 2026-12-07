using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Workflow
{
    internal static class WorkflowReferenceHelpers
    {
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
            ValidateOptionalClass(provider, outcome.EventHandler, path + ".EventHandler", issues);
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
                result = new AxWorkflowElementReference { Name = trimmed, ElementName = trimmed, Type = inferredType };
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
            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(elemName))
                name = elemName;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(elemName))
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

            var elemRef = new AxWorkflowElementReference { Name = name, ElementName = elemName, Type = wfType };
            ValidateWorkflowElementReference(provider, elemRef, path, errors);
            if (errors.Count > 0)
                return false;

            result = elemRef;
            return true;
        }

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
