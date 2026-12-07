using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    public sealed class SecurityDutyPatch
    {
        public List<AxSecurityPrivilegeReference> Privileges { get; } = new List<AxSecurityPrivilegeReference>();
        public List<string> RemoveItems { get; } = new List<string>();
    }

    /// <summary>
    /// Reusable generic incremental patcher for <see cref="AxSecurityDuty"/> and <see cref="AxSecurityDutyExtension"/>
    /// supporting <c>privileges</c> and <c>removeSecurityItems</c> / <c>removePrivileges</c>.
    /// </summary>
    public class SecurityDutyPatcher<TAx> : IncrementalPatcherBase<TAx, SecurityDutyPatch> where TAx : class
    {
        private static readonly string[] CreateKeys = { "privileges" };
        private static readonly string[] UpdateKeys = { "privileges", "removeSecurityItems", "removePrivileges" };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly Func<TAx, KeyedObjectCollection<AxSecurityPrivilegeReference>> _privilegesSelector;

        public SecurityDutyPatcher(
            Func<IMetadataProvider> providerAccessor,
            Func<TAx, KeyedObjectCollection<AxSecurityPrivilegeReference>> privilegesSelector)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _privilegesSelector = privilegesSelector ?? throw new ArgumentNullException(nameof(privilegesSelector));
        }

        public override PatchPlan<SecurityDutyPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx current,
            bool isCreate)
        {
            var patch = new SecurityDutyPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<SecurityDutyPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<SecurityDutyPatch>(patch, errors);
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "privileges", out object privsRaw) && privsRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(privsRaw, out var privList))
                {
                    errors.Add(new ValidationIssue("privileges", "'privileges' must be an array of privilege names or objects.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < privList.Count; i++)
                    {
                        string path = "privileges[" + i + "]";
                        string privName;
                        NoYes enabled = NoYes.Yes;

                        if (privList[i] is string s)
                        {
                            privName = s.Trim();
                        }
                        else if (SchemaValidator.ToDictionary(privList[i]) is IReadOnlyDictionary<string, object> pDict)
                        {
                            privName = SecurityGrantHelpers.ReadDictString(pDict, "name", "privilege");
                            string enStr = SecurityGrantHelpers.ReadDictString(pDict, "enabled");
                            if (!string.IsNullOrWhiteSpace(enStr)
                                && (!Enum.TryParse(enStr, ignoreCase: true, out enabled) || !Enum.IsDefined(typeof(NoYes), enabled)))
                            {
                                errors.Add(new ValidationIssue(path + ".enabled", "Invalid NoYes value '" + enStr + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                                continue;
                            }
                        }
                        else
                        {
                            errors.Add(new ValidationIssue(path, "Privilege entry must be a string name or object."));
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(privName))
                        {
                            errors.Add(new ValidationIssue(path, "Privilege name cannot be empty."));
                            continue;
                        }
                        if (!seen.Add(privName))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate privilege '" + privName + "' in request."));
                            continue;
                        }
                        if (!provider.SecurityPrivileges.Exists(privName))
                        {
                            errors.Add(new ValidationIssue(path, "SecurityPrivilege '" + privName + "' was not found in SecurityPrivileges."));
                            continue;
                        }

                        patch.Privileges.Add(new AxSecurityPrivilegeReference { Name = privName, Enabled = enabled });
                    }
                }
            }

            foreach (string remKey in new[] { "removeSecurityItems", "removePrivileges" })
            {
                if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, remKey, out object remRaw) && remRaw != null)
                {
                    if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                    {
                        errors.Add(new ValidationIssue(remKey, "'" + remKey + "' must be an array of strings.", "array"));
                    }
                    else
                    {
                        foreach (object item in remList)
                        {
                            string s = item?.ToString()?.Trim();
                            if (!string.IsNullOrEmpty(s)) patch.RemoveItems.Add(s);
                        }
                    }
                }
            }

            return new PatchPlan<SecurityDutyPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(TAx target, SecurityDutyPatch patch)
        {
            var lines = new List<string>();
            var col = _privilegesSelector(target);
            if (col == null) return lines;

            foreach (string rm in patch.RemoveItems)
                SecurityGrantHelpers.RemoveNamed(col, rm);
            if (patch.RemoveItems.Count > 0)
                lines.Add("Removed " + patch.RemoveItems.Count + " privilege reference(s).");

            foreach (var p in patch.Privileges)
            {
                var existing = col.FirstOrDefault(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null) existing.Enabled = p.Enabled;
                else col.Add(p);
            }
            if (patch.Privileges.Count > 0)
                lines.Add("Applied " + patch.Privileges.Count + " privilege reference(s).");

            return lines;
        }
    }

    /// <summary>
    /// Concrete incremental patcher for <see cref="AxSecurityDuty"/>.
    /// </summary>
    public sealed class SecurityDutyPatcher : SecurityDutyPatcher<AxSecurityDuty>
    {
        public SecurityDutyPatcher(Func<IMetadataProvider> providerAccessor)
            : base(providerAccessor, d => d.Privileges)
        {
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSecurityDuty"/>.
    /// Validates every referenced privilege in <c>provider.SecurityPrivileges</c> and populates full <c>Read</c>.
    /// </summary>
    public sealed class AxSecurityDutyHandler : ElementHandler<AxSecurityDuty>
    {
        public AxSecurityDutyHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxSecurityDuty",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityDuty>(VsTemplateDefaults.CreateSecurityDuty),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new SecurityDutyPatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSecurityDuty candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate.Privileges == null) return issues;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var privRef in candidate.Privileges)
            {
                if (privRef == null || string.IsNullOrWhiteSpace(privRef.Name))
                {
                    issues.Add(new ValidationIssue("Privileges", "Every AxSecurityPrivilegeReference must have a non-empty Name."));
                    continue;
                }
                if (!seen.Add(privRef.Name))
                    issues.Add(new ValidationIssue("Privileges." + privRef.Name, "Duplicate privilege '" + privRef.Name + "' on AxSecurityDuty."));
                if (!provider.SecurityPrivileges.Exists(privRef.Name))
                    issues.Add(new ValidationIssue("Privileges." + privRef.Name, "SecurityPrivilege '" + privRef.Name + "' was not found in SecurityPrivileges."));
            }

            return issues;
        }

        protected override void EnrichReadResult(AxSecurityDuty element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            var privNames = (element.Privileges ?? Enumerable.Empty<AxSecurityPrivilegeReference>())
                .Select(p => p.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

            result.Properties["PrivilegeCount"] = privNames.Count.ToString();
            if (privNames.Count > 0)
                result.Properties["Privileges"] = string.Join(",", privNames.Take(200));
            result.Message = "AxSecurityDuty '" + element.Name + "' (" + privNames.Count + " privilege(s)).";
        }
    }
}
