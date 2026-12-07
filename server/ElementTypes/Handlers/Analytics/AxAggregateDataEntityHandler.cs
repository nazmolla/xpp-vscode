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
    /// First-class handler for <see cref="AxAggregateDataEntity"/>.
    /// Instantiates Visual Studio's default template (<c>AggregateViewDataSource.Name = "DataSource"</c>,
    /// <c>IsReadOnly = Yes</c>, 5 <c>Auto*</c> <c>FieldGroups</c>), validates <c>AggregateViewDataSource</c>
    /// (<c>AggregateMeasurements</c> / <c>AggregateDimensions</c>), mapped measures &amp; dimension attributes,
    /// EDTs/enums, <c>ConfigurationKey</c>, and runs <c>AxAggregateDataEntityValidator</c>.
    /// </summary>
    public sealed class AxAggregateDataEntityHandler : ElementHandler<AxAggregateDataEntity>
    {
        public AxAggregateDataEntityHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxAggregateDataEntity",
                providerAccessor,
                new DelegateElementTemplate<AxAggregateDataEntity>(VsTemplateDefaults.CreateAggregateDataEntity),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxAggregateDataEntity candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (!string.IsNullOrWhiteSpace(candidate.ConfigurationKey)
                && !provider.ConfigurationKeys.Exists(candidate.ConfigurationKey.Trim()))
            {
                issues.Add(new ValidationIssue(
                    "ConfigurationKey",
                    "ConfigurationKey '" + candidate.ConfigurationKey + "' was not found in ConfigurationKeys."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.FormRef) && !provider.MenuItemDisplays.Exists(candidate.FormRef.Trim()))
                issues.Add(new ValidationIssue("FormRef", "AxMenuItemDisplay '" + candidate.FormRef + "' was not found in MenuItemDisplays."));

            AxAggregateMeasurement measurement = null;
            AxAggregateDimension rootDimension = null;

            if (candidate.AggregateViewDataSource != null)
            {
                var ds = candidate.AggregateViewDataSource;
                if (string.IsNullOrWhiteSpace(ds.Name))
                    ds.Name = "DataSource";

                if (!string.IsNullOrWhiteSpace(ds.Measurement))
                {
                    measurement = provider.AggregateMeasurements.Read(ds.Measurement.Trim());
                    if (measurement == null)
                    {
                        issues.Add(new ValidationIssue(
                            "AggregateViewDataSource.Measurement",
                            "AxAggregateMeasurement '" + ds.Measurement + "' was not found in AggregateMeasurements."));
                    }
                }

                if (!string.IsNullOrWhiteSpace(ds.Table))
                {
                    string src = ds.Table.Trim();
                    measurement = measurement ?? provider.AggregateMeasurements.Read(src);
                    rootDimension = provider.AggregateDimensions.Read(src);
                    if (measurement == null && rootDimension == null
                        && !provider.Tables.Exists(src) && !provider.Views.Exists(src))
                    {
                        issues.Add(new ValidationIssue(
                            "AggregateViewDataSource.Table",
                            "Aggregate data source '" + src + "' was not found in AggregateMeasurements, AggregateDimensions, Tables, or Views."));
                    }
                }
            }

            if (candidate.Fields != null)
            {
                for (int i = 0; i < candidate.Fields.Count; i++)
                {
                    var field = candidate.Fields[i];
                    string fPath = "Fields[" + i + "]";
                    if (field == null || string.IsNullOrWhiteSpace(field.Name))
                    {
                        issues.Add(new ValidationIssue(fPath + ".Name", "AxAggregateDataEntityField requires a non-empty Name."));
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(field.ConfigurationKey)
                        && !provider.ConfigurationKeys.Exists(field.ConfigurationKey.Trim()))
                    {
                        issues.Add(new ValidationIssue(
                            fPath + ".ConfigurationKey",
                            "ConfigurationKey '" + field.ConfigurationKey + "' was not found in ConfigurationKeys."));
                    }

                    if (field is AxAggregateDataEntityMappedField mapped)
                    {
                        if (!string.IsNullOrWhiteSpace(mapped.ExtendedDataType)
                            && !provider.Edts.Exists(mapped.ExtendedDataType.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                fPath + ".ExtendedDataType",
                                "EDT '" + mapped.ExtendedDataType + "' was not found in Edts."));
                        }

                        if (!string.IsNullOrWhiteSpace(mapped.Measure) && measurement != null)
                        {
                            bool measureFound;
                            if (!string.IsNullOrWhiteSpace(mapped.MeasureGroup))
                            {
                                var mg = measurement.MeasureGroups?.FirstOrDefault(g =>
                                    string.Equals(g.Name, mapped.MeasureGroup.Trim(), StringComparison.OrdinalIgnoreCase));
                                measureFound = mg != null
                                    && ((mg.Measures != null && mg.Measures.Any(m => string.Equals(m.Name, mapped.Measure.Trim(), StringComparison.OrdinalIgnoreCase)))
                                        || (mg.CalculatedMeasures != null && mg.CalculatedMeasures.Any(cm => string.Equals(cm.Name, mapped.Measure.Trim(), StringComparison.OrdinalIgnoreCase))));
                            }
                            else
                            {
                                measureFound = (measurement.MeasureGroups ?? Enumerable.Empty<AxMeasureGroup>())
                                    .Any(mg => (mg.Measures != null && mg.Measures.Any(m => string.Equals(m.Name, mapped.Measure.Trim(), StringComparison.OrdinalIgnoreCase)))
                                        || (mg.CalculatedMeasures != null && mg.CalculatedMeasures.Any(cm => string.Equals(cm.Name, mapped.Measure.Trim(), StringComparison.OrdinalIgnoreCase))));
                            }

                            if (!measureFound)
                            {
                                issues.Add(new ValidationIssue(
                                    fPath + ".Measure",
                                    "Measure '" + mapped.Measure + "' was not found on AxAggregateMeasurement '" + measurement.Name + "'."));
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(mapped.Dimension))
                        {
                            AxKpiHandler.ValidateDimensionAndAttribute(
                                provider,
                                measurement,
                                mapped.Dimension,
                                mapped.Attribute,
                                fPath,
                                issues);
                        }
                        else if (!string.IsNullOrWhiteSpace(mapped.Attribute) && rootDimension != null)
                        {
                            bool attrFound = rootDimension.Attributes != null
                                && rootDimension.Attributes.Any(a => string.Equals(a.Name, mapped.Attribute.Trim(), StringComparison.OrdinalIgnoreCase));
                            if (!attrFound)
                            {
                                issues.Add(new ValidationIssue(
                                    fPath + ".Attribute",
                                    "Attribute '" + mapped.Attribute + "' was not found on AxAggregateDimension '" + rootDimension.Name + "'."));
                            }
                        }
                    }
                    else if (field is AxAggregateDataEntityUnMappedField unmapped)
                    {
                        if (!string.IsNullOrWhiteSpace(unmapped.ExtendedDataType)
                            && !provider.Edts.Exists(unmapped.ExtendedDataType.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                fPath + ".ExtendedDataType",
                                "EDT '" + unmapped.ExtendedDataType + "' was not found in Edts."));
                        }

                        if (unmapped is AxAggregateDataEntityUnmappedFieldEnum enumField
                            && !string.IsNullOrWhiteSpace(enumField.EnumType)
                            && !provider.Enums.Exists(enumField.EnumType.Trim()))
                        {
                            issues.Add(new ValidationIssue(
                                fPath + ".EnumType",
                                "Enum '" + enumField.EnumType + "' was not found in Enums."));
                        }

                        if (unmapped.IsComputedField == NoYes.Yes && !string.IsNullOrWhiteSpace(unmapped.ExpressionClassName))
                        {
                            AxKpiHandler.ValidateClassAndMethod(
                                provider,
                                unmapped.ExpressionClassName,
                                unmapped.ExpressionMethodName,
                                fPath,
                                issues);
                        }
                    }
                }
            }

            return issues;
        }
    }
}
