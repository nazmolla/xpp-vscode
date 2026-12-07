using System;
using System.Collections.Generic;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Non-generic element template contract for instantiating a new D365FO metadata element
    /// with Visual Studio's default structure and property values.
    /// </summary>
    public interface IElementTemplate
    {
        Type ElementClrType { get; }

        object CreateNewElement(string name, IReadOnlyDictionary<string, string> properties = null);
    }

    /// <summary>
    /// Strongly-typed element template contract (ISP/SRP) for instantiating a new <typeparamref name="TAx"/>
    /// with Visual Studio's <c>ItemCreationWizard</c> / <c>ConverterUtility</c> defaults.
    /// </summary>
    public interface IElementTemplate<out TAx> : IElementTemplate where TAx : class
    {
        TAx CreateNew(string name, IReadOnlyDictionary<string, string> properties = null);
    }

    /// <summary>
    /// Delegate-backed <see cref="IElementTemplate{TAx}"/> adapter for wiring <see cref="Templates.VsTemplateDefaults"/>
    /// factories via constructor dependency injection without mutable state.
    /// </summary>
    public sealed class DelegateElementTemplate<TAx> : IElementTemplate<TAx> where TAx : class
    {
        private readonly Func<string, IReadOnlyDictionary<string, string>, TAx> _factory;

        public DelegateElementTemplate(Func<string, IReadOnlyDictionary<string, string>, TAx> factory)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        public DelegateElementTemplate(Func<string, TAx> simpleFactory)
        {
            if (simpleFactory == null) throw new ArgumentNullException(nameof(simpleFactory));
            _factory = (name, _) => simpleFactory(name);
        }

        public Type ElementClrType => typeof(TAx);

        public TAx CreateNew(string name, IReadOnlyDictionary<string, string> properties = null) =>
            _factory(name, properties);

        object IElementTemplate.CreateNewElement(string name, IReadOnlyDictionary<string, string> properties) =>
            CreateNew(name, properties);
    }
}
