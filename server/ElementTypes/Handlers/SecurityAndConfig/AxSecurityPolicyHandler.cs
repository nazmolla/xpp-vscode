using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>
    /// First-class handler for <see cref="AxSecurityPolicy"/> (Extensible Data Security / XDS).
    /// Preserves complete XDS shape and cross-element validation (<c>PrimaryTable</c> in <c>Query</c>,
    /// <c>ContextType</c> / <c>RoleName</c> / <c>ContextString</c>, recursive <c>ConstrainedTables</c> relation chains
    /// across base tables and <c>AxTableExtension</c>s, and <c>AxSecurityPolicyConstrainedExpression</c> values)
    /// while closing the missing <c>Read</c> gap.
    /// </summary>
    public sealed class AxSecurityPolicyHandler : ElementHandler<AxSecurityPolicy>
    {
        public AxSecurityPolicyHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxSecurityPolicy",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityPolicy>(VsTemplateDefaults.CreateSecurityPolicy),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSecurityPolicy candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (string.IsNullOrWhiteSpace(candidate.PrimaryTable) || string.IsNullOrWhiteSpace(candidate.Query))
            {
                if (string.IsNullOrWhiteSpace(candidate.PrimaryTable))
                    issues.Add(new ValidationIssue("PrimaryTable", "An AxSecurityPolicy requires PrimaryTable."));
                if (string.IsNullOrWhiteSpace(candidate.Query))
                    issues.Add(new ValidationIssue("Query", "An AxSecurityPolicy requires Query."));
                return issues;
            }

            if (!Enum.IsDefined(typeof(SecurityPolicyApplicability), candidate.Operation))
                issues.Add(new ValidationIssue("Operation", "Invalid SecurityPolicyApplicability '" + candidate.Operation + "'."));

            if (!Enum.IsDefined(typeof(SecurityPolicyContextType), candidate.ContextType))
                issues.Add(new ValidationIssue("ContextType", "Invalid SecurityPolicyContextType '" + candidate.ContextType + "'."));

            if (!Enum.IsDefined(typeof(NoYes), candidate.Enabled)
                || !Enum.IsDefined(typeof(NoYes), candidate.ConstrainedTable)
                || !Enum.IsDefined(typeof(NoYes), candidate.UseNotExistJoin))
            {
                issues.Add(new ValidationIssue("$", "AxSecurityPolicy contains an invalid NoYes value."));
            }

            if (candidate.ContextType == SecurityPolicyContextType.RoleName)
            {
                if (string.IsNullOrWhiteSpace(candidate.RoleName))
                {
                    issues.Add(new ValidationIssue("RoleName", "A RoleName security policy requires RoleName."));
                }
                else if (!provider.SecurityRoles.Exists(candidate.RoleName))
                {
                    issues.Add(new ValidationIssue("RoleName", "Security role '" + candidate.RoleName + "' was not found in SecurityRoles."));
                }
            }
            else if (candidate.ContextType == SecurityPolicyContextType.RoleProperty && string.IsNullOrWhiteSpace(candidate.ContextString))
            {
                issues.Add(new ValidationIssue("ContextString", "A RoleProperty security policy requires ContextString (the role property it matches)."));
            }
            // ContextType ContextString without a ContextString is the most common standard shape (91 of 129 policies, e.g. DMFMyEntities).

            if (!provider.Tables.Exists(candidate.PrimaryTable) && !provider.Views.Exists(candidate.PrimaryTable))
            {
                issues.Add(new ValidationIssue("PrimaryTable", "Primary table '" + candidate.PrimaryTable + "' was not found."));
            }

            AxQuery query = provider.Queries.Read(candidate.Query);
            if (query == null)
            {
                issues.Add(new ValidationIssue("Query", "Query '" + candidate.Query + "' was not found in Queries."));
            }
            else if (!(query is AxQuerySimple simpleQuery))
            {
                issues.Add(new ValidationIssue("Query", "Only AxQuerySimple queries can be used in XDS security policies (found " + query.GetType().Name + ")."));
            }
            else if (!QueryContainsTable(simpleQuery, candidate.PrimaryTable, provider))
            {
                issues.Add(new ValidationIssue(
                    "Query",
                    "Query '" + candidate.Query + "' does not contain PrimaryTable '" + candidate.PrimaryTable + "'."));
            }

            ValidateConstrainedEntities(candidate.ConstrainedTables, candidate.PrimaryTable, depth: 0, "ConstrainedTables", provider, issues);
            return issues;
        }

        protected override void EnrichReadResult(AxSecurityPolicy element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            result.Properties["PrimaryTable"] = element.PrimaryTable ?? string.Empty;
            result.Properties["Query"] = element.Query ?? string.Empty;
            result.Properties["ContextType"] = element.ContextType.ToString();
            result.Properties["Operation"] = element.Operation.ToString();
            result.Properties["Enabled"] = element.Enabled.ToString();
            result.Properties["ConstrainedTable"] = element.ConstrainedTable.ToString();
            if (!string.IsNullOrEmpty(element.RoleName))
                result.Properties["RoleName"] = element.RoleName;
            if (!string.IsNullOrEmpty(element.ContextString))
                result.Properties["ContextString"] = element.ContextString;

            result.Message = "AxSecurityPolicy '" + element.Name + "' on PrimaryTable '" + element.PrimaryTable
                + "' via Query '" + element.Query + "' (" + (element.ConstrainedTables?.Count ?? 0) + " top-level constrained entity/entities).";
        }

        private static bool QueryContainsTable(AxQuerySimple query, string tableName, IMetadataProvider provider)
        {
            if (query?.DataSources == null) return false;
            if (DataSourceTreeContainsTable(query.DataSources, tableName))
                return true;

            // Also check AxQuerySimpleExtension data sources extending this query.
            string extPrefix = query.Name + ".";
            foreach (string extKey in provider.QuerySimpleExtensions?.GetPrimaryKeys() ?? Enumerable.Empty<string>())
            {
                if (!extKey.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var qExt = provider.QuerySimpleExtensions.Read(extKey);
                if (qExt?.DataSources != null && qExt.DataSources.Any(eds =>
                        eds?.DataSource != null && DataSourceTreeContainsTable(new[] { eds.DataSource }, tableName)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool DataSourceTreeContainsTable(IEnumerable<AxQuerySimpleDataSource> sources, string tableName)
        {
            if (sources == null) return false;
            foreach (var ds in sources)
            {
                if (ds == null) continue;
                if (string.Equals(ds.Table, tableName, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (ds.DataSources != null && DataSourceTreeContainsTable(ds.DataSources, tableName))
                    return true;
            }
            return false;
        }

        private static void ValidateConstrainedEntities(
            IEnumerable<AxSecurityPolicyConstrainedEntity> entities,
            string parentTable,
            int depth,
            string path,
            IMetadataProvider provider,
            List<ValidationIssue> issues)
        {
            if (entities == null) return;
            var list = entities.ToList();
            if (list.Count == 0) return;

            if (depth > 3)
            {
                issues.Add(new ValidationIssue(path, "Constrained entities nested more than four levels deep are not supported."));
                return;
            }

            for (int i = 0; i < list.Count; i++)
            {
                var entity = list[i];
                string itemPath = path + "[" + i + "]";
                if (entity == null || string.IsNullOrWhiteSpace(entity.Name))
                {
                    issues.Add(new ValidationIssue(itemPath + ".Name", "Every constrained entity requires a non-empty Name."));
                    continue;
                }

                if (!Enum.IsDefined(typeof(NoYes), entity.Constrained))
                {
                    issues.Add(new ValidationIssue(itemPath + ".Constrained", "Constrained entity '" + entity.Name + "' has an invalid NoYes value."));
                }

                string nextParentTable = parentTable;
                if (entity is AxSecurityPolicyConstrainedTable constrainedTable)
                {
                    if (string.IsNullOrWhiteSpace(constrainedTable.TableRelation))
                    {
                        issues.Add(new ValidationIssue(itemPath + ".TableRelation", "Constrained table '" + entity.Name + "' requires TableRelation."));
                    }
                    else
                    {
                        AxTable tbl = provider.Tables.Read(entity.Name);
                        if (tbl == null)
                        {
                            issues.Add(new ValidationIssue(itemPath + ".Name", "Constrained table '" + entity.Name + "' was not found in Tables."));
                        }
                        else
                        {
                            AxTableRelation relation = FindTableRelation(provider, tbl, constrainedTable.TableRelation);
                            if (relation == null)
                            {
                                issues.Add(new ValidationIssue(
                                    itemPath + ".TableRelation",
                                    "Relation '" + constrainedTable.TableRelation + "' was not found on constrained table '" + entity.Name + "' (or its extensions)."));
                            }
                            else if (!string.Equals(relation.RelatedTable, parentTable, StringComparison.OrdinalIgnoreCase))
                            {
                                issues.Add(new ValidationIssue(
                                    itemPath + ".TableRelation",
                                    "Relation '" + constrainedTable.TableRelation + "' on '" + entity.Name + "' points to '"
                                    + relation.RelatedTable + "', not parent table '" + parentTable + "'."));
                            }
                        }
                    }

                    nextParentTable = entity.Name;
                }
                else if (entity is AxSecurityPolicyConstrainedExpression constrainedExpr)
                {
                    if (string.IsNullOrWhiteSpace(constrainedExpr.Value))
                    {
                        issues.Add(new ValidationIssue(itemPath + ".Value", "Constrained expression '" + entity.Name + "' requires a non-empty Value."));
                    }
                }
                else
                {
                    issues.Add(new ValidationIssue(
                        itemPath,
                        "Constrained entity '" + entity.Name + "' requires \"$type\": \"AxSecurityPolicyConstrainedTable\" or \"AxSecurityPolicyConstrainedExpression\".",
                        allowedValues: new[] { "AxSecurityPolicyConstrainedTable", "AxSecurityPolicyConstrainedExpression" }));
                }

                ValidateConstrainedEntities(entity.ConstrainedTables, nextParentTable, depth + 1, itemPath + ".ConstrainedTables", provider, issues);
            }
        }

        private static AxTableRelation FindTableRelation(IMetadataProvider provider, AxTable table, string relationName)
        {
            var direct = table.Relations?.FirstOrDefault(r => string.Equals(r.Name, relationName, StringComparison.OrdinalIgnoreCase));
            if (direct != null) return direct;

            string extPrefix = table.Name + ".";
            foreach (string extName in provider.TableExtensions?.GetPrimaryKeys() ?? Enumerable.Empty<string>())
            {
                if (!extName.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var ext = provider.TableExtensions.Read(extName);
                var extRel = ext?.Relations?.FirstOrDefault(r => string.Equals(r.Name, relationName, StringComparison.OrdinalIgnoreCase));
                if (extRel != null)
                    return extRel;
            }

            return null;
        }
    }
}
