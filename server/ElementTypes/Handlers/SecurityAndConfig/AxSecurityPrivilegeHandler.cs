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
    public sealed class SecurityPrivilegePatch
    {
        public List<AxSecurityEntryPointReference> EntryPoints { get; } = new List<AxSecurityEntryPointReference>();
        public HashSet<string> GrantOnlyUpdates { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public List<AxSecurityDataEntityPermission> DataEntityPermissions { get; } = new List<AxSecurityDataEntityPermission>();
        public List<AxSecurityFormControlReferenceCollection> FormControlPermissions { get; } = new List<AxSecurityFormControlReferenceCollection>();
        public List<AxSecurityDataEntityReference> DirectAccessPermissions { get; } = new List<AxSecurityDataEntityReference>();
        public List<string> RemoveItems { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxSecurityPrivilege"/> supporting <c>entryPoints</c>,
    /// <c>dataEntityPermissions</c>, <c>formControlPermissions</c>, <c>serverPermissions</c> /
    /// <c>directAccessPermissions</c>, and <c>removeSecurityItems</c>.
    /// </summary>
    public sealed class SecurityPrivilegePatcher : IncrementalPatcherBase<AxSecurityPrivilege, SecurityPrivilegePatch>
    {
        private static readonly string[] CreateKeys =
        {
            "entryPoints", "dataEntityPermissions", "formControlPermissions", "serverPermissions", "directAccessPermissions"
        };

        private static readonly string[] UpdateKeys =
        {
            "entryPoints", "dataEntityPermissions", "formControlPermissions", "serverPermissions", "directAccessPermissions", "removeSecurityItems"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly ISecurityGrantPolicy _grants;

        public SecurityPrivilegePatcher(Func<IMetadataProvider> providerAccessor, ISecurityGrantPolicy grants)
            : base(CreateKeys, UpdateKeys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        }

        public override PatchPlan<SecurityPrivilegePatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxSecurityPrivilege current,
            bool isCreate)
        {
            var patch = new SecurityPrivilegePatch();
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var provider = _providerAccessor();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<SecurityPrivilegePatch>(patch);

            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available."));
                return new PatchPlan<SecurityPrivilegePatch>(patch, errors);
            }

            // 1. entryPoints
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "entryPoints", out object epRaw) && epRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(epRaw, out var epList))
                {
                    errors.Add(new ValidationIssue("entryPoints", "'entryPoints' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < epList.Count; i++)
                    {
                        string path = "entryPoints[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(epList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Entry point item must be a JSON object.", "object"));
                            continue;
                        }

                        string name = SecurityGrantHelpers.ReadDictString(dict, "name");
                        string objTypeStr = SecurityGrantHelpers.ReadDictString(dict, "objectType");
                        string objName = SecurityGrantHelpers.ReadDictString(dict, "objectName");
                        string objChild = SecurityGrantHelpers.ReadDictString(dict, "objectChildName");
                        SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object grantRaw);

                        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(objName))
                            name = objName.Replace('.', '_');

                        if (string.IsNullOrWhiteSpace(name))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Entry point requires 'name'."));
                            continue;
                        }

                        var existingEp = !isCreate
                            ? current?.EntryPoints?.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                            : null;

                        bool grantOnlyUpdate = existingEp != null
                            && string.IsNullOrWhiteSpace(objTypeStr)
                            && string.IsNullOrWhiteSpace(objName);

                        EntryPointType epType;
                        if (grantOnlyUpdate)
                        {
                            epType = existingEp.ObjectType;
                            objName = existingEp.ObjectName;
                            objChild = existingEp.ObjectChildName;
                            patch.GrantOnlyUpdates.Add(name);
                        }
                        else
                        {
                            if (!SecurityGrantHelpers.TryParseEntryPointType(objTypeStr, out epType, out string legacyWeb))
                            {
                                string msg = legacyWeb != null
                                    ? "Legacy AX 2012 web entry point type '" + legacyWeb + "' is not supported in D365FO EntryPointType."
                                    : "Invalid entry point objectType '" + objTypeStr + "'.";
                                errors.Add(new ValidationIssue(
                                    path + ".objectType",
                                    msg,
                                    allowedValues: new[] { "MenuItemDisplay", "MenuItemOutput", "MenuItemAction", "ServiceOperation" }));
                                continue;
                            }

                            string targetName = string.IsNullOrWhiteSpace(objName) ? name : objName;
                            if (epType == EntryPointType.ServiceOperation && targetName.IndexOf('.') > 0 && string.IsNullOrWhiteSpace(objChild))
                            {
                                int dot = targetName.IndexOf('.');
                                objChild = targetName.Substring(dot + 1);
                                targetName = targetName.Substring(0, dot);
                            }

                            if (!SecurityGrantHelpers.ValidateEntryPointTarget(provider, epType, targetName, objChild, out string targetErr))
                            {
                                errors.Add(new ValidationIssue(path + ".objectName", targetErr));
                                continue;
                            }

                            objName = targetName;
                        }

                        AccessGrant grant;
                        if (grantRaw != null)
                        {
                            if (!_grants.TryParseGrantFor(grantRaw, _grants.TargetOf(epType), out grant, out string grantErr))
                            {
                                errors.Add(new ValidationIssue(path + ".grant", grantErr));
                                continue;
                            }
                        }
                        else
                        {
                            grant = existingEp?.Grant ?? _grants.DefaultGrantForEntryPoint(epType, current?.Name);
                        }

                        var newEp = new AxSecurityEntryPointReference
                        {
                            Name = name,
                            ObjectType = epType,
                            ObjectName = objName,
                            ObjectChildName = objChild,
                            Grant = grant
                        };
                        string dupWarning = _grants.DuplicateEntryPointWarning(
                            (current?.EntryPoints ?? Enumerable.Empty<AxSecurityEntryPointReference>()).Concat(patch.EntryPoints), newEp);
                        if (dupWarning != null) warnings.Add(dupWarning);
                        patch.EntryPoints.Add(newEp);
                    }
                }
            }

            // 2. dataEntityPermissions
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "dataEntityPermissions", out object depRaw) && depRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(depRaw, out var depList))
                {
                    errors.Add(new ValidationIssue("dataEntityPermissions", "'dataEntityPermissions' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < depList.Count; i++)
                    {
                        string path = "dataEntityPermissions[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(depList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Data entity permission item must be a JSON object.", "object"));
                            continue;
                        }

                        string entityName = SecurityGrantHelpers.ReadDictString(dict, "name", "dataEntity", "entityName");
                        if (string.IsNullOrWhiteSpace(entityName))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Data entity permission requires 'name'."));
                            continue;
                        }

                        if (!provider.DataEntityViews.Exists(entityName)
                            && !provider.CompositeDataEntityViews.Exists(entityName)
                            && !provider.AggregateDataEntities.Exists(entityName))
                        {
                            errors.Add(new ValidationIssue(path + ".name", "Data entity '" + entityName + "' was not found."));
                            continue;
                        }

                        AccessGrant grant;
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object gRaw) && gRaw != null)
                        {
                            if (!_grants.TryParseGrantFor(gRaw, GrantTarget.DataEntity, out grant, out string gErr))
                            {
                                errors.Add(new ValidationIssue(path + ".grant", gErr));
                                continue;
                            }
                        }
                        else
                        {
                            SecurityGrantHelpers.TryParseGrantString("Read", out grant, out _);
                        }

                        IntegrationMode mode = IntegrationMode.All;
                        string modeStr = SecurityGrantHelpers.ReadDictString(dict, "integrationMode");
                        if (!string.IsNullOrWhiteSpace(modeStr))
                        {
                            if (!Enum.TryParse(modeStr, ignoreCase: true, out mode) || !Enum.IsDefined(typeof(IntegrationMode), mode))
                            {
                                errors.Add(new ValidationIssue(
                                    path + ".integrationMode",
                                    "Invalid integrationMode '" + modeStr + "'.",
                                    allowedValues: Enum.GetNames(typeof(IntegrationMode))));
                                continue;
                            }
                        }

                        patch.DataEntityPermissions.Add(new AxSecurityDataEntityPermission
                        {
                            Name = entityName,
                            Grant = grant,
                            IntegrationMode = mode
                        });
                    }
                }
            }

            // 3. formControlPermissions -> FormControlOverrides
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "formControlPermissions", out object fcRaw) && fcRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(fcRaw, out var fcList))
                {
                    errors.Add(new ValidationIssue("formControlPermissions", "'formControlPermissions' must be an array.", "array"));
                }
                else
                {
                    for (int i = 0; i < fcList.Count; i++)
                    {
                        string path = "formControlPermissions[" + i + "]";
                        var dict = SchemaValidator.ToDictionary(fcList[i]);
                        if (dict == null)
                        {
                            errors.Add(new ValidationIssue(path, "Form control permission entry must be a JSON object.", "object"));
                            continue;
                        }

                        string formName = SecurityGrantHelpers.ReadDictString(dict, "form", "formName", "name");
                        if (string.IsNullOrWhiteSpace(formName))
                        {
                            errors.Add(new ValidationIssue(path + ".form", "Form control permission requires 'form' (or 'name')."));
                            continue;
                        }
                        if (!provider.Forms.Exists(formName))
                        {
                            errors.Add(new ValidationIssue(path + ".form", "Form '" + formName + "' was not found in Forms."));
                            continue;
                        }

                        var col = new AxSecurityFormControlReferenceCollection { Name = formName };
                        if (SecurityGrantHelpers.TryGetRequestValue(dict, "controls", out object ctlsRaw) && ctlsRaw != null
                            && SchemaValidator.TryToObjectList(ctlsRaw, out var ctlItems))
                        {
                            for (int j = 0; j < ctlItems.Count; j++)
                            {
                                string cPath = path + ".controls[" + j + "]";
                                var cDict = SchemaValidator.ToDictionary(ctlItems[j]);
                                if (cDict == null)
                                {
                                    errors.Add(new ValidationIssue(cPath, "Control permission entry must be an object.", "object"));
                                    continue;
                                }
                                string ctlName = SecurityGrantHelpers.ReadDictString(cDict, "name", "control");
                                if (string.IsNullOrWhiteSpace(ctlName))
                                {
                                    errors.Add(new ValidationIssue(cPath + ".name", "Control name is required."));
                                    continue;
                                }
                                AccessGrant cGrant;
                                if (SecurityGrantHelpers.TryGetRequestValue(cDict, "grant", out object cgRaw) && cgRaw != null)
                                {
                                    if (!SecurityGrantHelpers.TryParseGrant(cgRaw, out cGrant, out string cgErr))
                                    {
                                        errors.Add(new ValidationIssue(cPath + ".grant", cgErr));
                                        continue;
                                    }
                                }
                                else
                                {
                                    SecurityGrantHelpers.TryParseGrantString("Read", out cGrant, out _);
                                }
                                col.Controls.Add(new AxSecurityFormControlReference { Name = ctlName, Grant = cGrant });
                            }
                        }
                        else
                        {
                            // Single shorthand { form: "CustTable", control: "CreditLimit", grant: "Read,Update" }
                            string singleCtl = SecurityGrantHelpers.ReadDictString(dict, "control", "controlName");
                            if (string.IsNullOrWhiteSpace(singleCtl))
                            {
                                errors.Add(new ValidationIssue(path + ".controls", "Provide 'controls' array or 'control' name for form '" + formName + "'."));
                                continue;
                            }
                            AccessGrant singleGrant;
                            if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object sgRaw) && sgRaw != null)
                            {
                                if (!SecurityGrantHelpers.TryParseGrant(sgRaw, out singleGrant, out string sgErr))
                                {
                                    errors.Add(new ValidationIssue(path + ".grant", sgErr));
                                    continue;
                                }
                            }
                            else
                            {
                                SecurityGrantHelpers.TryParseGrantString("Read", out singleGrant, out _);
                            }
                            col.Controls.Add(new AxSecurityFormControlReference { Name = singleCtl, Grant = singleGrant });
                        }

                        patch.FormControlPermissions.Add(col);
                    }
                }
            }

            // 4. serverPermissions & directAccessPermissions
            BindServerAndDirectPermissions(rawRequest, "serverPermissions", provider, patch, errors, current, warnings);
            BindServerAndDirectPermissions(rawRequest, "directAccessPermissions", provider, patch, errors, current, warnings);

            // 5. removeSecurityItems
            if (SecurityGrantHelpers.TryGetRequestValue(rawRequest, "removeSecurityItems", out object remRaw) && remRaw != null)
            {
                if (!SchemaValidator.TryToObjectList(remRaw, out var remList))
                {
                    errors.Add(new ValidationIssue("removeSecurityItems", "'removeSecurityItems' must be an array of strings.", "array"));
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

            return new PatchPlan<SecurityPrivilegePatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxSecurityPrivilege target, SecurityPrivilegePatch patch)
        {
            var lines = new List<string>();

            foreach (string rm in patch.RemoveItems)
            {
                SecurityGrantHelpers.RemoveNamed(target.EntryPoints, rm);
                SecurityGrantHelpers.RemoveNamed(target.DataEntityPermissions, rm);
                SecurityGrantHelpers.RemoveNamed(target.FormControlOverrides, rm);
                SecurityGrantHelpers.RemoveNamed(target.DirectAccessPermissions, rm);
            }
            if (patch.RemoveItems.Count > 0)
                lines.Add("Removed " + patch.RemoveItems.Count + " security item(s).");

            foreach (var ep in patch.EntryPoints)
            {
                var existing = target.EntryPoints.FirstOrDefault(e => string.Equals(e.Name, ep.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (!patch.GrantOnlyUpdates.Contains(ep.Name))
                    {
                        existing.ObjectType = ep.ObjectType;
                        existing.ObjectName = ep.ObjectName;
                        existing.ObjectChildName = ep.ObjectChildName;
                    }
                    existing.Grant = ep.Grant;
                }
                else
                {
                    target.EntryPoints.Add(ep);
                }
            }
            if (patch.EntryPoints.Count > 0)
                lines.Add("Applied " + patch.EntryPoints.Count + " entry point(s).");

            foreach (var dep in patch.DataEntityPermissions)
            {
                var existing = target.DataEntityPermissions.FirstOrDefault(d => string.Equals(d.Name, dep.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Grant = dep.Grant;
                    existing.IntegrationMode = dep.IntegrationMode;
                }
                else
                {
                    target.DataEntityPermissions.Add(dep);
                }
            }
            if (patch.DataEntityPermissions.Count > 0)
                lines.Add("Applied " + patch.DataEntityPermissions.Count + " data entity permission(s).");

            foreach (var fco in patch.FormControlPermissions)
            {
                var existing = target.FormControlOverrides.FirstOrDefault(f => string.Equals(f.Name, fco.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    foreach (var ctl in fco.Controls)
                    {
                        var exCtl = existing.Controls.FirstOrDefault(c => string.Equals(c.Name, ctl.Name, StringComparison.OrdinalIgnoreCase));
                        if (exCtl != null) exCtl.Grant = ctl.Grant;
                        else existing.Controls.Add(ctl);
                    }
                }
                else
                {
                    target.FormControlOverrides.Add(fco);
                }
            }
            if (patch.FormControlPermissions.Count > 0)
                lines.Add("Applied " + patch.FormControlPermissions.Count + " form control permission override(s).");

            foreach (var dap in patch.DirectAccessPermissions)
            {
                var existing = target.DirectAccessPermissions.FirstOrDefault(d => string.Equals(d.Name, dap.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Grant = dap.Grant;
                    foreach (var f in dap.Fields)
                    {
                        var exF = existing.Fields.FirstOrDefault(x => string.Equals(x.Name, f.Name, StringComparison.OrdinalIgnoreCase));
                        if (exF != null) exF.Grant = f.Grant;
                        else existing.Fields.Add(f);
                    }
                }
                else
                {
                    target.DirectAccessPermissions.Add(dap);
                }
            }
            if (patch.DirectAccessPermissions.Count > 0)
                lines.Add("Applied " + patch.DirectAccessPermissions.Count + " direct/table permission(s).");

            return lines;
        }

        private void BindServerAndDirectPermissions(
            IReadOnlyDictionary<string, object> rawRequest,
            string key,
            IMetadataProvider provider,
            SecurityPrivilegePatch patch,
            List<ValidationIssue> errors,
            AxSecurityPrivilege current,
            List<string> warnings)
        {
            if (!SecurityGrantHelpers.TryGetRequestValue(rawRequest, key, out object raw) || raw == null)
                return;

            if (!SchemaValidator.TryToObjectList(raw, out var items))
            {
                errors.Add(new ValidationIssue(key, "'" + key + "' must be an array.", "array"));
                return;
            }

            for (int i = 0; i < items.Count; i++)
            {
                string path = key + "[" + i + "]";
                var dict = SchemaValidator.ToDictionary(items[i]);
                if (dict == null)
                {
                    errors.Add(new ValidationIssue(path, "Permission entry must be a JSON object.", "object"));
                    continue;
                }

                // ServiceOperation shorthand: { service: "MyService", operation: "myOp", grant: "Invoke" } or { name: "MyService.myOp" }
                string service = SecurityGrantHelpers.ReadDictString(dict, "service");
                string operation = SecurityGrantHelpers.ReadDictString(dict, "operation", "method");
                string rawName = SecurityGrantHelpers.ReadDictString(dict, "name", "table");

                if (string.IsNullOrWhiteSpace(service) && !string.IsNullOrWhiteSpace(rawName) && rawName.IndexOf('.') > 0)
                {
                    int dot = rawName.IndexOf('.');
                    service = rawName.Substring(0, dot);
                    operation = rawName.Substring(dot + 1);
                }

                if (!string.IsNullOrWhiteSpace(service))
                {
                    if (!SecurityGrantHelpers.ValidateEntryPointTarget(provider, EntryPointType.ServiceOperation, service, operation, out string svcErr))
                    {
                        errors.Add(new ValidationIssue(path, svcErr));
                        continue;
                    }

                    AccessGrant svcGrant;
                    if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object sgRaw) && sgRaw != null)
                    {
                        if (!_grants.TryParseGrantFor(sgRaw, GrantTarget.ServiceOperation, out svcGrant, out string sgErr))
                        {
                            errors.Add(new ValidationIssue(path + ".grant", sgErr));
                            continue;
                        }
                    }
                    else
                    {
                        svcGrant = _grants.DefaultGrantForEntryPoint(EntryPointType.ServiceOperation, current?.Name);
                    }

                    string epName = string.IsNullOrWhiteSpace(operation) ? service : service + "_" + operation;
                    var svcEp = new AxSecurityEntryPointReference
                    {
                        Name = epName,
                        ObjectType = EntryPointType.ServiceOperation,
                        ObjectName = service,
                        ObjectChildName = operation,
                        Grant = svcGrant
                    };
                    string dupWarning = _grants.DuplicateEntryPointWarning(
                        (current?.EntryPoints ?? Enumerable.Empty<AxSecurityEntryPointReference>()).Concat(patch.EntryPoints), svcEp);
                    if (dupWarning != null) warnings.Add(dupWarning);
                    patch.EntryPoints.Add(svcEp);
                    continue;
                }

                // Otherwise table/view/entity DirectAccessPermission entry
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    errors.Add(new ValidationIssue(path + ".name", "Specify 'name' (table/view) or 'service' + 'operation'."));
                    continue;
                }

                if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, rawName, out var effectiveFields))
                {
                    errors.Add(new ValidationIssue(path + ".name", "Table, view, or entity '" + rawName + "' was not found."));
                    continue;
                }

                AccessGrant tblGrant;
                if (SecurityGrantHelpers.TryGetRequestValue(dict, "grant", out object tgRaw) && tgRaw != null)
                {
                    if (!_grants.TryParseGrantFor(tgRaw, GrantTarget.Table, out tblGrant, out string tgErr))
                    {
                        errors.Add(new ValidationIssue(path + ".grant", tgErr));
                        continue;
                    }
                }
                else
                {
                    SecurityGrantHelpers.TryParseGrantString("Read", out tblGrant, out _);
                }

                var dap = new AxSecurityDataEntityReference
                {
                    Name = rawName,
                    Grant = tblGrant
                };

                if (SecurityGrantHelpers.TryGetRequestValue(dict, "fields", out object fieldsRaw) && fieldsRaw != null
                    && SchemaValidator.TryToObjectList(fieldsRaw, out var fieldItems))
                {
                    for (int j = 0; j < fieldItems.Count; j++)
                    {
                        string fPath = path + ".fields[" + j + "]";
                        var fDict = SchemaValidator.ToDictionary(fieldItems[j]);
                        if (fDict == null)
                        {
                            errors.Add(new ValidationIssue(fPath, "Field permission entry must be an object.", "object"));
                            continue;
                        }
                        string fName = SecurityGrantHelpers.ReadDictString(fDict, "name", "field");
                        if (string.IsNullOrWhiteSpace(fName) || !effectiveFields.Contains(fName))
                        {
                            errors.Add(new ValidationIssue(fPath + ".name", "Field '" + fName + "' was not found on '" + rawName + "'."));
                            continue;
                        }
                        AccessGrant fGrant = tblGrant;
                        if (SecurityGrantHelpers.TryGetRequestValue(fDict, "grant", out object fgRaw) && fgRaw != null
                            && !SecurityGrantHelpers.TryParseGrant(fgRaw, out fGrant, out string fgErr))
                        {
                            errors.Add(new ValidationIssue(fPath + ".grant", fgErr));
                            continue;
                        }
                        dap.Fields.Add(new AxSecurityDataEntityFieldReference { Name = fName, Grant = fGrant });
                    }
                }

                patch.DirectAccessPermissions.Add(dap);
            }
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxSecurityPrivilege"/>.
    /// Validates all entry points, data entity permissions, form control overrides, and direct access permissions,
    /// and populates structured <c>EntryPoints</c> on <c>Read</c>.
    /// </summary>
    public sealed class AxSecurityPrivilegeHandler : ElementHandler<AxSecurityPrivilege>
    {
        private readonly ISecurityGrantPolicy _grants;

        public AxSecurityPrivilegeHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            ISecurityGrantPolicy grants)
            : base(
                "AxSecurityPrivilege",
                providerAccessor,
                new DelegateElementTemplate<AxSecurityPrivilege>(VsTemplateDefaults.CreateSecurityPrivilege),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new SecurityPrivilegePatcher(providerAccessor, grants))
        {
            _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxSecurityPrivilege candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            if (candidate.EntryPoints != null)
            {
                foreach (var ep in candidate.EntryPoints)
                {
                    if (ep == null || string.IsNullOrWhiteSpace(ep.Name))
                    {
                        issues.Add(new ValidationIssue("EntryPoints", "Every entry point must have a non-empty Name."));
                        continue;
                    }
                    string p = "EntryPoints." + ep.Name;
                    if (!SecurityGrantHelpers.ValidateEntryPointTarget(provider, ep.ObjectType, ep.ObjectName, ep.ObjectChildName, out string epErr))
                        issues.Add(new ValidationIssue(p, epErr));
                    if (!SecurityGrantHelpers.IsGrantValid(ep.Grant, out string grantErr))
                        issues.Add(new ValidationIssue(p + ".Grant", grantErr));
                    // On update the patcher checks what the request changes; existing entry points are left alone.
                    else if (isCreate && _grants.ValidateGrantShape(ep.Grant, _grants.TargetOf(ep.ObjectType)) is string shapeErr)
                        issues.Add(new ValidationIssue(p + ".Grant", shapeErr));
                }
            }

            if (candidate.DataEntityPermissions != null)
            {
                foreach (var dep in candidate.DataEntityPermissions)
                {
                    if (dep == null || string.IsNullOrWhiteSpace(dep.Name))
                    {
                        issues.Add(new ValidationIssue("DataEntityPermissions", "Every data entity permission must have a non-empty Name."));
                        continue;
                    }
                    string p = "DataEntityPermissions." + dep.Name;
                    if (!provider.DataEntityViews.Exists(dep.Name)
                        && !provider.CompositeDataEntityViews.Exists(dep.Name)
                        && !provider.AggregateDataEntities.Exists(dep.Name))
                    {
                        issues.Add(new ValidationIssue(p, "Data entity '" + dep.Name + "' was not found."));
                    }
                    if (!Enum.IsDefined(typeof(IntegrationMode), dep.IntegrationMode))
                        issues.Add(new ValidationIssue(p + ".IntegrationMode", "Invalid IntegrationMode '" + dep.IntegrationMode + "'."));
                    if (!SecurityGrantHelpers.IsGrantValid(dep.Grant, out string gErr))
                        issues.Add(new ValidationIssue(p + ".Grant", gErr));
                    else if (isCreate && _grants.ValidateGrantShape(dep.Grant, GrantTarget.DataEntity) is string shapeErr)
                        issues.Add(new ValidationIssue(p + ".Grant", shapeErr));
                }
            }

            if (candidate.FormControlOverrides != null)
            {
                foreach (var fco in candidate.FormControlOverrides)
                {
                    if (fco == null || string.IsNullOrWhiteSpace(fco.Name))
                    {
                        issues.Add(new ValidationIssue("FormControlOverrides", "FormControlOverrides item requires Form Name."));
                        continue;
                    }
                    if (!provider.Forms.Exists(fco.Name))
                        issues.Add(new ValidationIssue("FormControlOverrides." + fco.Name, "Form '" + fco.Name + "' was not found in Forms."));
                }
            }

            if (candidate.DirectAccessPermissions != null)
            {
                foreach (var dap in candidate.DirectAccessPermissions)
                {
                    if (dap == null || string.IsNullOrWhiteSpace(dap.Name))
                    {
                        issues.Add(new ValidationIssue("DirectAccessPermissions", "DirectAccessPermission item requires Name."));
                        continue;
                    }
                    if (!SecurityGrantHelpers.TableViewOrEntityExists(provider, dap.Name, out var fields))
                    {
                        issues.Add(new ValidationIssue("DirectAccessPermissions." + dap.Name, "Table, view, or entity '" + dap.Name + "' was not found."));
                        continue;
                    }
                    if (dap.Fields != null)
                    {
                        foreach (var f in dap.Fields)
                        {
                            if (f == null || string.IsNullOrWhiteSpace(f.Name) || !fields.Contains(f.Name))
                                issues.Add(new ValidationIssue("DirectAccessPermissions." + dap.Name + ".Fields", "Field '" + f?.Name + "' was not found on '" + dap.Name + "'."));
                        }
                    }
                }
            }

            return issues;
        }

        protected override void EnrichReadResult(AxSecurityPrivilege element, IMetadataProvider provider, ReadObjectResult result)
        {
            result.EntryPoints = (element.EntryPoints ?? Enumerable.Empty<AxSecurityEntryPointReference>())
                .Select(e => new EntryPointDto
                {
                    Name = e.Name,
                    ObjectType = e.ObjectType.ToString(),
                    ObjectName = string.IsNullOrEmpty(e.ObjectChildName) ? e.ObjectName : e.ObjectName + "." + e.ObjectChildName,
                    Grant = SecurityGrantHelpers.GrantToString(e.Grant)
                })
                .ToList();
        }
    }
}
