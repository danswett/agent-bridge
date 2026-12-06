using System.Collections.Concurrent;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5865 (docs/design/doorbell-mailbox-delivery.md, sections 1 and 5): the route-once decision in live lane delivery,
// behind messageDelivery.mailbox. A covered, proven Copilot reader's message is filed in its mailbox and one doorbell
// for everything unread is typed at the lane's next idle safe point; every other message keeps the typed route.
internal sealed class MailboxDelivery : IDisposable
{
    readonly Func<string> mode;
    readonly Func<string, AgentKind> agent;
    readonly Func<string, bool> fleetLaunched;
    readonly ProvenReaderGate readers;
    readonly MailboxStore store;
    readonly DoorbellRinger ringer;
    readonly DeliveryJournal journal;
    readonly Func<string, long> position;
    // The incarnation each session's mail was filed for: a doorbell is only ever typed into that process.
    readonly ConcurrentDictionary<string, DoorbellTarget> filed = new(StringComparer.Ordinal);
    readonly ITimer tick;

    // Raised once a minute for a session owed a doorbell, so the dispatch pump revisits it for the re-ring.
    internal event Action<string>? Wake;

    internal MailboxDelivery(Func<string> mode, Func<string, AgentKind> agent, Func<string, bool> fleetLaunched, ProvenReaderGate readers,
        MailboxStore store, DoorbellRinger ringer, DeliveryJournal journal, Func<string, long> position, TimeProvider time)
    {
        (this.mode, this.agent, this.fleetLaunched, this.readers) = (mode, agent, fleetLaunched, readers);
        (this.store, this.ringer, this.journal, this.position) = (store, ringer, journal, position);
        tick = time.CreateTimer(_ =>
        {
            foreach (var session in filed.Keys) { if (Owed(session) is not null) { Wake?.Invoke(session); } }
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    internal readonly record struct Choice(MessageRoute Route, DoorbellTarget Incarnation);

    // Mailbox to file, Refused when the shared store refuses both routes, Typed otherwise. Made once per offer,
    // under the scheduler lock: filed mail is never typed, so the composer bound on its body is skipped.
    internal Choice Choose(DeliveryQueueItem item)
    {
        var incarnation = new DoorbellTarget(item.Target, item.Process.Id, item.Process.StartedAt?.UtcTicks ?? 0);
        var health = journal.Uncertain ? MailboxHealth.SharedRefuses
            : journal.MailboxDamaged || journal.RingsDamaged ? MailboxHealth.MailboxUnavailable : MailboxHealth.Healthy;
        return new(MailboxRouting.Decide(mode(), agent(item.Target), fleetLaunched(item.Target), health, readers, incarnation,
            new(0, 1, 1, 1, item.Target)).Route, incarnation);
    }

    // A ring whose keys are unconfirmed fences every typed handoff into that composer until it settles.
    internal bool Ringing(string session) => journal.Rings(session).Any(r => r.Pending);

    internal MessageRoute Route(DeliveryQueueItem item, Choice choice, DeliveryClass sender, string priority, out string? code)
    {
        code = null;
        if (choice.Route == MessageRoute.Refused) { code = "mailboxUnavailable"; return MessageRoute.Refused; }
        if (choice.Route == MessageRoute.Typed) { return MessageRoute.Typed; }
        switch (store.Accept(item, MailboxSenderClass.Name(sender), priority))
        {
            case MailboxAdmission.StoreFull: code = "storeFull"; return MessageRoute.Refused;
            case MailboxAdmission.LowDisk: code = "lowDisk"; return MessageRoute.Refused;
        }
        filed[item.Target] = choice.Incarnation;
        return MessageRoute.Mailbox;
    }

    // The incarnation owed a doorbell: still proven, no ring pending or parked, and unread mail.
    internal DoorbellTarget? Owed(string session) =>
        filed.TryGetValue(session, out var target) && readers.Proven(target) && !journal.RingsDamaged &&
        !journal.Rings(session).Any(r => r.Pending) && journal.Mailbox(session).Any(e => e.State == "mailboxed") ? target : null;

    // Called only at the lane's idle safe point, outside the scheduler lock; the ringer batches and backs off.
    internal bool Ring(DoorbellTarget target) => ringer.Ring(target, position(target.Session)) == "rung";

    public void Dispose() => tick.Dispose();
}
