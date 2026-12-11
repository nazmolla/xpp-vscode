using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// The staging table of a data management entity compared with the one the staging table builder (Visual Studio's data
    /// entity wizard) creates. Older versions enabled data management without generating the staging table.
    /// Never fixed automatically: staging tables store data and need a database sync.
    /// </summary>
    public sealed class DataEntityStagingConformanceRule : IConformanceRule
    {
        public const string StagingTable = "entity-staging-table";
        public const string StagingStructure = "staging-structure";

        private readonly IDataEntityStagingTableBuilder _staging;

        public DataEntityStagingConformanceRule(IDataEntityStagingTableBuilder staging)
        {
            _staging = staging ?? throw new ArgumentNullException(nameof(staging));
        }

        public IReadOnlyCollection<string> Ids { get; } = new[] { StagingTable, StagingStructure };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxDataEntityView entity) || entity.DataManagementEnabled != NoYes.Yes) return;
            string name = string.IsNullOrWhiteSpace(entity.DataManagementStagingTable) ? null : entity.DataManagementStagingTable.Trim();
            AxTable actual = name == null ? null : subject.Provider.Tables.Read(name);
            if (actual == null)
            {
                string expectedName = name ?? _staging.DefaultStagingName(entity.Name);
                findings.Add(new ConformanceFinding(StagingTable, ConformanceSeverity.Error, "DataManagementStagingTable",
                    "Data entity '" + entity.Name + "' has DataManagementEnabled = Yes but " + (name == null ? "no staging table" : "its staging table '" + name + "' does not exist")
                    + ", so data management cannot import or export it.",
                    "standard entities with data management enabled name an existing staging table",
                    "Manual: update the entity (xpp_update_object with properties { DataManagementEnabled: 'Yes' }): F&O Studio generates staging table '"
                    + expectedName + "' as Visual Studio's wizard does; then build and synchronize the database."));
                return;
            }

            AxTable expected = _staging.BuildStagingTable(entity, actual.Name, subject.Provider, new List<string>(), out _);
            if (expected == null) return;
            var actualFields = new HashSet<string>(actual.Fields?.Where(f => f != null).Select(f => f.Name) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var managementFields = expected.FieldGroups?.FirstOrDefault(g => g.Name == "ExtensionList")?.Fields?.Select(f => f.DataField).ToList() ?? new List<string>();
            var missing = managementFields.Where(f => !string.IsNullOrEmpty(f) && !actualFields.Contains(f)).ToList();
            if (missing.Count > 0)
                findings.Add(new ConformanceFinding(StagingStructure, ConformanceSeverity.Error, "DataManagementStagingTable",
                    "Staging table '" + actual.Name + "' lacks the data management field(s) " + string.Join(", ", missing)
                    + ": the data management framework fills and reads them for every import and export.",
                    "every standard staging table has DefinitionGroup, ExecutionId, IsSelected and TransferStatus (field group ExtensionList)",
                    "Manual (the staging table stores data): add the fields as Visual Studio's wizard does, or delete the staging table and update the entity so "
                    + "F&O Studio generates it again; then build and synchronize."));
            if (actual.TableGroup != expected.TableGroup)
                findings.Add(new ConformanceFinding(StagingStructure, ConformanceSeverity.Warning, "DataManagementStagingTable.TableGroup",
                    "Staging table '" + actual.Name + "' has TableGroup " + actual.TableGroup + "; staging tables use " + expected.TableGroup + ".",
                    "staging tables of Visual Studio's data entity wizard use TableGroup Staging",
                    "Manual: set TableGroup to " + expected.TableGroup + " on the staging table."));
        }
    }
}
