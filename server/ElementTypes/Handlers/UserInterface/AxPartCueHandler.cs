using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxPartCue"/> (<c>IMetadataProvider.PartCues</c>).
    /// Validates <c>MenuItemName</c> in <c>provider.MenuItemDisplays</c>, <c>Table</c>/<c>DataField</c>,
    /// <c>PreviewPartReference</c>, and referenced <c>Query</c> if set.
    /// </summary>
    public sealed class AxPartCueHandler : ElementHandler<AxPartCue>
    {
        public AxPartCueHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IElementTemplate<AxPartCue> template = null)
            : base(
                "AxPartCue",
                providerAccessor,
                template ?? new DelegateElementTemplate<AxPartCue>(CreateWithStandardDefaults),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        // Standard cues always set CueMax (50 on 73 of 106, never 0); 0 shows no count.
        private static AxPartCue CreateWithStandardDefaults(string name, IReadOnlyDictionary<string, string> properties)
        {
            var cue = VsTemplateDefaults.CreatePartCue(name);
            cue.CueMax = 50;
            return cue;
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxPartCue candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (isCreate && string.IsNullOrWhiteSpace(candidate.Label))
                issues.Add(new ValidationIssue("Label", "AxPartCue '" + candidate.Name + "' requires 'Label' (a label id such as @MyLabels:OpenOrders): every standard cue has one; it is the text on the tile."));

            if (candidate.ShowSum == Microsoft.Dynamics.AX.Metadata.Core.MetaModel.NoYes.Yes
                && !string.IsNullOrWhiteSpace(candidate.Table) && !string.IsNullOrWhiteSpace(candidate.DataField))
            {
                var field = DataModelReferenceLookup.ResolveSourceField(provider, candidate.Table, candidate.DataField).UnderlyingTableField;
                if (field != null && !(field is AxTableFieldReal) && !(field is AxTableFieldInt))
                    issues.Add(new ValidationIssue("DataField", "ShowSum sums DataField, but '" + candidate.Table + "." + candidate.DataField + "' is not a number ("
                        + field.GetType().Name.Replace("AxTableField", "") + "). Use an amount or quantity field (Real or Int), or set ShowSum to No to show the record count."));
            }

            if (string.IsNullOrWhiteSpace(candidate.MenuItemName))
            {
                issues.Add(new ValidationIssue("MenuItemName", "AxPartCue '" + candidate.Name + "' requires 'MenuItemName' naming an existing AxMenuItemDisplay."));
            }
            else
            {
                var mi = provider.MenuItemDisplays.Read(candidate.MenuItemName);
                if (mi == null)
                {
                    issues.Add(new ValidationIssue("MenuItemName", "Display menu item '" + candidate.MenuItemName + "' not found in IMetadataProvider.MenuItemDisplays."));
                }
                else if (!string.IsNullOrWhiteSpace(mi.Query) && !provider.Queries.Exists(mi.Query))
                {
                    issues.Add(new ValidationIssue("MenuItemName", "Display menu item '" + candidate.MenuItemName + "' references non-existent Query '" + mi.Query + "'."));
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate.Table))
            {
                if (!DataModelReferenceLookup.TableLikeExists(provider, candidate.Table))
                {
                    issues.Add(new ValidationIssue("Table", "Table '" + candidate.Table + "' not found."));
                }
                else if (!string.IsNullOrWhiteSpace(candidate.DataField)
                         && !DataModelReferenceLookup.TableOrViewHasField(provider, candidate.Table, candidate.DataField, out _))
                {
                    issues.Add(new ValidationIssue("DataField", "DataField '" + candidate.DataField + "' not found on '" + candidate.Table + "' or its extensions."));
                }
            }
            else if (!string.IsNullOrWhiteSpace(candidate.DataField))
            {
                issues.Add(new ValidationIssue("DataField", "DataField '" + candidate.DataField + "' requires 'Table' to be set."));
            }

            if (!string.IsNullOrWhiteSpace(candidate.PreviewPartReference)
                && !provider.MenuItemDisplays.Exists(candidate.PreviewPartReference)
                && !provider.InfoParts.Exists(candidate.PreviewPartReference)
                && !provider.FormParts.Exists(candidate.PreviewPartReference))
            {
                issues.Add(new ValidationIssue("PreviewPartReference", "PreviewPartReference '" + candidate.PreviewPartReference + "' not found."));
            }

            string queryProp = candidate.GetType().GetProperty("Query")?.GetValue(candidate) as string;
            if (!string.IsNullOrWhiteSpace(queryProp) && !provider.Queries.Exists(queryProp))
            {
                issues.Add(new ValidationIssue("Query", "Query '" + queryProp + "' not found."));
            }

            return issues;
        }
    }
}
