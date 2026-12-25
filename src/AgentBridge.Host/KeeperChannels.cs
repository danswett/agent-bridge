using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L4 of headless launch (inbox-contract §6; MESSAGING's stop seam StopOptions.InboxEnd): how the host reaches a session's keeper. The keeper is
// always the pipe client (Eng's L5 ruling); its connection is recorded when its registration is acked and forgotten when it closes, a reconnect
// replacing it. A session reaches its keeper through the launch whose keeper named it (InboxStore.LaunchOf). End sends keeper.end and wake sends
// keeper.wake; both answer false when no keeper is connected, so a stop then terminates as it would without one. INERT until composed (L3c-2).
public sealed class KeeperChannels(Func<string, Guid?> launchOf)
{
    readonly ConcurrentDictionary<Guid, IProtocolChannel> channels = new();
    // Each connected keeper's last turn report (keeper.turn), with when it came; forgotten with its connection or when its turn ends.
    readonly ConcurrentDictionary<Guid, (KeeperTurn Turn, DateTimeOffset At)> turns = new();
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

    // Each connected keeper's release as the host read it at registration (KeeperRegisterOp.PipeRelease); null when it could not be read.
    readonly ConcurrentDictionary<Guid, string?> releases = new();
    // Q2 (#8622): each connection already sent keeper.end, forgotten when it closes; a reconnect is not ending.
    readonly ConcurrentDictionary<Guid, IProtocolChannel> ending = new();
    readonly Lock gate = new();

    public void Registered(Guid request, IProtocolChannel channel) => Register(request, channel, null);

    // #8439: the registration the host composes, with the keeper's release, which the host's log says.
    public void Registered(Guid request, IProtocolChannel channel, string? release)
    {
        Register(request, channel, release);
        Log($"[keeper-release] launch {request:D} registered on release {release ?? "unknown"}");
    }

    void Register(Guid request, IProtocolChannel channel, string? release)
    {
        // One lock for registering and for a close's forgetting (#8649): an old connection's close never takes a reconnect's release or turn.
        lock (gate)
        {
            channels[request] = channel;
            releases[request] = release;
        }
        _ = channel.Closed.ContinueWith(_ =>
        {
            var forgot = false;
            lock (gate)
            {
                if (channels.TryRemove(new(request, channel))) { turns.TryRemove(request, out var _); usages.TryRemove(request, out var _); commands.TryRemove(request, out var _); backgrounds.TryRemove(request, out var _); forgot = openQuestions.TryRemove(request, out var _); releases.TryRemove(request, out var _); }
                ending.TryRemove(new(request, channel));
            }
            if (forgot) { OpenQuestionChanged?.Invoke(request); }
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
        JsonElement t = default, s = default, e = default, o = default;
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
                    || !DateTimeOffset.TryParseExact(q.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out queued)))
        {
            return Refused("bad-argument", "keeper.turn needs a request, a turn and its start (both null or absent between turns), held and urgent counts, and an optional runtime epoch and oldest op");
        }
        if (!channels.TryGetValue(request, out var registered) || !ReferenceEquals(registered, channel))
        { return Refused("not-registered", "no keeper is registered for that request on this connection"); }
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
        if (open != (wasOpen ? before.Question : null)) { OpenQuestionChanged?.Invoke(request); }
        turns.TryGetValue(request, out var was);
        if (t.ValueKind != JsonValueKind.String || t.GetString() is not { } id)
        {
            if (turns.TryRemove(request, out var ended)) { Log($"[keeper-turn] launch {request:D} turn {ended.Turn.Turn} ended"); }
            return new { result = "reported" };
        }
        var turn = new KeeperTurn(id, DateTimeOffset.ParseExact(s.GetString()!, "O", CultureInfo.InvariantCulture), held, urgent, epoch == Guid.Empty ? null : epoch,
            o.ValueKind == JsonValueKind.Object ? (oldest, queued) : null);
        turns[request] = (turn, now);
        if (was.Turn?.Turn != id)
        {
            if (was.Turn is { } previous) { Log($"[keeper-turn] launch {request:D} turn {previous.Turn} ended"); }
            var first = turn.Oldest is { } w ? $", the oldest op {w.Op:D} queued {w.Since.UtcDateTime:HH:mm:ss}Z" : "";
            Log($"[keeper-turn] launch {request:D} turn {id} opened {turn.Since.UtcDateTime:HH:mm:ss}Z, {held} held ({urgent} urgent){first}");
        }
        else if (was.Turn.Held != held || was.Turn.Urgent != urgent) { Log($"[keeper-turn] launch {request:D} turn {id}: {held} held ({urgent} urgent)"); }
        return new { result = "reported" };
    }

    // A session's open turn as its keeper last reported it, and when; null between turns, with no keeper connected, or once the report is
    // older than KeeperTurnReport.Stale (a keeper that stopped reporting is not believed).
    public (KeeperTurn Turn, DateTimeOffset At)? TurnOf(string session, DateTimeOffset now) =>
        launchOf(session) is { } request && turns.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale ? report : null;

    // N10b: a session's context use from its keeper's fresh usage report; null when unknown, with no keeper connected or once stale. Optional on a
    // roster row, so it never costs the roster (#9772 CCR): with no usage cached the inbox is not asked, and a lookup that fails is unknown.
    public AgentBridge.Protocol.ContextWindowUse? ContextOf(string session, DateTimeOffset now)
    {
        if (usages.IsEmpty) { return null; }
        Guid? launch;
        try { launch = launchOf(session); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
        return launch is { } request && usages.TryGetValue(request, out var report) && now - report.At < KeeperTurnReport.Stale
            ? new(report.Usage.Size, report.Usage.Used, 100.0 * report.Usage.Used / report.Usage.Size, "complete") : null;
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

    // Other members, which a newer keeper may add (lastCall, §11.4), are ignored.
    static KeeperUsage? Usage(JsonElement data) =>
        data.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
        && u.TryGetProperty("used", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var used)
        && u.TryGetProperty("size", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var size)
        && used >= 0 && size > 0 && used <= size ? new(used, size) : null;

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

    public Task<bool> EndAsync(Guid request, CancellationToken ct) => SendAsync(request, KeeperServe.End, ct);

    // Q2 (#8622): the launch's keeper is still connected and was never asked to end (by a person's end or a refresh), so a refresh may end and
    // resume it. One that closed since, which forgets its ending mark, or that was asked to end, is not.
    public bool Live(Guid request)
    {
        lock (gate) { return channels.TryGetValue(request, out var channel) && channel.IsOpen && !(ending.TryGetValue(request, out var asked) && ReferenceEquals(channel, asked)); }
    }

    Task<bool> SendAsync(string session, string name, CancellationToken ct) =>
        launchOf(session) is { } request ? SendAsync(request, name, ct) : Task.FromResult(false);

    static object Refused(string reason, string message) => new { result = "refused", reason, message };

    async Task<bool> SendAsync(Guid request, string name, CancellationToken ct)
    {
        if (!channels.TryGetValue(request, out var channel) || !channel.IsOpen) { return false; }
        // Marked before the send: a refresh that claims right after a person's end never sees the keeper as not ending. A close forgets it.
        if (name == KeeperServe.End) { lock (gate) { if (channels.TryGetValue(request, out var now) && ReferenceEquals(now, channel)) { ending[request] = channel; } } }
        // The connection can break between the open check and the send; that is the same as no keeper (the stop then terminates it).
        try { await channel.SendEventAsync(name, null, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
        return true;
    }
}
