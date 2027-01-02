using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// docs/design/doorbell-mailbox-delivery.md section 3: the host-pipe ops the inbox doors (CLI #5919, MCP #5920) call.
// MailboxReader is the only read path and binds the named session to the caller's ancestry; only inbox.commit acks.
public sealed class InboxReadOps
{
    public const string Read = "inbox.read", Commit = "inbox.commit", Register = "inbox.register", Unread = "inbox.unread";
    // #7699: this host sends an inbox.register event to a registered or waiting reader's pipe when it should register again.
    public const string SignalCapability = "inbox.register.signal";
    readonly Func<MailboxReader?> reader;
    readonly InboxReaderAdverts? adverts;

    internal InboxReadOps(MailboxReader reader) : this(() => reader) { }
    internal InboxReadOps(Func<MailboxReader?> reader) => this.reader = reader;
    internal MailboxReader? Reader => reader();
    internal InboxReadOps(Func<MailboxReader?> reader, InboxReaderAdverts adverts) : this(reader)
    {
        this.adverts = adverts;
        ReadBy = adverts.Read;
        adverts.ObserveRegistrations(Readers);
        adverts.Settled += Signal;
    }
    // #5865: the reader opens with the lane, after the pipe is up (unavailable until then); a successful CLI read proves the
    // incarnation the caller binds to (#6191: not whatever process the session has by the time the advert runs).
    internal Action<DoorbellTarget>? ReadBy { get; init; }
    // Test seam (#9755): runs when a repeat registration has found its proof live, before it is acknowledged.
    internal Action? BeforeRepeatAck { get; set; }

    // The proven-reader evidence of design section 5 (#6156): what ProvenReaderGate listens to.
    internal InboxReaders Readers { get; } = new();

    // inbox.register: a bridge MCP server that serves read_inbox says it is its session's reader. Only an attributed agent
    // connection for that session, whose ancestry binds to that session's live incarnation, may; the proof is that
    // incarnation's for as long as this pipe stays open. `attributed` is the session of the channel's live agent credential.
    internal static object HandleRegister(InboxReadOps? ops, IProtocolChannel channel, JsonElement data, string? attributed, Action<string>? log)
    {
        if (channel is not LocalChannel local) { return Refuse("unavailable", Register, log); }
        ops?.Readers.RegistrationAttempted(local);
        if (ops?.reader() is not { } reader)
        {
            // #7699: the mailbox may have opened since the check above, so ask again once the waiter is recorded.
            if (attributed is not null) { ops?.Readers.Want(local, attributed, null); ops?.Signal(); }
            return Refuse("unavailable", Register, log);
        }
        string? session, name; string?[] verbs;
        try
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)
                || data.EnumerateObject().Any(p => p.Name is not ("session" or "reader" or "verbs"))
                || !data.TryGetProperty("session", out var s) || s.ValueKind != JsonValueKind.String
                || !data.TryGetProperty("reader", out var r) || r.ValueKind != JsonValueKind.String
                || !data.TryGetProperty("verbs", out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > 8
                || v.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            { return Forget(ops, local, "request", log); }
            (session, name, verbs) = (s.GetString(), r.GetString(), [.. v.EnumerateArray().Select(e => e.GetString())]);
        }
        catch (InvalidOperationException) { return Forget(ops, local, "request", log); }
        // The host knows one reader version; anything else is not evidence it can use.
        if (name != ProvenReaderGate.Capability || !verbs.Contains("read")) { return Forget(ops, local, "reader", log); }
        if (attributed is null) { return Forget(ops, local, "unattributed", log); }
        if (attributed != session) { return Forget(ops, local, "session-mismatch", log); }
        // #7699: a repeat while this pipe's proof is live changes nothing, so it costs no ancestry walk and writes no log. It
        // re-arms the pipe, as a full registration does, so a later loss of that proof asks it again. #9755: re-arm before the
        // proof check, so a loss after the check finds the pipe armed; a loss before it fails the check and the pipe binds again.
        ops.Readers.Want(local, session!, null);
        if (ops.adverts is { } adverts && ops.Readers.Live(local) is { } live && live.Session == session && adverts.Proven.Contains(live))
        { ops.BeforeRepeatAck?.Invoke(); return new { registered = true }; }
        if (reader.Resolve(session, local.Peer?.Ancestry ?? ProcessAncestry.Unknown, out var refused) is not { } bound)
        {
            // A refusal can clear with the incarnation unchanged (an ambiguity resolving), so the pipe waits on binding, not on a
            // new incarnation; asking again covers a change applied between the bind and recording the waiter.
            ops.Readers.Want(local, session, null);
            ops.Signal();
            return refused;
        }
        if (!ops.Readers.Add(local, new(new(bound.Id, bound.Process.Id, bound.Process.StartedAt?.UtcTicks ?? 0), name, ["read"])))
        { return Refuse("unavailable", Register, log); }
        log?.Invoke($"inbox reader registered: session={bound.Id}");
        return new { registered = true };
    }

    // ops is null until the mailbox is wired on this host (activation is #5865); a relay channel has no ancestry.
    internal static InboxReply Handle(InboxReadOps? ops, IProtocolChannel channel, string op, JsonElement data, Action<string>? log)
    {
        if (ops?.reader() is not { } reader || channel is not LocalChannel local) { return Refuse("unavailable", op, log); }
        string? session, through, page, prove;
        try
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)
                || data.EnumerateObject().Any(p => p.Name is not ("session" or "through" or "page" or "prove") || p.Value.ValueKind != JsonValueKind.String))
            { return Refuse("request", op, log); }
            string? Field(string name) => data.TryGetProperty(name, out var v) ? v.GetString() : null;
            (session, through, page, prove) = (Field("session"), Field("through"), Field("page"), Field("prove"));
        }
        // A name or value escaping an unpaired surrogate cannot be decoded.
        catch (InvalidOperationException) { return Refuse("request", op, log); }
        var caller = local.Peer?.Ancestry ?? ProcessAncestry.Unknown;
        // Capture provenance before serving: the registered pipe may close and lose its entry during the read.
        var cliRead = !ops.Readers.IsMcp(local) && local.IsOpen;
        InboxSession? served = null;
        if (op == Unread)
        {
            // #9085 S3d-2: `inbox wait` asks once with prove=reader, for its own named session only: the CLI proof a read gives.
            if (through is not null || page is not null || prove is not (null or "reader") || prove is not null && session is null) { return Refuse("request", op, log); }
            var counted = reader.Unread(session, caller, prove is null ? null : b => served = b);
            if (counted.Refused is null && served is { } proven && cliRead) { ops.ReadBy?.Invoke(new(proven.Id, proven.Process.Id, proven.Process.StartedAt?.UtcTicks ?? 0)); }
            return counted;
        }
        if (prove is not null) { return Refuse("request", op, log); }
        if (op == Commit) { return through is null && page is not null ? reader.Commit(session, caller, page) : Refuse("request", op, log); }
        if (page is not null) { return through is null ? reader.Replay(session, caller, page) : Refuse("request", op, log); }
        // #6191: the advert names the binding the read served, never a second lookup that may resolve another incarnation.
        if (reader.Read(session, caller, through, b => served = b) is var reply && served is { } bound && cliRead)
        { ops.ReadBy?.Invoke(new(bound.Id, bound.Process.Id, bound.Process.StartedAt?.UtcTicks ?? 0)); }
        return reply;
    }

    // A closed reason and the op only: never the caller's text, a body or a sender.
    static InboxReply Refuse(string reason, string op, Action<string>? log)
    {
        log?.Invoke($"inbox read refused: reason={reason} op={op}");
        return new(Refused: reason);
    }

    // A registration this pipe can never make: no signal will help it.
    static InboxReply Forget(InboxReadOps? ops, LocalChannel channel, string reason, Action<string>? log)
    {
        ops?.Readers.Forget(channel);
        return Refuse(reason, Register, log);
    }

    // #7699: ask each reader pipe whose proof is not live to register again, once for each incarnation it can now bind to. The
    // bind is checked outside the registrations' lock, then each pipe is marked only if no other signal took it meanwhile.
    internal void Signal()
    {
        if (reader() is not { } r || adverts is null) { return; }
        var proven = adverts.Proven.ToHashSet();
        var ready = Readers.Due(adverts.Incarnation, proven).Where(d => r.Binds(d.Session, d.Pipe.Peer?.Ancestry ?? ProcessAncestry.Unknown));
        foreach (var pipe in Readers.Mark([.. ready])) { _ = Ask(pipe); }

        static async Task Ask(LocalChannel pipe)
        {
            try { await pipe.SendEventAsync(Register); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }
}

// Live inbox-reader registrations, one per pipe. An incarnation stays proven while any of its registered pipes is open, so a
// reconnecting MCP server's old pipe closing late does not end the new one's proof. Events are raised under the lock, so
// ProvenReaderGate never sees a Closed overtake a later Advertised for the same incarnation.
internal sealed class InboxReaders : IInboxReaderAdverts
{
    readonly object gate = new();
    readonly Dictionary<LocalChannel, DoorbellTarget> open = [];
    readonly ConditionalWeakTable<LocalChannel, object> mcp = new();
    // #7699: every open pipe that registered for a session and may yet bind, with the incarnation it was last asked to bind to.
    readonly Dictionary<LocalChannel, (string Session, DoorbellTarget? Signalled)> owed = [];

    public event Action<InboxReaderAdvert>? Advertised;
    public event Action<DoorbellTarget>? Closed;

    // A refused registration is not reader proof, but its pipe's later reads are still MCP, not CLI.
    internal void RegistrationAttempted(LocalChannel channel) => mcp.GetValue(channel, static _ => new());
    internal bool IsMcp(LocalChannel channel) => mcp.TryGetValue(channel, out _);

    internal void Want(LocalChannel channel, string session, DoorbellTarget? signalled)
    {
        lock (gate)
        {
            if (!channel.IsOpen) { return; }
            var added = owed.TryAdd(channel, (session, signalled));
            if (!added) { owed[channel] = (session, signalled); }
            else { _ = channel.Closed.ContinueWith(_ => Forget(channel), TaskScheduler.Default); }
        }
    }

    internal void Forget(LocalChannel channel) { lock (gate) { owed.Remove(channel); } }

    internal DoorbellTarget? Live(LocalChannel channel) { lock (gate) { return open.TryGetValue(channel, out var t) ? t : null; } }

    // The pipes that may be asked now: no live proof, and a live incarnation of their session they have not yet been asked to bind to.
    internal List<(LocalChannel Pipe, string Session, DoorbellTarget Now)> Due(Func<string, DoorbellTarget?> incarnation, ISet<DoorbellTarget> proven)
    {
        List<(LocalChannel, string, DoorbellTarget)> due = [];
        lock (gate)
        {
            foreach (var (channel, (session, signalled)) in owed)
            {
                if (open.TryGetValue(channel, out var target) && proven.Contains(target)) { continue; }
                if (incarnation(session) is not { } now || now == signalled) { continue; }
                due.Add((channel, session, now));
            }
        }
        return due;
    }

    // Records each pipe as asked for that incarnation, unless it was already, or re-registered for another session meanwhile.
    internal List<LocalChannel> Mark(IEnumerable<(LocalChannel Pipe, string Session, DoorbellTarget Now)> due)
    {
        List<LocalChannel> asked = [];
        lock (gate)
        {
            foreach (var (channel, session, now) in due)
            {
                if (!owed.TryGetValue(channel, out var o) || o.Session != session || o.Signalled == now) { continue; }
                owed[channel] = (session, now);
                asked.Add(channel);
            }
        }
        return asked;
    }

    internal bool Add(LocalChannel channel, InboxReaderAdvert advert)
    {
        RegistrationAttempted(channel);
        Want(channel, advert.Incarnation.Session, null);
        bool added;
        lock (gate)
        {
            if (!channel.IsOpen) { return false; }
            added = !open.TryGetValue(channel, out var previous);
            open[channel] = advert.Incarnation;
            if (previous is { } old && old != advert.Incarnation && !open.ContainsValue(old)) { Closed?.Invoke(old); }
            Advertised?.Invoke(advert);
        }
        if (added) { _ = channel.Closed.ContinueWith(_ => End(channel), TaskScheduler.Default); }
        return true;
    }

    void End(LocalChannel channel)
    {
        lock (gate)
        {
            if (open.Remove(channel, out var target) && !open.ContainsValue(target)) { Closed?.Invoke(target); }
        }
    }
}
