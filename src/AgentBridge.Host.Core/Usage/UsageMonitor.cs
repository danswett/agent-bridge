using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Usage;

// Asks each agent for its allowance at the pace its sessions set, and says when what it would
// show has changed. The pacing is agent-ha-bridge's Sync-DaemonUsage:
//   * every Interval while a session of that agent is open on this machine, every
//     IdleInterval while none is;
//   * a session opening or closing brings the next ask forward, never within MinimumGap of
//     the last one;
//   * a clock that went backwards makes an ask due rather than holding every ask off.
// One difference: while agent-ha-bridge's daemon runs for this user it is already asking the
// same vendors for the same accounts, so this host asks only at the idle pace.
//
// Further Copilot accounts (usage.copilotAccounts) are read as agent-ha-bridge reads them: each on
// a clock of its own, always at the idle pace (the sessions here spend the signed-in account, never
// theirs), one a pass at most and the one that has waited longest. An endpoint that accepts a
// connection and never answers holds a read for its whole timeout and retries, so three in one pass
// could hold the others' reads for minutes; and in a fixed order a short pace would keep the later
// accounts waiting for good.
//
// A reading is announced (Changed) when anything but its time changed, or when the last
// announcement of it is Republish old, so a client can tell a host still confirming an
// unchanged figure from one that stopped.
//
// Claude's and Codex's collectors can ask the agent itself for a fresh reading (#200), in the
// background and at a pace of their own (ProbePace). The monitor tells them each pass whether a
// session is open and whether it is asking at the busy pace, and asks them early (WakeAt) when a
// probe has finished, so a probe's reading is shown within a tick or two rather than at the next
// turn. Disposing the monitor never ends a probe, one ended mid-refresh can sign the agent out,
// and ordinary shutdown waits for a standalone Codex probe's answers, whose input goes with
// this process. Updates may explicitly abandon that wait.
public sealed class UsageMonitor : IAsyncDisposable
{
    readonly IReadOnlyList<IUsageCollector> collectors;
    readonly ISessionSource sessions;
    readonly UsageOptions options;
    readonly TimeProvider time;
    readonly Func<string?> agentHaBridge;
    readonly Action<string> log;
    readonly Dictionary<string, State> states = new(StringComparer.Ordinal);
    readonly SemaphoreSlim pass = new(1, 1);
    readonly object sync = new();
    readonly CancellationTokenSource stop = new();
    UsageReport report = UsageReport.Empty;
    long version;
    Task? loop;
    volatile bool abandonProbes;
    bool? deferring;
    DateTimeOffset deferCheckedAt;
    // The sessions open at the last pass, by agent and id (passes run one at a time).
    HashSet<(AgentKind Agent, string Id)> seen = [];

    public UsageMonitor(IEnumerable<IUsageCollector> collectors, ISessionSource sessions, UsageOptions options, TimeProvider? time = null,
        Func<string?>? agentHaBridge = null, Action<string>? log = null)
    {
        this.collectors = [.. collectors];
        this.sessions = sessions;
        this.options = options;
        this.time = time ?? TimeProvider.System;
        this.agentHaBridge = agentHaBridge ?? (() => null);
        this.log = log ?? (_ => { });
        foreach (var c in this.collectors) { states[c.Key] = new State(); }
    }

    // Raised after a pass that changed what a client shows, with the report and its version.
    public event Action<UsageReport, long>? Changed;

    // The latest reading of every agent that has said anything, newest figures included, and
    // the version of the last announcement.
    public (UsageReport Report, long Version) Current
    {
        get { lock (sync) { return (report, version); } }
    }

    // probes: what lets Claude Code and Codex be asked to read their own allowance (serve only);
    // without it each is read from what it last saved.
    public static IReadOnlyList<IUsageCollector> Collectors(UsageOptions options, IUsageHttp http, ICommandRunner commands, TimeProvider? time = null, Action<string>? log = null,
        IReadOnlyList<CopilotAccount>? accounts = null, UsageProbes? probes = null)
    {
        var store = OperatingSystem.IsWindows() ? new WindowsCredentialStore() : null;
        var credentials = new CopilotCredentials(options, commands, store, time: time, log: log);
        return [new CopilotUsageCollector(options, http, credentials, time), new ClaudeUsageCollector(options, time, probes, log), new CodexUsageCollector(options, time, probes, log),
            .. (accounts ?? []).OrderBy(a => a.Slot).Select(a => new CopilotAccountCollector(options, http, credentials, a, time))];
    }

    public void Start()
    {
        loop ??= Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await PassAsync(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception e) { log($"usage: a pass failed: {e.GetType().Name}"); }
                try { await Task.Delay(options.Tick, time, stop.Token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    // One look at what is due, and an ask of each agent that is. Returns whether anything
    // was announced.
    public async Task<bool> PassAsync(CancellationToken cancellationToken = default)
    {
        await pass.WaitAsync(cancellationToken);
        try { return await PassLockedAsync(cancellationToken); }
        finally { pass.Release(); }
    }

    async Task<bool> PassLockedAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var snapshot = sessions.Snapshot();
        var open = snapshot.Select(s => s.Agent).ToHashSet();
        // The sessions the last pass did not see, by agent: a new one beside another still open is
        // an arrival too, which open alone never shows (#238 review).
        var ids = snapshot.Select(s => (s.Agent, s.Id)).ToHashSet();
        var arrived = ids.Where(s => !seen.Contains(s)).Select(s => s.Agent).ToHashSet();
        seen = ids;
        bool? defer = null;
        var due = new List<(IUsageCollector Collector, State State)>();
        var further = new List<(IUsageCollector Collector, State State)>();
        foreach (var collector in collectors)
        {
            var state = states[collector.Key];
            if (collector.Slot is not null)
            {
                if (Due(state, false, now)) { further.Add((collector, state)); }
                continue;
            }
            var sessionOpen = open.Contains(collector.Agent);
            // Asked only when a session would otherwise set the busy pace: the probe lists
            // named objects and scheduled tasks, which is not free.
            if (sessionOpen) { defer ??= Deferring(now); }
            var busy = sessionOpen && defer != true;
            // A collector that cannot take its pace still gets its turn, and the other agents
            // theirs: like a failed read, it ends nothing but itself.
            try
            {
                collector.Pace(sessionOpen, busy);
                if (arrived.Contains(collector.Agent)) { collector.SessionArrived(); }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log($"usage: pacing {collector.Agent.ToString().ToLowerInvariant()} failed: {e.GetType().Name}");
            }
            if (!Due(state, busy, now) && !Woken(collector, state, now)) { continue; }
            // Stamped before asking, so an ask that fails still waits its turn rather than
            // being repeated every tick until one works.
            state.CheckedAt = now;
            if (collector.Agent == AgentKind.Copilot && busy && !state.Busy && collector.SessionOpened(now))
            {
                log("usage: a Copilot session opened here; asking gh for the allowance again");
            }
            state.Busy = busy;
            due.Add((collector, state));
        }
        // A turn stamped ahead of the clock has waited longest of all, as Due counts it overdue.
        if (further.OrderByDescending(f => f.State.CheckedAt > now ? TimeSpan.MaxValue : now - f.State.CheckedAt).ThenBy(f => f.Collector.Slot).FirstOrDefault() is { Collector: not null } next)
        {
            next.State.CheckedAt = now;
            due.Add(next);
        }
        if (due.Count == 0) { return false; }

        var announce = false;
        foreach (var (collector, state) in due)
        {
            AgentUsage? read;
            // What the log may say of a failure: a further account's errors name its login, for the
            // account's own devices, and the host's log names no account.
            string? plain;
            try
            {
                read = await collector.CollectAsync(cancellationToken);
                plain = collector is CopilotAccountCollector c ? c.Plain : read?.Error;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                read = UsageRead.Failure(collector.Agent, $"Usage for {collector.Agent.ToString().ToLowerInvariant()} could not be collected: {UsageFetch.Describe(e)}", now) with { Slot = collector.Slot };
                plain = read.Error;
            }
            // Nothing to say: whatever was read before stands and ages, unless the collector has
            // withdrawn it.
            if (read is null)
            {
                if (collector.TakeWithdrawal() && state.Latest is not null)
                {
                    lock (sync) { state.Latest = null; }
                    state.Signature = "";
                    state.PublishedAt = now;
                    state.Said = null;
                    announce = true;
                }
                continue;
            }
            read = UsageProtocol.FitAgent(read);
            string signature;
            try { signature = Signature(read); }
            // A reading JSON cannot carry (a NaN or an infinity a collector let through) is never
            // kept: kept, it made every later report throw, and no agent's usage went out until the
            // host restarted (#238 review). Said as this agent's failure; the others go on.
            catch (Exception e) when (e is ArgumentException or JsonException or NotSupportedException)
            {
                read = UsageProtocol.FitAgent(UsageRead.Failure(collector.Agent, $"Usage for {collector.Agent.ToString().ToLowerInvariant()} could not be read: it gave a figure that is not a number", now) with { Slot = collector.Slot });
                plain = read.Error;
                signature = Signature(read);
            }
            Say(collector, state, read, plain);
            lock (sync) { state.Latest = read; }
            if (signature == state.Signature && now - state.PublishedAt < options.Republish) { continue; }
            state.Signature = signature;
            state.PublishedAt = now;
            announce = true;
        }

        UsageReport current;
        long v;
        lock (sync)
        {
            report = UsageProtocol.Fit(new UsageReport([.. collectors.Select(c => states[c.Key].Latest).OfType<AgentUsage>()]));
            if (announce) { version++; }
            (current, v) = (report, version);
        }
        if (announce) { Changed?.Invoke(current, v); }
        return announce;
    }

    bool Due(State state, bool busy, DateTimeOffset now)
    {
        var elapsed = now - state.CheckedAt;
        if (elapsed < TimeSpan.Zero) { return true; }
        if (elapsed >= (busy ? options.Interval : options.IdleInterval)) { return true; }
        return busy != state.Busy && elapsed >= Min(options.Interval, options.MinimumGap);
    }

    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    // A collector that has something new to read (a probe it started has finished, or its reading
    // has grown old enough to probe for) is asked before its turn, never within MinimumGap of the
    // last ask: otherwise a reading probed for every quarter hour, and asked every quarter hour,
    // would be found a moment short of stale at each ask and probed for only every half hour.
    bool Woken(IUsageCollector collector, State state, DateTimeOffset now) =>
        collector.WakeAt is { } wake && now >= wake && now - state.CheckedAt >= options.MinimumGap;

    // At most once a minute: whether agent-ha-bridge started or stopped matters to the pace,
    // which is minutes, and the probe should not run on every tick.
    bool Deferring(DateTimeOffset at)
    {
        if (deferring is { } known && at - deferCheckedAt < TimeSpan.FromMinutes(1) && at >= deferCheckedAt) { return known; }
        deferCheckedAt = at;
        string? reason;
        try { reason = agentHaBridge(); }
        catch (Exception) { reason = "unknown"; }
        var now = reason is not null;
        if (deferring != now && (deferring is not null || now))
        {
            log(now ? "usage: agent-ha-bridge is asking for this user's allowances too; asking only every "
                + $"{options.IdleInterval.TotalMinutes:0} minutes from here" : "usage: agent-ha-bridge has stopped; asking at the usual pace");
        }
        deferring = now;
        return now;
    }

    // Said when an agent's state changes, not every poll, and never with an account in it: a
    // further account is named by its place.
    void Say(IUsageCollector collector, State state, AgentUsage read, string? plain)
    {
        var said = read.Windows.Count > 0
            ? $"read from {read.Source.ToString().ToLowerInvariant()}{(plain is null ? "" : $" ({plain})")}"
            : $"could not be read: {plain}";
        if (said == state.Said) { return; }
        state.Said = said;
        var who = collector.Slot is { } slot ? $"further Copilot account {slot}" : collector.Agent.ToString().ToLowerInvariant();
        log($"usage: {who} {said}");
    }

    // Everything a client shows about a reading but when it was taken: the same windows under
    // another account are another reading, and credits spent can move the amount before they
    // move the percent by a tenth.
    static string Signature(AgentUsage a) =>
        JsonSerializer.Serialize(a with { MeasuredAt = DateTimeOffset.UnixEpoch }, ProtocolJson.Options);

    public void AbandonProbesForUpdate() => abandonProbes = true;

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (loop is not null)
        {
            try { await loop; }
            catch (OperationCanceledException) { }
        }
        // A probe whose input goes with this process is let finish its answers and the grace after
        // them: its input is the only thing that would end it, and that mid-refresh can sign the
        // agent out (E13). Bounded: one that has not answered by then is taken for hung.
        HoldProbes(TimeSpan.FromHours(1));
        var probes = Task.WhenAll(collectors.Select(c => c.StoppingAsync()));
        if (abandonProbes) { log("usage: abandoning pending probes for an update"); }
        else if (!probes.IsCompleted)
        {
            var most = options.CodexReportTimeout + options.CodexGrace;
            log($"usage: waiting up to {most.TotalSeconds:0} s for Codex's app-server to answer and finish before stopping, so a refresh it may be making is not cut off");
            using var limit = new CancellationTokenSource();
            await Task.WhenAny(probes, Task.Delay(most, time, limit.Token));
            await limit.CancelAsync();
        }
        stop.Dispose();
    }

    // The host is about to stop or be updated (#238): no probe whose process goes with the host
    // starts for the next while, and the answer says whether one is still running or within its
    // grace. Asked again, the hold is extended; once it lapses, probing goes on as before, so an
    // update that never comes holds nothing for good.
    public bool HoldProbes(TimeSpan @for)
    {
        var until = time.GetUtcNow() + @for;
        var holding = false;
        foreach (var c in collectors) { holding |= c.Hold(until); }
        return holding;
    }

    // Holds the probes and waits, at most max, for any still running to be done with this process.
    // Returns whether none is any more.
    // Cancelling gives up the wait (OperationCanceledException), never the probe, which goes on.
    public async Task<bool> SettleProbesAsync(TimeSpan max, CancellationToken cancellationToken = default)
    {
        if (!HoldProbes(max + options.CodexGrace)) { return true; }
        log($"usage: waiting up to {max.TotalSeconds:0} s for Codex's app-server to answer and finish first");
        var done = Task.WhenAll(collectors.Select(c => c.StoppingAsync()));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(done, Task.Delay(max, time, limit.Token));
        await limit.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return done.IsCompleted;
    }

    sealed class State
    {
        public DateTimeOffset CheckedAt = DateTimeOffset.MinValue;
        public bool Busy;
        public string Signature = "";
        public DateTimeOffset PublishedAt = DateTimeOffset.MinValue;
        public AgentUsage? Latest;
        public string? Said;
    }
}
