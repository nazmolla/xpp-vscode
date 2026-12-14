using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.Tools
{
    /// <summary>
    /// Lists the objects of a D365FO model per type through the metadata API (the model manifest and each type's
    /// ListObjectsForModel). Runs on any thread: the readers use metadata providers of their own.
    /// </summary>
    internal sealed class ModelObjectLister
    {
        private const int DefaultLimit = 200;
        private const int MaxLimit = 1000;

        private readonly IModelCatalog _catalog;
        private readonly IMetadataReaders _readers;

        public ModelObjectLister(IModelCatalog catalog, IMetadataReaders readers)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
        }

        public string Handle(string idToken, string json)
        {
            string args = JsonHelpers.ExtractToolArgumentsObject(json);
            string modelName = JsonHelpers.ExtractArgString(args, "modelName", "model");
            string objectType = JsonHelpers.ExtractArgString(args, "objectType", "type");
            string nameFilter = JsonHelpers.ExtractArgString(args, "nameFilter");
            int offset = ParseInt(JsonHelpers.ExtractArgString(args, "offset"), 0);
            int limit = ParseInt(JsonHelpers.ExtractArgString(args, "limit", "maxResults"), DefaultLimit);
            if (offset < 0) offset = 0;
            if (limit < 1) limit = 1;
            if (limit > MaxLimit) limit = MaxLimit;

            if (string.IsNullOrWhiteSpace(modelName))
                return JsonHelpers.BuildToolResult(idToken, "Parameter 'modelName' is required.", isError: true);

            // objectType becomes a path segment; only allow plain Ax* type names.
            if (!string.IsNullOrWhiteSpace(objectType)
                && !System.Text.RegularExpressions.Regex.IsMatch(objectType.Trim(), "^Ax[A-Za-z]+$"))
                return JsonHelpers.BuildToolResult(idToken,
                    "Invalid objectType '" + objectType + "'. Use a D365FO type name such as AxClass or AxTable.", isError: true);

            try
            {
                var model = ResolveModel(modelName.Trim(), out string resolveError);
                if (model == null)
                    return JsonHelpers.BuildToolResult(idToken, resolveError, isError: true);

                return string.IsNullOrWhiteSpace(objectType)
                    ? JsonHelpers.BuildToolResult(idToken, BuildSummary(model))
                    : BuildListing(idToken, model, objectType.Trim(), nameFilter, offset, limit);
            }
            catch (Exception ex)
            {
                McpLogger.Log("xpp_list_model_objects error: " + ex);
                return JsonHelpers.BuildToolResult(idToken, "Failed to list model objects: " + ex.Message, isError: true);
            }
        }

        private List<KeyValuePair<string, int>> Counts(ModelEntry model) =>
            _readers.ObjectTypes.Select(t => new KeyValuePair<string, int>(t, _readers.NamesInModel(t, model.Name).Count)).Where(c => c.Value > 0).ToList();

        private string BuildSummary(ModelEntry model)
        {
            var counts = Counts(model);
            var sb = new StringBuilder();
            AppendModelHeader(sb, model);
            sb.AppendLine("Total objects: " + counts.Sum(c => c.Value));
            sb.AppendLine();
            sb.AppendLine("Objects per type:");
            foreach (var c in counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine("  " + c.Key + ": " + c.Value);
            sb.AppendLine();
            sb.Append("Call again with objectType (and optionally nameFilter/offset/limit) to list names for one type.");
            return sb.ToString();
        }

        private string BuildListing(string idToken, ModelEntry model, string objectType,
            string nameFilter, int offset, int limit)
        {
            var all = _readers.IsObjectType(objectType) ? _readers.NamesInModel(objectType, model.Name) : new List<string>();
            if (all.Count == 0)
            {
                var available = Counts(model).Select(c => c.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
                return JsonHelpers.BuildToolResult(idToken,
                    "Model '" + model.Name + "' has no " + objectType + " objects. Types present: "
                    + string.Join(", ", available));
            }

            IEnumerable<string> names = all;
            if (!string.IsNullOrWhiteSpace(nameFilter))
            {
                string f = nameFilter.Trim();
                names = names.Where(n => n.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            var sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var page = sorted.Skip(offset).Take(limit).ToList();

            var sb = new StringBuilder();
            AppendModelHeader(sb, model);
            sb.AppendLine("Type: " + objectType
                + (string.IsNullOrWhiteSpace(nameFilter) ? "" : "  Filter: '" + nameFilter.Trim() + "'"));
            sb.AppendLine(page.Count == 0
                ? "No objects in range (total matching: " + sorted.Count + ")."
                : "Showing " + (offset + 1) + "-" + (offset + page.Count) + " of " + sorted.Count + ":");
            foreach (string n in page)
                sb.AppendLine(n);
            if (offset + page.Count < sorted.Count)
                sb.Append("More results: call again with offset=" + (offset + page.Count) + ".");
            return JsonHelpers.BuildToolResult(idToken, sb.ToString().TrimEnd());
        }

        private static void AppendModelHeader(StringBuilder sb, ModelEntry model)
        {
            sb.AppendLine("Model: " + model.Name + "  Package: " + model.Package
                + "  (" + (model.IsCustom ? "custom, editable" : "reference, read-only") + ")");
        }

        private ModelEntry ResolveModel(string modelName, out string error)
        {
            error = null;
            var models = _catalog.Models;
            var model = _catalog.Find(modelName);
            if (model != null) return model;

            // Agents often pass the package name (ApplicationSuite) instead of the model (Foundation).
            var inPackage = models.Where(m => string.Equals(m.Package, modelName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (inPackage.Count == 1) return inPackage[0];

            if (models.Count == 0)
            {
                error = "No D365FO metadata folders found. Check the active D365FO configuration (XPPConfig) on this machine.";
                return null;
            }
            if (inPackage.Count > 1)
            {
                error = "'" + modelName + "' is a package with several models: " + string.Join(", ", inPackage.Select(m => m.Name).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                    + ". Pass one of these model names.";
                return null;
            }

            var similar = models.Select(m => m.Name)
                .Where(k => k.IndexOf(modelName, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();
            error = "Model '" + modelName + "' not found."
                + (similar.Count > 0 ? " Similar models: " + string.Join(", ", similar) : " Use xpp_list_models to see model names.");
            return null;
        }
        private static int ParseInt(string s, int fallback) =>
            int.TryParse(s, out int v) ? v : fallback;
    }
}
