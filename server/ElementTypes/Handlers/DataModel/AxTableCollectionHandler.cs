using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class TableCollectionPatch
    {
        public List<string> Tables { get; } = new List<string>();
        public List<string> RemoveTables { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxTableCollection"/> supporting <c>tables</c> and <c>removeTables</c>.
    /// </summary>
    public sealed class TableCollectionPatcher : IncrementalPatcherBase<AxTableCollection, TableCollectionPatch>
    {
        private static readonly string[] CreateKeys = { "tables" };
        private static readonly string[] UpdateKeys = { "tables", "removeTables" };

        public TableCollectionPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<TableCollectionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxTableCollection current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new TableCollectionPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<TableCollectionPatch>(patch, errors, warnings);

            if (PatchJsonReader.TryGetRaw(rawRequest, "tables", out object rawTables) && rawTables != null)
            {
                if (rawTables is string || rawTables is System.Collections.IDictionary || !(rawTables is System.Collections.IEnumerable seq))
                {
                    errors.Add(new ValidationIssue("tables", "Expected JSON array of table names or { name } objects.", "array"));
                }
                else
                {
                    int idx = 0;
                    foreach (object item in seq)
                    {
                        if (item is string s && !string.IsNullOrWhiteSpace(s))
                        {
                            patch.Tables.Add(s.Trim());
                        }
                        else if (PatchJsonReader.AsDictionary(item) is IReadOnlyDictionary<string, object> d)
                        {
                            string tn = PatchJsonReader.ReadString(d, "name", "Name", "table", "Table")?.Trim();
                            if (!string.IsNullOrWhiteSpace(tn)) patch.Tables.Add(tn);
                            else errors.Add(new ValidationIssue("tables[" + idx + "]", "Table reference requires 'name'."));
                        }
                        else
                        {
                            errors.Add(new ValidationIssue("tables[" + idx + "]", "Expected non-empty table name string."));
                        }
                        idx++;
                    }
                }
            }

            if (!isCreate)
            {
                var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeTables", "removeTables", errors);
                if (removals != null)
                {
                    var own = new HashSet<string>(
                        (current?.Tables ?? Enumerable.Empty<AxTableCollectionTableReference>()).Where(t => t != null && !string.IsNullOrEmpty(t.Name)).Select(t => t.Name),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (string rm in removals)
                    {
                        if (string.IsNullOrWhiteSpace(rm))
                        {
                            errors.Add(new ValidationIssue("removeTables", "Table name cannot be empty."));
                        }
                        else if (!own.Contains(rm.Trim()))
                        {
                            errors.Add(new ValidationIssue("removeTables", "Table '" + rm.Trim() + "' is not in table collection '" + (current?.Name ?? "") + "'."));
                        }
                        else
                        {
                            patch.RemoveTables.Add(rm.Trim());
                        }
                    }
                }
            }

            return new PatchPlan<TableCollectionPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxTableCollection target, TableCollectionPatch patch)
        {
            var report = new List<string>();

            foreach (string rm in patch.RemoveTables)
            {
                var hit = target.Tables.FirstOrDefault(t => string.Equals(t.Name, rm, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Tables.Remove(hit.Name))
                    report.Add("Table removed from collection: " + hit.Name);
            }

            foreach (string tn in patch.Tables)
            {
                if (target.Tables.Any(t => string.Equals(t.Name, tn, StringComparison.OrdinalIgnoreCase)))
                    continue;
                target.Tables.Add(new AxTableCollectionTableReference { Name = tn });
                report.Add("Table added to collection: " + tn);
            }

            return report;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxTableCollection"/> (<c>IMetadataProvider.TableCollections</c>).
    /// </summary>
    public sealed class AxTableCollectionHandler : ElementHandler<AxTableCollection>
    {
        private readonly IReadOutputWriter _readOutput;

        public AxTableCollectionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IReadOutputWriter readOutput,
            TableCollectionPatcher patcher = null,
            IElementTemplate<AxTableCollection> template = null)
            : base(
                "AxTableCollection",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxTableCollection>("AxTableCollection"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new TableCollectionPatcher())
        {
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxTableCollection candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate.Tables == null)
                return issues;

            for (int i = 0; i < candidate.Tables.Count; i++)
            {
                var tr = candidate.Tables[i];
                if (tr == null || string.IsNullOrWhiteSpace(tr.Name))
                {
                    issues.Add(new ValidationIssue("Tables[" + i + "].Name", "Table reference Name cannot be empty."));
                    continue;
                }
                if (!DataModelReferenceLookup.TableExists(provider, tr.Name))
                {
                    issues.Add(new ValidationIssue("Tables[" + tr.Name + "]", "Table '" + tr.Name + "' does not exist in IMetadataProvider.Tables."));
                    continue;
                }

                // A table collection shares the data of its tables across the companies of a virtual company, so it only makes
                // sense for regular tables that save data per company (as in both standard collections).
                var table = DataModelReferenceLookup.ReadTable(provider, tr.Name);
                if (table == null) continue;
                if (table.TableType.ToString() != "Regular")
                {
                    issues.Add(new ValidationIssue("Tables[" + tr.Name + "]", "Table '" + tr.Name + "' is a " + table.TableType
                        + " table. A table collection shares stored data across the companies of a virtual company, so it can only hold regular tables "
                        + "that save data per company (both standard collections hold only those). Remove it from 'tables'."));
                }
                else if (table.SaveDataPerCompany == NoYes.No)
                {
                    issues.Add(new ValidationIssue("Tables[" + tr.Name + "]", "Table '" + tr.Name + "' has SaveDataPerCompany=No: its data is already shared "
                        + "by all companies, so it has no place in a table collection (which shares per-company data across a virtual company; both standard "
                        + "collections hold only company-specific tables). Remove it from 'tables'."));
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxTableCollection element, IMetadataProvider provider, ReadObjectResult result)
        {
            _readOutput.AddReadArray(result, "tables",
                (element.Tables ?? Enumerable.Empty<AxTableCollectionTableReference>()).Where(t => t != null && !string.IsNullOrEmpty(t.Name)).Select(t => t.Name).ToList());
        }
    }
}
