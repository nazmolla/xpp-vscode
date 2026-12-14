using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.AnalysisServices.Tabular;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using XppVsCode.Server.MetaModel;
using Xunit;

namespace XppVsCode.Server.Tests
{
    /// <summary>
    /// The BI generators' output loaded by Microsoft's own parsers: TMDL by the Tabular Object Model, SQL by ScriptDom.
    /// Substring checks on our own output missed invalid files before (v0.19.0).
    /// </summary>
    public class BiOutputParserTests
    {
        [Fact]
        public void XdsInventoryIncludesNestedPolymorphicEntitiesAndPolicyContext()
        {
            var child = new Microsoft.Dynamics.AX.Metadata.MetaModel.AxSecurityPolicyConstrainedTable { Name = "XvsChild" };
            var parent = new Microsoft.Dynamics.AX.Metadata.MetaModel.AxSecurityPolicyConstrainedExpression { Name = "XvsParent" };
            parent.ConstrainedTables.Add(child);
            var root = new Microsoft.Dynamics.AX.Metadata.MetaModel.AxSecurityPolicy
            {
                Name = "XvsPolicy", PrimaryTable = "XvsPrimary", Query = "XvsQuery",
                ContextType = Microsoft.Dynamics.AX.Metadata.Core.MetaModel.SecurityPolicyContextType.RoleName, ContextString = "XvsContext", RoleName = "XvsRole",
                Operation = Microsoft.Dynamics.AX.Metadata.Core.MetaModel.SecurityPolicyApplicability.AllOperations,
            };
            root.ConstrainedTables.Add(parent);
            var policy = DataLineageService.ParseSecurityPolicy(root, "XvsPolicy");
            Assert.Equal(new[] { "XvsParent", "XvsChild" }, policy.ConstrainedTables);
            Assert.Equal("XvsContext", policy.ContextString);
            Assert.Equal("AllOperations", policy.Operation);
            root.Enabled = Microsoft.Dynamics.AX.Metadata.Core.MetaModel.NoYes.No;
            Assert.Null(DataLineageService.ParseSecurityPolicy(root, "XvsPolicy"));
        }

        private static Dictionary<string, object> Field(string name, string type, string label, string enumType = null) => new Dictionary<string, object>
        {
            ["name"] = name, ["type"] = type, ["label"] = label, ["enumType"] = enumType, ["helpText"] = "Help for " + name + "\nsecond line",
        };

        private static Dictionary<string, object> Relation(string name, string related, params (string field, string relatedField, string value)[] constraints) => new Dictionary<string, object>
        {
            ["name"] = name,
            ["relatedTable"] = related,
            ["constraints"] = constraints.Select(c =>
            {
                var d = new Dictionary<string, object>();
                if (c.field != null) d["field"] = c.field;
                if (c.relatedField != null) d["relatedField"] = c.relatedField;
                if (c.value != null) d["value"] = c.value;
                return d;
            }).ToList(),
        };

        private static Dictionary<string, object> Table(string name, string label, string group, bool perCompany, List<string> pk,
            List<Dictionary<string, object>> fields, List<Dictionary<string, object>> relations, Dictionary<string, Dictionary<string, object>> enums = null) => new Dictionary<string, object>
        {
            ["name"] = name, ["label"] = label, ["helpText"] = "Table " + name, ["tableGroup"] = group, ["saveDataPerCompany"] = perCompany,
            ["validTimeState"] = "None", ["primaryKey"] = pk, ["fields"] = fields, ["relations"] = relations,
            ["enums"] = enums ?? new Dictionary<string, Dictionary<string, object>>(),
        };

        /// <summary>
        /// A fact with: a per-company dimension (natural key not unique across companies), a global dimension (unique key),
        /// a composite relation, a fixed-value relation, two relations to the same table (second filter path), labels that
        /// need quoting, a duplicate label and a container field.
        /// </summary>
        private static List<Dictionary<string, object>> SampleTables()
        {
            var statusEnum = new Dictionary<string, object>
            {
                ["isExtensible"] = false,
                ["values"] = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["value"] = 0, ["name"] = "Open", ["label"] = "Open \"order\"" },
                    new Dictionary<string, object> { ["value"] = 1, ["name"] = "Closed", ["label"] = "Closed" },
                },
            };
            var invoice = Table("XvsInvoice", "Customer's invoice", "Transaction", true, new List<string> { "DataAreaId", "InvoiceId" },
                new List<Dictionary<string, object>>
                {
                    Field("InvoiceId", "String", "Invoice"),
                    Field("CustAccount", "String", "Customer account"),
                    Field("InvoiceAccount", "String", "Invoice account"),
                    Field("CurrencyCode", "String", "Currency"),
                    Field("Amount", "Real", "Amount"),
                    Field("InvoiceDate", "Date", "Date"),
                    Field("Status", "Enum", "Status", "XvsStatus"),
                    Field("Packed", "Container", "Packed"),
                    Field("Notes", "String", "Amount"),       // duplicate label
                    Field("CustGroupRef", "Int64", "Group reference"),
                },
                new List<Dictionary<string, object>>
                {
                    Relation("Customer", "XvsCustomer", ("CustAccount", "AccountNum", null)),
                    Relation("InvoiceCustomer", "XvsCustomer", ("InvoiceAccount", "AccountNum", null)),
                    Relation("Currency", "XvsCurrency", ("CurrencyCode", "Code", null)),
                    Relation("CustomerComposite", "XvsCustomer", ("Notes", "Name", null), ("InvoiceId", "AccountNum", null)),
                    Relation("Fixed", "XvsCurrency", ("InvoiceId", "Txt", null), (null, "Code", "1")),
                    Relation("Group", "XvsGroup", ("CustGroupRef", "RecId", null)),
                },
                new Dictionary<string, Dictionary<string, object>> { ["XvsStatus"] = statusEnum });
            var customer = Table("XvsCustomer", "Customer", "Main", true, new List<string> { "DataAreaId", "AccountNum" },
                new List<Dictionary<string, object>> { Field("AccountNum", "String", "Customer account"), Field("Name", "String", "Name") },
                new List<Dictionary<string, object>>());
            var currency = Table("XvsCurrency", "Currency 'ISO'", "Group", false, new List<string> { "Code" },
                new List<Dictionary<string, object>> { Field("Code", "String", "Currency"), Field("Txt", "String", "Description") },
                new List<Dictionary<string, object>>());
            var group = Table("XvsGroup", "Customer", "Group", true, new List<string> { "RecId" },   // same label as XvsCustomer
                new List<Dictionary<string, object>> { Field("GroupId", "String", "Group") },
                new List<Dictionary<string, object>>());
            return new List<Dictionary<string, object>> { invoice, customer, currency, group };
        }

        private static string Src(Column c) => (c as DataColumn)?.SourceColumn;

        private static Database Load(Dictionary<string, string> files)
        {
            string dir = Path.Combine(Path.GetTempPath(), "xvs-tmdl-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var kv in files)
                {
                    string path = Path.Combine(dir, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, kv.Value);
                }
                return TmdlSerializer.DeserializeDatabaseFromFolder(dir);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
        }

        [Theory]
        [InlineData("directLake")]
        [InlineData("import")]
        public void SemanticModelLoadsInTabularObjectModel(string mode)
        {
            var model = DataLineageService.ComposeSemanticModel("XvsModel", "en-US", mode, SampleTables(), includeEnumTables: true);
            var db = Load(model.Files);
            var m = db.Model;

            Assert.Equal(model.Relationships.Count, m.Relationships.Count);
            Assert.Contains(m.Tables, t => t.Name == "Company");
            Assert.Contains(m.Tables, t => t.Name == "Customer's invoice");
            Assert.Contains(m.Tables, t => t.Name == "Currency 'ISO'");
            Assert.Equal(2, m.Tables.Count(t => t.Name.StartsWith("Customer", StringComparison.Ordinal) && t.Name != "Customer's invoice"));
            var invoice = m.Tables["Customer's invoice"];
            Assert.DoesNotContain(invoice.Columns, c => Src(c) == "packed");
            Assert.Single(invoice.Columns, c => c.IsKey);
            Assert.True(invoice.Columns["RecId"].IsKey);

            // Every relationship is between real columns of the tables (TOM resolved them), named by label.
            foreach (SingleColumnRelationship r in m.Relationships)
            {
                Assert.NotNull(r.FromColumn);
                Assert.NotNull(r.ToColumn);
            }
            var toCompany = m.Relationships.Cast<SingleColumnRelationship>().Where(r => r.ToTable.Name == "Company").ToList();
            Assert.Equal(3, toCompany.Count);   // the three per-company tables

            var currency = m.Relationships.Cast<SingleColumnRelationship>().Single(r => r.ToTable.Name == "Currency 'ISO'" && r.IsActive);
            Assert.Equal("Customer account", m.Relationships.Cast<SingleColumnRelationship>()
                .First(r => r.ToTable.Name == "Customer" && Src(r.FromColumn) == "custaccount").FromColumn.Name);
            Assert.Equal(RelationshipEndCardinality.One, currency.ToCardinality);

            // Natural key of a per-company table isn't unique: many-to-many.
            var cust = m.Relationships.Cast<SingleColumnRelationship>().Where(r => r.ToTable.Name == "Customer" && Src(r.ToColumn) == "accountnum").ToList();
            Assert.NotEmpty(cust);
            Assert.All(cust, r => Assert.Equal(RelationshipEndCardinality.Many, r.ToCardinality));
            // RecId target stays many-to-one.
            var grp = m.Relationships.Cast<SingleColumnRelationship>().Single(r => Src(r.ToColumn) == "recid" && Src(r.FromColumn) == "custgroupref");
            Assert.Equal(RelationshipEndCardinality.One, grp.ToCardinality);

            // Composite and fixed-value relations: emitted inactive.
            Assert.False(model.Relationships.Single(r => (string)r["name"] == "XvsInvoice_CustomerComposite")["active"] as bool? ?? true);
            Assert.False(model.Relationships.Single(r => (string)r["name"] == "XvsInvoice_Fixed")["active"] as bool? ?? true);

            // At most one active filter path between any two tables.
            AssertUnambiguous(m);

            bool enumTable = m.Tables.Any(t => t.Name == "Enum XvsStatus");
            Assert.Equal(mode == "import", enumTable);
            if (mode == "directLake")
                Assert.All(m.Tables.SelectMany(t => t.Partitions), p => Assert.Equal(ModeType.DirectLake, p.Mode));
        }

        private static void AssertUnambiguous(Model m)
        {
            var next = m.Relationships.Cast<SingleColumnRelationship>().Where(r => r.IsActive)
                .GroupBy(r => r.ToTable.Name).ToDictionary(g => g.Key, g => g.Select(r => r.FromTable.Name).ToList());
            foreach (string start in next.Keys)
            {
                var reached = new HashSet<string> { start };
                var stack = new Stack<string>(new[] { start });
                while (stack.Count > 0)
                    if (next.TryGetValue(stack.Pop(), out var targets))
                        foreach (string t in targets)
                        {
                            Assert.True(reached.Add(t), "Second active filter path from " + start + " to " + t);
                            stack.Push(t);
                        }
            }
        }

        [Fact]
        public void ModelWithoutRelationshipsHasNoRelationshipsFile()
        {
            var lone = Table("XvsCurrency", "Currency", "Group", false, new List<string> { "Code" },
                new List<Dictionary<string, object>> { Field("Code", "String", "Currency") }, new List<Dictionary<string, object>>());
            var model = DataLineageService.ComposeSemanticModel("XvsModel", "en-US", "directLake", new List<Dictionary<string, object>> { lone }, includeEnumTables: true);
            Assert.False(model.Files.ContainsKey("relationships.tmdl"));
            Assert.Empty(Load(model.Files).Model.Relationships);
        }

        private static List<DataLineageService.BiSecurityRole> SecurityRoles()
        {
            var clerk = new DataLineageService.BiSecurityRole { Name = "XvsClerk", Label = "Clerk's role" };
            clerk.GrantingRoles.AddRange(new[] { "XvsClerk", "XvsManager" });
            clerk.XdsNotes.Add("XDS policy XvsPolicy (primary table MyLegalEntities) is not translated.");
            var sys = new DataLineageService.BiSecurityRole { Name = "SystemUser" };
            sys.GrantingRoles.Add("SystemUser");
            sys.Warnings.Add("'SystemUser' is a baseline role.");
            return new List<DataLineageService.BiSecurityRole> { clerk, sys };
        }

        [Theory]
        [InlineData("directLake")]
        [InlineData("import")]
        public void SecurityRolesLoadIntoTheGeneratedModel(string mode)
        {
            var tables = SampleTables();
            var model = DataLineageService.ComposeSemanticModel("XvsModel", "en-US", mode, tables, includeEnumTables: false);
            var names = DataLineageService.TableDisplayNames(tables);
            var perCompany = tables.Where(t => (bool)t["saveDataPerCompany"])
                .Select(t => new KeyValuePair<string, string>((string)t["name"], names[(string)t["name"]])).ToList();
            var draft = DataLineageService.ComposeBiSecurity(SecurityRoles(), perCompany, mode, "both");

            var files = new Dictionary<string, string>(model.Files);
            foreach (var kv in draft.TmdlFiles) files.Add(kv.Key, kv.Value);
            var m = Load(files).Model;

            Assert.Equal(2, m.Roles.Count);
            var clerk = m.Roles["XvsClerk"];
            // Every per-company table, the Company table and the bridge are filtered.
            Assert.Equal(perCompany.Count + 2, clerk.TablePermissions.Count);
            foreach (var p in perCompany)
                Assert.Contains("\"XvsClerk\"", clerk.TablePermissions[p.Value].FilterExpression);
            Assert.True(m.Tables["Security User Company"].IsHidden);
        }

        private static TSqlScript ParseSql(string sql)
        {
            var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out IList<ParseError> errors);
            Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => "line " + e.Line + ": " + e.Message)) + "\n" + sql);
            return (TSqlScript)fragment;
        }

        [Fact]
        public void RlsScriptParsesAndFiltersByRoleAndCompanyRestriction()
        {
            var perCompany = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("XvsInvoice", "Invoice"), new KeyValuePair<string, string>("Xvs]Odd", "Odd") };
            var draft = DataLineageService.ComposeBiSecurity(SecurityRoles(), perCompany, "directLake", "both");
            var script = ParseSql(draft.Sql);
            var statements = script.Batches.SelectMany(b => b.Statements).ToList();

            Assert.DoesNotContain("IF NOT EXISTS sec", draft.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("userdataareafilter", draft.Sql, StringComparison.OrdinalIgnoreCase);
            var function = statements.OfType<CreateFunctionStatement>().Single();
            string body = draft.Sql.Substring(function.StartOffset, function.FragmentLength);
            // Only assignments of the requested roles (and roles containing them) count, unrestricted or restricted to the company.
            Assert.Contains("(N'XvsClerk', N'XvsManager')", body);
            Assert.Contains("sur.[assignmentstatus] = 1", body);
            Assert.Contains("[securityuserrolecondition]", body);
            Assert.Contains("@dataareaid", body);

            var policy = statements.OfType<CreateSecurityPolicyStatement>().Single();
            Assert.Equal(2, policy.SecurityPredicateActions.Count);
            Assert.Contains(statements.OfType<IfStatement>(), s => s.ThenStatement is DropSecurityPolicyStatement);   // re-runnable
            Assert.Single(statements.OfType<CreateViewStatement>());                      // bridge view for the Power BI roles
        }

        [Fact]
        public void RlsScriptWithoutPerCompanyTablesHasNoPolicy()
        {
            var draft = DataLineageService.ComposeBiSecurity(SecurityRoles(), new List<KeyValuePair<string, string>>(), "import", "fabricSql");
            var statements = ParseSql(draft.Sql).Batches.SelectMany(b => b.Statements).ToList();
            Assert.Empty(statements.OfType<CreateSecurityPolicyStatement>());
            Assert.Empty(draft.TmdlFiles);
        }

        [Fact]
        public void EntityViewJoinsOnRelationsAndParses()
        {
            var sources = new List<DataLineageService.EntityViewSource>
            {
                new DataLineageService.EntityViewSource { Name = "CustGroup", Table = "CustGroup", IsRoot = true, PerCompany = true },
                new DataLineageService.EntityViewSource { Name = "Terms", Table = "PaymTerm", Parent = "CustGroup", JoinMode = "OuterJoin", PerCompany = true, ParentPerCompany = true },
                new DataLineageService.EntityViewSource { Name = "Rate", Table = "ExchangeRateType", Parent = "CustGroup", JoinMode = "OuterJoin", ParentPerCompany = true },
                new DataLineageService.EntityViewSource { Name = "Dims", Table = "DimensionSetEntity", Parent = "CustGroup", IsTable = false },
                new DataLineageService.EntityViewSource { Name = "Missing", Table = "XvsTable", Parent = "CustGroup", Problem = "no join relation found" },
                new DataLineageService.EntityViewSource { Name = "Has", Table = "CustTable", Parent = "CustGroup", JoinMode = "ExistsJoin", PerCompany = true, ParentPerCompany = true },
            };
            sources[1].On.Add(Tuple.Create("CustGroup", "PaymTermId", "PaymTermId"));
            sources[2].On.Add(Tuple.Create("CustGroup", "AccountingCurrencyExchangeRateType", "RecId"));
            sources[5].On.Add(Tuple.Create("CustGroup", "CustGroup", "CustGroup"));
            var columns = new List<DataLineageService.EntityViewColumn>
            {
                new DataLineageService.EntityViewColumn { Name = "CustomerGroupId", DataSource = "CustGroup", Field = "CustGroup" },
                new DataLineageService.EntityViewColumn { Name = "PaymentTerms", DataSource = "Terms", Field = "PaymTermId" },
                new DataLineageService.EntityViewColumn { Name = "Dimension", DataSource = "Dims", Field = "DisplayValue" },
                new DataLineageService.EntityViewColumn { Name = "Odd]Name", DataSource = "Rate", Field = "Name" },
            };
            string sql = DataLineageService.BuildEntitySqlView("XvsGroupEntity", sources, columns, new List<string> { "Computed" }, new List<string>());
            ParseSql(sql);
            Assert.DoesNotContain("1 = 1", sql);
            Assert.Contains("[Terms].[paymtermid] = [CustGroup].[paymtermid] AND [Terms].[dataareaid] = [CustGroup].[dataareaid]", sql);
            Assert.DoesNotContain("[Rate].[dataareaid]", sql);   // global table
            Assert.DoesNotContain("[Dims]", sql.Substring(sql.IndexOf("CREATE", StringComparison.Ordinal)));   // not a table: left out
            Assert.Contains("1 = 0", sql);                       // unresolved join never multiplies rows
            Assert.Contains("EXISTS (SELECT 1 FROM [dbo].[custtable] AS [Has]", sql);
            Assert.Contains("AS [Odd]]Name]", sql);
        }

        [Fact]
        public void DerivedTableViewParses()
        {
            ParseSql(DataLineageService.BuildDerivedTableSqlView("DirPerson", new List<string> { "DirPartyTable" }));
        }
    }
}
