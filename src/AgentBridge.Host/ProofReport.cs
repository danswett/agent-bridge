using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Local.Updates;

namespace AgentBridge.Host;

// What ProofReport reads of the running host. Each is something the host already holds or does: the report opens nothing
// of its own but one connection to the host's own pipe.
sealed record ProofInputs
{
    public required string Version { get; init; }
    public required string Payload { get; init; }
    public required string Profile { get; init; }
    // Where the report is also written: the installation's root, only where the supervisor owns updates. Null writes nothing.
    public string? Root { get; init; }
    // The host has opened everything it opens before it serves, and serves (HostStartGate).
    public required Func<bool> Serving { get; init; }
    public required Func<CancellationToken, Task<bool>> PipeAnswers { get; init; }
    // One whole discovery pass (ISessionSource.CaptureStopSafety): the sessions that were running are listed again.
    public required Func<SessionStopSafetySnapshot?> Pass { get; init; }
    // Asks for a fresh pass (SessionSource.SearchAfreshAsync). Only passes after it count: the one the host's start took
    // came before it could tell headless sessions apart, so resumed ones and their missing keepers were left out.
    public Func<CancellationToken, Task> Fresh { get; init; } = _ => Task.CompletedTask;
    public required Func<string, bool> Headless { get; init; }
    // The sessions whose keeper has registered with this host.
    public required Func<IReadOnlyCollection<string>> KeeperSessions { get; init; }
    public required Func<RelayState> Relay { get; init; }
    public Func<string?> StoreFault { get; init; } = () => null;
    // The typed sends the last host was ended in (TypedSendMarks.Previous); null while that read is still running, and the report
    // is not final until it is in, within its 20 s (Copilot on #10798: the file is gone once read, so a later read has nothing).
    public Func<IReadOnlyList<CutSend>?> CutSends { get; init; } = () => [];
    public Func<(int Pid, long Started)> Self { get; init; } = () => { using var self = System.Diagnostics.Process.GetCurrentProcess(); return (self.Id, HostStart.Of(self.StartTime)); };
    public TimeProvider Time { get; init; } = TimeProvider.System;
    // Where the two store reads run, off the look. The tests run them inline, so each has landed by the next look.
    public Action<Action> Off { get; init; } = call => ThreadPool.QueueUserWorkItem(_ => call());
    // Told, with how long, each time the report is about to wait on Time; the tests move their fake clock only then.
    public Action<TimeSpan> Waiting { get; init; } = _ => { };
}

// #8403 (epic #8397): the host's proof that it serves, said on every start (HostProof says what each member means). It runs
// beside the start: nothing waits for it, it reads what the host already holds, and the host never reads it back.
// It looks every Poll until the report is final: the pipe answers, a whole discovery pass has listed the sessions, every
// headless session's keeper has registered and the last host's typed-send marks have been read; or Within is over, and then whatever is still missing is said by name.
// The relay is read at each look and never waited for. A keeper that is not back is named, not failed on: keepers come
// back on their own clock (11 to 23 s measured), which is outside what a new host controls.
sealed class ProofReport(ProofInputs host, Action<string> log)
{
    // What a proof says, apart from when: a look publishes a proof only when this changes. Each value is delimited, so no two
    // different proofs (21 sessions and 3 keepers, 2 and 13) say the same (#10780 review).
    internal static string Said(HostProof proof) => string.Join('\u001f', new object[] { proof.Final, proof.PipeAnswered, proof.StoresOpen,
        proof.Reattached, proof.Relay, proof.Sessions, proof.Keepers, proof.Unresolved.Count, proof.CutSends?.Count ?? 0 }.Concat(proof.Unresolved));

    // #8403's bound: the supervisor gives a new host this long to prove itself (HostSwitcher.ProofWithin, #9510).
    public static readonly TimeSpan Within = TimeSpan.FromSeconds(20);
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan PipeWait = TimeSpan.FromSeconds(5);

    // Names this process from the first answer, so host.proof never says pid 0 to a caller that binds on it.
    HostProof current = First(host);

    static HostProof First(ProofInputs host)
    {
        var (pid, started) = host.Self();
        return new(host.Version, InstallStateFile.FolderOf(host.Payload), host.Profile, pid, started, host.Time.GetUtcNow(), false,
            false, false, false, RelayState.Off, 0, 0, []);
    }

    // host.proof: what is known now, with the relay as it is this moment. Asked on the pipe, the answer is itself the
    // pipe answering, so the caller is not told "not yet" by the very thing that proves otherwise.
    public HostProof Now(bool onThePipe = false)
    {
        var said = Volatile.Read(ref current);
        return said with { Relay = host.Relay(), PipeAnswered = said.PipeAnswered || onThePipe };
    }

    IReadOnlyList<CutSend>? Cut()
    {
        try { return host.CutSends(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; }
    }

    public static ProofReport Start(ProofInputs host, Action<string> log, CancellationToken stopping)
    {
        var report = new ProofReport(host, log);
        _ = Task.Run(() => report.RunAsync(stopping), CancellationToken.None);
        return report;
    }

    // Dark (#8397): the installation's root where update-owner.json names the supervisor, else null. Then no report runs,
    // and host.proof answers "unknown op", as a host from before it does.
    public static string? SupervisorRoot(string payload) => UpdateOwner.RootOf(payload) is { } root && UpdateOwner.Supervisor(root) ? root : null;

    // Never throws: a report that fails says so in the log and leaves the last one standing.
    internal async Task RunAsync(CancellationToken stopping)
    {
        // The fresh pass is asked for as long as the report runs, never after.
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            var time = host.Time;
            var began = time.GetTimestamp();
            // Whether each session of the last whole pass is headless, as far as that could be read: reconciled with every
            // pass, so a session a later pass adds is asked about and one it drops is forgotten.
            Dictionary<string, bool> kinds = [];
            // Both store reads run off the look, one at a time: a store that blocks (InboxStore.Open waits on its mutex)
            // leaves its answer unread, never the report late. Until a keeper read lands, the last one stands.
            Task<(string Id, bool? Headless)[]>? reading = null;
            Task<IReadOnlyCollection<string>>? keeping = null;
            IReadOnlyCollection<string> back = [];
            // Nothing is final before a keeper read's answer is in: an empty pass once went final on the look that began it.
            var keepersIn = false;
            SessionStopSafetySnapshot? seen = null;
            Task? fresh = null;
            // last is what was last said; written is what the file holds. A write that fails is tried again at every look
            // until the file holds what was said, so one locked moment never leaves the supervisor an earlier report.
            string? last = null, written = null;
            var failing = false;
            void Write(HostProof proof, string said)
            {
                if (host.Root is not { } root || written == said) { return; }
                if (InstallStateFile.WriteProof(root, proof))
                {
                    if (failing) { log("proof: the report beside the record is written again"); }
                    (written, failing) = (said, false);
                }
                else if (!failing)
                {
                    failing = true;
                    log("proof: the report beside the record could not be written; it is tried again at each look, and the pipe still answers it");
                }
            }
            var pipe = false;
            while (true)
            {
                var left = Within - time.GetElapsedTime(began);
                var serving = host.Serving();
                // An answer counts only inside the budget: one that returns after it (a probe that blocked) proves nothing.
                if (serving && !pipe && left > TimeSpan.Zero)
                { pipe = await AnswersAsync(left < PipeWait ? left : PipeWait, stopping).ConfigureAwait(false) && time.GetElapsedTime(began) < Within; }
                // Only a pass after the fresh one asked for counts (ProofInputs.Fresh); one that fails is asked for again. Asked off
                // the look: SearchAfreshAsync runs discovery, store reads included, before it returns its task.
                if (serving && fresh is null or { IsFaulted: true } or { IsCanceled: true }) { fresh = Off(() => host.Fresh(asking.Token)).Unwrap(); }
                // A pass under way says nothing new: the last whole one stands.
                var pass = serving && fresh is { IsCompletedSuccessfully: true } ? (seen = host.Pass() ?? seen) : null;
                string[] ids = [.. (pass?.Sessions ?? []).Select(s => s.Session.Id)];
                foreach (var (id, known) in reading is { IsCompletedSuccessfully: true } ? reading.Result : []) { if (known is { } k) { kinds[id] = k; } }
                if (reading is { IsCompleted: true }) { reading = null; }
                foreach (var gone in kinds.Keys.Except(ids).ToArray()) { kinds.Remove(gone); }
                string[] unsure = [.. ids.Where(id => !kinds.ContainsKey(id))];
                if (reading is null && unsure.Length > 0) { reading = Off(() => unsure.Select(id => (id, IsHeadless(id))).ToArray()); }
                keeping ??= Off(host.KeeperSessions);
                if (keeping.IsCompleted) { if (keeping.IsCompletedSuccessfully) { (back, keepersIn) = (keeping.Result, true); } keeping = null; }
                var awaited = ids.Where(id => kinds.GetValueOrDefault(id) && !back.Contains(id)).ToArray();
                List<string> unresolved = [];
                if (pass?.Held is { } held) { unresolved.Add($"discovery held: {held.Reason}"); }
                if (host.StoreFault() is { } fault) { unresolved.Add($"inbox store: {fault}"); }
                unresolved.AddRange((pass?.Sessions ?? []).Where(s => s.Process is not { Id: > 0 }).Select(s => $"session {s.Session.Id}: its process is unknown"));
                unresolved.AddRange(awaited.Select(id => $"session {id}: its keeper has not registered"));
                unresolved.AddRange(unsure.Select(id => $"session {id}: whether it is headless could not be read"));
                if (unresolved.Count > HostProof.MostUnresolved)
                { unresolved = [.. unresolved.Take(HostProof.MostUnresolved - 1), $"and {unresolved.Count - HostProof.MostUnresolved + 1} more"]; }
                left = Within - time.GetElapsedTime(began);
                var cut = Cut();
                var final = left <= TimeSpan.Zero || (pipe && pass is not null && keepersIn && awaited.Length == 0 && unsure.Length == 0 && cut is not null);
                var proof = new HostProof(host.Version, current.Folder, host.Profile, current.Pid, current.Started, time.GetUtcNow(), final, pipe, serving,
                    pass is not null, host.Relay(), pass?.Sessions.Count ?? 0, back.Count, unresolved, cut ?? []);
                // Said again only when something in it changed, so a start says it a handful of times and then never again.
                var now = Said(proof);
                if (now != last) { last = now; Volatile.Write(ref current, proof); }
                Write(Volatile.Read(ref current), last);
                if (final)
                {
                    var served = proof.ToProof();
                    log($"proof: {(served.Serving ? "serving" : $"not serving ({served.Missing})")} {time.GetElapsedTime(began).TotalSeconds:0.0} s after it began: {proof.Sessions} session(s), "
                        + $"{proof.Keepers} keeper(s), relay {proof.Relay.ToString().ToLowerInvariant()}{(unresolved.Count == 0 ? "" : $"; unresolved: {string.Join("; ", unresolved)}")}");
                    // The final report is what a supervisor decides on: its write is tried again for as long again, then given up.
                    var retrying = time.GetTimestamp();
                    while (host.Root is not null && written != last && time.GetElapsedTime(retrying) < Within)
                    {
                        await DelayAsync(Poll, stopping).ConfigureAwait(false);
                        Write(Volatile.Read(ref current), last);
                    }
                    if (host.Root is not null && written != last) { log("proof: the final report beside the record could not be written; the pipe still answers it"); }
                    return;
                }
                // No wait runs past the budget; with none left (it ran out during this look), the next look is the final one.
                left = Within - time.GetElapsedTime(began);
                if (left > TimeSpan.Zero) { await DelayAsync(left < Poll ? left : Poll, stopping).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"proof: the report stopped ({e.GetType().Name}); what it last said stands"); }
        finally { asking.Cancel(); }
    }

    // A session whose input is its inbox is a headless one. One that cannot be read is null: asked again at the next
    // look, never taken as typed. A store that cannot be read is said by StoreFault, not here.
    bool? IsHeadless(string session)
    {
        try { return host.Headless(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    Task<T> Off<T>(Func<T> read)
    {
        var made = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Off(() => { try { made.SetResult(read()); } catch (Exception e) { made.SetException(e); } });
        return made.Task;
    }

    // The timer is set before Waiting is told, so a clock moved at once still ends it.
    Task DelayAsync(TimeSpan wait, CancellationToken stopping)
    {
        var delay = Task.Delay(wait, host.Time, stopping);
        host.Waiting(wait);
        return delay;
    }

    // One bounded try: no answer in the wait, or a failure, is "not yet", and the next look tries again.
    async Task<bool> AnswersAsync(TimeSpan wait, CancellationToken stopping)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            // Off the look too: a probe that blocks before it returns its task must not hold the look past its wait.
            var answer = Off(() => host.PipeAnswers(bound.Token)).Unwrap().WaitAsync(wait, host.Time, stopping);
            if (!answer.IsCompleted) { host.Waiting(wait); }
            return await answer.ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException && !stopping.IsCancellationRequested) { return false; }
        finally { bound.Cancel(); }
    }
}
