using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.Services
{
    public sealed class ServicePatch
    {
        public List<AxServiceOperation> Operations { get; } = new List<AxServiceOperation>();
        public List<string> RemoveOperations { get; } = new List<string>();
        /// <summary>Operations whose request passed enableIdempotence (an update keeps the saved value otherwise).</summary>
        public HashSet<string> IdempotenceGiven { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxService"/> supporting <c>operations</c> and <c>removeOperations</c>.
    /// </summary>
    public sealed class ServiceIncrementalPatcher : IncrementalPatcherBase<AxService, ServicePatch>
    {
        private static readonly string[] CreateKeys = { "operations" };
        private static readonly string[] UpdateKeys = { "operations", "removeOperations" };

        public ServiceIncrementalPatcher() : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<ServicePatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxService current,
            bool isCreate)
        {
            var patch = new ServicePatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<ServicePatch>(patch);

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "operations", out object opsRaw) && opsRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(opsRaw, out var opList))
                {
                    errors.Add(new ValidationIssue("operations", "'operations' must be an array.", "array"));
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < opList.Count; i++)
                    {
                        string path = "operations[" + i + "]";
                        if (opList[i] is string simpleMethod)
                        {
                            string m = simpleMethod.Trim();
                            if (string.IsNullOrEmpty(m))
                            {
                                errors.Add(new ValidationIssue(path, "Operation method name cannot be empty."));
                                continue;
                            }
                            if (!seen.Add(m))
                            {
                                errors.Add(new ValidationIssue(path, "Duplicate service operation '" + m + "' in request."));
                                continue;
                            }
                            patch.Operations.Add(new AxServiceOperation { Name = m, Method = m });
                            continue;
                        }

                        var dict = SchemaValidator.ToDictionary(opList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Service operation entry must be a string method name or JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        string method = SecurityGrantHelpers.ReadDictString(dict, "method");
                        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(method))
                            name = method;
                        if (string.IsNullOrWhiteSpace(method) && !string.IsNullOrWhiteSpace(name))
                            method = name;

                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(method))
                        {
                            errors.Add(new ValidationIssue(path + ".method", "Service operation requires 'name' / 'method'."));
                            continue;
                        }
                        if (!seen.Add(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Duplicate service operation '" + name + "' in request."));
                            continue;
                        }

                        var op = new AxServiceOperation
                        {
                            Name = name,
                            Method = method
                        };

                        string idem = SecurityGrantHelpers.ReadDictString(dict, "enableIdempotence");
                        if (!string.IsNullOrWhiteSpace(idem))
                        {
                            if (!Enum.TryParse(idem, ignoreCase: true, out NoYes idemVal) || !Enum.IsDefined(typeof(NoYes), idemVal))
                            {
                                errors.Add(new ValidationIssue(path + ".enableIdempotence", "Invalid NoYes value '" + idem + "'.", allowedValues: Enum.GetNames(typeof(NoYes))));
                                continue;
                            }
                            op.EnableIdempotence = idemVal;
                            patch.IdempotenceGiven.Add(name);
                        }

                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "subscriberAccessLevel", out object salRaw) && salRaw != null)
                        {
                            if (!SecurityGrantHelpers.TryParseGrant(salRaw, out AccessGrant grant, out string gErr))
                            {
                                errors.Add(new ValidationIssue(path + ".subscriberAccessLevel", gErr));
                                continue;
                            }
                            op.SubscriberAccessLevel = grant;
                        }

                        patch.Operations.Add(op);
                    }
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeOperations", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue("removeOperations", "'removeOperations' must be an array of strings.", "array"));
                }
                else
                {
                    foreach (object item in remList)
                    {
                        string s = item?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveOperations.Add(s);
                    }
                }
            }

            return new PatchPlan<ServicePatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxService target, ServicePatch patch)
        {
            var lines = new List<string>();

            foreach (string rm in patch.RemoveOperations)
                SecurityGrantHelpers.RemoveNamed(target.ServiceOperations, rm);
            if (patch.RemoveOperations.Count > 0)
                lines.Add("Removed " + patch.RemoveOperations.Count + " service operation(s).");

            foreach (var op in patch.Operations)
            {
                var existing = target.ServiceOperations.FirstOrDefault(o => string.Equals(o.Name, op.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Method = op.Method;
                    if (patch.IdempotenceGiven.Contains(op.Name))
                        existing.EnableIdempotence = op.EnableIdempotence;
                    if (op.SubscriberAccessLevel != null)
                        existing.SubscriberAccessLevel = op.SubscriberAccessLevel;
                }
                else
                {
                    target.ServiceOperations.Add(op);
                }
            }
            if (patch.Operations.Count > 0)
                lines.Add("Applied " + patch.Operations.Count + " service operation(s).");

            return lines;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxService"/> with full <c>Create</c>, <c>Update</c>, and <c>Read</c>.
    /// Verifies <c>Class</c> exists in <c>provider.Classes</c> and every <c>AxServiceOperation.Method</c>
    /// exists on that <see cref="AxClass"/> (or its inheritance chain), then runs <c>AxServiceValidator</c>.
    /// </summary>
    public sealed class AxServiceHandler : ElementHandler<AxService>
    {
        public AxServiceHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxService",
                providerAccessor,
                new DelegateElementTemplate<AxService>(VsTemplateDefaults.CreateService),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ServiceIncrementalPatcher())
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxService candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (string.IsNullOrWhiteSpace(candidate.ExternalName))
                candidate.ExternalName = candidate.Name;

            AxClass svcClass = null;
            if (string.IsNullOrWhiteSpace(candidate.Class))
            {
                if (candidate.ServiceOperations != null && candidate.ServiceOperations.Count > 0)
                {
                    issues.Add(new ValidationIssue(
                        "Class",
                        "AxService '" + candidate.Name + "' must specify 'Class' before adding ServiceOperations."));
                }
            }
            else
            {
                svcClass = provider.Classes.Read(candidate.Class.Trim());
                if (svcClass == null)
                {
                    issues.Add(new ValidationIssue(
                        "Class",
                        "Service implementation class '" + candidate.Class + "' was not found in Classes."));
                }
            }

            if (candidate.ServiceOperations != null && candidate.ServiceOperations.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var op in candidate.ServiceOperations)
                {
                    if (op == null || string.IsNullOrWhiteSpace(op.Name))
                    {
                        issues.Add(new ValidationIssue("ServiceOperations", "Every AxServiceOperation requires a non-empty Name."));
                        continue;
                    }

                    string p = "ServiceOperations." + op.Name;
                    if (!seen.Add(op.Name))
                        issues.Add(new ValidationIssue(p, "Duplicate service operation '" + op.Name + "'."));

                    string methodName = string.IsNullOrWhiteSpace(op.Method) ? op.Name : op.Method.Trim();
                    op.Method = methodName;

                    if (svcClass != null)
                    {
                        AxMethod method = FindMethodInHierarchy(provider, svcClass, methodName);
                        if (method == null)
                        {
                            issues.Add(new ValidationIssue(
                                p + ".Method",
                                "Method '" + methodName + "' was not found on service class '" + svcClass.Name + "' (or its base classes)."));
                        }
                        else
                        {
                            // The service framework calls operations on an instance: 532/533 standard operations are public instance methods, 0 static.
                            var sig = XppSignature.Parse(method.Source);
                            if (sig != null && sig.IsStatic)
                                issues.Add(new ValidationIssue(p + ".Method",
                                    "Method '" + methodName + "' is static; service operations must be public instance methods. Remove 'static' or wrap it in a public instance method."));
                            else if (sig != null && !string.Equals(sig.Access, "public", StringComparison.OrdinalIgnoreCase))
                                issues.Add(new ValidationIssue(p + ".Method",
                                    "Method '" + methodName + "' is " + sig.Access + "; service operations must be public instance methods. Make it public."));
                        }
                    }
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxService element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);

            var ops = (element.ServiceOperations ?? Enumerable.Empty<AxServiceOperation>())
                .Select(o => o.Name + ":" + o.Method)
                .ToList();

            result.Properties["OperationCount"] = ops.Count.ToString();
            if (ops.Count > 0)
                result.Properties["Operations"] = string.Join(",", ops.Take(100));
            result.Message = "AxService '" + element.Name + "' -> Class '" + (element.Class ?? "<unset>") + "' (" + ops.Count + " operation(s)).";
        }

        private static AxMethod FindMethodInHierarchy(IMetadataProvider provider, AxClass startClass, string methodName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AxClass cursor = startClass;
            while (cursor != null && visited.Add(cursor.Name))
            {
                AxMethod found = cursor.Methods?.FirstOrDefault(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                    return found;

                string ext = !string.IsNullOrWhiteSpace(cursor.Extends)
                    ? cursor.Extends.Trim()
                    : XppSignature.ParseClassDeclaration(cursor.Declaration)?.Extends;
                cursor = string.IsNullOrWhiteSpace(ext) ? null : provider.Classes.Read(ext);
            }
            return null;
        }
    }
}
