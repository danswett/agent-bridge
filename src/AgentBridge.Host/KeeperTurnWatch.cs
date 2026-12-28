using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Keeper-turn-never-ends, host side (Chief S54 (b)): a keeper reporting a turn open while the host's own reading of its runtime has been idle,
// nothing running or asked, for After is suspended alone, ended, and resumed by a new keeper, as after an update. Once per turn; never logs
// words from the session.
public sealed class KeeperTurnWatch
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(10);

    readonly Func<IEnumerable<Session>> sessions;
    readonly Func<string, DateTimeOffset, (string Keeper, string Turn, DateTimeOffset Since)?> turnOf;
    readonly Func<string, (string Keeper, string Turn, DateTimeOffset Since), CancellationToken, Task<string?>> recover;
    readonly Func<DateTimeOffset> clock;
    readonly Action<string> log;
    readonly TimeSpan after;
    readonly Lock gate = new();
    // Turns tried, by session (keeper, id, start: ids restart per keeper, Eng R5), kept while the session is listed (#8458 review), the last
    // Tried; recent: when each session was recovered, for the cap.
    readonly Dictionary<string, List<(string Keeper, string Turn, DateTimeOffset Since)>> tried = new(StringComparer.Ordinal);
    const int Tried = 8;
    readonly Dictionary<string, List<DateTimeOffset>> recent = new(StringComparer.Ordinal);
    readonly HashSet<string> capped = new(StringComparer.Ordinal);

    // Fable's read of #8458: a session recovered Cap times within CapWindow is left alone (logged once) until the window allows another.
    public const int Cap = 3;
    public static readonly TimeSpan CapWindow = TimeSpan.FromHours(1);

    // turnOf: the keeper's open turn as last reported (KeeperChannels.TurnOf); recover: suspends that turn's keeper and resumes the session,
    // null once resumed, else why not.
    public KeeperTurnWatch(Func<IEnumerable<Session>> sessions, Func<string, DateTimeOffset, (string Keeper, string Turn, DateTimeOffset Since)?> turnOf,
        Func<string, (string Keeper, string Turn, DateTimeOffset Since), CancellationToken, Task<string?>> recover, Func<DateTimeOffset>? clock = null, Action<string>? log = null, TimeSpan? after = null)
    {
        this.sessions = sessions;
        this.turnOf = turnOf;
        this.recover = recover;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.log = log ?? (_ => { });
        this.after = after ?? After;
    }

    // Stuck: idle by DeafPolicy for at least after, on positive evidence only (Fable): an idle transition dated after the turn began. A reading
    // absent, behind or not understood is dated before it, so a healthy long turn is left alone.
    public static bool Stuck(Session s, DateTimeOffset since, DateTimeOffset now, TimeSpan after) =>
        DeafPolicy.Unsafe(s) is null && s.StatusSince > since && now - s.StatusSince >= after;

    // Fable's read of #8458: current only if the transcript's size now is what the host's last complete pass consumed (Q8 P1-1) and still ends
    // in the bytes it read; else the turn is left alone.
    public static bool Current(long? read, string? transcript, byte[]? anchor)
    {
        if (read is null || string.IsNullOrWhiteSpace(transcript)) { return false; }
        try
        {
            using var stream = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != read) { return false; }
            if (anchor is not { Length: > 0 }) { return true; }
            if (read < anchor.Length) { return false; }
            stream.Position = read.Value - anchor.Length;
            var now = new byte[anchor.Length];
            stream.ReadExactly(now);
            return now.AsSpan().SequenceEqual(anchor);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    // Each recovery runs on its own: one waiting out a keeper slow to exit never holds up another session's.
    public Task SweepAsync(CancellationToken ct)
    {
        if (ReadOnly?.Invoke() is not null) { return Task.CompletedTask; }
        var now = clock();
        var listed = sessions().ToList();
        lock (gate)
        {
            var ids = listed.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in tried.Keys.Where(k => !ids.Contains(k)).ToList()) { tried.Remove(gone); }
        }
        foreach (var s in listed)
        {
            if (turnOf(s.Id, now) is not { } turn || !Stuck(s, turn.Since, now, after)) { continue; }
            lock (gate)
            {
                var was = tried.TryGetValue(s.Id, out var list) ? list : tried[s.Id] = [];
                if (was.Contains(turn)) { continue; }
                var times = recent.TryGetValue(s.Id, out var t) ? t : recent[s.Id] = [];
                times.RemoveAll(at => now - at >= CapWindow);
                if (times.Count >= Cap)
                {
                    if (capped.Add(s.Id)) { log($"[keeper-turn] {Short(s.Id)} turn {turn.Turn} stuck, but its session was recovered {Cap} times within {CapWindow.TotalMinutes:0} min; left alone"); }
                    continue;
                }
                capped.Remove(s.Id);
                times.Add(now);
                was.Add(turn);
                if (was.Count > Tried) { was.RemoveAt(0); }
            }
            log($"[keeper-turn] {Short(s.Id)} turn {turn.Turn} stuck: open since {turn.Since.UtcDateTime:HH:mm:ss}Z, runtime idle since {s.StatusSince.UtcDateTime:HH:mm:ss}Z; resuming it under a new keeper");
            _ = RecoverAsync(s.Id, turn, now, ct);
        }
        return Task.CompletedTask;
    }

    // Eng R5: a recovery that could not end its turn (RetryPrefix) is tried again after EndBackoff, outside the cap.
    public IReadOnlyList<TimeSpan> EndBackoff { get; init; } = Backoff;
    // Why the host serves read-only now (ServeReadOnly), if it does.
    public Func<string?>? ReadOnly { get; init; }
    readonly Dictionary<string, int> endFailures = new(StringComparer.Ordinal);

    async Task RecoverAsync(string session, (string Keeper, string Turn, DateTimeOffset Since) turn, DateTimeOffset at, CancellationToken ct)
    {
        string? failed;
        try { failed = await recover(session, turn, ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is not OutOfMemoryException) { failed = e.GetType().Name; }
        if (failed is not null && failed.StartsWith(HeadlessStart.RetryPrefix, StringComparison.Ordinal))
        {
            int n;
            lock (gate) { n = endFailures[session] = endFailures.GetValueOrDefault(session) + 1; }
            var wait = EndBackoff[Math.Min(n - 1, EndBackoff.Count - 1)];
            log($"[keeper-turn] {Short(session)} turn {turn.Turn} not ended: {failed[HeadlessStart.RetryPrefix.Length..]}; trying again in {wait.TotalMinutes:0.#} min");
            try { await Task.Delay(wait, ct); }
            catch (OperationCanceledException) { return; }
            lock (gate)
            {
                if (tried.TryGetValue(session, out var was)) { was.Remove(turn); }
                if (recent.TryGetValue(session, out var times)) { times.Remove(at); }
            }
            return;
        }
        lock (gate) { endFailures.Remove(session); }
        log(failed is null ? $"[keeper-turn] {Short(session)} resumed after its turn never ended" : $"[keeper-turn] {Short(session)} not resumed: {failed}");
    }

    public async Task RunAsync(TimeSpan every, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await SweepAsync(ct); }
                catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException)) { log($"[keeper-turn] sweep failed: {e.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    static string Short(string id) => id.Length > 8 ? id[..8] : id;

    // A stuck turn whose keeper could not be asked to end is tried again after each wait, the last repeated.
    public static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(15)];
}
