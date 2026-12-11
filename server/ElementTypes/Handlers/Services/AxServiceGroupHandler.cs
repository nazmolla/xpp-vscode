using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.Services
{
    public sealed class ServiceGroupPatch
    {
        public List<AxServiceGroupService> Services { get; } = new List<AxServiceGroupService>();
        public List<string> RemoveServices { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxServiceGroup"/> supporting <c>services</c> and <c>removeServices</c>.
    /// </summary>
    public sealed class ServiceGroupPatcher : IncrementalPatcherBase<AxServiceGroup, ServiceGroupPatch>
    {
        private static readonly string[] CreateKeys = { "services" };
        private static readonly string[] UpdateKeys = { "services", "removeServices" };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public ServiceGroupPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<ServiceGroupPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxServiceGroup current,
            bool isCreate)
        {
            var patch = new ServiceGroupPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ServiceGroupPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<ServiceGroupPatch>(patch, errors);
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "services", out object svcsRaw) && svcsRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(svcsRaw, out var svcList))
                {
                    errors.Add(new ValidationIssue("services", "'services' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < svcList.Count; i++)
                    {
                        string path = "services[" + i + "]";
                        string name;
                        string service;

                        if (svcList[i] is string s)
                        {
                            name = s.Trim();
                            service = name;
                        }
                        else if (SchemaValidator.ToDictionary(svcList[i]) is IReadOnlyDictionary<string, object> dict)
                        {
                            name = SecurityGrantHelpers.ReadDictString(dict, "name");
                            service = SecurityGrantHelpers.ReadDictString(dict, "service");
                            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(service))
                                name = service;
                            if (string.IsNullOrWhiteSpace(service) && !string.IsNullOrWhiteSpace(name))
                                service = name;
                        }
                        else
                        {
                            errors.Add(new ValidationIssue(path, "Service entry must be a string service name or JSON object."));
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(service))
                        {
                            errors.Add(new ValidationIssue(path, "Service entry requires 'service' (or 'name')."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path, "Duplicate service reference '" + name + "' in request."));
                            continue;
                        }
                        if (!provider.Services.Exists(service))
                        {
                            errors.Add(new ValidationIssue(path + ".service", "AxService '" + service + "' was not found in Services."));
                            continue;
                        }

                        patch.Services.Add(new AxServiceGroupService { Name = name, Service = service });
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeServices", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue("removeServices", "'removeServices' must be an array of strings.", "array"));
                }
                else
                {
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveServices.Add(s);
                    }
                }
            }

            return new PatchPlan<ServiceGroupPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxServiceGroup target, ServiceGroupPatch patch)
        {
            var lines = new List<string>();

            foreach (string rm in patch.RemoveServices)
            {
                var found = target.Services.FirstOrDefault(s =>
                    string.Equals(s.Name, rm, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Service, rm, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                    target.Services.Remove(found);
            }
            if (patch.RemoveServices.Count > 0)
                lines.Add("Removed " + patch.RemoveServices.Count + " service reference(s).");

            foreach (var svc in patch.Services)
            {
                var existing = target.Services.FirstOrDefault(s => string.Equals(s.Name, svc.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    existing.Service = svc.Service;
                else
                    target.Services.Add(svc);
            }
            if (patch.Services.Count > 0)
                lines.Add("Applied " + patch.Services.Count + " service reference(s).");

            return lines;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxServiceGroup"/> with full <c>Create</c>, <c>Update</c>, and <c>Read</c>.
    /// Verifies each referenced <c>Service</c> exists in <c>provider.Services</c> and runs <c>AxServiceGroupValidator</c>.
    /// </summary>
    public sealed class AxServiceGroupHandler : ElementHandler<AxServiceGroup>
    {
        public AxServiceGroupHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxServiceGroup",
                providerAccessor,
                new DelegateElementTemplate<AxServiceGroup>(VsTemplateDefaults.CreateServiceGroup),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ServiceGroupPatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxServiceGroup candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate.Services == null) return issues;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in candidate.Services)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name))
                {
                    issues.Add(new ValidationIssue("Services", "Every AxServiceGroupService entry requires a non-empty Name."));
                    continue;
                }

                string p = "Services." + entry.Name;
                if (!seen.Add(entry.Name))
                    issues.Add(new ValidationIssue(p, "Duplicate service reference '" + entry.Name + "' in ServiceGroup."));

                string targetService = string.IsNullOrWhiteSpace(entry.Service) ? entry.Name : entry.Service.Trim();
                entry.Service = targetService;

                if (!provider.Services.Exists(targetService))
                {
                    issues.Add(new ValidationIssue(p + ".Service", "AxService '" + targetService + "' was not found in Services."));
                }
            }

            return issues;
        }

        /// <summary>0/58 standard service groups are empty; an empty group deploys no endpoint.</summary>
        protected override void OnAfterCommit(AxServiceGroup committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (committed.Services == null || committed.Services.Count == 0)
                reportLines.Add("WARNING: The service group has no services, so no endpoint is deployed: add them with services: ['<AxService name>'].");
        }

        protected override void EnrichReadResult(AxServiceGroup element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            var svcs = (element.Services ?? Enumerable.Empty<AxServiceGroupService>())
                .Select(s => string.IsNullOrEmpty(s.Service) ? s.Name : s.Service)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

            result.Properties["ServiceCount"] = svcs.Count.ToString();
            if (svcs.Count > 0)
                result.Properties["Services"] = string.Join(",", svcs.Take(100));
            result.Message = "AxServiceGroup '" + element.Name + "' (" + svcs.Count + " service(s)).";
        }
    }
}
