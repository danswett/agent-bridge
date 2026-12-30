using System.Collections.Concurrent;
using System.Globalization;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Leaf 7 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 5): which route a
// message takes, decided once. Live lane delivery calls it (#5865, LiteComposition); a successful inbox read or
// a live MCP registration proves the reader; #6192 also gates the live migration batch.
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
    // Incarnations proven before a gate subscribed (a proof restored at host start).
    IReadOnlyCollection<DoorbellTarget> Proven => [];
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
        // A seed closed between the snapshots is removed again, unless a fresh advert replaced it; one closed later is removed by its event.
        var seeded = doors.Proven.Select(t => new KeyValuePair<DoorbellTarget, long>(t, Interlocked.Increment(ref version))).ToArray();
        var added = seeded.Where(s => proven.TryAdd(s.Key, s.Value)).ToArray();
        var still = doors.Proven;
        foreach (var s in added.Where(s => !still.Contains(s.Key))) { proven.TryRemove(s); }
    }

    internal bool Proven(DoorbellTarget incarnation) => proven.ContainsKey(incarnation);
    internal long? Version(DoorbellTarget incarnation) => proven.TryGetValue(incarnation, out var value) ? value : null;
}

// CLI reads and live MCP registrations prove the same incarnation, but closing a registration never revokes a CLI read.
// Owner P0 (Dec 12): a CLI read's proof is kept in `inbox-readers.json` beside the journal, so a host restart or update does not
// forget a reader whose process lives on. It is restored only for that exact incarnation (session, pid, start), once the session
// source shows it; a replaced or ended process drops it. An unreadable file restores nothing.
internal sealed class InboxReaderAdverts : IInboxReaderAdverts
{
    const int MaxKept = 1024;
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    readonly ISessionSource source;
    readonly TimeProvider time;
    readonly string? file;
    readonly object gate = new();
    readonly Dictionary<string, (DoorbellTarget Target, bool Read)> proof = new(StringComparer.Ordinal);
    // A read's proof kept for an incarnation not live now (host start, or a process the source lost for a moment), since when unseen.
    readonly Dictionary<string, (DoorbellTarget Target, DateTimeOffset At)> restored = new(StringComparer.Ordinal);
    string? saved;
    public event Action<InboxReaderAdvert>? Advertised;
    public event Action<DoorbellTarget>? Closed;

    internal InboxReaderAdverts(ISessionSource source, string? folder = null, TimeProvider? time = null)
    {
        this.source = source;
        this.time = time ?? TimeProvider.System;
        file = folder is null ? null : Path.Combine(folder, "inbox-readers.txt");
        foreach (var t in Load()) { restored[t.Target.Session] = t; }
        source.Changed += (_, _) =>
        {
            lock (gate)
            {
                foreach (var (session, evidence) in proof.ToArray())
                {
                    if (Incarnation(session) is var now && now != evidence.Target)
                    {
                        proof.Remove(session); Closed?.Invoke(evidence.Target);
                        // A process the source cannot see for a moment keeps a read's proof, to restore if that same process returns.
                        if (now is null && evidence.Read) { restored[session] = (evidence.Target, this.time.GetUtcNow()); }
                    }
                }
                Restore();
                Save();
            }
            // #7699: outside the lock, since the registrations' lock is taken before this one.
            Settled?.Invoke();
        };
        lock (gate) { Restore(); Save(); }
    }

    // Raised once each source change has been applied to the proofs.
    internal event Action? Settled;

    public IReadOnlyCollection<DoorbellTarget> Proven { get { lock (gate) { return [.. proof.Values.Select(p => p.Target)]; } } }

    // Under gate: a kept proof whose incarnation is live again proves it; a different live process drops it.
    void Restore()
    {
        var stale = time.GetUtcNow() - Retention;
        foreach (var (session, kept) in restored.ToArray())
        {
            var now = Incarnation(session);
            if (now is null && kept.At > stale) { continue; }
            restored.Remove(session);
            // #8927 review: a restarted host re-estimates the same live process's start within StartSlack; that live incarnation is proven.
            if (now is not null && kept.Target.Same(now)) { Prove(now, read: true); }
        }
    }

    // Under gate: written only when it changes, whole and atomically; a failed write keeps the proof in memory.
    void Save()
    {
        if (file is null) { return; }
        // A live proof is written unseen-since 0 (now, when loaded); a kept one keeps when it went unseen.
        var lines = proof.Values.Where(p => p.Read).Select(p => (p.Target, At: default(DateTimeOffset)))
            .Concat(restored.Values.OrderByDescending(p => p.At)).Take(MaxKept)
            .Select(p => string.Join('\t', p.Target.Session, p.Target.Pid.ToString(CultureInfo.InvariantCulture),
                p.Target.StartedAt.ToString(CultureInfo.InvariantCulture), p.At.UtcTicks.ToString(CultureInfo.InvariantCulture)))
            .Order(StringComparer.Ordinal).ToArray();
        var text = string.Join('\n', lines);
        if (text == saved) { return; }
        try
        {
            var temp = file + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, file, overwrite: true);
            saved = text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    List<(DoorbellTarget Target, DateTimeOffset At)> Load()
    {
        string[] lines;
        try { lines = file is not null && File.Exists(file) ? File.ReadAllLines(file) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        saved = string.Join('\n', lines);
        List<(DoorbellTarget, DateTimeOffset)> kept = [];
        foreach (var line in lines.Take(MaxKept))
        {
            if (line.Split('\t') is [var session, var pid, var start, var at] && MailboxStore.ValidSession(session) &&
                int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0 &&
                long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 &&
                long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var a) && a is >= 0 and <= 3155378975999999999)
            { kept.Add((new(session, p, s), a == 0 ? time.GetUtcNow() : new(a, TimeSpan.Zero))); }
        }
        return kept;
    }

    internal DoorbellTarget? Incarnation(string session) => source.ProcessOf(session) is { Id: > 0, StartedAt: { } at } p ? new(session, p.Id, at.UtcTicks) : null; // #6191: no start, unknown

    internal void ObserveRegistrations(IInboxReaderAdverts registrations)
    {
        registrations.Advertised += a =>
        {
            if (a.Capability == ProvenReaderGate.Capability && a.Verbs.Contains("read")) { Prove(a.Incarnation, read: false); }
        };
        registrations.Closed += target =>
        {
            lock (gate)
            {
                if (proof.TryGetValue(target.Session, out var evidence) && evidence.Target == target && !evidence.Read)
                { proof.Remove(target.Session); Closed?.Invoke(target); }
            }
        };
    }

    // Only while the read's bound incarnation is still the session's: a replacement in between proves nothing.
    internal void Read(DoorbellTarget bound) { lock (gate) { Prove(bound, read: true); Save(); } }

    void Prove(DoorbellTarget bound, bool read)
    {
        lock (gate)
        {
            if (Incarnation(bound.Session) != bound) { return; }
            if (proof.TryGetValue(bound.Session, out var old) && old.Target != bound) { Closed?.Invoke(old.Target); }
            var wasRead = old.Target == bound && old.Read;
            proof[bound.Session] = (bound, read || wasRead);
            if (read) { restored.Remove(bound.Session); }
            Advertised?.Invoke(new(bound, ProvenReaderGate.Capability, ["read"]));
        }
    }
}

internal static class MailboxRouting
{
    // The agents whose sessions the mailbox serves: Copilot CLI, and Claude Code through its reader (PR3 slice B, Chief S54). Codex stays typed.
    internal static bool Rings(AgentKind agent) => agent is AgentKind.Copilot or AgentKind.Claude;

    // messageDelivery.mailbox covers the sessions of the agents that ring; any other mode string is off.
    internal static bool Covers(string mode, AgentKind agent, bool fleetLaunched) =>
        Rings(agent) && mode switch
        {
            MessageDeliverySettings.All => true,
            MessageDeliverySettings.Fleet => fleetLaunched,
            _ => false,
        };

    // Whether the mode covers a new Copilot launch, whose prompt then asks for one inbox read (#5942): under "all" every launch,
    // under "fleet" a fleet one.
    internal static bool CoversCopilot(string mode, bool fleetLaunched) => Covers(mode, AgentKind.Copilot, fleetLaunched);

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