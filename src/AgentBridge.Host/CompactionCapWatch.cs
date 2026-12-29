using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #10391 S1: the host, not the agent, watches the compaction cap. Past it, a session's memory of its own task is mostly
// summaries of summaries; the fleet rule asks each session to hand over at 15, and sessions went past it unseen. The count is
// the transcript's own (Activity.Compactions, re-derived after a restart); what the host saw and did is kept here, written
// before anything is shown or done, so a restart neither forgets a session nor acts on it twice.
internal sealed class CompactionCapWatch(string path, TimeProvider time, Action<string>? log = null)
{
    public const int Cap = 15;
    public const string FileName = "compaction-cap.json";
    public const string Reached = "reached";
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    // A session gone this long is pruned; a live one never is, however old its entry.
    static readonly TimeSpan Kept = TimeSpan.FromDays(30);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly object gate = new();
    Dictionary<string, Seen>? seen;
    bool tried, unreadableSaid;

    public Func<string, Task>? Changed { get; set; }

    // S2a: what the host then does, each step recorded after it is done (reached -> told -> alerted | alert-unrouted), so a restart
    // repeats at most the last step: a duplicate beats a loss. Only an agent-driven session is told; a person's is never typed into.
    // The alert goes to the sessions on this host that hold the roles agents.compactionCapAlert lists, and a role held on no session
    // here goes through Remote to its seat on another host (S2b, #10434).
    public const string Told = "told", Alerted = "alerted", AlertUnrouted = "alert-unrouted";
    internal static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(5);
    // Host mail (sender agent-bridge-host, never the owner) to a local session; true once it is taken. Null until the host can mail: nothing moves.
    public Func<string, string, Task<bool>>? Send { get; set; }
    public Func<IReadOnlyList<string>>? AlertRoles { get; set; }
    // The live local sessions holding a role; none when no session here does.
    public Func<string, IReadOnlyList<string>>? Seats { get; set; }
    // S2b (#10434): a role no live session here holds is alerted through its relay seat, wherever its holder runs: (role, capped
    // session, text) -> Taken true when that host took it, false when it did not (tried again), null when the role has no holder to
    // send to (unrouted); Why says what happened.
    public Func<string, string, string, Task<(bool? Taken, string Why)>>? Remote { get; set; }
    // #10484: false while the host is still wiring Send and Remote at startup; a sweep then records the cap but neither tells nor
    // alerts, since an alert routed before Remote is wired would be marked unrouted for good.
    public bool Ready { get; set; } = true;
    // Remote's answer for one send (#10507). A busy inbox took nothing, so it is tried again, as is Unconfirmed (a duplicate beats a loss).
    // Any other pending is held, by this host's outbox or by the other host's lane, and is taken: each retry has a new request id, so
    // retrying a held alert would deliver one copy per retry.
    internal static (bool? Taken, string Why) RemoteTaken(AgentBridge.Host.Lite.LiteOutcome sent) =>
        sent.Kind is AgentBridge.Host.Lite.LiteKind.Delivered or AgentBridge.Host.Lite.LiteKind.Queued
            || sent.Kind == AgentBridge.Host.Lite.LiteKind.Pending && !AgentBridge.Host.Lite.LiteDeliver.NothingTaken(sent)
            ? (true, "") : (false, $"{sent.Kind.ToString().ToLowerInvariant()}{(sent.Code is { } code ? $": {code}" : "")}");
    readonly Dictionary<string, DateTimeOffset> retryAt = [];
    readonly HashSet<string> failSaid = [];
    // Who already took an alert still being retried (capped id, lead or role), so a retry goes only to the rest; memory only: a restart
    // may repeat it once.
    readonly HashSet<(string Capped, string To)> took = [];

    // Read on each commit of each session: from memory, the file read once.
    public CompactionCap? Get(string id)
    {
        lock (gate)
        {
            if (!tried) { Load(); }
            return seen?.GetValueOrDefault(id) is { } s ? new(s.Count, Cap, s.Action, s.At) { Told = s.Told } : null;
        }
    }

    // Only a session the source lists and is not ending is acted on: a session first seen past the cap as it ends (as at a deploy)
    // is never flagged. One the host already recorded is not recorded again, only its count moved on.
    public async Task SweepAsync(IReadOnlyList<Session> sessions)
    {
        List<(string Id, int Count)> moved = [];
        lock (gate)
        {
            if (seen is null && !Load()) { return; }
            var next = new Dictionary<string, Seen>(seen!, StringComparer.Ordinal);
            var now = time.GetUtcNow();
            var touched = false;
            foreach (var s in sessions)
            {
                // Seen listed, dated at most daily: a session is pruned only once it has been gone Kept, never for how long it has been capped.
                if (next.TryGetValue(s.Id, out var listed) && now - (listed.LastSeen ?? listed.At) >= TimeSpan.FromDays(1)) { next[s.Id] = listed with { LastSeen = now }; touched = true; }
                if (s.Status == SessionStatus.Ending || s.Activity.Compactions is not { } count || count < Cap) { continue; }
                if (next.TryGetValue(s.Id, out var was) && count <= was.Count) { continue; }
                next[s.Id] = was is null ? new(count, Reached, now) { LastSeen = now } : was with { Count = count };
                moved.Add((s.Id, count));
            }
            var live = sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var pruned = next.Keys.Where(id => !live.Contains(id) && (next[id].LastSeen ?? next[id].At) < now - Kept).ToList();
            pruned.ForEach(id => next.Remove(id));
            if ((moved.Count > 0 || pruned.Count > 0 || touched) && Save(next)) { seen = next; }
            else { moved.Clear(); }
        }
        foreach (var (id, count) in moved)
        {
            log?.Invoke($"compaction cap: session {id} at {count} compactions (cap {Cap})");
            try { if (Changed is { } changed) { await changed(id).ConfigureAwait(false); } }
            catch (Exception e) { log?.Invoke($"compaction cap: showing {id} failed: {e.GetType().Name}"); }
        }
        await StepAsync(sessions).ConfigureAwait(false);
    }

    // Only a session listed now and not ending is told or alerted about; one that ended first is left as it was. A cap never stalls
    // silently (Eng R8): a tell not taken still alerts the lead, saying so, and is tried again until it lands (Told false, then true).
    async Task StepAsync(IReadOnlyList<Session> sessions)
    {
        if (Send is not { } send || !Ready) { return; }
        var now = time.GetUtcNow();
        List<(Session Session, Seen Entry)> due;
        lock (gate)
        {
            if (seen is null) { return; }
            due = [.. sessions.Where(s => s.Status != SessionStatus.Ending && (!retryAt.TryGetValue(s.Id, out var at) || now >= at))
                .Select(s => (s, seen.GetValueOrDefault(s.Id)!)).Where(d => d.Item2 is { Action: Reached or Told } or { Told: false })];
        }
        foreach (var (session, entry) in due)
        {
            var id = session.Id;
            // What the ledger holds wins over the driver now (a person's reply resets it); a tell is only tried while an agent drives.
            bool? told = entry.Told ?? (entry.Action == Told ? true : session.Driver == DriverKind.Agent ? false : null);
            var retry = false;
            if (told == false && session.Driver == DriverKind.Agent)
            {
                told = await MailAsync(send, id, id, $"agent-bridge-host: this session has reached {entry.Count} compactions (the cap is {Cap}). Write your handover now, send it to your lead, and stop: past the cap your memory of the task is mostly summaries of summaries.");
                retry = told == false;
                if (told == true && !await MarkAsync(id, entry.Action == Reached ? Told : entry.Action, true)) { retry = true; }
            }
            if (entry.Action is Reached or Told && !await AlertAsync(send, id, entry.Count, told)) { retry = true; }
            if (retry) { retryAt[id] = now + RetryEvery; } else { retryAt.Remove(id); }
        }
    }

    async Task<bool> AlertAsync(Func<string, string, Task<bool>> send, string id, int count, bool? told)
    {
        var listed = AlertRoles?.Invoke() ?? [];
        List<string> unrouted = [];
        List<string> leads = [];
        foreach (var role in listed)
        {
            var held = (Seats?.Invoke(role) ?? []).Where(lead => lead != id).ToList();
            if (held.Count == 0) { unrouted.Add(role); }
            leads.AddRange(held.Where(lead => !leads.Contains(lead)));
        }
        var text = $"agent-bridge-host: session {id} reached {count} compactions (the cap is {Cap}); " + told switch
        {
            true => "it was told to write its handover and stop. Relaunch it from that handover.",
            false => "it could not be told to hand over yet; the host is still trying.",
            null => "it is not driven by an agent, so it was flagged and not told.",
        };
        var all = true;
        foreach (var lead in leads.Where(lead => !took.Contains((id, lead))))
        {
            if (await MailAsync(send, id, lead, text)) { took.Add((id, lead)); } else { all = false; }
        }
        List<string> said = [.. unrouted.Select(role => $"compaction cap: no local seat for role {role}; it was not alerted about {id}")];
        var routed = leads.Count > 0;
        if (Remote is { } remote)
        {
            said.Clear();
            foreach (var role in unrouted)
            {
                if (took.Contains((id, "role:" + role))) { routed = true; continue; }
                (bool? Taken, string Why) answer;
                try { answer = await remote(role, id, text).ConfigureAwait(false); }
                catch (Exception e) { answer = (false, e.GetType().Name); }
                if (answer.Taken is null) { said.Add($"compaction cap: no seat holder for role {role} here or on another host ({answer.Why}); it was not alerted about {id}"); continue; }
                routed = true;
                if (answer.Taken == true) { took.Add((id, "role:" + role)); }
                else
                {
                    all = false;
                    if (failSaid.Add(id)) { log?.Invoke($"compaction cap: alert to role {role} about {id} was not taken ({answer.Why}); tried again every {RetryEvery.TotalMinutes:0} min"); }
                }
            }
        }
        if (!all || !await MarkAsync(id, routed ? Alerted : AlertUnrouted, told)) { return false; }
        took.RemoveWhere(t => t.Capped == id);
        if (listed.Count == 0) { log?.Invoke($"compaction cap: agents.compactionCapAlert is unset; nobody was alerted about {id}"); }
        said.ForEach(line => log?.Invoke(line));
        return true;
    }
    async Task<bool> MailAsync(Func<string, string, Task<bool>> send, string capped, string to, string text)
    {
        bool taken;
        try { taken = await send(to, text).ConfigureAwait(false); }
        catch (Exception e) { log?.Invoke($"compaction cap: mail to {to} failed: {e.GetType().Name}"); taken = false; }
        // Said once per capped session, not at each retry.
        if (!taken && failSaid.Add(capped)) { log?.Invoke($"compaction cap: mail to {to} about {capped} was not taken; tried again every {RetryEvery.TotalMinutes:0} min"); }
        return taken;
    }

    async Task<bool> MarkAsync(string id, string action, bool? told)
    {
        lock (gate)
        {
            if (seen?.GetValueOrDefault(id) is not { } was) { return false; }
            var next = new Dictionary<string, Seen>(seen, StringComparer.Ordinal) { [id] = was with { Action = action, Told = told } };
            if (!Save(next)) { return false; }
            seen = next;
        }
        log?.Invoke($"compaction cap: session {id} {action}{(told == false ? " (not yet told)" : "")}");
        try { if (Changed is { } changed) { await changed(id).ConfigureAwait(false); } }
        catch (Exception e) { log?.Invoke($"compaction cap: showing {id} failed: {e.GetType().Name}"); }
        return true;
    }

    public async Task RunAsync(Func<IReadOnlyList<Session>> sessions, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Every, time);
        try
        {
            do
            {
                try { await SweepAsync(sessions()).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"compaction cap sweep failed: {e.GetType().Name}"); }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    // An unreadable ledger acts on nothing (it may hold what was already done) and is said once, not each minute; it is never overwritten.
    bool Load()
    {
        tried = true;
        try
        {
            seen = !File.Exists(path) ? new(StringComparer.Ordinal)
                : JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json) is { Version: 1, Sessions: { } all }
                    ? new(all, StringComparer.Ordinal) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { seen = null; }
        if (seen is null && !unreadableSaid) { unreadableSaid = true; log?.Invoke($"compaction cap: {FileName} cannot be read; no session is flagged until it can"); }
        if (seen is not null) { unreadableSaid = false; }
        return seen is not null;
    }

    bool Save(Dictionary<string, Seen> all)
    {
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Document(1, all), Json));
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"compaction cap: {FileName} cannot be written ({e.GetType().Name}); nothing is flagged");
            return false;
        }
    }

    sealed record Seen(int Count, string Action, DateTimeOffset At)
    {
        public DateTimeOffset? LastSeen { get; init; }
        public bool? Told { get; init; }
    }
    sealed record Document(int Version, Dictionary<string, Seen>? Sessions);
}
