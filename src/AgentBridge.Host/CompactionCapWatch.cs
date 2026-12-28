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

    // Read on each commit of each session: from memory, the file read once.
    public CompactionCap? Get(string id)
    {
        lock (gate)
        {
            if (!tried) { Load(); }
            return seen?.GetValueOrDefault(id) is { } s ? new(s.Count, Cap, s.Action, s.At) : null;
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
            if (moved.Count == 0 && pruned.Count == 0 && !touched) { return; }
            if (!Save(next)) { return; }
            seen = next;
        }
        foreach (var (id, count) in moved)
        {
            log?.Invoke($"compaction cap: session {id} at {count} compactions (cap {Cap})");
            try { if (Changed is { } changed) { await changed(id).ConfigureAwait(false); } }
            catch (Exception e) { log?.Invoke($"compaction cap: showing {id} failed: {e.GetType().Name}"); }
        }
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
    }
    sealed record Document(int Version, Dictionary<string, Seen>? Sessions);
}
