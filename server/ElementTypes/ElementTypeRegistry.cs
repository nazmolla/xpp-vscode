using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Constructor-injected registry of <see cref="IElementHandler"/> instances and complete
    /// <see cref="IMetadataProvider"/> property mappings (60 root + 18 extension = 78 authorable providers,
    /// plus the 6 explicit infrastructure providers).
    /// </summary>
    public sealed class ElementTypeRegistry : IElementTypeRegistry
    {
        private static readonly string[] BaseInfraNames =
        {
            "Item",
            "ModelManifest",
            "IgnoreLists",
            "RuleSets",
            "TypeForwarderLists",
            "Updates",
            // Retired AX 2012 Enterprise Portal SharePoint pages property still present on older 10.0.4x compiler packages.
            "Pages"
        };

        private static readonly string[] InfraNames = BaseInfraNames
            .Where(n => typeof(IMetadataProvider).GetProperty(n, BindingFlags.Public | BindingFlags.Instance) != null)
            .ToArray();

        private static readonly HashSet<string> InfraSet =
            new HashSet<string>(InfraNames, StringComparer.Ordinal);

        private static readonly IReadOnlyCollection<string> InfraReadOnly =
            new ReadOnlyCollection<string>(InfraNames);

        private readonly Dictionary<string, IElementHandler> _handlersByType;
        private readonly IReadOnlyCollection<IElementHandler> _allHandlers;
        private readonly Dictionary<string, ProviderPropertyMapping> _mappingsByLookupKey;
        private readonly IReadOnlyCollection<ProviderPropertyMapping> _authorableMappings;

        public ElementTypeRegistry(IEnumerable<IElementHandler> handlers = null)
        {
            _handlersByType = new Dictionary<string, IElementHandler>(StringComparer.OrdinalIgnoreCase);
            var handlerList = new List<IElementHandler>();

            if (handlers != null)
            {
                foreach (var handler in handlers)
                {
                    if (handler == null) continue;
                    if (string.IsNullOrWhiteSpace(handler.ObjectType))
                        throw new ArgumentException("IElementHandler.ObjectType cannot be null or empty.");
                    if (_handlersByType.ContainsKey(handler.ObjectType))
                        throw new ArgumentException("Duplicate IElementHandler registered for '" + handler.ObjectType + "'.");

                    _handlersByType[handler.ObjectType] = handler;
                    handlerList.Add(handler);
                }
            }

            _allHandlers = new ReadOnlyCollection<IElementHandler>(handlerList);
            BuildProviderMappings(out _mappingsByLookupKey, out _authorableMappings);

            // Also map concrete subtype names (e.g. AxQuerySimple -> AxQuery handler, AxEdtString -> AxEdt handler)
            // when a canonical family handler is registered without a separate subtype override.
            foreach (var mapping in _authorableMappings)
            {
                if (_handlersByType.TryGetValue(mapping.CanonicalObjectType, out var canonicalHandler))
                {
                    foreach (var sub in mapping.ConcreteSubtypes)
                    {
                        if (!_handlersByType.ContainsKey(sub.Name))
                            _handlersByType[sub.Name] = canonicalHandler;
                    }
                }
            }
        }

        public IReadOnlyCollection<string> InfrastructureProviderProperties => InfraReadOnly;

        public IReadOnlyCollection<ProviderPropertyMapping> AuthorableProviderMappings => _authorableMappings;

        public IElementHandler Get(string objectType) =>
            TryGet(objectType, out var handler) ? handler : null;

        public bool TryGet(string objectType, out IElementHandler handler)
        {
            handler = null;
            return !string.IsNullOrWhiteSpace(objectType)
                && _handlersByType.TryGetValue(objectType.Trim(), out handler);
        }

        public IReadOnlyCollection<IElementHandler> All() => _allHandlers;

        public ProviderPropertyMapping GetProviderMapping(string objectTypeOrClrName) =>
            TryGetProviderMapping(objectTypeOrClrName, out var mapping) ? mapping : null;

        public bool TryGetProviderMapping(string objectTypeOrClrName, out ProviderPropertyMapping mapping)
        {
            mapping = null;
            if (string.IsNullOrWhiteSpace(objectTypeOrClrName)) return false;
            return _mappingsByLookupKey.TryGetValue(objectTypeOrClrName.Trim(), out mapping);
        }

        public object GetSubProvider(IMetadataProvider provider, string objectTypeOrClrName)
        {
            if (provider == null || !TryGetProviderMapping(objectTypeOrClrName, out var mapping))
                return null;
            return mapping.ProviderProperty.GetValue(provider);
        }

        public IReadOnlyList<string> VerifyPlatformCoverage(IMetadataProvider provider = null, bool throwOnMissing = false)
        {
            var missing = new List<string>();
            var uncategorized = new List<string>();

            foreach (var prop in typeof(IMetadataProvider).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (InfraSet.Contains(prop.Name))
                    continue;

                if (!_mappingsByLookupKey.TryGetValue(prop.Name, out var mapping))
                {
                    uncategorized.Add(prop.Name);
                    continue;
                }

                if (!_handlersByType.ContainsKey(mapping.CanonicalObjectType))
                {
                    missing.Add(mapping.CanonicalObjectType);
                    continue;
                }

                if (provider != null && prop.GetValue(provider) == null)
                {
                    missing.Add(mapping.CanonicalObjectType + " (null sub-provider on IMetadataProvider." + prop.Name + ")");
                }
            }

            foreach (string u in uncategorized)
                missing.Add("UncategorizedProviderProperty:" + u);

            missing.Sort(StringComparer.Ordinal);

            if (throwOnMissing && missing.Count > 0)
            {
                throw new InvalidOperationException(
                    "ElementTypeRegistry is missing " + missing.Count + " authorable IMetadataProvider handler(s): "
                    + string.Join(", ", missing) + ".");
            }

            return missing;
        }

        private static void BuildProviderMappings(
            out Dictionary<string, ProviderPropertyMapping> byKey,
            out IReadOnlyCollection<ProviderPropertyMapping> authorableList)
        {
            byKey = new Dictionary<string, ProviderPropertyMapping>(StringComparer.OrdinalIgnoreCase);
            var list = new List<ProviderPropertyMapping>();

            var metadataAsm = typeof(AxTable).Assembly;
            Type[] allPublicClasses;
            try
            {
                allPublicClasses = metadataAsm.GetTypes()
                    .Where(t => t != null && t.IsPublic && t.IsClass
                        && string.Equals(t.Namespace, "Microsoft.Dynamics.AX.Metadata.MetaModel", StringComparison.Ordinal))
                    .ToArray();
            }
            catch (ReflectionTypeLoadException ex)
            {
                allPublicClasses = ex.Types
                    .Where(t => t != null && t.IsPublic && t.IsClass
                        && string.Equals(t.Namespace, "Microsoft.Dynamics.AX.Metadata.MetaModel", StringComparison.Ordinal))
                    .ToArray();
            }

            foreach (var prop in typeof(IMetadataProvider).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (InfraSet.Contains(prop.Name) || prop.GetIndexParameters().Length > 0)
                    continue;

                Type elementType = ResolveProviderElementType(prop.PropertyType);
                if (elementType == null)
                    continue;

                string canonicalName = elementType.Name;
                bool isExtension = canonicalName.EndsWith("Extension", StringComparison.Ordinal);
                string baseObjectType = isExtension ? ResolveBaseTypeOfExtension(canonicalName) : null;

                var concreteSubs = allPublicClasses
                    .Where(t => !t.IsAbstract && elementType.IsAssignableFrom(t) && t != elementType)
                    .OrderBy(t => t.Name, StringComparer.Ordinal)
                    .ToArray();

                var mapping = new ProviderPropertyMapping(
                    prop.Name,
                    prop,
                    canonicalName,
                    elementType,
                    new ReadOnlyCollection<Type>(concreteSubs),
                    isExtension,
                    baseObjectType);

                list.Add(mapping);
                byKey[prop.Name] = mapping;
                byKey[canonicalName] = mapping;
                byKey[elementType.FullName] = mapping;

                foreach (Type sub in concreteSubs)
                {
                    if (!byKey.ContainsKey(sub.Name))
                        byKey[sub.Name] = mapping;
                    if (!byKey.ContainsKey(sub.FullName))
                        byKey[sub.FullName] = mapping;
                }
            }

            authorableList = new ReadOnlyCollection<ProviderPropertyMapping>(list);
        }

        private static Type ResolveProviderElementType(Type providerInterface)
        {
            foreach (Type iface in new[] { providerInterface }.Concat(providerInterface.GetInterfaces()))
            {
                if (iface.IsGenericType)
                {
                    string defName = iface.GetGenericTypeDefinition().Name;
                    if (defName == "ISingleKeyedMetadataProvider`1" || defName == "IReadOnlySingleKeyedMetadataProvider`1")
                        return iface.GetGenericArguments()[0];
                }
            }

            MethodInfo read = providerInterface.GetMethod("Read", new[] { typeof(string) })
                ?? providerInterface.GetInterfaces()
                    .Select(i => i.GetMethod("Read", new[] { typeof(string) }))
                    .FirstOrDefault(m => m != null);
            return read?.ReturnType;
        }

        private static string ResolveBaseTypeOfExtension(string extensionTypeName)
        {
            if (string.Equals(extensionTypeName, "AxQuerySimpleExtension", StringComparison.OrdinalIgnoreCase))
                return "AxQuery";
            string stem = extensionTypeName.Substring(0, extensionTypeName.Length - "Extension".Length);
            return stem;
        }
    }
}
