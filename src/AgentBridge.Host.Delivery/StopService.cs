using System.Buffers.Text;
using System.Security.Cryptography;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// session.stop for a host: what hello offers, and one session ended.
public interface ISessionStopper
{
    // Whether hello offers sessions.stop now; asked per hello, like answers.
    bool Available { get; }

    Task<StopResult> StopAsync(StopRequest request, CancellationToken cancellationToken = default);
}

// What opening a session's process came to: held, gone, or refused with the reason.
public sealed record HeldOpen(IHeldProcess? Process, bool Gone, string? Refusal)
{
    public static HeldOpen Of(IHeldProcess process) => new(process, false, null);
    public static HeldOpen Exited() => new(null, true, null);
    public static HeldOpen Refused(string reason) => new(null, false, reason);
}

// Complete describes the held snapshot; exit additionally requires a successful rescan.
public sealed record ProcessTreeTermination(bool Complete, string? Diagnostic);

// A session's process, held so that its id cannot pass to another process while it is.
public interface IHeldProcess : IDisposable
{
    int Id { get; }
    DateTimeOffset StartedAt => default;
    bool RootExited => false;

    // True once the process has exited; false if it is still running after timeout.
    Task<bool> WaitForExitAsync(TimeSpan timeout);

    // Null once termination is asked for; otherwise a host-log diagnostic, not client text.
    string? Terminate();
    ProcessTreeTermination CaptureTree() => new(false, "process-tree capture is unavailable");
    ProcessTreeTermination TerminateTree(Func<bool> authorized) => new(false, "process-tree termination is unavailable");
}

// Opens the process with this id only if it is still the one that started at startedAt, runs
// as this user and is not elevated. The real one is WindowsProcessControl; tests use a fake
// that only ever touches processes they started.
public interface IProcessControl
{
    HeldOpen Open(int processId, DateTimeOffset startedAt);
}

public sealed class StopOptions
{
    // Where Copilot's session-state lives, to check its transcript for a question before
    // typing /exit.
    public required string CopilotHome { get; init; }

    public bool PlatformSupported { get; init; } = OperatingSystem.IsWindows();

    // How long a first press waits for the second. agent-ha-bridge: StopConfirmSeconds.
    public TimeSpan ConfirmWindow { get; init; } = TimeSpan.FromSeconds(Stops.ConfirmSeconds);

    // The total graceful budget, including waiting to type and injecting /exit.
    // agent-ha-bridge: Stop-BridgeCopilotSession's GraceSeconds.
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(12);

    // How long a terminated process is given to be gone.
    public TimeSpan TerminateWait { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan RememberFor { get; init; } = TimeSpan.FromMinutes(15);

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

// Ends a session the way agent-ha-bridge's End session does (hooks/daemon-launch.ps1,
// Invoke-PendingStops; hooks/session-launch.ps1, Stop-BridgeCopilotSession):
//   * A session that is not idle (working, waiting on you, or idle with background work it
//     started), or may be asking despite reporting idle, takes two presses. The first only
//     arms, and says so; the second, within ConfirmWindow and against the same process, ends
//     it. Enforced here, not by a client, because every client and every device can send
//     session.stop. An otherwise idle session ends on one press.
//   * Graceful first: /exit typed into the agent's console, as a reply would be, so the CLI
//     writes its transcript and releases its lock, and the session stays resumable. If it is
//     still running after Grace, the process alone is terminated. Fleet recovery, authorized
//     by a person-issued grant and launch provenance, ends an errored or hung process's tree.
//   * Never the wrong process: the process discovery bound the session to, by id and start
//     time, must be the one running under that id now, both when arming and when
//     confirming, and is held open by handle from then until it has gone, so its id cannot
//     pass to another process.
//   * Never while agent-ha-bridge is active for this user (G5), checked when the request
//     arrives, before typing and before terminating; never an elevated or another user's
//     process. One delivery per session at a time: ending holds the session's DeliveryGate
//     claim throughout, so no answer or reply is typed into a session being ended.
public sealed class StopService : ISessionStopper
{
    static readonly KeyPlan ExitKeys = new([new KeySend("/exit", true, CopilotPlanner.ReplyEnterDelayMs, 0)]);

    readonly ISessionSource source;
    readonly IProcessInspector processes;
    readonly IAgentHaBridgeProbe probe;
    readonly IConsoleInjector injector;
    readonly IProcessControl control;
    readonly StopOptions options;
    readonly Action<string> log;
    readonly DeliveryGate gate;
    readonly OutcomeMemory<StopResult> requests;
    readonly Lock armsGate = new();
    // First presses waiting for their second, by session. Several can be waiting at once (two
    // devices pressed), and any one of them confirms.
    readonly Dictionary<string, List<Arm>> arms = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<IHeldProcess, byte> uncertainProcesses = new();

    sealed record Arm(string Token, int ProcessId, DateTimeOffset StartedAt, DateTimeOffset At);

    // Test-only compatibility overload; production must pass the shared gate explicitly.
    internal StopService(ISessionSource source, IProcessInspector processes, IAgentHaBridgeProbe probe, IConsoleInjector injector,
        IProcessControl control, StopOptions options, Action<string>? log = null, DeliveryGate? gate = null)
        : this(gate ?? new DeliveryGate(), source, processes, probe, injector, control, options, log) { }

    public StopService(DeliveryGate gate, ISessionSource source, IProcessInspector processes, IAgentHaBridgeProbe probe, IConsoleInjector injector,
        IProcessControl control, StopOptions options, Action<string>? log = null)
    {
        this.source = source;
        this.processes = processes;
        this.probe = probe;
        this.injector = new GateTrackedInjector(injector, gate);
        this.control = control;
        this.options = options;
        this.log = log ?? (_ => { });
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
        requests = new OutcomeMemory<StopResult>(options.Time, options.RememberFor, this.gate, Busy, allowExclusion: true);
    }

    public bool Available => options.PlatformSupported && probe.Recent() is null;

    // Why a session this host started is not to be typed into yet (LaunchService.HeldForReply): its
    // window has not been seen ready and may show a startup question, folder trust above all, which
    // /exit's Enter would answer ("Yes, this session only"). Such a session is terminated untyped.
    // Set once the launcher exists.
    public Func<string, string?>? LaunchHeld { get; set; }

    public Task<StopResult> StopAsync(StopRequest request, CancellationToken cancellationToken = default)
        => StopAuditedAsync(request, null, cancellationToken);

    public Task<StopResult> StopAuditedAsync(StopRequest request, Func<int, DateTimeOffset, bool>? beforeDispatch,
        CancellationToken cancellationToken = default, string? principal = null, Action? onConflict = null,
        Action? onReplay = null, bool personConfirmation = true, bool fleetRecovery = false,
        Func<int, DateTimeOffset, bool>? beforeTreeDispatch = null, Func<int, DateTimeOffset, bool>? stillAllowed = null)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key)) { return Task.FromResult(Refused("request must be a UUID")); }
        if (!personConfirmation && request.Confirm is not null) { return Task.FromResult(Refused("person-required")); }
        if (fleetRecovery && (personConfirmation || beforeDispatch is null)) { return Task.FromResult(Refused("person-required")); }
        return requests.Once(key, () => EndAsync(request, key, beforeDispatch, personConfirmation, fleetRecovery, beforeTreeDispatch, stillAllowed), result =>
            log($"end {key.ToString()[..8]} for {Short(request.Id)}: {result.Outcome.ToString().ToLowerInvariant()}{(result.Forced == true ? " (terminated)" : "")}{(result.Reason is null ? "" : $" ({result.Reason})")}"),
            owner: (principal, request.Id), foreign: () =>
            {
                onConflict?.Invoke();
                return Task.FromResult(Refused("the stop request belongs to another operation"));
            }, repeated: onReplay is null ? null : result => { onReplay(); return result; });
    }

    async Task<StopResult> EndAsync(StopRequest request, Guid key, Func<int, DateTimeOffset, bool>? beforeDispatch, bool personConfirmation, bool fleetRecovery,
        Func<int, DateTimeOffset, bool>? beforeTreeDispatch, Func<int, DateTimeOffset, bool>? stillAllowed)
    {
        Session session;
        int processId;
        DateTimeOffset startedAt;
        var confirmed = false;
        try
        {
            if (!options.PlatformSupported) { return Refused("ending sessions is not supported on this platform yet; end it at the machine"); }
            if (probe.Active() is { } active) { return Refused(active); }
            if (Stops.Check(request) is { } invalid) { return Refused(invalid); }
            if (source.GetForDelivery(request.Id) is not { } found) { return Stale("the session has ended"); }
            session = found;
            // The process discovery bound the session to, by id and start time, and the one
            // running under that id now must be it. A session whose process has exited stays
            // listed until the next discovery pass, and its id can pass to another agent
            // process meanwhile, which must never be ended in its place.
            if (source.ProcessOf(session.Id) is not { } bound) { return Refused("the session's process is not known; end it at the machine"); }
            processId = bound.Id;
            // The start time is the process's identity: without it, a process that later takes
            // the id could not be told from this one.
            if (bound.StartedAt is not { } started) { return Refused("the host cannot read when the session's process started, so it cannot tell it from another; end it at the machine"); }
            startedAt = started;
            if (processes.GetAgentProcesses(session.Agent).FirstOrDefault(p => p.Id == processId) is not { StartedAt: { } now } || !Same(now, startedAt))
            {
                return Stale("the session's process has ended");
            }

            // Refused on the first press, not after the person has confirmed.
            var check = control.Open(processId, startedAt);
            check.Process?.Dispose();
            if (check.Refusal is { } refusal) { return Refused(refusal); }
            if (check.Gone) { return Stale("the session's process has ended"); }
            // Another press is ending it already.
            if (session.Status == SessionStatus.Ending) { return Busy(); }

            if (fleetRecovery)
            {
                if (source.GetForStop(session.Id) is not { } recovery || !Recoverable(recovery))
                { return new(StopOutcome.Confirm, "person-required"); }
                session = recovery;
            }
            if (ConfirmationHint(session, unaged: !personConfirmation, recovery: fleetRecovery) is { } doing)
            {
                if (!personConfirmation) { return new(StopOutcome.Confirm, "person-required"); }
                if (!Confirms(session.Id, request.Confirm, processId, startedAt, out var why))
                {
                    if (beforeDispatch?.Invoke(processId, startedAt) == false) { return AuditRefused(); }
                    return AskAgain(session.Id, processId, startedAt, doing, why);
                }
                confirmed = true;
            }
            if (personConfirmation) { Disarm(session.Id); }
        }
        catch (Exception e)
        {
            log($"end of {Short(request.Id)} failed before it was tried: {e.Message}");
            return Refused("the machine couldn't end the session");
        }

        if (!gate.TryClaim(session.Id, key, allowExclusion: true)) { return Busy(); }
        StopResult result;
        try
        {
            try { result = await EndProcessAsync(session, processId, startedAt, confirmed, beforeDispatch, personConfirmation, fleetRecovery, beforeTreeDispatch, stillAllowed); }
            catch (Exception e)
            {
                log($"end of {Short(session.Id)} (pid {processId}) failed part way: {e.Message}");
                result = Failed("the machine couldn't finish ending the session; check at the machine");
            }
        }
        finally { gate.Release(session.Id, key); }
        // Removed as soon as it has gone, rather than at the next discovery pass; shown as it
        // really is again if it is still there.
        if (result.Outcome == StopOutcome.Ended)
        {
            try { await source.RefreshAsync(); }
            catch (Exception) { }
        }
        await SetEndingAsync(session.Id, false);
        return result;
    }

    // A first press, or one that does not confirm: armed, and answered with the token a second
    // press sends.
    StopResult AskAgain(string sessionId, int pid, DateTimeOffset startedAt, string doing, string? why)
    {
        var token = ArmFor(sessionId, pid, startedAt);
        var seconds = (int)Math.Round(options.ConfirmWindow.TotalSeconds);
        log($"end requested for {Short(sessionId)} (pid {pid}) while {doing}; {why ?? "waiting for a second press"}");
        return new StopResult(StopOutcome.Confirm, $"{(why is null ? "" : why + "; ")}{doing}; the confirmation lapses in {seconds} s")
        {
            Confirm = token,
            ConfirmSeconds = seconds,
        };
    }

    // confirmed: whether this press was the second press of a session that was not idle. One
    // that was idle when it arrived is checked again once the typing turn is taken, which can
    // be a while if another session is being typed into: a session that has started working
    // or asking meanwhile needs a second press like any other.
    async Task<StopResult> EndProcessAsync(Session session, int pid, DateTimeOffset startedAt, bool confirmed, Func<int, DateTimeOffset, bool>? beforeDispatch, bool personConfirmation, bool fleetRecovery,
        Func<int, DateTimeOffset, bool>? beforeTreeDispatch, Func<int, DateTimeOffset, bool>? stillAllowed)
    {
        // A self-end's authority, asked again before typing and before terminating: it can be revoked while the stop waits.
        bool Revoked() => stillAllowed?.Invoke(pid, startedAt) == false;
        StopResult? CheckAgent(bool rootExited = false)
        {
            var authorize = rootExited ? beforeTreeDispatch : beforeDispatch;
            if ((rootExited && authorize is null) || authorize?.Invoke(pid, startedAt) == false) { return AuditRefused(); }
            if (probe.Active() is { } changed) { return Refused(changed); }
            var row = source.GetForStop(session.Id);
            var current = row ?? (rootExited ? session : null);
            // A saved session's lane error is a cached copy: once the row has left discovery,
            // only Error or NotResponding attention can still back recovery of its tree.
            if (source.Held is not null || current is null
                || (fleetRecovery ? !Recoverable(current, lane: row is not null) : current.Status != SessionStatus.Idle || current.QueueDeferral?.LaneError is not null))
            { return new(StopOutcome.Confirm, "person-required"); }
            if (ConfirmationHint(current, unaged: true, recovery: fleetRecovery) is not null) { return new(StopOutcome.Confirm, "person-required"); }
            var instance = source.ProcessOf(session.Id);
            var live = processes.GetAgentProcesses(current.Agent).FirstOrDefault(p => p.Id == pid);
            if (instance is null ? !rootExited : instance.Id != pid || instance.StartedAt is not { } bound || !Same(bound, startedAt))
            { return Stale("the session's process has changed"); }
            if (live is null ? !rootExited : live.StartedAt is not { } at || !Same(at, startedAt))
            { return Stale("the session's process has changed"); }
            return null;
        }
        var opened = control.Open(pid, startedAt);
        if (opened.Refusal is { } refusal) { return Refused(refusal); }
        // Gone between the press and now: what the press asked for has happened.
        if (opened.Process is not { } held)
        {
            if (fleetRecovery) { return Failed("still-running"); }
            if (!personConfirmation && beforeDispatch?.Invoke(pid, startedAt) == false) { return AuditRefused(); }
            return Ended(false);
        }
        Task? pendingWorker = null;
        // Whether the handle outlives this stop, until every failed worker is proven gone.
        var hold = false;
        var began = options.Time.GetTimestamp();
        using var deadline = new CancellationTokenSource(options.Grace, options.Time);
        try
        {
            var typed = false;
            var uncertainEnter = false;
            var ownsTyping = false;
            try { await gate.WaitToTypeAsync(deadline.Token); ownsTyping = true; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            { log($"end of {Short(session.Id)} exhausted its typing budget; continuing without typing"); }
            catch (InvalidOperationException e)
            { log($"end of {Short(session.Id)} cannot type; continuing to termination: {e.Message}"); }
            try
            {
                if (probe.Active() is { } active) { return Refused(active); }
                // Read before the session is shown as ending, which would hide its own status.
                if ((fleetRecovery ? source.GetForStop(session.Id) : source.GetForDelivery(session.Id)) is not { } now)
                { return Stale("the session has ended"); }
                // Typed words would answer a question, and Enter accept it: a session that is
                // asking anything, or whose launch here has not seen its window ready, is
                // terminated without them.
                var asking = MayBeAsking(now, out var notReady);
                if (!confirmed && ConfirmationHint(now, asking, unaged: !personConfirmation, recovery: fleetRecovery) is { } doing)
                {
                    if (!personConfirmation) { return new(StopOutcome.Confirm, "person-required"); }
                    if (beforeDispatch?.Invoke(pid, startedAt) == false) { return AuditRefused(); }
                    return AskAgain(session.Id, pid, startedAt, doing, "the session is no longer idle");
                }
                if (personConfirmation && beforeDispatch?.Invoke(pid, startedAt) == false) { return AuditRefused(); }
                await SetEndingAsync(session.Id, true);
                if (fleetRecovery && held.CaptureTree() is { Complete: false } capture)
                { log($"end of {Short(session.Id)} could not bind its tree: {capture.Diagnostic}"); return Failed("still-running"); }
                if (!personConfirmation && CheckAgent() is { } agentRefusal) { return agentRefusal; }
                var parked = fleetRecovery && now.QueueDeferral?.LaneError is not null;
                if (ownsTyping && !asking && !parked)
                {
                    InjectionResult typing;
                    StopResult? fenceRefusal = null;
                    string? Proceed()
                    {
                        fenceRefusal = Revoked() ? NoLongerAllowed() : personConfirmation ? null : CheckAgent();
                        if (fenceRefusal is null && personConfirmation && stillAllowed is not null && probe.Active() is { } bridge)
                        { fenceRefusal = Refused(bridge); }
                        // CheckAgent refuses an ordinary end's lane error; recovery accepts one, but must never type into it.
                        if (fenceRefusal is null && fleetRecovery && source.GetForStop(session.Id)?.QueueDeferral?.LaneError is not null)
                        { fenceRefusal = new(StopOutcome.Confirm, "person-required"); }
                        return fenceRefusal is null ? null : "agent-stop-refused";
                    }
                    async Task<InjectionResult> InjectAsync(KeyPlan keys)
                    {
                        try { return await injector.InjectAsync(pid, keys, deadline.Token); }
                        catch (InjectorWorkerException e) when (e.Unstarted)
                        { return new InjectionResult(InjectionStatus.NothingTyped, e.Message); }
                        catch (InjectorWorkerException e) when (e.Exited.IsCompletedSuccessfully)
                        { return new InjectionResult(InjectionStatus.Interrupted, e.Message); }
                        catch (Exception e)
                        {
                            pendingWorker = e is InjectorWorkerException worker ? worker.Exited : Task.FromException(e);
                            hold = true;
                            log($"end of {Short(session.Id)} retains its injector fence and PID handle: {e.Message}");
                            return new InjectionResult(InjectionStatus.Interrupted, e.Message);
                        }
                    }
                    async Task<(CopilotInputBox? Box, CopilotInputBoxState? State)> ReadBoxAsync()
                    {
                        ConsoleScreen? screen = null;
                        // Only the deadline cancels this keyless read, before any Enter: an unreadable box, so refused (#6202 review).
                        try { screen = session.Agent == AgentKind.Copilot ? await injector.ReadScreenAsync(pid, deadline.Token) : null; }
                        catch (Exception e) when (e is not OperationCanceledException || deadline.IsCancellationRequested) { }
                        // The read honours the deadline only while waiting for the slot, so rows it returns after the
                        // deadline are no evidence: an Enter planned on them would fail unstarted and read as uncertain.
                        if (deadline.IsCancellationRequested) { return default; }
                        return screen?.Rows is { } rows && CopilotInputBoxReader.Read(rows) is var read ? (read.Box, read.State) : default;
                    }
                    // The footer under a box must still show a mode a typed key or Enter is safe in, and still be the bottom.
                    static ScreenRowCheck[] Mode(CopilotInputBox box)
                    {
                        var footer = box.Rows[^1].Row + 1;
                        return
                        [
                            new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                            new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                            .. CopilotInputBoxReader.Narrow(box) ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
                            new(footer + 1, ScreenCheck.BlankFrom, []),
                        ];
                    }
                    // Screen reads share the injector's slot, so the earlier check can be stale.
                    var plan = personConfirmation && stillAllowed is null ? ExitKeys : ExitKeys with { Proceed = Proceed };
                    CopilotInputBox? box = null;
                    if (stillAllowed is not null)
                    {
                        // A self-end types only into an empty Copilot box, held to its rows and footer mode so a person's draft
                        // or shell mode is never submitted.
                        if ((await ReadBoxAsync()).Box is not { Empty: true } read)
                        { return Refused("the session's input box is not empty or could not be read; nothing was done"); }
                        box = read;
                        plan = new KeyPlan([new KeySend("/exit", false, 0, CopilotPlanner.ReplyEnterDelayMs, box.Rows, Mode(box))]) { Proceed = Proceed, Final = Proceed };
                    }
                    typing = await InjectAsync(plan);
                    if (box is not null && typing.Status == InjectionStatus.Typed && pendingWorker is null)
                    {
                        // The command menu "/exit" opens can move the box, so it is read again: the Enter holds the whole box
                        // as read, holding only "/exit", and its footer's mode, or it is never pressed (#6202 review).
                        // Content drops the spaces around a row, so a typed leading space is caught on the raw row instead.
                        if ((await ReadBoxAsync()).State is not { Lines: 1, Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal } state
                            || !ReplyService.Exact(state, "/exit"))
                        {
                            log($"self-end of {Short(session.Id)} (pid {pid}) stopped: the box no longer read as /exit alone");
                            return Refused("the session's input box changed or could not be read after /exit was typed, so it was not submitted; nothing was ended");
                        }
                        var exit = new CopilotInputBox(state.Rows, state.Content);
                        typing = await InjectAsync(new KeyPlan(
                            [new KeySend("", true, 0, 0, exit.Rows, [.. Mode(exit), new(exit.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)])])
                            { Proceed = Proceed, Final = Proceed });
                        uncertainEnter = typing.Status == InjectionStatus.Interrupted;
                    }
                    if (typing.Status == InjectionStatus.NothingTyped && fenceRefusal is not null) { return fenceRefusal; }
                    // A self-end whose /exit did not go through whole is never turned into a termination;
                    // an unproven paste worker still holds its fence and handle until it exits.
                    if (stillAllowed is not null && typing.Status != InjectionStatus.Typed && !uncertainEnter)
                    {
                        log($"self-end of {Short(session.Id)} (pid {pid}) stopped: {typing.Status} {typing.Detail}");
                        return Refused("the session's input box changed before /exit was submitted; nothing was ended");
                    }
                    typed = pendingWorker is null && typing.Status != InjectionStatus.NothingTyped;
                    log($"typed /exit into {Short(session.Id)} (pid {pid}) -> {typing.Status} {typing.Detail}");
                }
                else if (ownsTyping)
                {
                    log(parked
                        ? $"{Short(session.Id)} (pid {pid}) has a parked lane, so /exit is not typed"
                        : notReady is not null
                        ? $"{Short(session.Id)} (pid {pid}) has not been seen ready since it was started here, so /exit is not typed"
                        : $"{Short(session.Id)} (pid {pid}) is asking a question, so /exit is not typed");
                }
            }
            finally { if (ownsTyping && pendingWorker is null) { gate.DoneTyping(); } }

            var remaining = options.Grace - options.Time.GetElapsedTime(began);
            if ((typed || fleetRecovery || uncertainEnter) && await held.WaitForExitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)
                && (!fleetRecovery || pendingWorker is null && gate.WorkerProof() is null))
            {
                log($"ended {Short(session.Id)}: exited cleanly (pid {pid})");
                return Ended(false);
            }
            // Enter can close the console before its worker reports success. Lost acknowledgement
            // is not proof of refusal, and must never authorize a termination or another Enter.
            if (uncertainEnter)
            {
                log($"self-end of {Short(session.Id)} (pid {pid}) uncertain after Enter; no termination attempted");
                return Failed("the /exit Enter may have been sent, so the session may have ended; check at the machine");
            }
            if (probe.Active() is { } started)
            {
                return Failed($"{started}, so the host stopped short of terminating the session; check at the machine");
            }
            // An agent cannot confirm interrupting work that began during the graceful wait.
            if (!personConfirmation && CheckAgent(fleetRecovery && held.RootExited) is { } terminationRefusal)
            { return fleetRecovery && (typed || pendingWorker is not null) ? Failed("still-running") : terminationRefusal; }
            if (Revoked()) { return NoLongerAllowed(); }
            // A failed injector worker, this stop's or an earlier delivery's, may still be typing:
            // terminating would let the id pass to another process it could type into.
            if (pendingWorker is not null || gate.WorkerProof() is not null)
            {
                hold = true;
                log($"end of {Short(session.Id)} (pid {pid}) not terminated: an injector worker is not proven gone");
                return Failed("a typing attempt may still be running, so the host kept the session's process held and did not end it; check at the machine");
            }
            // A self-end ends a session only through its own /exit, typed whole: one that could not type it (no typing
            // turn, or a session asking or not yet ready) is refused, never terminated (#6202 review).
            if (stillAllowed is not null && !typed)
            {
                log($"self-end of {Short(session.Id)} (pid {pid}) not terminated: /exit was not typed");
                return Refused("the session could not be sent /exit, so nothing was ended; try again once it is idle");
            }
            StopResult? treeRefusal = null;
            bool Authorized() { treeRefusal = CheckAgent(held.RootExited); return treeRefusal is null; }
            var tree = fleetRecovery ? held.TerminateTree(Authorized) : null;
            var refused = fleetRecovery ? tree!.Diagnostic : held.Terminate();
            if (treeRefusal is not null) { return typed ? Failed("still-running") : treeRefusal; }
            if (refused is not null) { log($"end of {Short(session.Id)} (pid {pid}) could not terminate: {refused}"); }
            if (await held.WaitForExitAsync(options.TerminateWait) && (!fleetRecovery || tree!.Complete && gate.WorkerProof() is null))
            {
                log($"ended {Short(session.Id)}: {(typed ? $"did not exit within {options.Grace.TotalSeconds:0} s; " : "")}terminated pid {pid}");
                return Ended(true);
            }
            if (!personConfirmation) { return Failed("still-running"); }
            return Failed(refused is not null
                ? "the machine couldn't end the session"
                : "the session's process was terminated but has not exited; check at the machine");
        }
        finally
        {
            // On every path, a refusal included: the id must not pass on while any worker is unproven.
            if (!hold && gate.WorkerProof() is null) { held.Dispose(); }
            else
            {
                uncertainProcesses.TryAdd(held, 0);
                _ = ReleaseWhenQuietAsync(held, pendingWorker);
            }
        }
    }

    // own: this stop's failed worker, whose typing slot it still holds.
    async Task ReleaseWhenQuietAsync(IHeldProcess held, Task? own)
    {
        try
        {
            if (own is not null) { await own; }
            while (gate.WorkerProof() is { } others) { await others; }
        }
        catch (Exception e)
        {
            log($"injector quiescence remains unknown for pid {held.Id}; retaining its handle{(own is null ? "" : " and typing fence")}: {e.Message}");
            return;
        }
        held.Dispose();
        uncertainProcesses.TryRemove(held, out _);
        if (own is not null) { gate.DoneTyping(); }
    }

    // A Copilot question, a subagent's included, written since the session source last read
    // the transcript. One that cannot be read cannot say nothing is asking.
    bool CopilotAsking(Session session)
    {
        if (session.Agent != AgentKind.Copilot || !Guid.TryParseExact(session.Id, "D", out _)) { return false; }
        var state = CopilotPrompts.Before(Path.Combine(options.CopilotHome, "session-state", session.Id, "events.jsonl"));
        return !state.Readable || state.Asking;
    }

    bool MayBeAsking(Session session, out string? notReady)
    {
        notReady = LaunchHeld?.Invoke(session.Id);
        return session.Question is not null || notReady is not null || CopilotAsking(session);
    }

    // lane: whether the session's lane error was read live from its stop row.
    internal static bool Recoverable(Session session, bool lane = true) => session.Status is SessionStatus.Idle or SessionStatus.Working or SessionStatus.Errored
        && (session.Attention?.Kind is AttentionKind.Error or AttentionKind.NotResponding
            || lane && session.Attention is null && session.Question is null && session.QueueDeferral?.LaneError is not null);

    string? ConfirmationHint(Session session, bool? asking = null, bool unaged = false, bool recovery = false) =>
        Doing(session, unaged, recovery && Recoverable(session)) ?? ((asking ?? MayBeAsking(session, out _)) ? "this session may be asking a question" : null);

    async Task SetEndingAsync(string id, bool ending)
    {
        try { await source.SetEndingAsync(id, ending); }
        catch (Exception) { }
    }

    // What a second press would interrupt, as agent-ha-bridge's Get-DaemonStopConfirmHint
    // says it; null for an idle session, which ends on one press.
    // unaged: an agent's End asks what the host still holds, not what the shown background dropped after Limits.BackgroundShellStale (#1396).
    static string? Doing(Session s, bool unaged = false, bool recovery = false) => s.Status switch
    {
        SessionStatus.Working when !recovery => "this session is still working",
        SessionStatus.Waiting => "this session is waiting on you",
        _ when (unaged ? s.BackgroundUnaged ?? s.Activity.Background : s.Activity.Background) is { Agents: > 0 } => "this session is waiting for background agents it started",
        _ when (unaged ? s.BackgroundUnaged ?? s.Activity.Background : s.Activity.Background) is not null => "this session is waiting for background commands it started",
        _ => null,
    };

    // Whether this press confirms a first press of the same session against the same process,
    // within the window. Only positive proof confirms; why not, when a token was sent.
    bool Confirms(string sessionId, string? token, int pid, DateTimeOffset startedAt, out string? why)
    {
        why = null;
        if (token is null) { return false; }
        lock (armsGate)
        {
            var arm = arms.TryGetValue(sessionId, out var list) ? list.FirstOrDefault(a => string.Equals(a.Token, token, StringComparison.Ordinal)) : null;
            if (arm is null || options.Time.GetUtcNow() - arm.At > options.ConfirmWindow)
            {
                why = "the first press has lapsed";
                return false;
            }
            if (arm.ProcessId != pid || !Same(arm.StartedAt, startedAt))
            {
                why = "the session's process has changed since the first press";
                return false;
            }
            arms.Remove(sessionId);
            return true;
        }
    }

    string ArmFor(string sessionId, int pid, DateTimeOffset startedAt)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var now = options.Time.GetUtcNow();
        lock (armsGate)
        {
            foreach (var id in arms.Keys.ToList())
            {
                arms[id].RemoveAll(a => now - a.At > options.ConfirmWindow);
                if (arms[id].Count == 0) { arms.Remove(id); }
            }
            if (!arms.TryGetValue(sessionId, out var list)) { arms[sessionId] = list = []; }
            list.Add(new Arm(token, pid, startedAt, now));
        }
        return token;
    }

    void Disarm(string sessionId)
    {
        lock (armsGate) { arms.Remove(sessionId); }
    }

    // Two readings of one creation time, which may differ by rounding but never by more.
    static bool Same(DateTimeOffset a, DateTimeOffset b) => Math.Abs((a - b).Ticks) <= TimeSpan.TicksPerMillisecond;

    static string Short(string id) => id.Length > 8 ? id[..8] : id;

    static StopResult Ended(bool forced) => new(StopOutcome.Ended) { Forced = forced ? true : null };
    static StopResult AuditRefused() => Refused("the host could not record the stop; check at the machine");
    static StopResult NoLongerAllowed() => Refused("the end is no longer authorized; nothing more was done");
    static StopResult Refused(string reason) => new(StopOutcome.Refused, reason);
    static StopResult Stale(string reason) => new(StopOutcome.Stale, reason);
    static StopResult Failed(string reason) => new(StopOutcome.Failed, reason);
    static StopResult Busy() => new(StopOutcome.Busy, "an answer or reply to this session is being delivered, or it is already being ended");
}

// macOS and Linux, until delivery through tmux exists: hello never offers sessions.stop, and a
// stop sent anyway is refused without touching anything.
public sealed class UnsupportedPlatformStopper : ISessionStopper
{
    public bool Available => false;

    public Task<StopResult> StopAsync(StopRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new StopResult(StopOutcome.Refused, "ending sessions is not supported on this platform yet; end it at the machine"));
}
