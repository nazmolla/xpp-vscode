using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    public sealed class DirectAccessPermissionPatch
    {
        public List<AxSecurityDataEntityReference> Entities { get; } = new List<AxSecurityDataEntityReference>();
        public List<string> RemoveEntities { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxSecurityDirectAccessPermission"/> supporting <c>entities</c> / <c>tables</c>
    /// and <c>removeEntities</c>.
    /// </summary>
    public sealed class DirectAccessPermissionPatcher : IncrementalPatcherBase<AxSecurityDirectAccessPermission, DirectAccessPermissionPatch>
    {
        private static readonly string[] CreateKeys = { "entities", "tables" };
        private static readonly string[] UpdateKeys = { "entities", "tables", "removeEntities" };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public DirectAccessPermissionPatcher(Func<IMetadataProvider> providerAccessor)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<DirectAccessPermissionPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxSecurityDirectAccessPermission current,
            bool isCreate)
        {
            var patch = new DirectAccessPermissionPatch();
            var errors = new List<ValidationIssue>();
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<DirectAccessPermissionPatch>(patch);

            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<DirectAccessPermissionPatch>(patch, errors);
            }

            foreach (string listKey in new[] { "entities", "tables" })
            {
                if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, listKey, out object raw) || raw == null)
                    continue;
                if (!SchemaValidator.TryToObjectList(raw, out var items))
                {
                    errors.Add(new ValidationIssue(listKey, "'" + listKey + "' must be an array.", "array"));
                    continue;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    string path = listKey + "[" + i + "]";
                    var dict = SchemaValidator.ToDictionary(items[i]);
                    if (dict == null)
                    {
                        errors.Add(new ValidationIssue(path, "Permission entry must be a JSON object.", "object"));
                        continue;
                    }

                    string name = SecurityGrantHelpers.ReadDictString(dict, "name", "table", "entity");
                    if (string.IsNullOrWhiteSpace(name) || !SecurityGrantHelpers.TableViewOrEntityExists(provider, name, out var effectiveFields))
                    {
                        errors.Add(new ValidationIssue(path + ".name", "Table, view, or entity '" + name + "' was not found."));
                        continue;
                    }

                    AccessGrant grant;
                    if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object gRaw) && gRaw != null)
                    {
                        if (!SecurityGrantHelpers.TryParseGrant(gRaw, out grant, out string gErr))
                        {
                            errors.Add(new ValidationIssue(path + ".grant", gErr));
                            continue;
                        }
                    }
                    else
                    {
                        SecurityGrantHelpers.TryParseGrantString("Read", out grant, out _);
                    }

                    var entry = new AxSecurityDataEntityReference { Name = name, Grant = grant };
                    if (SecurityGrantHelpers.TryGetRequestValue(dict, "fields", out object fRaw) && fRaw != null
                        && SchemaValidator.TryToObjectList(fRaw, out var fList))
                    {
                        for (int j = 0; j < fList.Count; j++)
                        {
                            string fPath = path + ".fields[" + j + "]";
                            var fDict = SchemaValidator.ToDictionary(fList[j]);
                            if (fDict == null)
                            {
                                errors.Add(new ValidationIssue(fPath, "Field permission item must be an object.", "object"));
                                continue;
                            }
                            string fName = SecurityGrantHelpers.ReadDictString(fDict, "name", "field");
                            if (string.IsNullOrWhiteSpace(fName) || !effectiveFields.Contains(fName))
                            {
                                errors.Add(new ValidationIssue(fPath + ".name", "Field '" + fName + "' was not found on '" + name + "'."));
                                continue;
                            }
                            AccessGrant fGrant = grant;
                            if (SecurityGrantHelpers.TryGetRequestValue(fDict, "grant", out object fgRaw) && fgRaw != null
                                && !SecurityGrantHelpers.TryParseGrant(fgRaw, out fGrant, out string fgErr))
                            {
                                errors.Add(new ValidationIssue(fPath + ".grant", fgErr));
                                continue;
                            }
                            entry.Fields.Add(new AxSecurityDataEntityFieldReference { Name = fName, Grant = fGrant });
                        }
                    }

                    patch.Entities.Add(entry);
                }
            }

            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeEntities", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                    errors.Add(new ValidationIssue("removeEntities", "'removeEntities' must be an array of strings.", "array"));
                else
                    foreach (object r in remList)
                    {
                        string s = r?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) patch.RemoveEntities.Add(s);
                    }
            }

            return new PatchPlan<DirectAccessPermissionPatch>(patch, errors);
        }

        public override IReadOnlyList<string> Apply(AxSecurityDirectAccessPermission target, DirectAccessPermissionPatch patch)
        {
            var lines = new List<string>();
            foreach (string rm in patch.RemoveEntities)
                SecurityGrantHelpers.RemoveNamed(target.Entities, rm);
            if (patch.RemoveEntities.Count > 0)
                lines.Add("Removed " + patch.RemoveEntities.Count + " direct access entity/table permission(s).");

            foreach (var e in patch.Entities)
            {
                var existing = target.Entities.FirstOrDefault(x => string.Equals(x.Name, e.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Grant = e.Grant;
                    foreach (var f in e.Fields)
                    {
                        var exF = existing.Fields.FirstOrDefault(x => string.Equals(x.Name, f.Name, StringComparison.OrdinalIgnoreCase));
                        if (exF != null) exF.Grant = f.Grant;
                        else existing.Fields.Add(f);
                    }
                }
                else
                {
                    target.Entities.Add(e);
                }
            }
            if (patch.Entities.Count > 0)
                lines.Add("Applied " + patch.Entities.Count + " direct access entity/table permission(s).");

            return lines;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSecurityDirectAccessPermission"/>.
    /// Validates referenced tables, views, or entities, field names, and <see cref="AccessGrant"/> values.
    /// </summary>
    public sealed class AxSecurityDirectAccessPermissionHandler : ElementHandler<AxSecurityDirectAccessPermission>
    {
        public AxSecurityDirectAccessPermissionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxSecurityDirectAccessPermission",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityDirectAccessPermission>(VsTemplateDefaults.CreateSecurityDirectAccessPermission),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new DirectAccessPermissionPatcher(providerAccessor))
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSecurityDirectAccessPermission candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (candidate.Entities == null) return issues;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ent in candidate.Entities)
            {
                if (ent == null || string.IsNullOrWhiteSpace(ent.Name))
                {
                    issues.Add(new ValidationIssue("Entities", "Every AxSecurityDataEntityReference requires a non-empty Name."));
                    continue;
                }

                string p = "Entities." + ent.Name;
                if (!seen.Add(ent.Name))
                    issues.Add(new ValidationIssue(p, "Duplicate entity/table permission '" + ent.Name + "'."));

                if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, ent.Name, out var effectiveFields))
                {
                    issues.Add(new ValidationIssue(p, "Table, view, or entity '" + ent.Name + "' was not found."));
                    continue;
                }

                if (!SecurityGrantHelpers.IsGrantValid(ent.Grant, out string gErr))
                    issues.Add(new ValidationIssue(p + ".Grant", gErr));

                if (ent.Fields != null)
                {
                    foreach (var f in ent.Fields)
                    {
                        if (f == null || string.IsNullOrWhiteSpace(f.Name))
                        {
                            issues.Add(new ValidationIssue(p + ".Fields", "Field permission Name cannot be empty."));
                            continue;
                        }
                        if (!effectiveFields.Contains(f.Name))
                            issues.Add(new ValidationIssue(p + ".Fields." + f.Name, "Field '" + f.Name + "' was not found on '" + ent.Name + "'."));
                        if (!SecurityGrantHelpers.IsGrantValid(f.Grant, out string fgErr))
                            issues.Add(new ValidationIssue(p + ".Fields." + f.Name + ".Grant", fgErr));
                    }
                }
            }

            return issues;
        }
    }
}
