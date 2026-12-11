using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxTile"/> (<c>IMetadataProvider.Tiles</c>) providing full
    /// <c>Create</c>, <c>Update</c>, <c>Read</c>, and reference validation (<c>MenuItemName</c>, <c>Query</c>,
    /// <c>CountryRegionCodes</c>, <c>ConfigurationKey</c>, and <c>KPI</c> when <c>Type == TileType.KPI</c>).
    /// </summary>
    public sealed class AxTileHandler : ElementHandler<AxTile>
    {
        private static readonly Regex CountryRegionTokenPattern = new Regex(@"^[A-Za-z]{2,3}$", RegexOptions.Compiled);

        public AxTileHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IElementTemplate<AxTile> template = null)
            : base(
                "AxTile",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxTile>("AxTile"),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxTile candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            // 1. MenuItemName validation (MenuItemDisplays by default, or MenuItemOutputs / MenuItemActions per MenuItemType)
            if (!string.IsNullOrWhiteSpace(candidate.MenuItemName))
            {
                if (!DataModelReferenceLookup.MenuItemExistsForType(provider, candidate.MenuItemType, candidate.MenuItemName))
                {
                    issues.Add(new ValidationIssue(
                        "MenuItemName",
                        "MenuItem" + candidate.MenuItemType + " '" + candidate.MenuItemName + "' not found."));
                }
            }

            // Standard: MenuItemName on 759 of 762 Standard/Count tiles; the one Link tile has a URL.
            string tileType = candidate.Type.ToString();
            if ((tileType == "Standard" || tileType == "Count") && string.IsNullOrWhiteSpace(candidate.MenuItemName))
                issues.Add(new ValidationIssue("MenuItemName", "A " + tileType + " tile needs MenuItemName: the menu item (usually a display item) it opens"
                    + (tileType == "Count" ? " and whose list it counts" : "") + "."));
            if (tileType == "Link" && string.IsNullOrWhiteSpace(ReadProperty(candidate, "URL") ?? ReadProperty(candidate, "Url")))
                issues.Add(new ValidationIssue("URL", "A Link tile needs URL: the address it opens."));

            // 2. Query validation
            if (!string.IsNullOrWhiteSpace(candidate.Query) && !provider.Queries.Exists(candidate.Query))
            {
                issues.Add(new ValidationIssue("Query", "AxQuery '" + candidate.Query + "' not found in Queries."));
            }

            // 3. KPI validation when Type == TileType.KPI (or whenever KPI is specified)
            if (candidate.Type == TileType.KPI)
            {
                if (string.IsNullOrWhiteSpace(candidate.KPI))
                    issues.Add(new ValidationIssue("KPI", "AxTile '" + candidate.Name + "' has Type=KPI and requires 'KPI' naming an existing AxKPI."));
                else if (!provider.KPIs.Exists(candidate.KPI))
                    issues.Add(new ValidationIssue("KPI", "AxKPI '" + candidate.KPI + "' not found in KPIs."));
            }
            else if (!string.IsNullOrWhiteSpace(candidate.KPI) && !provider.KPIs.Exists(candidate.KPI))
            {
                issues.Add(new ValidationIssue("KPI", "AxKPI '" + candidate.KPI + "' not found in KPIs."));
            }

            // 4. CountryRegionCodes validation (comma-separated ISO 2/3-letter country/region codes)
            if (!string.IsNullOrWhiteSpace(candidate.CountryRegionCodes))
            {
                var invalidTokens = candidate.CountryRegionCodes
                    .Split(',')
                    .Select(t => t.Trim())
                    .Where(t => t.Length == 0 || !CountryRegionTokenPattern.IsMatch(t))
                    .ToList();

                if (invalidTokens.Count > 0)
                {
                    issues.Add(new ValidationIssue(
                        "CountryRegionCodes",
                        "Invalid CountryRegionCodes '" + candidate.CountryRegionCodes + "' (expected comma-separated ISO 2-3 letter codes, e.g. 'US,CA,GB')."));
                }
            }

            // 5. ConfigurationKey validation
            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
            {
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));
            }

            return issues;
        }

        // Read by name (the property is URL or Url depending on the platform).
        private static string ReadProperty(object item, string property) =>
            item?.GetType().GetProperty(property)?.GetValue(item)?.ToString();

        protected override void OnAfterCommit(AxTile committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (committed.Type.ToString() == "Count" && committed.MenuItemType == MenuItemType.Action)
                reportLines.Add("WARNING: Count tile " + committed.Name + " opens action menu item " + committed.MenuItemName
                    + ": a Count tile counts the records of a list, so it normally opens a display menu item (form or query); "
                    + "no standard Count tile uses an action item without a URL.");
        }
    }
}
