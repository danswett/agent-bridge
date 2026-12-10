using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Design leaf 5 (docs/design/doorbell-mailbox-delivery.md, Scope (Q1) and section 7): one mapping from the
// authenticated sender to its class, shared by the typed route, mailbox acceptance and migration (#5865).
internal static class MailboxSenderClass
{
    // Only the authenticated owner flag makes owner: an id, display name or body never does. Ingress never
    // yields system; that class is the host's own notices, filed by the host.
    internal static DeliveryClass Of(DeliverySender sender) => sender.Owner ? DeliveryClass.Owner : DeliveryClass.Agent;

    internal static string Name(DeliveryClass sender) => sender switch
    {
        DeliveryClass.Owner => "owner",
        DeliveryClass.System => "system",
        DeliveryClass.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(sender)),
    };
}

internal sealed partial class MailboxStore
{
    // The typed route's class, so no caller files mail under a free-text class.
    internal MailboxAdmission Accept(DeliveryQueueItem item, DeliveryClass sender, string priority) =>
        Accept(item, MailboxSenderClass.Name(sender), priority);
}
