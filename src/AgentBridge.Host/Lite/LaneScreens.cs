using System.Collections.Concurrent;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// What the lane knows of a session's screen: a bounded-age snapshot, because the scheduler asks for it under
// its own lock and must not read a console there. RefreshAsync reads the screen (a pump calls it before it asks
// the scheduler to deliver); Get answers from the last read, or "unknown" (null, null) when there is none, the
// read failed, or it is older than MaxAge. Age is measured on the monotonic TimeProvider clock, so a wall-clock
// step cannot make an old snapshot fresh. Unknown never admits a delivery.
internal sealed class LaneScreens
{
    public static readonly TimeSpan MaxAge = RosterScreenProof.MaxAge;
    // Unchanged readings wake the fleet row at most this often; the pump re-reads at most 2 s apart while mail waits.
    static readonly TimeSpan ObservedEvery = TimeSpan.FromSeconds(1);

    readonly Func<string, CancellationToken, Task<(bool? Idle, bool? Empty)>> read;
    readonly TimeProvider time;
    readonly TimeSpan maxAge;
    readonly ConcurrentDictionary<string, Snapshot> snapshots = new(StringComparer.Ordinal);

    sealed record Snapshot(bool? Idle, bool? Empty, long At, long Signaled, DateTimeOffset Seen, SessionProcess? Process);
    internal Func<string, AgentKind> Adapter { get; init; } = _ => AgentKind.Copilot;
    internal Func<string, SessionProcess?> Process { get; init; } = _ => null;

    public Func<string, string?> TargetFailure { get; init; } = _ => null;
    // Raised after a read whose reading changed, or whose last wake is a second old, so the fleet row keeps fresh proof.
    public event Action? Observed;

    public LaneScreens(Func<string, CancellationToken, Task<(bool? Idle, bool? Empty)>> read, TimeProvider time, TimeSpan? maxAge = null)
    {
        this.read = read;
        this.time = time;
        this.maxAge = maxAge ?? MaxAge;
    }

    public static LaneScreens Create(ISessionSource source, IConsoleInjector injector, TimeProvider time, Action<string>? log = null,
        Func<SessionProcess, bool>? processEnded = null, ComposerSamples? samples = null)
    {
        var diagnostics = new SubmitDeferralLog(time, log ?? (_ => { }));
        string? Failure(string session)
        {
            if (source.Held is not null || source.StopSafetyGeneration is not { } generation) { return null; }
            var revision = source.Revision;
            var found = source.GetForDelivery(session);
            var process = source.ProcessOf(session);
            // A failed tracker update can leave the committed PID and binding inconsistent even after a stable pass.
            var cause = found is null ? "targetEnded" :
                process is not { Id: > 0 } || found.ProcessId != process.Id ? null :
                process.StartedAt is not null && processEnded?.Invoke(process) == true ? "targetEnded" : null;
            // GuardForm can lag Tracker.Discovered even without a Revision change; only a completed stable pass is evidence.
            return source.Held is null && source.Revision == revision && source.StopSafetyGeneration == generation ? cause : null;
        }
        return new(async (session, cancellation) =>
        {
            var value = Failure(session) is { } cause ? (Idle: (bool?)null, Empty: (bool?)null, Footer: cause) :
                await ReadAsync(source, injector, session, cancellation, samples);
            diagnostics.Note(session, value.Idle, value.Empty, value.Footer);
            return (value.Idle, value.Empty);
        }, time) { Adapter = id => source.GetForDelivery(id)?.Agent ?? AgentKind.Unknown, Process = source.ProcessOf, TargetFailure = Failure };
    }

    // The snapshot is dated when its read began, so it is never younger than what it saw. A read that fails
    // leaves "unknown"; a cancelled one leaves the earlier snapshot to age out.
    public async Task RefreshAsync(string session, CancellationToken cancellationToken = default)
    {
        var at = time.GetTimestamp();
        var seen = time.GetUtcNow();
        var process = Process(session);
        (bool? Idle, bool? Empty) value;
        try { value = await read(session, cancellationToken); }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { value = (null, null); }
        if (Process(session) != process) { value = (null, null); }
        var stored = snapshots.AddOrUpdate(session, new Snapshot(value.Idle, value.Empty, at, at, seen, process), (_, old) => old.At > at ? old
            : new Snapshot(value.Idle, value.Empty, at, old.Process == process && (old.Idle, old.Empty) == value && time.GetElapsedTime(old.Signaled, at) < ObservedEvery ? old.Signaled : at, seen, process));
        if (stored.At == at && stored.Signaled == at) { Observed?.Invoke(); }
    }

    public (bool? Idle, bool? Empty) Get(string session)
    {
        if (!snapshots.TryGetValue(session, out var snapshot)) { return (null, null); }
        var age = time.GetElapsedTime(snapshot.At);
        return age >= TimeSpan.Zero && age <= maxAge ? (snapshot.Idle, snapshot.Empty) : (null, null);
    }

    // What Get answers, dated by the wall time its read began (kept, never redated by a later clock step); null when Get would answer unknown.
    public RosterScreenProof? Proof(string session, SessionProcess? process)
    {
        if (process is not { Id: > 0, StartedAt: not null } || !snapshots.TryGetValue(session, out var snapshot)
            || snapshot.Process != process || Process(session) != process || snapshot is { Idle: null, Empty: null }) { return null; }
        var age = time.GetElapsedTime(snapshot.At);
        return age >= TimeSpan.Zero && age <= maxAge ? new(snapshot.Idle, snapshot.Empty, snapshot.Seen) : null;
    }

    static async Task<(bool? Idle, bool? Empty, string Footer)> ReadAsync(ISessionSource source, IConsoleInjector injector, string session, CancellationToken cancellationToken,
        ComposerSamples? samples = null)
    {
        if (source.GetForDelivery(session) is not { } found || source.ProcessOf(session) is not { } process) { return (null, null, "unknown"); }
        ConsoleScreen screen;
        try { screen = await injector.ReadScreenAsync(process.Id, cancellationToken); }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return (null, null, $"unreadable error={e.GetType().Name}"); }
        if (screen.Rows is not { } rows) { return (null, null, "unreadable" + Problem(screen.Problem)); }
        var readings = SubmitGuard.Read(found, rows, screen.Cursor);
        var footer = found.Agent == AgentKind.Copilot ? CopilotFooter(rows) : "unknown";
        // #6307 requirement 3: a Copilot box the host could not check keeps a redacted sample; a box read as a draft, shell or vim does not.
        // A box read empty under the idle footer while it drew something keeps one too, so the CLI's hint can be checked later.
        if (samples is not null && found.Agent == AgentKind.Copilot && SubmitGuard.ReadCopilot(rows) is { Box: null, Seen: false } or { Box.Content.Length: 0, State.Content.Length: > 0 })
        { samples.Note(found.Id, rows, footer); }
        return (readings.Idle, readings.Empty, footer);
    }

    // #6307: an idle box with an unknown footer names which row kept it from reading as Copilot's own.
    internal static string CopilotFooter(IReadOnlyList<string> rows) => SubmitGuard.ReadCopilot(rows) is var screen
        && screen.State is { Main: false } state ? $"unknown anchor={CopilotInputBoxReader.Unanchored(rows, state)}" : screen.Footer;

    // Chief S54: a console read that failed outright has no rows to sample, so its cause is the evidence. Like the rest of the
    // deferral line it is a closed reading: the injector's problem is named by its kind and error number, never its words.
    static readonly (string Sign, string Kind)[] Problems =
    [
        ("inputOwner = inbox", "inbox-owned"), ("injector could not start", "injector-not-started"), ("injector is missing", "injector-missing"),
        ("garbled", "garbled"), ("stopped responding", "injector-timeout"), ("stopped before reading", "injector-exited"),
        ("administrator", "elevated"), ("no console", "no-console"), ("reach the session's console", "attach-failed"),
        ("console input", "input-failed"), ("cannot read", "unsupported"), ("screen changed", "screen-changed"), ("read the session's screen", "screen-failed"),
    ];
    internal static string Problem(string? problem)
    {
        if (string.IsNullOrWhiteSpace(problem)) { return " problem=other"; }
        var kind = Problems.FirstOrDefault(p => problem.Contains(p.Sign, StringComparison.Ordinal)).Kind ?? "other";
        var at = problem.IndexOf("(error ", StringComparison.Ordinal);
        var code = at < 0 ? "" : string.Concat(problem.Skip(at + 7).TakeWhile(char.IsAsciiDigit).Take(10));
        return $" problem={kind}{(code.Length > 0 ? $" code={code}" : "")}";
    }

    // Unsafe/unreadable is unknown, never evidence of a person's draft.
    internal static (bool? Idle, bool? Empty) Map(Session session, IReadOnlyList<string> rows)
    {
        return SubmitGuard.Read(session, rows);
    }
}
