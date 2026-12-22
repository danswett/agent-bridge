using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// What converting a typed session to headless came to at its console. Exited: the console is gone; Refusal is then null when the session was
// adopted, or why adopting it failed. Not exited: Refusal says why, nothing was adopted, and the session is still typed. Console is the
// process that exited and what a self-relaunch put around it, which no later holder check counts as another holder. Typed: /exit reached
// the console (or its typing was interrupted) but it did not exit in time, so it was written to and may still exit.
public sealed record HeadlessExit(bool Exited, string? Refusal, IReadOnlySet<SessionProcess>? Console = null, bool Typed = false);

public sealed partial class StopService
{
    public static readonly TimeSpan HeadlessExitWait = TimeSpan.FromSeconds(30);

    // Convert to headless (inbox-contract §7.6): /exit is typed into the console of an idle Copilot session that nothing is asking, the way an
    // end types it. The process is bound by id and start time and held open, delivery admission, the session's claim and the typing slot are
    // held, the input box is verified empty, and the session is checked again at the worker's slot. The console is never terminated: one that
    // does not exit within wait stays typed. adopt runs once it has exited, still under the claim, so no delivery reaches the session between
    // its console and its inbox; it returns why it could not adopt, or null. Between turns only: a session that is working, waiting, running
    // background work, or may be asking is refused, and so is one another runtime may hold too (ISessionSource.OtherHolder): checked before
    // anything is typed and again once the console exited, before adopting.
    public async Task<HeadlessExit> ExitToHeadlessAsync(string sessionId, Guid key, Func<string?> adopt, TimeSpan wait)
    {
        if (!options.PlatformSupported) { return No("unsupported-platform"); }
        if (probe.Active() is { } active) { return No(active); }
        using var admission = gate.TryEnterDelivery();
        if (admission is null) { return No("host-stopping"); }
        if (source.GetForDelivery(sessionId) is not { } session) { return No("session-ended"); }
        if (session.Agent != AgentKind.Copilot) { return No("not-copilot"); }
        if (source.ProcessOf(sessionId) is not { StartedAt: { } startedAt } bound) { return No("process-unknown"); }
        var pid = bound.Id;
        if (Unfit(session) is { } unfit) { return No(unfit); }
        var console = new HashSet<SessionProcess> { new(pid, startedAt) };
        if (source.OtherHolder(sessionId, console) is { } holder) { log($"{Short(sessionId)} is not converted to headless: {holder}"); return No(holder); }
        var opened = control.Open(pid, startedAt);
        if (opened.Refusal is { } refusal) { return No(refusal); }
        if (opened.Process is not { } held) { return No("session-ended"); }
        if (!gate.TryClaim(sessionId, key)) { held.Dispose(); return No("busy"); }
        Task? pendingWorker = null;
        try
        {
            using var typingWait = new CancellationTokenSource(options.Grace, options.Time);
            try { await gate.WaitToTypeAsync(typingWait.Token); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { return No("busy"); }
            try
            {
                using var deadline = new CancellationTokenSource(options.Grace, options.Time);
                if (Recheck() is { } changed) { return No(changed); }
                ConsoleScreen? screen = null;
                try { screen = await injector.ReadScreenAsync(pid, deadline.Token); }
                catch (Exception e) when (e is not OutOfMemoryException) { log($"headless conversion of {Short(sessionId)} could not verify its input box: {e.GetType().Name}"); }
                if (screen?.Rows is not { } rows || SubmitGuard.ForStop(AgentKind.Copilot, rows) is not { } box
                    || SubmitGuard.ReadCopilot(rows) is not { Box: { } read, State: { Working: false, BackgroundOnly: false, BackgroundWait: false } })
                { return No("composer-busy"); }
                // An end's box admits a working footer; this one is typed between turns only, so a turn's footer must not appear up to the key.
                box = box with { Checks = [.. box.Checks!, new(read.Rows[^1].Row + 1, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] };
                string? late = null;
                // Screen reads share the injector's slot, and a turn can start after the worker attaches, so the checks above are made again
                // at the slot and at the key.
                var plan = ExitKeys.Pinned(box) with { Proceed = () => late = Recheck(), Final = () => late = Recheck() };
                InjectionResult typing;
                try { typing = await injector.InjectAsync(pid, plan, deadline.Token); }
                catch (InjectorWorkerException e) when (e.Exited.IsCompletedSuccessfully) { typing = new(InjectionStatus.Interrupted, e.Message); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    pendingWorker = e is InjectorWorkerException worker ? worker.Exited : Task.FromException(e);
                    typing = new(InjectionStatus.Interrupted, e.Message);
                }
                log($"typed /exit into {Short(sessionId)} (pid {pid}) to convert it to headless -> {typing.Status} {typing.Detail}");
                if (typing.Status == InjectionStatus.NothingTyped && pendingWorker is null) { return No(late ?? "exit-not-typed"); }
            }
            finally { if (pendingWorker is null) { gate.DoneTyping(); } }
            if (!await held.WaitForExitAsync(wait))
            {
                log($"{Short(sessionId)} (pid {pid}) did not exit within {wait.TotalSeconds:0} s, so it stays a typed session");
                return new(false, "console-did-not-exit", Typed: true);
            }
            // A runtime that resumed it while its console was exiting keeps it: never adopted beside one.
            var notAdopted = source.OtherHolder(sessionId, console);
            if (notAdopted is null)
            {
                try { notAdopted = adopt(); }
                catch (Exception e) when (e is not OutOfMemoryException) { notAdopted = $"adopt-failed: {e.GetType().Name}"; }
            }
            if (notAdopted is not null) { log($"{Short(sessionId)} exited but was not adopted: {notAdopted}"); }
            return new(true, notAdopted, console);
        }
        finally
        {
            gate.Release(sessionId, key);
            if (pendingWorker is null && gate.WorkerProof() is null) { held.Dispose(); }
            else
            {
                uncertainProcesses.TryAdd(held, 0);
                _ = ReleaseWhenQuietAsync(held, pendingWorker);
            }
        }

        // The same session, process and fitness, read again.
        string? Recheck() =>
            probe.Active() is { } now ? now
            : source.GetForDelivery(sessionId) is not { } current ? "session-ended"
            : source.ProcessOf(sessionId) is not { StartedAt: { } at } rebound || rebound.Id != pid || !Same(at, startedAt)
                || processes.GetAgentProcesses(AgentKind.Copilot).FirstOrDefault(p => p.Id == pid) is not { StartedAt: { } running } || !Same(running, startedAt)
                ? "session-ended"
            : Unfit(current) ?? source.OtherHolder(sessionId, console);

        static HeadlessExit No(string reason) => new(false, reason);
    }

    // Why a session is not to be converted: already inbox-owned, or not between turns (working, waiting on someone, background work, a lane
    // error, or a question that may be showing: one the transcript holds, a Copilot transcript that cannot be read, or a launch here not yet
    // seen ready).
    string? Unfit(Session s) =>
        options.InputOwnership?.InboxOwns(s.Id) == true ? "already-headless"
        : s.Status != SessionStatus.Idle || Doing(s, unaged: true) is not null ? "in-turn"
        : s.QueueDeferral?.LaneError is not null ? "lane-error"
        : MayBeAsking(s, out var notReady) ? notReady is not null ? "not-ready" : "asking"
        : null;
}
