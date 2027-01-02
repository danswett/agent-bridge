using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L4 of headless launch (inbox-contract §6; MESSAGING's stop seam StopOptions.InboxEnd): how the host reaches a session's keeper. The keeper is
// always the pipe client (Eng's L5 ruling); its connection is recorded when its registration is acked and forgotten when it closes, a reconnect
// replacing it. A session reaches its keeper through the launch whose keeper named it (InboxStore.LaunchOf). End sends keeper.end and wake sends
// keeper.wake; both answer false when no keeper is connected, so a stop then terminates as it would without one. INERT until composed (L3c-2).
public sealed class KeeperChannels(Func<string, Guid?> launchOf, Func<Guid, string?>? sessionOf = null)
{
    readonly ConcurrentDictionary<Guid, IProtocolChannel> channels = new();
    // Each connected keeper's last turn report (keeper.turn), with when it came; forgotten with its connection or when its turn ends.
    readonly ConcurrentDictionary<Guid, (KeeperTurn Turn, DateTimeOffset At)> turns = new();
    // Each launch with a turn open -> its session, resolved once from the store (#8463: the fleet row reads memory only).
    readonly ConcurrentDictionary<string, Guid> open = new(StringComparer.Ordinal);
    // open's reverse, and when an unresolved launch's session is asked again.
    readonly ConcurrentDictionary<Guid, string> named = new();
    readonly ConcurrentDictionary<Guid, DateTimeOffset> retryAt = new();
    // A launch whose session the store is being asked for now: one lookup at a time, and one a Forget meanwhile cancels is never installed.
    readonly Dictionary<Guid, object> asking = [];
    // Guards channels, turns, named, open and asking together (#8555); the store is read outside it.
    readonly Lock gate = new();
    public static readonly TimeSpan SessionRetry = TimeSpan.FromSeconds(30);
    // N10b (#9758): each connected keeper's last known usage, with when it came; forgotten with its connection or a report without it.
    readonly ConcurrentDictionary<Guid, (KeeperUsage Usage, DateTimeOffset At)> usages = new();
    // N2b (#8288 row 2): each connected keeper's last listed slash commands, with when they came; forgotten as usage is.
    readonly ConcurrentDictionary<Guid, (IReadOnlyList<string> Commands, DateTimeOffset At)> commands = new();
    // N9 (#8288 row 9): and its last background work count (0 is none), forgotten likewise.
    readonly ConcurrentDictionary<Guid, (int Count, DateTimeOffset At)> backgrounds = new();
    // N6b (#8288 row 6): and the form its session has open (Guid.Empty: none), forgotten likewise.
    readonly ConcurrentDictionary<Guid, (Guid Question, DateTimeOffset At)> openQuestions = new();
    public Action<string> Log { get; init; } = _ => { };
    // N8 (#8288 row 8): a keeper's open form changed (opened, closed, or became unknown), with its launch request, so the list is made again.
    public Action<Guid>? OpenQuestionChanged { get; set; }

    // #10017 Q37 (r5055642219): the rebuild is the host's (its store lookup can fail); a failure is logged, never thrown into a keeper's report
    // or into a registration before its close handler is attached.
    void SayOpenQuestionChanged(Guid request)
    {
        try { OpenQuestionChanged?.Invoke(request); }
        catch (Exception e) { Log($"[keeper-question] launch {request:D}: rebuilding its list failed: {e.GetType().Name}: {e.Message}"); }
    }

    // Test seam: runs after a report's registration check, before its writes, so a test can land a close in between.
    internal Action? ReportChecked { get; init; }

    // Each connected keeper's release as the host read it at registration (KeeperRegisterOp.PipeRelease); null when it could not be read.
    readonly ConcurrentDictionary<Guid, string?> releases = new();
    // Q2 (#8622): each connection already sent keeper.end, forgotten when it closes; a reconnect is not ending.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> ending = new();
    // #9148: each connection whose last keeper.turn said it ends between turns on request, and the end-if-between asked on each, awaiting
    // its answer; both forgotten when it closes.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> between = new();
    // #10759: each connection whose last keeper.turn said it answers the probe (probe: true); forgotten when it closes.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> probing = new();
    // #10271 review: a connection that replaced one with a turn open, until its first report; its turn is unknown, never between turns.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> unreported = new();
    // #8396: the launches whose keeper has reported its turn (open or none) over its present connection: until then nothing is known of its turn.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> heard = new();
    public bool Heard(Guid request) => heard.TryGetValue(request, out var over) && channels.TryGetValue(request, out var now) && ReferenceEquals(over, now);
    internal int HeardCount => heard.Count;
    readonly ConcurrentDictionary<Guid, (IProtocolChannel Channel, TaskCompletionSource<KeeperEndAnswer> Answer, string? Probe)> asked = new();
    public TimeSpan EndAnswer { get; init; } = TimeSpan.FromSeconds(5);

    public void Registered(Guid request, IProtocolChannel channel) => Register(request, channel, null);

    // #8439: the registration the host composes, with the keeper's release, which the host's log says.
    public void Registered(Guid request, IProtocolChannel channel, string? release)
    {
        Register(request, channel, release);
        Log($"[keeper-release] launch {request:D} registered on release {release ?? "unknown"}");
    }

    void Register(Guid request, IProtocolChannel channel, string? release)
    {
        var replaced = false;
        // One lock for registering and for a close's forgetting (#8649): an old connection's close never takes a reconnect's release or turn.
        lock (gate)
        {
            // #8458 review: a connection replacing another takes none of its turn; what the old one reported is forgotten with it.
            // #10271 Q36: a connection that had not reported since its replacement, or that closed with a turn open or unreported, hands that
            // on, however many reconnects follow and whether or not it closed first.
            var held = unreported.TryGetValue(request, out var mark) && !ReferenceEquals(mark, channel) && (!channels.TryGetValue(request, out var now) || ReferenceEquals(now, mark));
            if (channels.TryGetValue(request, out var old) && !ReferenceEquals(old, channel)) { held |= turns.TryRemove(request, out var _); Forget(request); replaced = openQuestions.TryRemove(request, out var _); }
            if (held) { unreported[request] = channel; }
            channels[request] = channel;
            releases[request] = release;
        }
        // #10017 review: the old connection's open form is forgotten with it; the new one reports its own.
        if (replaced) { SayOpenQuestionChanged(request); }
        _ = channel.Closed.ContinueWith(_ =>
        {
            var forgot = false;
            lock (gate)
            {
                var current = channels.TryRemove(new(request, channel));
                if (current) { if (turns.TryRemove(request, out var _)) { unreported[request] = channel; } usages.TryRemove(request, out var _); commands.TryRemove(request, out var _); backgrounds.TryRemove(request, out var _); forgot = openQuestions.TryRemove(request, out var _); releases.TryRemove(request, out var _); Forget(request); }
                ending.TryRemove(new(request, channel));
                between.TryRemove(new(request, channel));
                probing.TryRemove(new(request, channel));
                heard.TryRemove(new(request, channel));
                // Kept for the next registration unless another connection is current (a replayed registration's second close keeps it too).
                if (!current && channels.TryGetValue(request, out var other) && !ReferenceEquals(other, channel)) { unreported.TryRemove(new(request, channel)); }
            }
            if (forgot) { SayOpenQuestionChanged(request); }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // FABLE-TURNS-REVIEW step 1: a keeper's report of its session's turn (KeeperTurnReport), taken only over the connection that keeper
    // registered on. Opening, ending and a change in what is held behind the turn are said in the host's log.
    public object Report(IProtocolChannel channel, JsonElement data, DateTimeOffset now)
    {
        // A null turn and since may be written or left out (the writer may omit nulls); nothing else is taken. Other fields, which a newer keeper
        // may add, are ignored, not refused (#8600), so this host still takes a newer keeper's turn. oldest {op, since} is the oldest op waiting
        // behind the turn (#8600), absent when none: the writer leaves it out, so a null oldest or an empty-GUID op is refused (#9334), and it names
        // one only behind an open turn holding mail, so an oldest between turns or with nothing held is refused too.
        JsonElement t = default, s = default, e = default, f = default, o = default;
        Guid epoch = default, oldest = default;
        DateTimeOffset queued = default;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || data.TryGetProperty("turn", out t) && t.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
            || data.TryGetProperty("since", out s) && s.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
            || (t.ValueKind == JsonValueKind.String) != (s.ValueKind == JsonValueKind.String)
            || !data.TryGetProperty("held", out var h) || !h.TryGetInt32(out var held) || held < 0
            || !data.TryGetProperty("urgent", out var u) || !u.TryGetInt32(out var urgent) || urgent < 0 || urgent > held
            || t.ValueKind == JsonValueKind.String && t.GetString() is { Length: 0 or > 64 }
            || s.ValueKind == JsonValueKind.String && !DateTimeOffset.TryParseExact(s.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || data.TryGetProperty("epoch", out e) && e.ValueKind is not JsonValueKind.Null
                && (e.ValueKind != JsonValueKind.String || !Guid.TryParseExact(e.GetString(), "D", out epoch) || epoch == Guid.Empty)
            || data.TryGetProperty("oldest", out o)
                && (o.ValueKind != JsonValueKind.Object || t.ValueKind != JsonValueKind.String || held == 0
                    || !o.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String || !Guid.TryParseExact(op.GetString(), "D", out oldest)
                    || oldest == Guid.Empty
                    || !o.TryGetProperty("since", out var q) || q.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParseExact(q.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out queued))
            || data.TryGetProperty("fault", out f) && f.ValueKind is not JsonValueKind.Null
                && (f.ValueKind != JsonValueKind.String || f.GetString() is not { Length: > 0 and <= 64 } token || !token.All(ch => ch is (>= 'a' and <= 'z') or '-') || t.ValueKind != JsonValueKind.String))
        {
            return Refused("bad-argument", "keeper.turn needs a request, a turn and its start (both null or absent between turns), held and urgent counts, and an optional runtime epoch, oldest op and turn fault (a lower-case token)");
        }
        if (!channels.TryGetValue(request, out var registered) || !ReferenceEquals(registered, channel))
        { return Refused("not-registered", "no keeper is registered for that request on this connection"); }
        ReportChecked?.Invoke();
        object? claim;
        // #10009: rechecked and written under the lock a close forgets the connection's state under, so a close landing after the check
        // above can never leave this report's turn, usage, commands or background count cached for a connection that is gone.
        var changed = false;
        try
        {
            lock (gate)
            {
                if (!channels.TryGetValue(request, out var still) || !ReferenceEquals(still, channel))
                {
                    between.TryRemove(new(request, channel));
                    return Refused("not-registered", "no keeper is registered for that request on this connection");
                }
                if (data.TryGetProperty("ends", out var ends) && ends.ValueKind == JsonValueKind.String && ends.GetString() == KeeperEndIfBetween.Ends) { between[request] = channel; }
                else { between.TryRemove(new(request, channel)); }
                if (data.TryGetProperty("probe", out var probe) && probe.ValueKind == JsonValueKind.True) { probing[request] = channel; }
                else { probing.TryRemove(new(request, channel)); }
                unreported.TryRemove(new(request, channel));
                // N10b (#9758, Eng m906): usage {used, size}, in a turn or between turns. Absent is unknown, never 0, and so is a malformed one: usage only
                // informs a display, so it never costs the turn report its hold and cancel rest on.
                if (Usage(data) is { } use) { usages[request] = (use, now); } else { usages.TryRemove(request, out _); }
                // N2b: the slash commands likewise: absent or malformed is unknown, never a refused turn.
                if (Commands(data) is { } listed) { commands[request] = (listed, now); } else { commands.TryRemove(request, out _); }
                // N9: the background work count likewise.
                if (data.TryGetProperty("backgroundWork", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out var count)
                    && count is >= 0 and <= KeeperTurnReport.MaxBackgroundWork) { backgrounds[request] = (count, now); }
                else { backgrounds.TryRemove(request, out _); }
                var wasOpen = openQuestions.TryGetValue(request, out var before);
                // N6b: the open form likewise: null is none; absent, or anything but a nonzero UUID, is unknown.
                Guid? open = !data.TryGetProperty("openQuestion", out var oq) ? null : oq.ValueKind == JsonValueKind.Null ? Guid.Empty
                    : oq.ValueKind == JsonValueKind.String && Guid.TryParseExact(oq.GetString(), "D", out var asked) && asked != Guid.Empty ? asked : null;
                if (open is { } known) { openQuestions[request] = (known, now); } else { openQuestions.TryRemove(request, out _); }
                // N8: said once the lock is released, so the list's rebuild never runs under it.
                changed = open != (wasOpen ? before.Question : null);
                turns.TryGetValue(request, out var was);
                if (t.ValueKind != JsonValueKind.String || t.GetString() is not { } id)
                {
                    if (turns.TryRemove(request, out var ended)) { Log($"[keeper-turn] launch {request:D} turn {ended.Turn.Turn} ended"); }
                    Forget(request);
                    // Review of #8396: heard only once the turn state it vouches for is in place, as Heard reads without the lock.
                    heard[request] = channel;
                    return new { result = "reported" };
                }
                var turn = new KeeperTurn(id, DateTimeOffset.ParseExact(s.GetString()!, "O", CultureInfo.InvariantCulture), held, urgent, epoch == Guid.Empty ? null : epoch,
                    Oldest: o.ValueKind == JsonValueKind.Object ? (oldest, queued) : null,
                    Fault: f.ValueKind == JsonValueKind.String ? f.GetString() : null);
                turns[request] = (turn, now);
                heard[request] = channel;
                claim = Claim(request, now);
                if (was.Turn?.Turn != id)
                {
                    if (was.Turn is { } previous) { Log($"[keeper-turn] launch {request:D} turn {previous.Turn} ended"); }
                    var first = turn.Oldest is { } w ? $", the oldest op {w.Op:D} queued {w.Since.UtcDateTime:HH:mm:ss}Z" : "";
                    Log($"[keeper-turn] launch {request:D} turn {id} opened {turn.Since.UtcDateTime:HH:mm:ss}Z, {held} held ({urgent} urgent){first}");
                }
                else if (was.Turn.Held != held || was.Turn.Urgent != urgent) { Log($"[keeper-turn] launch {request:D} turn {id}: {held} held ({urgent} urgent)"); }
                if (turn.Fault != (was.Turn?.Turn == id ? was.Turn.Fault : null))
                { Log($"[keeper-turn] launch {request:D} turn {id}: " + (turn.Fault is { } fault ? $"fault {fault}" : "recovered")); }
            }
        }
        finally
        {
            if (changed) { SayOpenQuestionChanged(request); }
        }
        if (claim is not null) { Remember(request, claim, now); }
        return new { result = "reported" };
    }

    // A session's open turn as its keeper last reported it, and when; null between turns, with no keeper connected, or once the report is
    // older than KeeperTurnReport.Stale (a keeper that stopped reporting is not believed).
    // No turn open on any keeper (the usual case) answers without the store-backed launch lookup.
    public (KeeperTurn Turn, DateTimeOffset At)? TurnOf(string session, DateTimeOffset now) =>
        !turns.IsEmpty && launchOf(session) is { } request && turns.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report : null;

    // #8151 review: TurnOf's null, told apart. Known with its open turn (a fresh report); known between turns (the keeper on its current
    // connection has reported, #8396's Heard, and has no turn open); unknown otherwise (no keeper connected, a stale report, or a keeper that
    // has not reported since it connected), which is not an end.
    public (bool Known, KeeperTurn? Turn) ReportOf(string session, DateTimeOffset now) =>
        launchOf(session) is not { } request || !channels.ContainsKey(request) ? (false, null)
        : turns.TryGetValue(request, out var report) ? (now - report.At < KeeperTurnReport.Stale ? (true, report.Turn) : (false, null))
        : (Heard(request), null);

    // KeeperTurnWatch.Stuck: when the session's open turn began, from memory; null if none, unresolved or stale.
    public DateTimeOffset? OpenTurnSince(string session, DateTimeOffset now) =>
        open.TryGetValue(session, out var request) && turns.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report.Turn.Since : null;

    // Once per open turn (retried after SessionRetry); a store fault never refuses the report. Claimed under gate.
    object? Claim(Guid request, DateTimeOffset now)
    {
        if (sessionOf is null || named.ContainsKey(request) || asking.ContainsKey(request) || retryAt.TryGetValue(request, out var at) && now < at) { return null; }
        var claim = new object();
        asking[request] = claim;
        return claim;
    }

    void Remember(Guid request, object claim, DateTimeOffset now)
    {
        string? session;
        try { session = sessionOf!(request); }
        catch (Exception e) when (e is not OutOfMemoryException) { session = null; Log($"[keeper-turn] launch {request:D}: its session could not be read ({e.GetType().Name})"); }
        lock (gate)
        {
            // Forgotten while the store was read (its turn ended, its connection closed): nothing is installed.
            if (!asking.TryGetValue(request, out var mine) || !ReferenceEquals(mine, claim)) { return; }
            asking.Remove(request);
            if (session is null) { retryAt[request] = now + SessionRetry; return; }
            retryAt.TryRemove(request, out _);
            named[request] = session;
            open[session] = request;
        }
    }

    // Under gate.
    void Forget(Guid request)
    {
        asking.Remove(request);
        retryAt.TryRemove(request, out _);
        // Only this launch's entry: a newer launch that has taken the session over keeps its own.
        if (named.TryRemove(request, out var session)) { open.TryRemove(new(session, request)); }
    }

    // N10b: a session's context use from its keeper's fresh usage report; null when unknown, with no keeper connected or once stale. Optional on a
    // roster row, so it never costs the roster (#9772 CCR): with no usage cached the inbox is not asked, and a lookup that fails is unknown.
    public AgentBridge.Protocol.ContextWindowUse? ContextOf(string session, DateTimeOffset now) =>
        UsageOf(session, now) is { } u ? new(u.Size, u.Used, 100.0 * u.Used / u.Size, "complete") : null;

    // N10c: its last call and its total since the keeper started, each null when absent (an older keeper) or malformed: unknown, never 0.
    // Other members a newer keeper may add are ignored.
    static KeeperUsage? Usage(JsonElement data) =>
        data.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
        && u.TryGetProperty("used", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var used)
        && u.TryGetProperty("size", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var size)
        && used >= 0 && size > 0 && used <= size ? new(used, size, LastCall(u), Total(u)) : null;

    static AcpCall? LastCall(JsonElement u) =>
        u.TryGetProperty("lastCall", out var c) && c.ValueKind == JsonValueKind.Object && Tokens(c) is { } n
        && (!c.TryGetProperty("model", out var m) || m.ValueKind == JsonValueKind.String)
            ? new(c.TryGetProperty("model", out m) ? m.GetString() : null, n[0], n[1], n[2], n[3]) : null;

    static AcpTotal? Total(JsonElement u) =>
        u.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Object && Tokens(t) is { } n
        && t.TryGetProperty("calls", out var k) && k.ValueKind == JsonValueKind.Number && k.TryGetInt64(out var calls) && calls > 0
        && t.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParseExact(s.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var since)
            ? new(calls, n[0], n[1], n[2], n[3], since) : null;

    // Each token count: absent is unknown (null); present, a whole nonnegative number, or the whole object is refused.
    static long?[]? Tokens(JsonElement o)
    {
        var n = new long?[KeeperTurnReport.TokenNames.Length];
        for (var i = 0; i < n.Length; i++)
        {
            if (!o.TryGetProperty(KeeperTurnReport.TokenNames[i], out var v)) { continue; }
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var x) || x < 0) { return null; }
            n[i] = x;
        }
        return n;
    }

    // N10c: a session's usage from its keeper's fresh report (its context use, last call and total since the keeper started); null when
    // unknown, with no keeper connected or once stale. Never costs its caller: with none cached the inbox is not asked, and a failed lookup is unknown.
    public KeeperUsage? UsageOf(string session, DateTimeOffset now)
    {
        if (usages.IsEmpty) { return null; }
        Guid? launch;
        try { launch = launchOf(session); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
        return launch is { } request && usages.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report.Usage : null;
    }

    // N2b: a session's slash commands from its keeper's fresh report; null when unknown, with no keeper connected or once stale.
    // N9: a session's background work count from its keeper's fresh report; null when unknown, with no keeper connected or once stale.
    public int? BackgroundOf(string session, DateTimeOffset now) =>
        launchOf(session) is { } request && backgrounds.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report.Count : null;

    // N6b: the form a session has open from its keeper's fresh report (Guid.Empty: none); null when unknown, with no keeper connected or once stale.
    public Guid? OpenQuestionOf(string session, DateTimeOffset now) => OpenQuestionReportOf(session, now)?.Question;

    // N8: and when that report came.
    // Asked inside SessionSource.Commit, so optional like ContextOf (#10017 CCR): with none cached the inbox is not asked, and a lookup that fails is unknown.
    public (Guid Question, DateTimeOffset At)? OpenQuestionReportOf(string session, DateTimeOffset now)
    {
        if (openQuestions.IsEmpty) { return null; }
        Guid? launch;
        try { launch = launchOf(session); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
        return launch is { } request && openQuestions.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report : null;
    }

    // N8: whether this form is open, from that report. Its own id is open and none is closed; another id is unknown (#10017 CCR): the keeper
    // names only one of the forms open (the lowest id, CopilotAcpAdapter.OpenForm), so it proves nothing of the rest.
    public (bool Open, DateTimeOffset At)? FormOpenOf(string session, Guid form, DateTimeOffset now) => OpenQuestionReportOf(session, now) is { } report
        ? report.Question == form ? (true, report.At) : report.Question == Guid.Empty ? (false, report.At) : null : null;

    public IReadOnlyList<string>? CommandsOf(string session, DateTimeOffset now) =>
        launchOf(session) is { } request && commands.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report.Commands : null;

    // A list the keeper would send (KeeperTurnReport.Commands), whole, or none.
    static IReadOnlyList<string>? Commands(JsonElement data) =>
        data.TryGetProperty("commands", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() is > 0 and <= KeeperTurnReport.MaxCommands
        && c.EnumerateArray().All(n => n.ValueKind == JsonValueKind.String && KeeperTurnReport.Listed(n.GetString()!))
            ? [.. c.EnumerateArray().Select(n => n.GetString()!)] : null;

    // The open turn last reported, however old: what the log names as holding an update.
    public (KeeperTurn Turn, DateTimeOffset At)? ReportedTurnOf(string session) =>
        launchOf(session) is { } request && turns.TryGetValue(request, out var report) ? report : null;

    // StopOptions.InboxEnd: true once the keeper was asked to end its runtime.
    public Task<bool> EndAsync(string session, CancellationToken ct) => SendAsync(session, KeeperServe.End, ct);

    // The session has new work in the inbox; a hint (the keeper also drains on its timer).
    public Task<bool> WakeAsync(string session, CancellationToken ct) => SendAsync(session, KeeperServe.Wake, ct);

    // A connected keeper's release, null when it was not read or the keeper is not connected.
    public string? ReleaseOf(Guid request) { lock (gate) { return channels.ContainsKey(request) && releases.TryGetValue(request, out var release) ? release : null; } }

    // #8439: the connected keepers on an older release than current (this host's), and how many have a release that could not be read (never
    // counted as current). A prerelease ranks below the stable release of the same number, as FleetHostBuild ranks hosts.
    public (IReadOnlyList<Guid> Older, int Unknown) Releases(string current)
    {
        var host = Fleet.FleetHostBuild.Numeric(current);
        List<Guid> older = [];
        var unknown = 0;
        // Read under the lock that registers them, so a reconnect's channel is never judged by the old connection's release.
        List<(Guid, string?)> pairs;
        lock (gate) { pairs = [.. channels.Keys.Select(r => (r, releases.GetValueOrDefault(r)))]; }
        foreach (var (request, release) in pairs)
        {
            if (release is null || Fleet.FleetHostBuild.Numeric(release) is not { } version) { unknown++; continue; }
            if (host is not null && (version < host || version == host && Prerelease(release) && !Prerelease(current))) { older.Add(request); }
        }
        return (older, unknown);
    }

    // A prerelease marker is a hyphen before any build metadata ('+'), which may hold hyphens of its own (#8649).
    static bool Prerelease(string release) => release.Split('+')[0].Contains('-');

    // The launches whose keepers are connected now (an app update suspends these), and ending one by its launch.
    public IReadOnlyList<Guid> Connected() => [.. channels.Where(c => c.Value.IsOpen).Select(c => c.Key)];

    public async Task<bool> EndAsync(Guid request, CancellationToken ct) => await SendAsync(request, KeeperServe.End, ct) is true;

    // #10271 Q36: ends only the connection a refresh found idle; null, sending nothing, once another connection has replaced it.
    public Task<bool?> EndAsync(Guid request, IProtocolChannel on, CancellationToken ct) => SendAsync(request, KeeperServe.End, ct, on);

    // #9148: the launch's keeper said, on its connection now, that it can be asked to end only between turns.
    public bool EndsBetween(Guid request)
    {
        lock (gate) { return channels.TryGetValue(request, out var channel) && channel.IsOpen && between.TryGetValue(request, out var said) && ReferenceEquals(channel, said); }
    }

    // #10759 review: every launch whose keeper answers the probe, with the connection it said so on, and every connected launch, read in one
    // step, so no keeper is in one and not the other for having registered or reported between two reads.
    public (IReadOnlyList<Guid> Connected, IReadOnlyDictionary<Guid, IProtocolChannel> Probing) Snapshot()
    {
        lock (gate)
        {
            return ([.. channels.Where(c => c.Value.IsOpen).Select(c => c.Key)],
                probing.Where(p => channels.TryGetValue(p.Key, out var now) && ReferenceEquals(now, p.Value) && now.IsOpen).ToDictionary(p => p.Key, p => p.Value));
        }
    }

    // #10271 Q36: the launch's connection, observed in one step: open, never asked to end, reported since any replacement (one that has not is
    // not between turns: its predecessor's open turn was the evidence), and with no fresh open turn. A refresh ends only this connection.
    public IProtocolChannel? Idle(Guid request, DateTimeOffset now)
    {
        lock (gate)
        {
            return channels.TryGetValue(request, out var channel) && channel.IsOpen && !(ending.TryGetValue(request, out var asked) && ReferenceEquals(channel, asked))
                && !(unreported.TryGetValue(request, out var mark) && ReferenceEquals(channel, mark))
                && !(turns.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale) ? channel : null;
        }
    }

    // #9148: asks the keeper to end only if its session is between turns, and waits up to EndAnswer, from before the send, for its
    // keeper.end-result. Null when no keeper was reached (as EndAsync's false). No answer in time (a keeper that stops reading holds the send
    // no longer), or the connection closing first, is Unanswered: neither ending nor turn-open is inferred.
    // #10271 Q36: asked only on the connection on, if given; another connection in its place answers as a turn open.
    public Task<KeeperEndAnswer?> EndIfBetweenAsync(Guid request, CancellationToken ct, IProtocolChannel? on = null) => AskAsync(request, ct, on, probing: false);

    // #10759: asks the keeper whether its session is between turns (keeper.between-turns), as EndIfBetweenAsync asks but ending nothing:
    // Ending is true when it answered between, false with the turn it named when in a turn; null and Unanswered as there. Asked only on the
    // connection on, if given: another in its place answers as in a turn.
    public Task<KeeperEndAnswer?> ProbeBetweenAsync(Guid request, CancellationToken ct, IProtocolChannel? on = null) => AskAsync(request, ct, on, probing: true);

    // #10759 review: each probe carries its own id ({probe}), which its answer must echo, so a late answer to an earlier probe never
    // answers a later one.
    async Task<KeeperEndAnswer?> AskAsync(Guid request, CancellationToken ct, IProtocolChannel? on, bool probing)
    {
        var probe = probing ? Guid.NewGuid().ToString("D") : null;
        if (!channels.TryGetValue(request, out var channel) || !channel.IsOpen) { return null; }
        if (on is not null && !ReferenceEquals(channel, on)) { return new(false, null); }
        var answer = new TaskCompletionSource<KeeperEndAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!asked.TryAdd(request, (channel, answer, probe))) { return KeeperEndAnswer.Unanswered; }
        try
        {
            using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
            within.CancelAfter(EndAnswer);
            try { await channel.SendEventAsync(probe is not null ? KeeperEndIfBetween.Probe : KeeperEndIfBetween.Event, probe is not null ? new System.Text.Json.Nodes.JsonObject { ["probe"] = probe } : null, within.Token); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { return null; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return KeeperEndAnswer.Unanswered; }
            try { await Task.WhenAny(answer.Task, channel.Closed).WaitAsync(within.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            if (!answer.Task.IsCompletedSuccessfully) { return KeeperEndAnswer.Unanswered; }
            if (answer.Task.Result.Ending && probe is null)
            {
                lock (gate) { if (channels.TryGetValue(request, out var now) && ReferenceEquals(now, channel)) { ending[request] = channel; } }
            }
            return answer.Task.Result;
        }
        finally { asked.TryRemove(new(request, (channel, answer, probe))); }
    }

    // #9148: the keeper's keeper.end-result, taken only over its own registered connection while an end-if-between is asked there.
    // #10759: or a probe: between and in-turn, with the probe's id, answer only that probe; ending and turn-open only an end-if-between.
    public object EndResult(IProtocolChannel channel, JsonElement data)
    {
        JsonElement t = default, p = default;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("result", out var v) || v.ValueKind != JsonValueKind.String
            || v.GetString() is not (KeeperEndIfBetween.Ending or KeeperEndIfBetween.TurnOpen or KeeperEndIfBetween.Between or KeeperEndIfBetween.InTurn)
            || data.TryGetProperty("turn", out t) && (t.ValueKind != JsonValueKind.String || t.GetString() is { Length: 0 or > 64 }
                || v.GetString() is KeeperEndIfBetween.Ending or KeeperEndIfBetween.Between)
            || data.TryGetProperty("probe", out p) != (v.GetString() is KeeperEndIfBetween.Between or KeeperEndIfBetween.InTurn)
            || p.ValueKind != JsonValueKind.Undefined && (p.ValueKind != JsonValueKind.String || !Guid.TryParseExact(p.GetString(), "D", out _)))
        {
            return Refused("bad-argument", "keeper.end-result needs a request, a result (ending or turn-open; between or in-turn, with the probe's id) and, with turn-open or in-turn, an optional turn");
        }
        if (!channels.TryGetValue(request, out var registered) || !ReferenceEquals(registered, channel))
        { return Refused("not-registered", "no keeper is registered for that request on this connection"); }
        var yes = v.GetString() is KeeperEndIfBetween.Ending or KeeperEndIfBetween.Between;
        if (!asked.TryGetValue(request, out var waiting) || !ReferenceEquals(waiting.Channel, channel)
            || waiting.Probe != (p.ValueKind == JsonValueKind.String ? p.GetString() : null)
            || !waiting.Answer.TrySetResult(new(yes, t.ValueKind == JsonValueKind.String ? t.GetString() : null)))
        { return Refused("unexpected", "no end-if-between or probe is waiting for that answer on this connection"); }
        return new { result = "taken" };
    }

    // Q2 (#8622): the launch's keeper is still connected and was never asked to end (by a person's end or a refresh), so a refresh may end and
    // resume it. One that closed since, which forgets its ending mark, or that was asked to end, is not.
    public bool Live(Guid request)
    {
        lock (gate) { return channels.TryGetValue(request, out var channel) && channel.IsOpen && !(ending.TryGetValue(request, out var asked) && ReferenceEquals(channel, asked)); }
    }

    async Task<bool> SendAsync(string session, string name, CancellationToken ct) => launchOf(session) is { } request && await SendAsync(request, name, ct) is true;

    static object Refused(string reason, string message) => new { result = "refused", reason, message };

    async Task<bool?> SendAsync(Guid request, string name, CancellationToken ct, IProtocolChannel? on = null)
    {
        if (!channels.TryGetValue(request, out var channel) || !channel.IsOpen) { return false; }
        if (on is not null && !ReferenceEquals(channel, on)) { return null; }
        // Marked before the send: a refresh that claims right after a person's end never sees the keeper as not ending. A close forgets it.
        if (name == KeeperServe.End) { lock (gate) { if (channels.TryGetValue(request, out var now) && ReferenceEquals(now, channel)) { ending[request] = channel; } } }
        // The connection can break between the open check and the send; that is the same as no keeper (the stop then terminates it).
        try { await channel.SendEventAsync(name, null, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
        return true;
    }
}

// #9148: a keeper's answer to keeper.end-if-between: ending, or not, with the open turn it named. Unanswered: it may be either.
public sealed record KeeperEndAnswer(bool Ending, string? Turn, bool Answered = true)
{
    public static KeeperEndAnswer Unanswered { get; } = new(false, null, false);
}
