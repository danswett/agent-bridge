using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Keeper-turn-never-ends, host side (notes fable/FABLE-KEEPER-TURN-NEVER-ENDS.txt and FABLE-KEEPERS-AND-HOST-RESTARTS-DEC18.txt, Chief S54's
// order (b)): a keeper is never replaced by an update, so one already running never takes a keeper-side fix. The host therefore watches for a
// keeper still reporting a turn open while its own reading of the session's runtime has been idle, with nothing running and nothing asked,
// for After. Such a session is suspended alone, its keeper ended, and a new keeper resumes it, as after an update; what the old keeper held
// behind the turn is withdrawn as proven no-effect and dispatched again. Once for each turn. Never logs words from the session.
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
    // The turns a recovery was started for, by session: tried once each, never again. A turn is its keeper instance, its id and when it
    // began, since ids restart in every keeper (Eng R5). Kept while the session is listed, whatever its keeper reports meanwhile (#8458 review:
    // a report missing for one sweep never makes a turn new again), the last Tried per session. recent: when each session was recovered, for the cap.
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

    // Stuck: the runtime idle (DeafPolicy's checks: nothing running, nothing asked) for at least after, on positive evidence only (Fable's read):
    // its own idle transition, dated by its transcript, after the turn began (the keeper's clock, the same machine). A reading that is absent,
    // behind or not understood (a parser's default Idle, events unread, lagging or renamed by a CLI release) is dated before the turn began,
    // and a prompt the runtime read makes it Working: either way a healthy long turn is left alone.
    public static bool Stuck(Session s, DateTimeOffset since, DateTimeOffset now, TimeSpan after) =>
        DeafPolicy.Unsafe(s) is null && s.StatusSince > since && now - s.StatusSince >= after;

    // Fable's read of #8458: the host's reading is current at the moment it acts only if the transcript holds nothing that reading has not seen:
    // its size now is the position the host's last successful, complete pass consumed (read; Q8 P1-1: never a size taken before a read that
    // then failed). One that grew since, a position never consumed, or a transcript that cannot be read now, leaves the turn alone.
    public static bool Current(long? read, string? transcript, byte[]? anchor)
    {
        if (read is null || string.IsNullOrWhiteSpace(transcript)) { return false; }
        try
        {
            // #8458 review: the same size is not enough; the bytes the host last consumed (anchor) still end there, else it was rewritten.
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

    // The fleet row's reading (FleetPublisher keeperStuck), on the publish path: the keeper's last reported open turn, if any, is stuck by the
    // same test. The turn is looked up only for a session already idle for After, and a lookup that fails reads as not stuck.
    public static bool Stuck(Session s, Func<DateTimeOffset?> openSince, DateTimeOffset now)
    {
        if (DeafPolicy.Unsafe(s) is not null || now - s.StatusSince < After) { return false; }
        try { return openSince() is { } since && Stuck(s, since, now, After); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    // Fable's read of #8463 (P2): a stuck session whose launch was suspended has lost its keeper's report, so the fleet row holds its attention
    // here, in memory, until it runs again: through each failed resume and after one refused for good, until the session is resumed or is
    // seen working after it was suspended (a person relaunched it). Forgotten when the host restarts, which resumes suspended launches anyway.
    public sealed class Recoveries
    {
        readonly Lock gate = new();
        readonly Dictionary<string, DateTimeOffset> held = new(StringComparer.Ordinal);

        public void Suspended(string session, DateTimeOffset at) { lock (gate) { held[session] = at; } }

        public void Resumed(string session) { lock (gate) { held.Remove(session); } }

        public bool Holds(Session s)
        {
            lock (gate)
            {
                if (!held.TryGetValue(s.Id, out var at)) { return false; }
                if (s.Status == SessionStatus.Working && s.StatusSince > at) { held.Remove(s.Id); return false; }
                return true;
            }
        }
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

    // Eng R5 (18:53): a recovery that could not end its turn (RetryPrefix: nothing was left suspended) is tried again for that same turn after
    // EndBackoff, the last wait repeated, and does not count against the cap; a recovery that ran resets it.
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

    // A stuck turn's resume that fails is tried again after each wait, the last repeated for as long as it fails (Fable, Eng R5: never a
    // remembered give-up), the launch kept suspended between tries; stalled is told once the backoff is spent, so it stays visible. A refusal
    // that is not a retry (the account, a holder) ends it at once.
    public static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(15)];

    public static async Task<string?> ResumeWithBackoffAsync(string session, Func<bool, CancellationToken, Task<string?>> resume,
        IReadOnlyList<TimeSpan> backoff, Action<string> log, CancellationToken ct, Action<string>? stalled = null)
    {
        for (var i = 0; ; i++)
        {
            string? failed;
            try { failed = await resume(true, ct); }
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException)) { failed = HeadlessStart.RetryPrefix + e.GetType().Name; }
            if (failed is null || !failed.StartsWith(HeadlessStart.RetryPrefix, StringComparison.Ordinal)) { return failed; }
            var why = failed[HeadlessStart.RetryPrefix.Length..];
            var wait = backoff[Math.Min(i, backoff.Count - 1)];
            log($"[keeper-turn] {Short(session)} resume failed ({why}); trying again in {wait.TotalMinutes:0.#} min (try {i + 1})");
            if (i == backoff.Count - 1) { stalled?.Invoke(why); }
            await Task.Delay(wait, ct);
        }
    }
}
