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
    // Each message filed this run keeps its offer's authority; mail recovered after a restart is bound by its authenticated record.
    readonly ConcurrentDictionary<Guid, (string Session, Func<bool> Current, Func<bool> Revoked)> authority = new();
    readonly ITimer tick;

    // Raised once a minute for a session owed a doorbell, so the dispatch pump revisits it for the re-ring.
    internal event Action<string>? Wake;

    internal MailboxDelivery(Func<string> mode, Func<string, AgentKind> agent, Func<string, bool> fleetLaunched, ProvenReaderGate readers,
        MailboxStore store, DoorbellRinger ringer, DeliveryJournal journal, Func<string, long> position, TimeProvider time)
    {
        (this.mode, this.agent, this.fleetLaunched, this.readers) = (mode, agent, fleetLaunched, readers);
        (this.store, this.ringer, this.journal, this.position) = (store, ringer, journal, position);
        tick = time.CreateTimer(_ => { foreach (var session in Owing()) { Wake?.Invoke(session); } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    // Code names the shared store's refusal ("storeFull" or "lowDisk"; #5865 design section 5) of a message the setting would type instead.
    internal readonly record struct Choice(MessageRoute Route, DoorbellTarget Incarnation, string? Code = null);

    // Mailbox to file, Refused when the shared store refuses both routes, Typed otherwise. Made once per offer,
    // under the scheduler lock: filed mail is never typed, so the composer bound on its body is skipped.
    internal Choice Choose(DeliveryQueueItem item)
    {
        var incarnation = new DoorbellTarget(item.Target, item.Process.Id, item.Process.StartedAt?.UtcTicks ?? 0);
        var health = journal.Uncertain ? MailboxHealth.SharedRefuses
            : journal.MailboxDamaged || journal.RingsDamaged ? MailboxHealth.MailboxUnavailable : MailboxHealth.Healthy;
        var setting = mode();
        var route = MailboxRouting.Decide(setting, agent(item.Target), fleetLaunched(item.Target), health, readers, incarnation, new(0, 1, 1, 1, item.Target)).Route;
        var code = route == MessageRoute.Typed && setting != MessageDeliverySettings.Off
            ? store.Shared(item, MailboxSenderClass.Name(MailboxSenderClass.Of(item.Sender))) : null;
        return new(code is null ? route : MessageRoute.Refused, incarnation, code);
    }

    // A ring whose keys are unconfirmed fences every typed handoff into that composer until it settles.
    internal bool Ringing(string session) => journal.Rings(session).Any(r => r.Pending);

    internal MessageRoute Route(DeliveryQueueItem item, Choice choice, DeliveryClass sender, string priority, Func<bool> current, Func<bool> revoked, out string? code)
    {
        code = null;
        if (choice.Route == MessageRoute.Refused) { code = "mailboxUnavailable"; return MessageRoute.Refused; }
        if (choice.Route == MessageRoute.Typed) { return MessageRoute.Typed; }
        switch (store.Accept(item, MailboxSenderClass.Name(sender), priority))
        {
            case MailboxAdmission.StoreFull: code = "storeFull"; return MessageRoute.Refused;
            case MailboxAdmission.LowDisk: code = "lowDisk"; return MessageRoute.Refused;
        }
        authority[item.Request] = (item.Target, current, revoked);
        return MessageRoute.Mailbox;
    }

    // True while some unread message may be announced: recovered mail, or mail whose offer authority still holds.
    internal bool Authorized(string session)
    {
        var unread = journal.Mailbox(session).Where(e => e.State == "mailboxed").Select(e => e.Id).ToHashSet();
        foreach (var (id, _) in authority.Where(a => a.Value.Session == session && !unread.Contains(a.Key))) { authority.TryRemove(id, out _); }
        return unread.Any(id => !authority.TryGetValue(id, out var a) || a.Current() && !a.Revoked());
    }

    // The incarnation owed a doorbell, from the newest unread record (so it survives a restart): still proven, no ring pending or parked.
    internal DoorbellTarget? Owed(string session) =>
        journal.Mailbox(session).LastOrDefault(e => e.State == "mailboxed")?.Accepted.Mailbox is { Pid: { } pid } m && new DoorbellTarget(session, pid,
            m.StartedAt ?? 0) is var target && readers.Proven(target) && !journal.RingsDamaged && !journal.Rings(session).Any(r => r.Pending) ? target : null;
    internal IEnumerable<string> Owing() => journal.Mailbox().Select(e => e.Accepted.Session).Distinct().Where(s => Owed(s) is not null).ToArray();

    // At the idle safe point, outside the scheduler lock: due expiry first (a same-millisecond TTL batch defers), then the ringer rechecks `still`.
    internal bool Ring(DoorbellTarget target, Func<bool> still) => store.Expire(target.Session, () => new HashSet<Guid>(), out var deferred) >= 0 &&
        !deferred && ringer.Ring(target, position(target.Session), still: still) == "rung";

    public void Dispose() => tick.Dispose();
}
