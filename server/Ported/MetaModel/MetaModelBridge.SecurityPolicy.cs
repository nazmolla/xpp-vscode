using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Storage;

namespace XppVsCode.Server.MetaModel
{
    public sealed partial class MetaModelBridge
    {
        private MetaModelResult CreateSecurityPolicy(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            var policy = new AxSecurityPolicy { Name = req.ObjectName };
            string error = ApplySecurityPolicyRequest(policy, req.ToUpdateRequest()) ?? ValidateSecurityPolicyReferences(policy);
            if (error != null) return Fail(error);
            MetaService.CreateSecurityPolicy(policy, saveInfo);
            return Ok("Created AxSecurityPolicy '" + req.ObjectName + "'. Review and test its effective access before deployment.");
        }

        private MetaModelResult UpdateSecurityPolicy(UpdateObjectRequest req)
        {
            var current = MetaService.GetSecurityPolicy(req.ObjectName);
            if (current == null) return Fail("Security policy '" + req.ObjectName + "' not found.");
            var saveInfo = GetOwnedObjectSaveInfo("AxSecurityPolicy", req.ObjectName, "Create a policy in your own model instead.", out string error);
            if (saveInfo == null) return Fail(error);
            var policy = ObjectCloner.MakeCopy(current);
            error = ApplySecurityPolicyRequest(policy, req) ?? ValidateSecurityPolicyReferences(policy);
            if (error != null) return Fail(error);
            MetaService.UpdateSecurityPolicy(policy, saveInfo);
            return Ok("Updated AxSecurityPolicy '" + req.ObjectName + "'. Review and test its effective access before deployment.");
        }

        private static string ApplySecurityPolicyRequest(AxSecurityPolicy policy, UpdateObjectRequest req)
        {
            foreach (var kv in req.Properties ?? new Dictionary<string, string>())
            {
                var prop = FindProperty(typeof(AxSecurityPolicy), kv.Key);
                if (prop == null || !prop.CanWrite || !IsSimpleType(prop.PropertyType) || string.Equals(prop.Name, "Name", StringComparison.OrdinalIgnoreCase))
                    return "Security policy property '" + kv.Key + "' cannot be set.";
                var type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (ConvertSimpleValue(kv.Value, type) == null || (type.IsEnum && !Enum.GetNames(type).Any(n => string.Equals(n, kv.Value, StringComparison.OrdinalIgnoreCase))))
                    return "Invalid value for security policy property '" + kv.Key + "'.";
            }
            ApplyTypedMetadataGraph(policy, req.ObjectType, req.TypedMetadataJson);
            ApplyProperties(policy, req.Properties);
            if (!string.Equals(policy.Name, req.ObjectName, StringComparison.Ordinal))
                return "A security policy's Name cannot be changed through its metadata.";
            if (!string.IsNullOrWhiteSpace(req.TypedMetadataJson))
            {
                object expected = ParseTypedMetadataToNode(req.ObjectType, req.TypedMetadataJson);
                string actualJson = BuildFullGraphJson(policy);
                if (actualJson == null) return "Cannot verify the security policy metadata; nothing was saved.";
                object actual = ParseTypedMetadataToNode(req.ObjectType, actualJson);
                var mismatches = new List<string>();
                ValidateMetadataSubset(expected, actual, "typedMetadata", mismatches, 0);
                if (mismatches.Count > 0) return "Security policy metadata was not applied: " + string.Join("; ", mismatches.Take(10)) + ".";
            }
            return ValidateSecurityPolicyShape(policy);
        }

        private static string ValidateSecurityPolicyShape(AxSecurityPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(policy.PrimaryTable) || string.IsNullOrWhiteSpace(policy.Query))
                return "A security policy needs PrimaryTable and Query.";
            if (!Enum.IsDefined(typeof(SecurityPolicyApplicability), policy.Operation) || !Enum.IsDefined(typeof(SecurityPolicyContextType), policy.ContextType))
                return "The policy operation or context type is invalid.";
            if (!Enum.IsDefined(typeof(NoYes), policy.Enabled) || !Enum.IsDefined(typeof(NoYes), policy.ConstrainedTable)
                || !Enum.IsDefined(typeof(NoYes), policy.UseNotExistJoin))
                return "The policy contains an invalid Yes/No value.";
            if (policy.ContextType == SecurityPolicyContextType.RoleName && string.IsNullOrWhiteSpace(policy.RoleName))
                return "A RoleName policy needs RoleName.";
            // Only RoleProperty needs it: 91 of 129 standard policies use ContextType ContextString with no ContextString.
            if (policy.ContextType == SecurityPolicyContextType.RoleProperty && string.IsNullOrWhiteSpace(policy.ContextString))
                return "A RoleProperty policy needs ContextString (the role property it matches).";
            return ValidateSecurityPolicyEntities(policy.ConstrainedTables, 0);
        }

        private static string ValidateSecurityPolicyEntities(IEnumerable<AxSecurityPolicyConstrainedEntity> entities, int depth)
        {
            if (depth > 3 && entities.Any()) return "Constrained entities nested more than four levels are not supported.";
            foreach (var entity in entities)
            {
                if (string.IsNullOrWhiteSpace(entity.Name)) return "Every constrained entity needs a name.";
                if (!Enum.IsDefined(typeof(NoYes), entity.Constrained))
                    return "Constrained entity '" + entity.Name + "' has an invalid Yes/No value.";
                if (entity is AxSecurityPolicyConstrainedTable table)
                {
                    if (string.IsNullOrWhiteSpace(table.TableRelation))
                        return "Constrained table '" + entity.Name + "' needs TableRelation.";
                }
                else if (entity is AxSecurityPolicyConstrainedExpression expression)
                {
                    if (string.IsNullOrWhiteSpace(expression.Value))
                        return "Constrained expression '" + entity.Name + "' needs Value.";
                }
                else return "Constrained entity '" + entity.Name + "' needs $type AxSecurityPolicyConstrainedTable or AxSecurityPolicyConstrainedExpression.";
                string error = ValidateSecurityPolicyEntities(entity.ConstrainedTables, depth + 1);
                if (error != null) return error;
            }
            return null;
        }

        private string ValidateSecurityPolicyReferences(AxSecurityPolicy policy)
        {
            if (MetaService.GetTable(policy.PrimaryTable) == null)
                return "Primary table '" + policy.PrimaryTable + "' not found.";
            var query = MetaService.GetQuery(policy.Query);
            if (query == null) return "Query '" + policy.Query + "' not found.";
            if (!(query is AxQuerySimple)) return "Only simple queries can be checked for XDS policies.";
            bool HasPrimary(IEnumerable<QueryDataSourceDto> sources) => sources.Any(ds =>
                string.Equals(ds.Table, policy.PrimaryTable, StringComparison.OrdinalIgnoreCase) || HasPrimary(ds.ChildDataSources));
            if (!HasPrimary(ExtractQueryDataSources(query))) return "Query '" + policy.Query + "' does not contain primary table '" + policy.PrimaryTable + "'.";
            if (policy.ContextType == SecurityPolicyContextType.RoleName && MetaService.GetSecurityRole(policy.RoleName) == null)
                return "Security role '" + policy.RoleName + "' not found.";
            return ValidateSecurityPolicyEntityReferences(policy.ConstrainedTables, policy.PrimaryTable);
        }

        private string ValidateSecurityPolicyEntityReferences(IEnumerable<AxSecurityPolicyConstrainedEntity> entities, string parentTable)
        {
            foreach (var entity in entities)
            {
                if (entity is AxSecurityPolicyConstrainedTable constrained)
                {
                    var table = MetaService.GetTable(entity.Name);
                    if (table == null) return "Constrained table '" + entity.Name + "' not found.";
                    var relation = table.Relations.FirstOrDefault(r => string.Equals(r.Name, constrained.TableRelation, StringComparison.OrdinalIgnoreCase));
                    if (relation == null)
                        foreach (string extName in NamesForType("AxTableExtension") ?? Enumerable.Empty<string>())
                        {
                            if (!extName.StartsWith(entity.Name + ".", StringComparison.OrdinalIgnoreCase)) continue;
                            relation = MetaService.GetTableExtension(extName)?.Relations.FirstOrDefault(r => string.Equals(r.Name, constrained.TableRelation, StringComparison.OrdinalIgnoreCase));
                            if (relation != null) break;
                        }
                    if (relation == null) return "Relation '" + constrained.TableRelation + "' not found on constrained table '" + entity.Name + "'.";
                    if (!string.Equals(relation.RelatedTable, parentTable, StringComparison.OrdinalIgnoreCase))
                        return "Relation '" + constrained.TableRelation + "' on '" + entity.Name + "' does not point to parent table '" + parentTable + "'.";
                }
                string error = ValidateSecurityPolicyEntityReferences(entity.ConstrainedTables, entity is AxSecurityPolicyConstrainedTable ? entity.Name : parentTable);
                if (error != null) return error;
            }
            return null;
        }
    }
}
