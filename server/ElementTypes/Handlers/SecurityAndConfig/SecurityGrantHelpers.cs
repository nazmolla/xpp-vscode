using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig
{
    /// <summary>
    /// Stateless helpers for parsing/validating D365FO <see cref="AccessGrant"/>, <see cref="EntryPointType"/>,
    /// extension naming, and security JSON delta dictionaries.
    /// </summary>
    internal static class SecurityGrantHelpers
    {
        internal static readonly Regex ExtensionNamePattern =
            new Regex(@"^(?<base>[A-Za-z_][A-Za-z0-9_]*)\.(?<suffix>[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.Compiled);

        internal static readonly HashSet<string> SystemTableFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "RecId", "RecVersion", "DataAreaId", "Partition", "TableId",
            "CreatedDateTime", "ModifiedDateTime", "CreatedBy", "ModifiedBy",
            "CreatedTransactionId", "ModifiedTransactionId"
        };

        internal static bool TryParseGrant(object raw, out AccessGrant grant, out string error)
        {
            grant = AccessGrant.Empty();
            error = null;

            if (raw == null)
            {
                error = "Grant cannot be null.";
                return false;
            }

            if (raw is string strVal)
                return TryParseGrantString(strVal, out grant, out error);

            if (SchemaValidator.ToDictionary(raw) is IReadOnlyDictionary<string, object> grantDict)
            {
                foreach (var kv in grantDict)
                {
                    string valStr = kv.Value?.ToString() ?? "Unset";
                    if (!Enum.TryParse(valStr, ignoreCase: true, out AccessGrantPermission perm)
                        || !Enum.IsDefined(typeof(AccessGrantPermission), perm))
                    {
                        error = "Invalid AccessGrantPermission '" + valStr + "' on '" + kv.Key + "'. Allowed: Unset, Allow, Deny.";
                        return false;
                    }

                    switch (kv.Key.ToLowerInvariant())
                    {
                        case "read": grant.Read = perm; break;
                        case "update": grant.Update = perm; break;
                        case "create": grant.Create = perm; break;
                        case "correct": grant.Correct = perm; break;
                        case "delete": grant.Delete = perm; break;
                        case "invoke": grant.Invoke = perm; break;
                        default:
                            error = "Unknown AccessGrant property '" + kv.Key + "'. Allowed: Read, Update, Create, Correct, Delete, Invoke.";
                            return false;
                    }
                }
                return true;
            }

            error = "Grant must be a string (e.g. 'Read', 'All', 'Read,Update') or an AccessGrant object.";
            return false;
        }

        internal static bool TryParseGrantString(string value, out AccessGrant grant, out string error)
        {
            grant = AccessGrant.Empty();
            error = null;

            var tokens = (value ?? string.Empty).Split(new[] { ',', ';', '|', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                error = "Grant is empty. Use Read, Update, Create, Correct, Delete, Invoke, None, or All.";
                return false;
            }

            foreach (string token in tokens)
            {
                switch (token.Trim().ToLowerInvariant())
                {
                    case "none":
                    case "unset":
                        break;
                    case "all":
                    case "maintain":
                        grant = AccessGrant.Merge(grant, AccessGrant.ConstructGrantAll());
                        break;
                    case "read": grant.Read = AccessGrantPermission.Allow; break;
                    case "update": grant.Update = AccessGrantPermission.Allow; break;
                    case "create": grant.Create = AccessGrantPermission.Allow; break;
                    case "correct": grant.Correct = AccessGrantPermission.Allow; break;
                    case "delete": grant.Delete = AccessGrantPermission.Allow; break;
                    case "invoke": grant.Invoke = AccessGrantPermission.Allow; break;
                    case "denyread": grant.Read = AccessGrantPermission.Deny; break;
                    case "denyupdate": grant.Update = AccessGrantPermission.Deny; break;
                    case "denycreate": grant.Create = AccessGrantPermission.Deny; break;
                    case "denycorrect": grant.Correct = AccessGrantPermission.Deny; break;
                    case "denydelete": grant.Delete = AccessGrantPermission.Deny; break;
                    case "denyinvoke": grant.Invoke = AccessGrantPermission.Deny; break;
                    default:
                        error = "Unknown grant '" + token + "'. Allowed: Read, Update, Create, Correct, Delete, Invoke, All, None (or DenyRead..DenyInvoke).";
                        return false;
                }
            }

            return true;
        }

        internal static bool IsGrantValid(AccessGrant grant, out string error)
        {
            error = null;
            if (grant == null) return true;
            if (!Enum.IsDefined(typeof(AccessGrantPermission), grant.Read)
                || !Enum.IsDefined(typeof(AccessGrantPermission), grant.Update)
                || !Enum.IsDefined(typeof(AccessGrantPermission), grant.Create)
                || !Enum.IsDefined(typeof(AccessGrantPermission), grant.Correct)
                || !Enum.IsDefined(typeof(AccessGrantPermission), grant.Delete)
                || !Enum.IsDefined(typeof(AccessGrantPermission), grant.Invoke))
            {
                error = "AccessGrant contains an undefined AccessGrantPermission enum value.";
                return false;
            }
            return true;
        }

        internal static AccessGrant DefaultGrantForEntryPoint(EntryPointType type)
        {
            var grant = AccessGrant.Empty();
            if (type == EntryPointType.MenuItemAction || type == EntryPointType.ServiceOperation)
                grant.Invoke = AccessGrantPermission.Allow;
            else
                grant.Read = AccessGrantPermission.Allow;
            return grant;
        }

        internal static string GrantToString(AccessGrant grant)
        {
            if (grant == null) return "None";
            var parts = new List<string>();
            void Append(string label, AccessGrantPermission p)
            {
                if (p == AccessGrantPermission.Allow) parts.Add(label);
                else if (p == AccessGrantPermission.Deny) parts.Add("Deny" + label);
            }
            Append("Read", grant.Read);
            Append("Update", grant.Update);
            Append("Create", grant.Create);
            Append("Correct", grant.Correct);
            Append("Delete", grant.Delete);
            Append("Invoke", grant.Invoke);
            return parts.Count == 0 ? "None" : string.Join(",", parts);
        }

        internal static bool TryParseEntryPointType(string raw, out EntryPointType type, out string legacyWebItemType)
        {
            type = EntryPointType.None;
            legacyWebItemType = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("Ax", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(2);

            if (Enum.TryParse(trimmed, ignoreCase: true, out type)
                && Enum.IsDefined(typeof(EntryPointType), type)
                && type != EntryPointType.None)
            {
                return true;
            }

            if (string.Equals(trimmed, "WebUrlItem", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "WebActionItem", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "WebManagedContentItem", StringComparison.OrdinalIgnoreCase))
            {
                legacyWebItemType = trimmed;
            }

            type = EntryPointType.None;
            return false;
        }

        internal static bool ValidateEntryPointTarget(
            IMetadataProvider provider,
            EntryPointType type,
            string objectName,
            string objectChildName,
            out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(objectName))
            {
                error = "Entry point ObjectName is required.";
                return false;
            }

            switch (type)
            {
                case EntryPointType.MenuItemDisplay:
                    if (!provider.MenuItemDisplays.Exists(objectName))
                    {
                        error = "MenuItemDisplay '" + objectName + "' was not found.";
                        return false;
                    }
                    return true;

                case EntryPointType.MenuItemOutput:
                    if (!provider.MenuItemOutputs.Exists(objectName))
                    {
                        error = "MenuItemOutput '" + objectName + "' was not found.";
                        return false;
                    }
                    return true;

                case EntryPointType.MenuItemAction:
                    if (!provider.MenuItemActions.Exists(objectName))
                    {
                        error = "MenuItemAction '" + objectName + "' was not found.";
                        return false;
                    }
                    return true;

                case EntryPointType.ServiceOperation:
                    string svcName = objectName;
                    string opName = objectChildName;
                    int dot = objectName.IndexOf('.');
                    if (dot > 0)
                    {
                        svcName = objectName.Substring(0, dot);
                        if (string.IsNullOrWhiteSpace(opName))
                            opName = objectName.Substring(dot + 1);
                    }

                    AxService svc = provider.Services.Read(svcName);
                    if (svc == null)
                    {
                        error = "Service '" + svcName + "' was not found in Services.";
                        return false;
                    }
                    if (!string.IsNullOrWhiteSpace(opName)
                        && (svc.ServiceOperations == null
                            || !svc.ServiceOperations.Any(o => string.Equals(o.Name, opName, StringComparison.OrdinalIgnoreCase))))
                    {
                        error = "Service operation '" + opName + "' was not found on Service '" + svcName + "'.";
                        return false;
                    }
                    return true;

                default:
                    // Handle any future enum additions via provider reflection if added in later platform versions.
                    var subProp = typeof(IMetadataProvider).GetProperties()
                        .FirstOrDefault(p => string.Equals(p.Name, type + "s", StringComparison.OrdinalIgnoreCase));
                    if (subProp != null)
                    {
                        object sub = subProp.GetValue(provider);
                        var existsMethod = sub?.GetType().GetMethod("Exists", new[] { typeof(string) });
                        if (existsMethod != null)
                        {
                            bool exists = (bool)existsMethod.Invoke(sub, new object[] { objectName });
                            if (!exists)
                            {
                                error = type + " '" + objectName + "' was not found.";
                                return false;
                            }
                            return true;
                        }
                    }

                    error = "Unsupported EntryPointType '" + type + "'. Allowed: MenuItemDisplay, MenuItemOutput, MenuItemAction, ServiceOperation.";
                    return false;
            }
        }

        internal static bool TableViewOrEntityExists(IMetadataProvider provider, string name, out HashSet<string> effectiveFields)
        {
            effectiveFields = new HashSet<string>(SystemTableFields, StringComparer.OrdinalIgnoreCase);
            if (provider == null || string.IsNullOrWhiteSpace(name))
                return false;

            var tbl = provider.Tables.Read(name);
            if (tbl != null)
            {
                if (tbl.Fields != null)
                    foreach (var f in tbl.Fields)
                        if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                string extPrefix = name + ".";
                foreach (string extKey in provider.TableExtensions.GetPrimaryKeys() ?? Enumerable.Empty<string>())
                {
                    if (!extKey.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var ext = provider.TableExtensions.Read(extKey);
                    if (ext?.Fields != null)
                        foreach (var f in ext.Fields)
                            if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                }
                return true;
            }

            var view = provider.Views.Read(name);
            if (view != null)
            {
                if (view.Fields != null)
                    foreach (var f in view.Fields)
                        if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                string extPrefix = name + ".";
                foreach (string extKey in provider.ViewExtensions.GetPrimaryKeys() ?? Enumerable.Empty<string>())
                {
                    if (!extKey.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var ext = provider.ViewExtensions.Read(extKey);
                    if (ext?.Fields != null)
                        foreach (var f in ext.Fields)
                            if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                }
                return true;
            }

            var entity = provider.DataEntityViews.Read(name);
            if (entity != null)
            {
                if (entity.Fields != null)
                    foreach (var f in entity.Fields)
                        if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                string extPrefix = name + ".";
                foreach (string extKey in provider.DataEntityViewExtensions.GetPrimaryKeys() ?? Enumerable.Empty<string>())
                {
                    if (!extKey.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var ext = provider.DataEntityViewExtensions.Read(extKey);
                    if (ext?.Fields != null)
                        foreach (var f in ext.Fields)
                            if (!string.IsNullOrEmpty(f?.Name)) effectiveFields.Add(f.Name);
                }
                return true;
            }

            return false;
        }

        internal static void ValidatePropertyModifications(
            KeyedObjectCollection<AxPropertyModification> mods,
            IReadOnlyCollection<string> allowedModifications,
            string extensionTypeName,
            List<ValidationIssue> issues)
        {
            if (mods == null || mods.Count == 0) return;
            var allowed = new HashSet<string>(allowedModifications ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var mod in mods)
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.Name))
                {
                    issues.Add(new ValidationIssue("PropertyModifications", "PropertyModification Name cannot be empty."));
                    continue;
                }
                if (!allowed.Contains(mod.Name))
                {
                    issues.Add(new ValidationIssue(
                        "PropertyModifications." + mod.Name,
                        "Property '" + mod.Name + "' cannot be modified by " + extensionTypeName + ".",
                        allowedValues: allowed.OrderBy(x => x, StringComparer.Ordinal).ToList()));
                }
            }
        }

        internal static bool TryGetRequestValue(IReadOnlyDictionary<string, object> req, string key, out object value)
        {
            value = null;
            if (req == null) return false;
            foreach (var kv in req)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        internal static string ReadDictString(IReadOnlyDictionary<string, object> dict, params string[] keys)
        {
            if (dict == null) return null;
            foreach (string key in keys)
            {
                if (TryGetRequestValue(dict, key, out object val) && val != null)
                    return val.ToString().Trim();
            }
            return null;
        }

        internal static void RemoveNamed<T>(KeyedObjectCollection<T> collection, string name)
            where T : class, INamedObject
        {
            if (collection == null || string.IsNullOrWhiteSpace(name)) return;
            var found = collection.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found != null)
                collection.Remove(found);
        }
    }
}
