using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Immutable descriptor mapping an authorable <c>objectType</c> (and any concrete subtype such as
    /// <c>AxQuerySimple</c> / <c>AxQueryComposite</c> or <c>AxEdtString</c>..10) to its exact
    /// <see cref="IMetadataProvider"/> sub-provider property.
    /// </summary>
    public sealed class ProviderPropertyMapping
    {
        public ProviderPropertyMapping(
            string providerPropertyName,
            PropertyInfo providerProperty,
            string canonicalObjectType,
            Type elementClrType,
            IReadOnlyList<Type> concreteSubtypes,
            bool isExtension,
            string baseObjectType)
        {
            ProviderPropertyName = providerPropertyName ?? throw new ArgumentNullException(nameof(providerPropertyName));
            ProviderProperty = providerProperty ?? throw new ArgumentNullException(nameof(providerProperty));
            CanonicalObjectType = canonicalObjectType ?? throw new ArgumentNullException(nameof(canonicalObjectType));
            ElementClrType = elementClrType ?? throw new ArgumentNullException(nameof(elementClrType));
            ConcreteSubtypes = concreteSubtypes ?? new Type[0];
            IsExtension = isExtension;
            BaseObjectType = baseObjectType;
        }

        public string ProviderPropertyName { get; }
        public PropertyInfo ProviderProperty { get; }
        public Type ProviderInterfaceType => ProviderProperty.PropertyType;
        public string CanonicalObjectType { get; }
        public Type ElementClrType { get; }
        public IReadOnlyList<Type> ConcreteSubtypes { get; }
        public bool IsExtension { get; }
        public string BaseObjectType { get; }
    }

    /// <summary>
    /// Registry of per-type <see cref="IElementHandler"/> instances and <see cref="IMetadataProvider"/>
    /// sub-provider mappings across all 78 authorable D365FO metadata element and extension types.
    /// </summary>
    public interface IElementTypeRegistry
    {
        /// <summary>The 6 non-element infrastructure properties on <see cref="IMetadataProvider"/>.</summary>
        IReadOnlyCollection<string> InfrastructureProviderProperties { get; }

        /// <summary>All 78 authorable <see cref="IMetadataProvider"/> property mappings.</summary>
        IReadOnlyCollection<ProviderPropertyMapping> AuthorableProviderMappings { get; }

        IElementHandler Get(string objectType);

        bool TryGet(string objectType, out IElementHandler handler);

        IReadOnlyCollection<IElementHandler> All();

        ProviderPropertyMapping GetProviderMapping(string objectTypeOrClrName);

        bool TryGetProviderMapping(string objectTypeOrClrName, out ProviderPropertyMapping mapping);

        object GetSubProvider(IMetadataProvider provider, string objectTypeOrClrName);

        /// <summary>
        /// Verifies registered handlers against all 78 authorable <see cref="IMetadataProvider"/> properties
        /// (excluding the 6 infrastructure properties). Returns missing canonical <c>objectType</c> names,
        /// or throws <see cref="InvalidOperationException"/> when <paramref name="throwOnMissing"/> is <c>true</c>.
        /// </summary>
        IReadOnlyList<string> VerifyPlatformCoverage(IMetadataProvider provider = null, bool throwOnMissing = false);
    }
}
