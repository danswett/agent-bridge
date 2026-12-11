using System.Collections.Concurrent;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Leaf 7 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 5): which route a
// message takes, decided once. Live lane delivery calls it (#5865, LiteComposition); a successful inbox read is the
// door that proves a reader today; #6192 also gates the live migration batch.
internal enum MessageRoute { Typed, Mailbox, Refused }

// Healthy; MailboxUnavailable when only mailbox-specific parts fail (typed is still safe); SharedRefuses when the
// shared store or journal fails, the store is full or the free-disk floor is reached (neither route is safe).
internal enum MailboxHealth { Healthy, MailboxUnavailable, SharedRefuses }

internal sealed record RouteDecision(MessageRoute Route, string? Doorbell = null);

internal sealed record InboxReaderAdvert(DoorbellTarget Incarnation, string Capability, IReadOnlyCollection<string> Verbs);

// What a door reports: a live MCP inbox-reader registration, or a successful (even empty) inbox read through the
// CLI, both for the exact incarnation that made them; Closed when that registration or incarnation ends.
internal interface IInboxReaderAdverts
{
    event Action<InboxReaderAdvert>? Advertised;
    event Action<DoorbellTarget>? Closed;
}

// A session is a proven reader only for the incarnation (session, pid, start time) that advertised
// "inbox-reader v1" with the read verb. The host's own capability or a launch record never proves one, and a
// restarted process starts unproven.
internal sealed class ProvenReaderGate
{
    internal const string Capability = "inbox-reader v1";

    readonly ConcurrentDictionary<DoorbellTarget, long> proven = new();
    long version;
    internal event Action<string>? Changed;

    internal ProvenReaderGate(IInboxReaderAdverts doors)
    {
        doors.Advertised += a =>
        {
            if (a.Capability == Capability && a.Verbs.Contains("read") &&
                proven.TryAdd(a.Incarnation, Interlocked.Increment(ref version))) { Changed?.Invoke(a.Incarnation.Session); }
        };
        doors.Closed += t => proven.TryRemove(t, out _);
    }

    internal bool Proven(DoorbellTarget incarnation) => proven.ContainsKey(incarnation);
    internal long? Version(DoorbellTarget incarnation) => proven.TryGetValue(incarnation, out var value) ? value : null;
}

// #5865: a successful inbox read (bound to the caller's ancestry) advertises the session's incarnation until it is gone.
internal sealed class InboxReaderAdverts : IInboxReaderAdverts
{
    readonly ISessionSource source;
    readonly ConcurrentDictionary<string, DoorbellTarget> read = new(StringComparer.Ordinal);
    public event Action<InboxReaderAdvert>? Advertised;
    public event Action<DoorbellTarget>? Closed;

    internal InboxReaderAdverts(ISessionSource source)
    {
        this.source = source;
        source.Changed += (_, _) => { foreach (var (session, target) in read) { if (Incarnation(session) != target && read.TryRemove(new(session, target))) { Closed?.Invoke(target); } } };
    }

    internal DoorbellTarget? Incarnation(string session) => source.ProcessOf(session) is { Id: > 0, StartedAt: { } at } p ? new(session, p.Id, at.UtcTicks) : null; // #6191: no start, unknown

    internal void Close(DoorbellTarget target)
    {
        if (read.TryRemove(new(target.Session, target))) { Closed?.Invoke(target); }
    }

    // Only while the read's bound incarnation is still the session's: a replacement in between proves nothing.
    internal void Read(DoorbellTarget bound)
    {
        if (Incarnation(bound.Session) is not { } target || target != bound) { return; }
        var session = bound.Session; if (read.TryGetValue(session, out var old) && old != target) { Closed?.Invoke(old); }
        read[session] = target;
        Advertised?.Invoke(new(target, ProvenReaderGate.Capability, ["read"]));
    }
}

internal static class MailboxRouting
{
    // messageDelivery.mailbox covers Copilot CLI sessions only; any other mode string is off.
    static bool Covers(string mode, AgentKind agent, bool fleetLaunched) =>
        agent == AgentKind.Copilot && mode switch
        {
            MessageDeliverySettings.All => true,
            MessageDeliverySettings.Fleet => fleetLaunched,
            _ => false,
        };

    // Whether the mode covers a fleet-launched Copilot session, whose launch prompt then asks for one inbox read (#5942).
    internal static bool CoversFleetCopilot(string mode) => Covers(mode, AgentKind.Copilot, fleetLaunched: true);

    // Whether a session's typed backlog may move to its mailbox: never while the setting excludes it, and never for
    // a session no doorbell can name, or the moved backlog would have no way to reach the reader.
    internal static bool MayMigrate(string mode, AgentKind agent, bool fleetLaunched, MailboxHealth health, ProvenReaderGate readers,
        DoorbellTarget incarnation) =>
        health == MailboxHealth.Healthy && Covers(mode, agent, fleetLaunched) && readers.Proven(incarnation) &&
        Doorbell.Format(new(0, 1, 1, 1, incarnation.Session)) is not null;

    // The route for one message, decided once: the doorbell text (which names --session-id) for a covered,
    // proven reader, the typed route otherwise, and neither when the shared store refuses.
    internal static RouteDecision Decide(string mode, AgentKind agent, bool fleetLaunched, MailboxHealth health, ProvenReaderGate readers,
        DoorbellTarget incarnation, DoorbellPointer pointer)
    {
        if (health == MailboxHealth.SharedRefuses) { return new(MessageRoute.Refused); }
        if (!MayMigrate(mode, agent, fleetLaunched, health, readers, incarnation) || pointer.Session != incarnation.Session) { return new(MessageRoute.Typed); }
        return Doorbell.Format(pointer) is { } text ? new(MessageRoute.Mailbox, text) : new(MessageRoute.Typed);
    }
}