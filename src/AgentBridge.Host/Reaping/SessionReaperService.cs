using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Supervision;

namespace AgentBridge.Host.Reaping;

public sealed record SessionReaperEvidence(ReaperSnapshot Snapshot, IReadOnlyList<string>? StopIntents,
    IReadOnlyList<string>? ObservedStopIntents = null)
{
    // Verified health facts for stale planning; null until a producer proves them.
    internal IReadOnlyList<SessionReaperHealthFact>? Health { get; init; }
}
internal sealed record SessionReaperHealthFact(SessionHealthIdentity Identity, SessionHealthObservation? Observation);
public sealed record SessionReaperStaleIntent(string Session, string State, long Revision, DateTimeOffset EnteredAt,
    string Operation, string Reason)
{
    // notify-session only (#6866 slice 3): the exact lead it would go to, the seat it was resolved through, or why there is none.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Target { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TargetRoleId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Undeliverable { get; init; }
}
public sealed record SessionReaperHealth(string Session, string? State, string Evidence, DateTimeOffset? Since,
    double? SecondsInState, string NextAction);
public sealed record SessionReaperReceipt(int Schema, string Id, string Machine, DateTimeOffset At, string Mode,
    IReadOnlyList<ReaperDecision> Ended, IReadOnlyList<ReaperDecision> Kept, string? Problem = null,
    IReadOnlyList<string>? ObservedStopIntents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SessionReaperStaleIntent>? Stale = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StaleProblem = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SessionReaperHealth>? Health = null);

public sealed class SessionReaperService : IAsyncDisposable
{
    readonly string folder, machine;
    readonly Func<SessionReaperSettings, CancellationToken, Task<SessionReaperEvidence>> read;
    readonly Func<SessionReaperSettings> settings;
    readonly Action<string> log;
    readonly TimeProvider clock;
    readonly CancellationTokenSource stop;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly StaleSessionDryRunPlanner stalePlanner;
    readonly BacklogPolicy backlogPolicy;
    // The one supervisor scheduler: each cycle drives one evidence tick; the gatherer runs no timer of its own.
    readonly SessionEvidenceGatherer health;
    Dictionary<SessionHealthIdentity, SessionHealthObservation?>? facts;
    Task<(SessionReaperSettings Config, SessionReaperEvidence Evidence)>? pendingRead;
    Task? loop;
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    DateTimeOffset? due;
    int started, disposed;
    // Never more often than the former fixed pass; the bound catches what no event reports (config, git and PR state).
    static readonly TimeSpan Floor = TimeSpan.FromMinutes(1), Safety = TimeSpan.FromMinutes(15);
    public event Action<SessionReaperReceipt>? Completed;
    internal Func<IReadOnlyList<string>?>? ReadStopIntents { get; set; }
    internal IDisposable? Subscription { get; set; }
    internal SessionEvidenceSnapshot HealthSnapshot => health.Current;
    internal SupervisorActionAdapter? Actions { get; set; }
    // Null when the session has no delivery lane to measure.
    internal Func<string, DeliveryBacklog?>? ReadBacklog { get; set; }
    // Episodes already told this host run; the notice journal keeps the same answer across restarts.
    readonly HashSet<Guid> noticed = [];
    int filed;

    // A session changed: the next pass runs at the floor rather than waiting for a deadline.
    public void Nudge() => Volatile.Read(ref changed).TrySetResult();
    // Resolves a session's launch lead for its notify-session intent (#6866 slice 3); null: intents name no target.
    internal Func<string, CancellationToken, Task<LeadNoticeRoute?>>? RouteLead { get; set; }

    public SessionReaperService(string folder, string machine, Func<CancellationToken, Task<SessionReaperEvidence>> read,
        Func<SessionReaperSettings> settings, Action<string> log, TimeProvider? time = null, CancellationToken stopping = default)
        : this(folder, machine, (_, ct) => read(ct), settings, log, time, stopping) { }

    internal SessionReaperService(string folder, string machine, Func<SessionReaperSettings, CancellationToken, Task<SessionReaperEvidence>> read,
        Func<SessionReaperSettings> settings, Action<string> log, TimeProvider? time = null, CancellationToken stopping = default)
    {
        this.folder = folder; this.machine = machine; this.read = read; this.settings = settings; this.log = log;
        clock = time ?? TimeProvider.System;
        // The policy threshold is independent of the shared evidence cadence.
        stalePlanner = new(TimeSpan.FromMinutes(15), clock);
        backlogPolicy = new(BacklogPolicySettings.Default, clock);
        health = new(() => facts?.Keys ?? throw new InvalidDataException("health evidence unavailable"),
            (identity, _) => Task.FromResult(facts?.GetValueOrDefault(identity)), TimeSpan.FromSeconds(30), clock);
        stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) == 0) { loop = Task.Run(LoopAsync); }
    }

    public async Task<SessionReaperReceipt?> CycleAsync(CancellationToken ct = default)
    {
        if (!await gate.WaitAsync(0, ct)) { return null; }
        try
        {
            var began = clock.GetTimestamp();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token, timeout.Token);
            var token = limit.Token;
            var receipt = new SessionReaperReceipt(1, Guid.NewGuid().ToString("N"), machine, clock.GetUtcNow(), "dry-run", [], []);
            SessionReaperSettings? retentionSettings = null, loaded = null;
            try
            {
                if (pendingRead is { IsCompleted: false }) { throw new InvalidOperationException("previous read still pending"); }
                pendingRead = Task.Run(async () =>
                {
                    var config = loaded = settings();
                    token.ThrowIfCancellationRequested();
                    var evidence = await read(config, token);
                    token.ThrowIfCancellationRequested();
                    if (ReadStopIntents is { } intents)
                    {
                        var observed = intents();
                        // The audit cannot prove global absence: an unaudited HA action may have preceded a restart.
                        evidence = evidence with { ObservedStopIntents = observed,
                            StopIntents = evidence.StopIntents is { } known && observed is not null
                                ? known.Concat(observed).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : null };
                    }
                    return (config, evidence);
                }, token);
                // A timed-out reader may ignore cancellation; never publish its late result or leave its fault unobserved.
                _ = pendingRead.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var (config, evidence) = await pendingRead.WaitAsync(token);
                retentionSettings = config;
                token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(began) >= TimeSpan.FromMinutes(2)) { throw new TimeoutException(); }
                var snapshot = evidence.Snapshot;
                if (snapshot.Machine != machine) { throw new InvalidDataException("wrong machine"); }
                if (!snapshot.Complete || !SessionReaperPolicy.Fresh(snapshot.At, clock.GetUtcNow()))
                    throw new InvalidDataException("discovery incomplete or stale");
                snapshot = snapshot with { IsVm = config.MachineId == machine ? config.IsVm : null,
                    OwnerLaptop = config.MachineId == machine ? config.OwnerLaptop : null };
                receipt = receipt with
                {
                    ObservedStopIntents = evidence.ObservedStopIntents,
                    Kept = SessionReaperPolicy.Plan(snapshot, clock.GetUtcNow(), config.ProtectedIds, config.ProtectedNames, evidence.StopIntents)
                        .Select(row => row.Eligible ? row with { Eligible = false, Reason = "dry-run: eligible" } : row).ToArray(),
                };
                due = SessionReaperPolicy.NextDue(snapshot, clock.GetUtcNow());
                if (config.StalePolicy) { receipt = await RouteNoticesAsync(await PlanStaleAsync(receipt, evidence.Health, config.SupervisorActions, token), token); }
                else { health.Invalidate(); }
                if (config.StalePolicy && config.SupervisorActions) { await NoticeBacklogAsync(evidence.Health, token); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || stop.IsCancellationRequested) { throw; }
            catch (Exception e) when (NonFatal(e) && e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or OperationCanceledException or TimeoutException
                or System.ComponentModel.Win32Exception or System.Security.SecurityException or ArgumentException)
            {
                // Only the reaper's own fixed evidence faults are named; any other message could carry host detail.
                var fault = e is InvalidDataException && Faults.Contains(e.Message) ? $"{e.GetType().Name}: {e.Message}" : e.GetType().Name;
                receipt = receipt with { Problem = $"evidence unavailable ({fault}); all sessions kept" };
                health.Invalidate();
                log($"session reaper: {receipt.Problem}");
                // Retention needs only the settings: a failed evidence read must not stop pruning, or failed cycles fill the budget.
                retentionSettings ??= loaded;
            }
            ct.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            try { WriteReceipt(receipt, retentionSettings); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException)
            { log($"session reaper receipt unavailable ({e.GetType().Name}); no ending permitted"); throw; }
            log($"session reaper dry-run: ended=0 kept={receipt.Kept.Count}; receipt={receipt.Id}.json");
            if (receipt.Stale is { } stale)
                log(filed > 0 ? $"session reaper stale: intents={stale.Count}; notices filed={filed}" : $"session reaper stale dry-run: intents={stale.Count}; no effects");
            foreach (Action<SessionReaperReceipt> subscriber in Completed?.GetInvocationList() ?? [])
            {
                try { subscriber(receipt); }
                catch (Exception e) when (NonFatal(e))
                { log($"session reaper subscriber unavailable ({e.GetType().Name}); receipt persisted"); }
            }
            return receipt;
        }
        // A cycle that ends without a written receipt leaves a gap; no state age may cross it.
        catch { health.Invalidate(); throw; }
        finally { gate.Release(); }
    }

    // The lead each notice would reach is recorded in the receipt; routing itself sends nothing.
    async Task<SessionReaperReceipt> RouteNoticesAsync(SessionReaperReceipt receipt, CancellationToken token)
    {
        if (RouteLead is not { } route || receipt.Stale is not { Count: > 0 } stale) { return receipt; }
        var routed = new List<SessionReaperStaleIntent>(stale.Count);
        foreach (var intent in stale)
        {
            if (intent.Operation != "notify-session") { routed.Add(intent); continue; }
            // A notice with no recorded lead is undeliverable, said so in the receipt and the log, never left unaddressed (#8256 read).
            var lead = await route(intent.Session, token) ?? new LeadNoticeRoute(null, Undeliverable: "no recorded lead");
            routed.Add(intent with { Target = lead.Session, TargetRoleId = lead.RoleId, Undeliverable = lead.Undeliverable });
            if (lead.Undeliverable is { } why) { log($"session reaper stale dry-run: notice for {intent.Session} undeliverable: {why}"); }
        }
        return receipt with { Stale = routed };
    }

    // Proposals only, except that with supervisor actions on a notify-session intent files one system notice per episode.
    // Nothing is probed, marked or ended.
    async Task<SessionReaperReceipt> PlanStaleAsync(SessionReaperReceipt receipt,
        IReadOnlyList<SessionReaperHealthFact>? evidence, bool act, CancellationToken token)
    {
        filed = 0;
        if (evidence is null || evidence.Select(fact =>
                Guid.TryParseExact(fact.Identity.Session, "D", out var id) || Guid.TryParseExact(fact.Identity.Session, "N", out id)
                    ? id.ToString("N") : fact.Identity.Session).Distinct(StringComparer.OrdinalIgnoreCase).Count() != evidence.Count)
        {
            // Unknown or ambiguous evidence cannot carry an age forward.
            health.Invalidate();
            return receipt with { Stale = [], Health = [], StaleProblem = "health evidence unavailable; no stale intents" };
        }
        SessionEvidenceSnapshot snapshot;
        facts = evidence.ToDictionary(fact => fact.Identity, fact => fact.Observation);
        try { snapshot = await health.TickAsync(token); }
        finally { facts = null; }
        var intents = new List<SessionReaperStaleIntent>();
        var rows = new List<SessionReaperHealth>();
        string? problem = null;
        foreach (var fact in evidence)
        {
            var state = snapshot.Sessions[fact.Identity];
            var plan = stalePlanner.Plan(state);
            if (plan.Decision is { } projection)
                rows.Add(new(fact.Identity.Session, projection.Health.Kind?.ToString(), projection.Health.Evidence.ToString(),
                    projection.Health.Age is null ? null : projection.Health.EnteredAt,
                    projection.Health.Age?.TotalSeconds, projection.NextAction));
            if (plan.Decision?.BlockedReason is not null)
                problem = "health evidence unavailable for some sessions; their stale intents omitted";
            foreach (var intent in plan.Intents)
            {
                var reason = intent.Reason;
                if (intent.Operation == "notify-session" && act && Actions is { } actions && Episode(state) is { } episode)
                {
                    if (noticed.Contains(episode)) { reason = "notice already filed"; }
                    else
                    {
                        var result = await actions.ExecuteAsync(new(episode, fact.Identity, SupervisorActionKind.NotifySession), token);
                        if (result is { Outcome: SupervisorActionOutcome.Requested, ReceiptWritten: true })
                        { noticed.Add(episode); filed++; reason = "notice filed"; }
                        else { reason = $"notice {result.Outcome.ToString().ToLowerInvariant()} ({result.Reason})"; }
                    }
                }
                intents.Add(new(fact.Identity.Session, intent.State.ToString(), intent.Revision, intent.EnteredAt, intent.Operation, reason));
            }
        }
        return receipt with { Stale = intents, Health = rows, StaleProblem = problem };
    }

    // One notice per overloaded backlog, named by its oldest undelivered message: delivering that message ends the episode,
    // and the same message after a restart answers Known from the notice journal rather than notifying twice.
    async Task NoticeBacklogAsync(IReadOnlyList<SessionReaperHealthFact>? evidence, CancellationToken token)
    {
        if (evidence is null || Actions is not { } actions || ReadBacklog is not { } read) return;
        var host = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(machine)).AsSpan(0, 16));
        var count = 0;
        foreach (var id in evidence.Select(fact => fact.Identity))
        {
            if (!Guid.TryParse(id.Session, out var session)) continue;
            if (read(id.Session) is not { } queue) continue;
            var target = new BacklogPolicyTarget(id.Profile, host, id.HostRun, session, id.Launch);
            var facts = new BacklogPolicyFacts(target, queue.Available ? queue.Depth : null, queue.OldestAge ?? TimeSpan.Zero,
                queue.ObservedAt, queue.Available, queue.Available);
            if (backlogPolicy.Evaluate(BacklogPolicyState.Initial(target), facts).Severity != BacklogPolicySeverity.Overloaded
                || queue.OldestId is not { } oldest) continue;
            var request = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.Join('|', id.Profile, session.ToString("N"), "backlog", oldest))).AsSpan(0, 16));
            if (noticed.Contains(request)) continue;
            var result = await actions.ExecuteAsync(new(request, id, SupervisorActionKind.NotifyBacklog), token);
            if (result is { Outcome: SupervisorActionOutcome.Requested, ReceiptWritten: true }) { noticed.Add(request); count++; }
        }
        if (count > 0) log($"session reaper backlog: notices filed={count}");
    }

    // An episode is named by what outlives a host restart: the session's own state start and its exact process.
    // The host run and the host-computed entry time are excluded, since both are new after a restart.
    // Without a native start there is no stable name, so nothing is sent.
    static Guid? Episode(SessionHealthState state)
    {
        if (state is not { Kind: { } kind, NativeSince: { } since, Identity: { Process.StartedAt: { } started } id }
            || !Guid.TryParse(id.Session, out var session)) return null;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('|', id.Profile,
            session.ToString("N"), id.Launch.ToString("N"), id.Process.Id, started.UtcTicks, kind, since.UtcTicks)));
        return new Guid(hash.AsSpan(0, 16));
    }

    async Task LoopAsync()
    {
        try
        {
            while (true)
            {
                var began = clock.GetUtcNow();
                // Changes before this read are in its evidence; only later ones wake the next pass early.
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref changed, signal);
                due = null;
                var settled = false;
                try { settled = await CycleAsync(stop.Token) is { Problem: null, Stale: null }; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception e) when (NonFatal(e))
                { log($"session reaper cycle unavailable ({e.GetType().Name}); next attempt in one minute"); }
                if (began + Floor - clock.GetUtcNow() is { Ticks: > 0 } floor) { await Task.Delay(floor, clock, stop.Token); }
                // Failed reads and stale-health ages keep the one-minute pass; a settled one waits for a reason to look.
                var wait = (due is { } at && at < began + Safety ? at : began + Safety) - clock.GetUtcNow();
                if (!settled || signal.Task.IsCompleted || wait <= TimeSpan.Zero) { continue; }
                using var expiry = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                await Task.WhenAny(signal.Task, Task.Delay(wait, clock, expiry.Token));
                await expiry.CancelAsync();
                stop.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    void WriteReceipt(SessionReaperReceipt receipt, SessionReaperSettings? config)
    {
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var reaper = Path.Combine(profile, "reaper");
        var directory = Path.Combine(reaper, "receipts");
        RefuseLinkedReceiptDirectories(profile, reaper, directory);
        Directory.CreateDirectory(directory);
        RefuseLinkedReceiptDirectories(profile, reaper, directory);
        var target = Path.Combine(directory, receipt.Id + ".json");
        var temporary = Path.Combine(directory, receipt.Id + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                file.Flush(flushToDisk: true);
            }
            RetainReceipts(directory, new FileInfo(temporary).Length, receipt.At, config);
            File.Move(temporary, target);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }

    static void RefuseLinkedReceiptDirectories(params string[] directories)
    {
        foreach (var directory in directories)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("receipt directory is a link");
        }
    }

    void RetainReceipts(string directory, long incoming, DateTimeOffset now, SessionReaperSettings? config)
    {
        const int maxCount = 256;
        const long maxBytes = 16 * 1024 * 1024;
        var files = new DirectoryInfo(directory).EnumerateFiles("*.json")
            .Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)
                && (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
        var count = files.Length;
        var bytes = files.Sum(file => file.Length);
        var approval = config?.ApprovedReceipt;
        string? approvedId = null;
        if (approval is not null)
        {
            var name = Path.GetFileNameWithoutExtension(approval.Replace('\\', Path.DirectorySeparatorChar));
            if (!Guid.TryParse(name, out var id)) { throw new IOException("approval receipt reference is unrecognized"); }
            approvedId = id.ToString("N");
        }
        // Unknown approval cannot authorize deletion; refuse growth at the budget instead.
        if (config is not null && incoming <= maxBytes)
        {
            foreach (var file in files)
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(file.Name), approvedId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (file.LastWriteTimeUtc >= now.AddDays(-7).UtcDateTime && count < maxCount && bytes <= maxBytes - incoming)
                    break;
                var length = file.Length;
                file.Delete();
                count--;
                bytes -= length;
            }
        }
        if (count >= maxCount || incoming > maxBytes || bytes > maxBytes - incoming)
        {
            log("session reaper receipt retention full; approval preserved or unavailable");
            throw new IOException("receipt retention budget exceeded");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
        try
        {
            try { await stop.CancelAsync(); }
            catch (Exception e) when (NonFatal(e))
            { log($"session reaper cancellation unavailable ({e.GetType().Name}); shutdown continues"); }
            try { if (loop is not null) { await loop; } }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) when (NonFatal(e))
            { log($"session reaper loop unavailable ({e.GetType().Name}); shutdown continues"); }
        }
        finally { Subscription?.Dispose(); stop.Dispose(); }
    }

    static readonly HashSet<string> Faults = ["host config unavailable", "native stop-safety snapshot unavailable",
        "native discovery held", "native discovery changed", "wrong machine", "discovery incomplete or stale"];

    static bool NonFatal(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException)
        && (error is AggregateException aggregate ? aggregate.InnerExceptions.All(NonFatal)
            : error.InnerException is null || NonFatal(error.InnerException));
}
