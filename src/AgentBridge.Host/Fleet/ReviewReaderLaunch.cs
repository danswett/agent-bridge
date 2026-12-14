namespace AgentBridge.Host.Fleet;

// review-records.md S4b-3 (Eng ruling Dec 14, option A): how ReviewReaders starts a reader. The host's own principal, with no credential,
// through the same ungranted fleet path an agent's launch takes (AgentPipeLaunch.LaunchReviewerAsync): its admission, kill switch,
// agent launch switch, approved workspace and request store, so the idle-reviewer end covers the reader. Only ReviewReaders calls it,
// only for a family its coordinator has just claimed, and only while that coordinator still holds this host's chief seat, checked
// before the launch and again at dispatch. It starts only a reviewer, only with a review.models model, only in review.workspace, at
// most PerHour times an hour; a start counts for the hour and then for as long as its reader still runs (Eng, Dec 14).
// The idle end skips a reader stuck on a tool approval, so each reader also has a hard limit (RunAsync): at the host's start and every
// Retry, each start Longest old whose reader still runs is ended through end (an untyped, audited stop of that request's own process),
// and tried again next round until it has gone. The starts are kept in ledger (one "request unix-ms" line each), so a restart keeps
// both caps and every limit; one that cannot be read or written starts no reader. readerOf: the live session that request's launch
// binds now (a late registration too), else null; it throws InvalidOperationException while that is unknown, and the start is kept.
public sealed class ReviewReaderLaunch(Func<FleetLaunchInput, Func<string?>, Task<FleetLaunchReceipt>> launch,
    Func<Guid, DateTimeOffset, CancellationToken, Task<string?>> registered, Func<string?> chief, string workspace,
    IReadOnlyDictionary<string, string> models, TimeProvider? time = null, Action<string>? log = null,
    string? ledger = null, Func<Guid, string?>? readerOf = null, Func<Guid, string, CancellationToken, Task<bool>>? end = null)
{
    // The subject's session name. A ':' is in no agent session's id, so no agent's principal is this one.
    public const string Session = "host:review-reader";
    public const string LedgerFile = "review-readers.txt";
    public const int PerHour = 16;
    // A start not yet registered is waited for this long, the window a handover is tried in.
    public static readonly TimeSpan Registration = ReviewReaders.HandoverWindow;
    public static readonly TimeSpan Longest = ReviewReaders.Longest, Retry = ReviewReaders.Renewal;
    // A start with no session yet counts as running this long (LaunchProvenance.FleetReservationLifetime: a folder-trust question
    // may hold its registration for 30 minutes).
    static readonly TimeSpan Unregistered = TimeSpan.FromMinutes(40);
    const int MaxLedgerBytes = 64 * 1024;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly record struct Start(Guid Request, DateTimeOffset At);
    readonly Lock gate = new();
    readonly List<Start>? recent = Load(ledger, log);

    public async Task<string?> LaunchAsync(ReviewReaders.Launch reader, CancellationToken ct)
    {
        string? Holds() => chief() is { } held && held == reader.Coordinator ? null : "policy";
        if (Holds() is not null || !models.TryGetValue(reader.Family, out var model) || model != reader.Model)
        { log?.Invoke($"review readers: {reader.Family} reader not started (the coordinator no longer holds the chief seat, or the model is not review.models')"); return null; }
        var request = Guid.NewGuid();
        if (!Take(request)) { log?.Invoke($"review readers: {reader.Family} reader not started ({PerHour} started in the last hour, {ReviewReaders.MaxReaders} still running, or the reader ledger is unusable)"); return null; }
        var receipt = await launch(new(1, request, Guid.Empty, Name(reader), workspace, "copilot", Model: model, Prompt: reader.Prompt,
            DisplayRole: "reviewer", EndWhenIdle: true), Holds);
        if (receipt is { Registered: true, Result.Session: { } session }) { return session; }
        // Not yet registered: it may still start, so its own request record is watched for the session it registers.
        if (receipt.Result.Outcome == AgentBridge.Protocol.LaunchOutcome.Unconfirmed && receipt.Reason != "audit-unavailable")
        { return await registered(request, clock.GetUtcNow() + Registration, ct); }
        log?.Invoke($"review readers: {reader.Family} reader not started ({receipt.Reason ?? receipt.Result.Outcome.ToString()})");
        return null;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (end is null || readerOf is null) { return; }
        try
        {
            while (true)
            {
                await SweepAsync(ct);
                await Task.Delay(Retry, clock, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        Start[] due;
        lock (gate)
        {
            if (recent is null) { return; }
            var now = clock.GetUtcNow();
            if (Prune(now)) { Save(); }
            due = [.. recent.Where(s => now - s.At >= Longest)];
        }
        foreach (var start in due)
        {
            try
            {
                if (readerOf!(start.Request) is { } session && !await end!(start.Request, session, ct))
                { log?.Invoke($"review readers: reader {session[..Math.Min(8, session.Length)]} not yet ended at its limit; tried again in {Retry.TotalMinutes:0} minutes"); }
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            { log?.Invoke($"review readers: a reader past its limit was not ended this round ({e.GetType().Name})"); }
        }
    }

    bool Take(Guid request)
    {
        lock (gate)
        {
            if (recent is null) { return false; }
            var now = clock.GetUtcNow();
            Prune(now);
            if (recent.Count >= PerHour || readerOf is not null && recent.Count(s => now - s.At < Unregistered || Running(s) != false) >= ReviewReaders.MaxReaders)
            { return false; }
            recent.Add(new(request, now));
            if (Save()) { return true; }
            recent.RemoveAt(recent.Count - 1);
            return false;
        }
    }

    // A start leaves the ledger once it is an hour old and its reader is known to have gone.
    bool Prune(DateTimeOffset now) => recent!.RemoveAll(s => now - s.At >= TimeSpan.FromHours(1) && Running(s) == false) > 0;

    // Null while unknown.
    bool? Running(Start start)
    {
        try { return readerOf?.Invoke(start.Request) is not null; }
        catch (InvalidOperationException) { return null; }
    }

    static List<Start>? Load(string? ledger, Action<string>? log)
    {
        if (ledger is null) { return []; }
        try
        {
            var info = new FileInfo(ledger);
            if (!info.Exists) { return []; }
            if (info.Length > MaxLedgerBytes) { throw new InvalidDataException(); }
            var starts = new List<Start>();
            foreach (var line in File.ReadAllLines(ledger))
            {
                if (line.Split(' ') is not [var id, var ms] || !Guid.TryParseExact(id, "D", out var request) || !long.TryParse(ms, out var at))
                { throw new InvalidDataException(); }
                starts.Add(new(request, DateTimeOffset.FromUnixTimeMilliseconds(at)));
            }
            return starts;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentOutOfRangeException)
        {
            log?.Invoke($"review readers: {LedgerFile} could not be read ({e.GetType().Name}); it is kept as found and no reader is started");
            return null;
        }
    }

    bool Save()
    {
        if (ledger is null) { return true; }
        var scratch = ledger + ".tmp";
        try
        {
            File.WriteAllLines(scratch, recent!.Select(s => $"{s.Request:D} {s.At.ToUnixTimeMilliseconds()}"));
            File.Move(scratch, ledger, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"review readers: {LedgerFile} could not be written ({e.GetType().Name})");
            return false;
        }
    }

    // A fleet name: 1 to 64 of A-Za-z0-9 space _.+()-, from the validated family, number and head only.
    internal static string Name(ReviewReaders.Launch reader) => $"review-{reader.Family}-{reader.Pr}-{reader.Head[..12]}";
}
