using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.CodeAndResources
{
    public sealed class EventSubscriptionBinding
    {
        public string Publisher { get; set; }
        public string PublisherType { get; set; }
        public string EventName { get; set; }
        public string HandlerClass { get; set; }
        public string HandlerMethod { get; set; }

        public bool HasAnyBinding =>
            !string.IsNullOrWhiteSpace(Publisher)
            || !string.IsNullOrWhiteSpace(EventName)
            || !string.IsNullOrWhiteSpace(HandlerClass)
            || !string.IsNullOrWhiteSpace(HandlerMethod);
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxEventSubscription"/>. The element exposes only <c>Name</c>, <c>IsObsolete</c>,
    /// <c>Visibility</c> and <c>Conflicts</c> (0 standard objects): it cannot hold a publisher/handler binding, so a
    /// request that passes one (<c>publisher</c>, <c>publisherType</c>, <c>eventName</c>, <c>handlerClass</c>,
    /// <c>handlerMethod</c>) is refused with how D365FO subscribes instead (event handler attributes in code).
    /// </summary>
    public sealed class EventSubscriptionPatcher : IncrementalPatcherBase<AxEventSubscription, EventSubscriptionBinding>
    {
        private static readonly string[] Keys =
        {
            "publisher", "publisherType", "eventName", "handlerClass", "handlerMethod"
        };

        public EventSubscriptionPatcher(Func<IMetadataProvider> providerAccessor)
            : base(Keys, Keys)
        {
            if (providerAccessor == null) throw new ArgumentNullException(nameof(providerAccessor));
        }

        public override PatchPlan<EventSubscriptionBinding> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxEventSubscription current,
            bool isCreate)
        {
            var binding = new EventSubscriptionBinding
            {
                Publisher = ReadOptString(rawRequest, "publisher"),
                PublisherType = ReadOptString(rawRequest, "publisherType"),
                EventName = ReadOptString(rawRequest, "eventName"),
                HandlerClass = ReadOptString(rawRequest, "handlerClass"),
                HandlerMethod = ReadOptString(rawRequest, "handlerMethod"),
            };

            if (!binding.HasAnyBinding)
                return new PatchPlan<EventSubscriptionBinding>(binding);

            string publisher = string.IsNullOrWhiteSpace(binding.Publisher) ? "MyTable" : binding.Publisher;
            var errors = new List<ValidationIssue>
            {
                new ValidationIssue("publisher",
                    "AxEventSubscription cannot store a publisher/handler binding: the element has no such properties and subscribes nothing at runtime. "
                    + "Subscribe in code instead: a public static method on a handler class with the event attribute, e.g. "
                    + "[DataEventHandler(tableStr(" + publisher + "), DataEventType::Inserted)] for table data events, "
                    + "[SubscribesTo(classStr(MyClass), delegateStr(MyClass, myDelegate))] for delegates, or [PostHandlerFor(...)]/[PreHandlerFor(...)] "
                    + "for methods (xpp_create_object objectType AxClass with methods)."),
            };
            return new PatchPlan<EventSubscriptionBinding>(binding, errors);
        }

        public override IReadOnlyList<string> Apply(AxEventSubscription target, EventSubscriptionBinding patch) => Array.Empty<string>();

        private static string ReadOptString(IReadOnlyDictionary<string, object> dict, string key)
        {
            if (dict == null) return null;
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    return kv.Value.ToString().Trim();
            }
            return null;
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxEventSubscription"/>.
    /// </summary>
    public sealed class AxEventSubscriptionHandler : ElementHandler<AxEventSubscription>
    {
        public AxEventSubscriptionHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxEventSubscription",
                providerAccessor,
                new DelegateElementTemplate<AxEventSubscription>(VsTemplateDefaults.CreateEventSubscription),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new EventSubscriptionPatcher(providerAccessor))
        {
        }
    }
}
