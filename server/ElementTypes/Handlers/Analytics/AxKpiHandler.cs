using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.Analytics
{
    /// <summary>
    /// First-class handler for <see cref="AxKPI"/>.
    /// Validates <c>Measurement</c> (<c>AggregateMeasurements</c>), <c>Value</c> &amp; <c>Goal</c> measure/expression
    /// and range dimension/attribute references, <c>Trends</c>, drill-through menu items, and runs <c>AxKPIValidator</c>.
    /// </summary>
    public sealed class AxKpiHandler : ElementHandler<AxKPI>
    {
        public AxKpiHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxKPI",
                providerAccessor,
                new DelegateElementTemplate<AxKPI>(VsTemplateDefaults.CreateKPI),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxKPI candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            AxAggregateMeasurement measurement = null;
            if (!string.IsNullOrWhiteSpace(candidate.Measurement))
            {
                measurement = provider.AggregateMeasurements.Read(candidate.Measurement.Trim());
                if (measurement == null)
                {
                    issues.Add(new ValidationIssue(
                        "Measurement",
                        "AxAggregateMeasurement '" + candidate.Measurement + "' was not found in AggregateMeasurements."));
                }
            }

            if (candidate.Value != null)
            {
                ValidateKpiValue(provider, measurement, candidate.Value, "Value", issues);
            }

            if (candidate.Goal != null)
            {
                ValidateKpiGoal(provider, measurement, candidate.Goal, "Goal", issues);
            }

            if (candidate.Trends != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidate.Trends.Count; i++)
                {
                    var trend = candidate.Trends[i];
                    string path = "Trends[" + i + "]";
                    if (trend == null || string.IsNullOrWhiteSpace(trend.Name))
                    {
                        issues.Add(new ValidationIssue(path + ".Name", "AxKPITrend requires a non-empty Name."));
                        continue;
                    }
                    if (!seen.Add(trend.Name))
                        issues.Add(new ValidationIssue(path + ".Name", "Duplicate KPI trend '" + trend.Name + "'."));

                    ValidateDimensionAndAttribute(provider, measurement, trend.Dimension, trend.Attribute, path, issues);
                    ValidateMenuItemByType(provider, trend.MenuItemType, trend.MenuItemName, path + ".MenuItemName", issues);
                }
            }

            if (candidate.DrillThroughLinkType == BIKPIDrillThruLinkType.MenuItem
                && !string.IsNullOrWhiteSpace(candidate.MenuItemName))
            {
                ValidateMenuItemByType(provider, candidate.MenuItemType, candidate.MenuItemName, "MenuItemName", issues);
            }

            return issues;
        }

        private static void ValidateKpiValue(
            IMetadataProvider provider,
            AxAggregateMeasurement measurement,
            AxKPIValue val,
            string path,
            List<ValidationIssue> issues)
        {
            if (val.ValueType == KPIValueType.BasedOnMeasure)
            {
                ValidateMeasureGroupAndMeasure(measurement, val.MeasureGroup, val.Measure, path, issues);
            }
            else if (val.ValueType == KPIValueType.BasedOnExpression && !string.IsNullOrWhiteSpace(val.ExpressionClassName))
            {
                ValidateClassAndMethod(provider, val.ExpressionClassName, val.ExpressionMethodName, path, issues);
            }

            ValidateRanges(provider, measurement, val.Ranges, path + ".Ranges", issues);
        }

        private static void ValidateKpiGoal(
            IMetadataProvider provider,
            AxAggregateMeasurement measurement,
            AxKPIGoal goal,
            string path,
            List<ValidationIssue> issues)
        {
            if (goal.GoalType == KPIGoalType.BasedOnMeasure)
            {
                ValidateMeasureGroupAndMeasure(measurement, goal.MeasureGroup, goal.Measure, path, issues);
            }
            else if (goal.GoalType == KPIGoalType.BasedOnExpression && !string.IsNullOrWhiteSpace(goal.ExpressionClassName))
            {
                ValidateClassAndMethod(provider, goal.ExpressionClassName, goal.ExpressionMethodName, path, issues);
            }

            ValidateRanges(provider, measurement, goal.Ranges, path + ".Ranges", issues);
        }

        private static void ValidateMeasureGroupAndMeasure(
            AxAggregateMeasurement measurement,
            string measureGroupName,
            string measureName,
            string path,
            List<ValidationIssue> issues)
        {
            if (measurement == null || string.IsNullOrWhiteSpace(measureGroupName))
                return;

            var mg = measurement.MeasureGroups?.FirstOrDefault(g =>
                string.Equals(g.Name, measureGroupName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (mg == null)
            {
                issues.Add(new ValidationIssue(
                    path + ".MeasureGroup",
                    "MeasureGroup '" + measureGroupName + "' was not found on AxAggregateMeasurement '" + measurement.Name + "'."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(measureName))
            {
                bool found = (mg.Measures != null && mg.Measures.Any(m => string.Equals(m.Name, measureName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    || (mg.CalculatedMeasures != null && mg.CalculatedMeasures.Any(cm => string.Equals(cm.Name, measureName.Trim(), StringComparison.OrdinalIgnoreCase)));
                if (!found)
                {
                    issues.Add(new ValidationIssue(
                        path + ".Measure",
                        "Measure '" + measureName + "' was not found in MeasureGroup '" + mg.Name + "' on '" + measurement.Name + "'."));
                }
            }
        }

        private static void ValidateRanges(
            IMetadataProvider provider,
            AxAggregateMeasurement measurement,
            IEnumerable<AxKPIRange> ranges,
            string path,
            List<ValidationIssue> issues)
        {
            if (ranges == null) return;
            int i = 0;
            foreach (var r in ranges)
            {
                string itemPath = path + "[" + i++ + "]";
                if (r == null || string.IsNullOrWhiteSpace(r.Name))
                {
                    issues.Add(new ValidationIssue(itemPath + ".Name", "AxKPIRange requires a non-empty Name."));
                    continue;
                }
                ValidateDimensionAndAttribute(provider, measurement, r.Dimension, r.Attribute, itemPath, issues);
            }
        }

        internal static void ValidateDimensionAndAttribute(
            IMetadataProvider provider,
            AxAggregateMeasurement measurement,
            string dimensionName,
            string attributeName,
            string path,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(dimensionName))
                return;

            string resolvedDimName = dimensionName.Trim();
            if (measurement?.MeasureGroups != null)
            {
                var dimOnMeas = measurement.MeasureGroups
                    .SelectMany(mg => mg.Dimensions ?? Enumerable.Empty<AxDimension>())
                    .FirstOrDefault(d => string.Equals(d.Name, resolvedDimName, StringComparison.OrdinalIgnoreCase));
                if (dimOnMeas != null && !string.IsNullOrWhiteSpace(dimOnMeas.DimensionName))
                    resolvedDimName = dimOnMeas.DimensionName.Trim();
            }

            AxAggregateDimension dim = provider.AggregateDimensions.Read(resolvedDimName);
            if (dim == null)
            {
                issues.Add(new ValidationIssue(
                    path + ".Dimension",
                    "AxAggregateDimension '" + resolvedDimName + "' was not found in AggregateDimensions."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(attributeName))
            {
                bool attrFound = dim.Attributes != null
                    && dim.Attributes.Any(a => string.Equals(a.Name, attributeName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!attrFound)
                {
                    issues.Add(new ValidationIssue(
                        path + ".Attribute",
                        "Dimension attribute '" + attributeName + "' was not found on AxAggregateDimension '" + dim.Name + "'."));
                }
            }
        }

        internal static void ValidateClassAndMethod(
            IMetadataProvider provider,
            string className,
            string methodName,
            string path,
            List<ValidationIssue> issues)
        {
            AxClass cls = provider.Classes.Read(className.Trim());
            if (cls == null)
            {
                issues.Add(new ValidationIssue(path + ".ExpressionClassName", "AxClass '" + className + "' was not found in Classes."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(methodName)
                && (cls.Methods == null || !cls.Methods.Any(m => string.Equals(m.Name, methodName.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                issues.Add(new ValidationIssue(
                    path + ".ExpressionMethodName",
                    "Method '" + methodName + "' was not found on class '" + cls.Name + "'."));
            }
        }

        private static void ValidateMenuItemByType(
            IMetadataProvider provider,
            MenuItemType itemType,
            string menuItemName,
            string path,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(menuItemName)) return;
            string trimmed = menuItemName.Trim();
            switch (itemType)
            {
                case MenuItemType.Display:
                    if (!provider.MenuItemDisplays.Exists(trimmed))
                        issues.Add(new ValidationIssue(path, "AxMenuItemDisplay '" + trimmed + "' was not found."));
                    break;
                case MenuItemType.Output:
                    if (!provider.MenuItemOutputs.Exists(trimmed))
                        issues.Add(new ValidationIssue(path, "AxMenuItemOutput '" + trimmed + "' was not found."));
                    break;
                case MenuItemType.Action:
                    if (!provider.MenuItemActions.Exists(trimmed))
                        issues.Add(new ValidationIssue(path, "AxMenuItemAction '" + trimmed + "' was not found."));
                    break;
            }
        }
    }
}
