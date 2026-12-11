using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// AxEventSubscription elements: the element has no publisher or handler properties, so it subscribes nothing (no standard
    /// model has one). Older versions created them for "subscribe to an event" requests and dropped the binding.
    /// </summary>
    public sealed class EventSubscriptionConformanceRule : IConformanceRule
    {
        public const string NoBinding = "event-subscription-binding";

        public IReadOnlyCollection<string> Ids { get; } = new[] { NoBinding };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxEventSubscription subscription)) return;
            findings.Add(new ConformanceFinding(NoBinding, ConformanceSeverity.Error, "$",
                "Event subscription '" + subscription.Name + "' subscribes nothing: the element cannot hold a publisher or a handler, so no code runs.",
                "0 standard AxEventSubscription elements; D365FO subscribes with event handler attributes in code",
                "Manual: write the handler as a public static method with [DataEventHandler(...)], [SubscribesTo(...)] or [PostHandlerFor(...)] "
                + "on a handler class (xpp_create_object AxClass), then delete this element (xpp_delete_object)."));
        }
    }
}
