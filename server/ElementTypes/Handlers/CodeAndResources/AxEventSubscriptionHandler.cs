using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;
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
    /// Incremental patcher and reference validator for <see cref="AxEventSubscription"/>.
    /// In D365FO 10.0.2790.108, <see cref="AxEventSubscription"/> exposes <c>Name</c>, <c>IsObsolete</c>,
    /// <c>Visibility</c>, and <c>Conflicts</c>; when callers pass publisher/subscriber coordinates
    /// (<c>publisher</c>, <c>publisherType</c>, <c>eventName</c>, <c>handlerClass</c>, <c>handlerMethod</c>),
    /// validates that the publisher class/table, event/delegate, and static handler method exist in metadata.
    /// </summary>
    public sealed class EventSubscriptionPatcher : IncrementalPatcherBase<AxEventSubscription, EventSubscriptionBinding>
    {
        private static readonly string[] Keys =
        {
            "publisher", "publisherType", "eventName", "handlerClass", "handlerMethod"
        };

        private static readonly HashSet<string> StandardTableEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "onInserting", "onInserted",
            "onUpdating", "onUpdated",
            "onDeleting", "onDeleted",
            "onValidatingWrite", "onValidatedWrite",
            "onValidatingDelete", "onValidatedDelete",
            "onValidatingField", "onValidatedField",
            "onModifyingField", "onModifiedField",
            "onInitializingRecord", "onInitializedRecord",
            "onValidatingFieldValue", "onValidatedFieldValue",
            "onCopying"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;

        public EventSubscriptionPatcher(Func<IMetadataProvider> providerAccessor)
            : base(Keys, Keys)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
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

            var errors = new List<ValidationIssue>();
            var provider = _providerAccessor();
            if (provider == null)
            {
                errors.Add(new ValidationIssue("$", "Metadata provider is not available to validate event subscription references."));
                return new PatchPlan<EventSubscriptionBinding>(binding, errors);
            }

            if (string.IsNullOrWhiteSpace(binding.Publisher))
                errors.Add(new ValidationIssue("publisher", "Specify 'publisher' (class or table name) when binding an event subscription."));
            if (string.IsNullOrWhiteSpace(binding.EventName))
                errors.Add(new ValidationIssue("eventName", "Specify 'eventName' (delegate, method, or table data event name)."));
            if (string.IsNullOrWhiteSpace(binding.HandlerClass))
                errors.Add(new ValidationIssue("handlerClass", "Specify 'handlerClass' (subscriber AxClass name)."));
            if (string.IsNullOrWhiteSpace(binding.HandlerMethod))
                errors.Add(new ValidationIssue("handlerMethod", "Specify 'handlerMethod' (public static subscriber method name)."));

            if (errors.Count > 0)
                return new PatchPlan<EventSubscriptionBinding>(binding, errors);

            ValidatePublisherAndEvent(provider, binding, errors);
            ValidateSubscriberHandler(provider, binding, errors);

            return new PatchPlan<EventSubscriptionBinding>(binding, errors);
        }

        public override IReadOnlyList<string> Apply(AxEventSubscription target, EventSubscriptionBinding patch)
        {
            if (patch == null || !patch.HasAnyBinding)
                return Array.Empty<string>();

            return new[]
            {
                "Validated event subscription binding: " + patch.Publisher + "." + patch.EventName
                + " -> " + patch.HandlerClass + "::" + patch.HandlerMethod + "."
            };
        }

        internal static void ValidatePublisherAndEvent(
            IMetadataProvider provider,
            EventSubscriptionBinding binding,
            List<ValidationIssue> errors)
        {
            bool forceClass = string.Equals(binding.PublisherType, "AxClass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.PublisherType, "Class", StringComparison.OrdinalIgnoreCase);
            bool forceTable = string.Equals(binding.PublisherType, "AxTable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(binding.PublisherType, "Table", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(binding.PublisherType) && !forceClass && !forceTable)
            {
                errors.Add(new ValidationIssue(
                    "publisherType",
                    "Invalid publisherType '" + binding.PublisherType + "'.",
                    allowedValues: new[] { "AxClass", "AxTable", "Class", "Table" }));
                return;
            }

            AxClass pubClass = !forceTable ? provider.Classes.Read(binding.Publisher) : null;
            AxTable pubTable = !forceClass && pubClass == null ? provider.Tables.Read(binding.Publisher) : null;

            if (pubClass == null && pubTable == null)
            {
                errors.Add(new ValidationIssue(
                    "publisher",
                    "Publisher '" + binding.Publisher + "' was not found in Classes or Tables."));
                return;
            }

            if (pubClass != null)
            {
                if (!ClassHasMethodOrDelegateInHierarchy(provider, pubClass, binding.EventName))
                {
                    errors.Add(new ValidationIssue(
                        "eventName",
                        "Event/delegate or method '" + binding.EventName + "' was not found on class '" + binding.Publisher + "' (or its base classes)."));
                }
            }
            else if (pubTable != null)
            {
                bool hasEvent = StandardTableEvents.Contains(binding.EventName)
                    || (pubTable.Methods != null && pubTable.Methods.Any(m => string.Equals(m.Name, binding.EventName, StringComparison.OrdinalIgnoreCase)));
                if (!hasEvent)
                {
                    errors.Add(new ValidationIssue(
                        "eventName",
                        "Event/delegate or method '" + binding.EventName + "' was not found on table '" + binding.Publisher + "'."));
                }
            }
        }

        internal static void ValidateSubscriberHandler(
            IMetadataProvider provider,
            EventSubscriptionBinding binding,
            List<ValidationIssue> errors)
        {
            AxClass handlerCls = provider.Classes.Read(binding.HandlerClass);
            if (handlerCls == null)
            {
                errors.Add(new ValidationIssue(
                    "handlerClass",
                    "Subscriber handler class '" + binding.HandlerClass + "' was not found in Classes."));
                return;
            }

            AxMethod method = handlerCls.Methods?.FirstOrDefault(m =>
                string.Equals(m.Name, binding.HandlerMethod, StringComparison.OrdinalIgnoreCase));
            if (method == null)
            {
                errors.Add(new ValidationIssue(
                    "handlerMethod",
                    "Subscriber method '" + binding.HandlerMethod + "' was not found on class '" + binding.HandlerClass + "'."));
                return;
            }

            var sig = XppSignature.Parse(method.Source);
            if (sig != null)
            {
                if (!sig.IsStatic)
                {
                    errors.Add(new ValidationIssue(
                        "handlerMethod",
                        "Subscriber method '" + binding.HandlerClass + "." + binding.HandlerMethod + "' must be static."));
                }
                if (!string.Equals(sig.Access, "public", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ValidationIssue(
                        "handlerMethod",
                        "Subscriber method '" + binding.HandlerClass + "." + binding.HandlerMethod + "' must be public (found '" + sig.Access + "')."));
                }
            }
        }

        private static bool ClassHasMethodOrDelegateInHierarchy(IMetadataProvider provider, AxClass start, string memberName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AxClass current = start;
            while (current != null && visited.Add(current.Name))
            {
                if (current.Methods != null && current.Methods.Any(m => string.Equals(m.Name, memberName, StringComparison.OrdinalIgnoreCase)))
                    return true;

                string ext = !string.IsNullOrWhiteSpace(current.Extends)
                    ? current.Extends.Trim()
                    : XppSignature.ParseClassDeclaration(current.Declaration)?.Extends;
                current = string.IsNullOrWhiteSpace(ext) ? null : provider.Classes.Read(ext);
            }
            return false;
        }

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
