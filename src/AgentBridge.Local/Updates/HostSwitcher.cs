namespace AgentBridge.Local.Updates;

// Switched: the host from `to` proved itself, and the record says so. Returned: it did not; the version that worked was
// started again and the failed proof counted. Unfinished: the sequence stopped where the next look goes on from.
public enum SwitchResult { Switched, Returned, Unfinished }

// State is the record as this run left it. HostAway is from the old host being gone to the new one proving itself
// (or, returned, to the previous one being started); null when no host was started here.
// Uncounted is a failed proof the record would not take: it is not lost, the next look carries it (Observed.Uncounted)
// and the planner has it written before anything else.
public sealed record SwitchOutcome(SwitchResult Result, InstallState State, string Said, TimeSpan? HostAway, bool EndedByForce, Proof? Proof,
    FailedProof? Uncounted = null);

// #8403 (epic #8397): one profile's switch, start to finish, over IHostProcesses. Nothing in the product calls it yet.
//
// Every stop on main is a request: a turn that never ends or either of two latches refuses it for ever (audit rows
// 40-48), and SwitchExit, the unwired switch this takes its order from, asked and then waited out a deadline without
// ever ending anything. Here the ask is a courtesy with a 3 s clock running beside it, and the new host has 20 s to
// prove itself or the version that worked is started again at once.
//
// Nothing is kept between the steps but the record: stop after any one of them and Reconcile.Next names the step that
// goes on from there. `write(expected, next)` is InstallStateFile.Write for the root: the written record, or null.
public sealed class HostSwitcher(IHostProcesses hosts, Func<InstallState, InstallState, InstallState?> write, TimeProvider time, Action<string> log)
{
    // The old host is ended this long after it was asked, whatever it answered (#8397, decision D3).
    public static readonly TimeSpan HandOver = TimeSpan.FromSeconds(3);
    // The new host proves itself within this, or the previous version is started again.
    public static readonly TimeSpan ProofWithin = TimeSpan.FromSeconds(20);
    // A call into the machine that has not returned after this long is given up on (Off).
    public static readonly TimeSpan CallWithin = TimeSpan.FromSeconds(5);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    // Moves active-slot.json to the version just committed (Step.MovePointer's writer); false when it could not.
    // After the record, never before: a crash between the two leaves a pointer the next look moves.
    public Func<VersionRef, bool>? MovePointer { get; init; }
    // Where a call into the machine runs: on the pool, never on the sequence. A call that blocks before it returns, or
    // a cancellation callback that blocks, then holds a pool thread and not a deadline. Tests run it in place.
    public Action<Action> Run { get; init; } = work => ThreadPool.UnsafeQueueUserWorkItem(_ => work(), null);

    // The profiles with a switch under way, or with a start one gave up on that has not returned (#8873). A start that
    // returns late is a host the next look sees; one started beside it would be a second host of the profile. So a
    // profile's claim is taken and its start made in one step, and the claim outlives the switch until the given-up
    // start returns. Held by the switcher: the one that runs a root's switches is the one whose claims count.
    readonly HashSet<string> claimed = [];

    public bool Claimed(string profile) { lock (claimed) { return claimed.Contains(profile); } }

    public async Task<SwitchOutcome> RunAsync(string profile, InstallState state, VersionRef to, HostSeen? old, CancellationToken ct = default)
    {
        bool taken;
        lock (claimed) { taken = claimed.Add(profile); }
        if (!taken)
        {
            return Said(SwitchResult.Unfinished, state, $"{profile}'s host is being switched, or a start given up on has not returned; nothing is "
                + "started beside it, and the next look sees what runs", null, false, null);
        }
        var late = new List<Task>();
        try { return await SwitchAsync(profile, state, to, old, late, ct).ConfigureAwait(false); }
        finally
        {
            if (late.Count == 0) { Unclaim(profile); }
            else { _ = Task.WhenAll(late).ContinueWith(_ => Unclaim(profile), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); }
        }
    }

    void Unclaim(string profile) { lock (claimed) { claimed.Remove(profile); } }

    // Every bound is measured on the clock that only goes forward (GetTimestamp): a wall clock set back mid-switch
    // would otherwise leave an old host unended for an hour, and one set forward would fail a healthy host's proof at
    // once. The wall clock is read for one thing, the time written beside a failed proof.
    async Task<SwitchOutcome> SwitchAsync(string profile, InstallState state, VersionRef to, HostSeen? old, List<Task> late, CancellationToken ct)
    {
        // A release on trial, or (to is current) a host being put on the version the record already names.
        var trial = to != state.Current;
        var back = (trial ? state.Current : state.Previous) ?? to;

        // The record first, and always: pending names the folder before anything runs from it, and a record that
        // cannot be written stops the switch here, before a host is touched. Without this write a machine whose record
        // could not take the failed-proof count would end and start its host on every look.
        if (write(state, trial ? state.OnTrial(to) : state) is not { } recorded)
        { return Said(SwitchResult.Unfinished, state, $"the record could not be written, so nothing was done to {profile}'s host", null, false, null); }

        var forced = false;
        long? gone = null;
        HostSeen? started;
        if (old is not null && Reconcile.SameFolder(old.Folder, to.Folder) && hosts.Alive(old.Pid, old.Started))
        {
            // An earlier run got this far and stopped: the host is already the one on trial, and only its proof is owed.
            started = old;
        }
        else
        {
            if (old is not null && hosts.Alive(old.Pid, old.Started))
            {
                var asked = time.GetTimestamp();
                var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = AskAsync(old, asking.Token);
                while (hosts.Alive(old.Pid, old.Started) && HandOver - time.GetElapsedTime(asked) is { } left && left > TimeSpan.Zero)
                { await Task.Delay(left < Poll ? left : Poll, time, CancellationToken.None).ConfigureAwait(false); }
                Release(asking);
                if (hosts.Alive(old.Pid, old.Started))
                {
                    forced = true;
                    log($"switch: {profile}'s host (pid {old.Pid}) had not left {HandOver.TotalSeconds:0} s after it was asked; ending it");
                    var ended = await Unstopped(() => hosts.End(old.Pid, old.Started)).ConfigureAwait(false);
                    if (ended is not (true, true))
                    {
                        return Said(SwitchResult.Unfinished, recorded, $"{profile}'s host (pid {old.Pid}) {NotEnded(ended.Returned)}, so {to.Version} was not started; "
                            + "the next look tries again", null, true, null);
                    }
                }
            }
            gone = time.GetTimestamp();
            var start = await Unstopped(() => hosts.Start(profile, to), late).ConfigureAwait(false);
            // A start that may still happen: nothing is started beside it. The next look sees what runs.
            if (!start.Returned) { return Said(SwitchResult.Unfinished, recorded, $"starting {to.Version} {NotBack}; nothing is started over it, and the next look sees what runs", null, forced, null); }
            started = start.Value;
        }

        Proof? proof = null;
        var since = time.GetTimestamp();
        var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // One read at a time: a read that never comes back is waited on, never asked again beside itself.
        Task<Proof?>? read = null;
        while (started is not null && hosts.Alive(started.Pid, started.Started) && ProofWithin - time.GetElapsedTime(since) is { } left && left > TimeSpan.Zero)
        {
            read ??= ReadAsync(started, reading.Token, ct);
            if (!read.IsCompleted)
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAny(read, Task.Delay(left < Poll ? left : Poll, time, waiting.Token)).ConfigureAwait(false);
                waiting.Cancel();
                ct.ThrowIfCancellationRequested();
                continue;
            }
            proof = await read.ConfigureAwait(false) ?? proof;
            read = null;
            if (proof is { Serving: true }) { break; }
            await Task.Delay(left < Poll ? left : Poll, time, ct).ConfigureAwait(false);
        }
        Release(reading);

        if (proof is { Serving: true })
        {
            TimeSpan? away = gone is { } wentAt ? time.GetElapsedTime(wentAt) : null;
            var relay = proof.RelayConnected ? "" : "; the relay is not connected yet";
            var unresolved = proof.Unresolved.Count == 0 ? "" : $"; not re-attached: {string.Join(", ", proof.Unresolved)}";
            if (!trial) { return Said(SwitchResult.Switched, recorded, $"{profile}'s host is on {to.Version}{relay}{unresolved}", away, forced, proof); }
            // One write: until it lands the machine is on the old version with a release on trial, after it on the new.
            return write(recorded, recorded with { Current = to, Previous = state.Current, Pending = null }) is { } committed
                ? Said(SwitchResult.Switched, committed, $"updated to {to.Version}{relay}{unresolved}{Pointed(to)}", away, forced, proof)
                : Said(SwitchResult.Unfinished, recorded, $"{to.Version} is serving but the record could not be written; the next look reads its proof again", away, forced, proof);
        }

        var why = started is null ? "could not be started"
            : !hosts.Alive(started.Pid, started.Started) ? "exited before it proved itself"
            : proof is null ? $"gave no proof within {ProofWithin.TotalSeconds:0} s"
            : $"was not serving within {ProofWithin.TotalSeconds:0} s ({proof.Missing})";
        var failed = started is null ? (true, true) : await Unstopped(() => hosts.End(started.Pid, started.Started)).ConfigureAwait(false);
        if (failed is not (true, true))
        {
            // Two hosts of one profile cannot run, so the previous one is not started over it. Not counted: the next
            // look finds this host on the pending folder and reads its proof again.
            return Said(SwitchResult.Unfinished, recorded, $"{to.Version}'s host {why} and {NotEnded(failed.Item1)} (pid {started!.Pid}); the next look tries again", null, forced, proof);
        }
        // The version that worked comes back before anything is written: the host being away is what a person sees.
        var returned = await Unstopped(() => hosts.Start(profile, back), late).ConfigureAwait(false);
        TimeSpan? down = gone is { } at ? time.GetElapsedTime(at) : null;
        var failedAt = time.GetUtcNow();
        var counted = write(recorded, recorded.WithFailedProof(to.Version, failedAt));
        return Said(SwitchResult.Returned, counted ?? recorded, $"could not switch to {to.Version}: its host {why}. "
            + (returned is (true, not null) ? $"Still on {back.Version}, which was started again"
                : !returned.Returned ? $"Starting {back.Version} again {NotBack}; the next look sees what runs"
                : $"{back.Version} could not be started again either; the next look starts it")
            + (counted is not null ? $" (failed proof {counted.FailedProofsOf(to.Version, failedAt)} of {InstallState.FailedProofLimit})"
                : "; this failed proof could not be written to the record, so the next look is handed it to count"),
            down, forced, proof, counted is null ? new(to.Version, 1, failedAt) : null);
    }

    string Pointed(VersionRef to)
    {
        try { return MovePointer is null || MovePointer(to) ? "" : "; active-slot.json could not be moved yet, and the next look moves it"; }
        catch (Exception e) when (e is not OutOfMemoryException) { return $"; active-slot.json could not be moved yet ({e.GetType().Name}), and the next look moves it"; }
    }

    static readonly string NotBack = $"did not return within {CallWithin.TotalSeconds:0} s";
    static string NotEnded(bool returned) => returned ? "could not be ended" : $"could not be ended (the call {NotBack})";

    // A call run off the sequence and waited for no longer than `within`. One that has not returned by then is
    // abandoned where it is: it is not cancelled (a blocked call hears nothing), its thread is the pool's until it
    // returns, and whatever it still does is seen by the next look, never acted on here. A call that throws, throws
    // here, as it did.
    async Task<(bool Returned, T? Value)> Off<T>(Func<T> call, TimeSpan within, CancellationToken ct, List<Task>? late = null)
    {
        var done = new TaskCompletionSource<T>();
        Run(() =>
        {
            try { done.TrySetResult(call()); }
            catch (Exception e) when (e is not OutOfMemoryException) { done.TrySetException(e); }
        });
        if (!done.Task.IsCompleted)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var first = await Task.WhenAny(done.Task, Task.Delay(within, time, waiting.Token)).ConfigureAwait(false);
            waiting.Cancel();
            if (first != done.Task)
            {
                _ = done.Task.ContinueWith(late => _ = late.Exception, TaskScheduler.Default);
                late?.Add(done.Task);
                ct.ThrowIfCancellationRequested();
                return (false, default);
            }
        }
        return (true, await done.Task.ConfigureAwait(false));
    }

    // Ending or starting a host is never cancelled part-way: once the old host is asked to go, a cancel would leave
    // no host running. Each call is still bounded by CallWithin.
    Task<(bool Returned, T? Value)> Unstopped<T>(Func<T> call, List<Task>? late = null) => Off(call, CallWithin, CancellationToken.None, late);

    // Cancels what is still asked of a host, off the sequence: a cancellation callback that blocks holds nothing here.
    void Release(CancellationTokenSource asked) => Run(() =>
    {
        try { asked.Cancel(); }
        catch (AggregateException) { }
        finally { asked.Dispose(); }
    });

    SwitchOutcome Said(SwitchResult result, InstallState state, string said, TimeSpan? away, bool forced, Proof? proof, FailedProof? uncounted = null)
    {
        log("switch: " + said);
        return new(result, state, said, away, forced, proof, uncounted);
    }

    // Never awaited by the sequence: an ask that hangs, throws or is refused costs nothing but its log line.
    async Task AskAsync(HostSeen old, CancellationToken ct)
    {
        try
        {
            if (await Off(() => hosts.AskHandOver(old, ct), HandOver, ct).ConfigureAwait(false) is (true, { } answer)) { await answer.ConfigureAwait(false); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"switch: the hand-over ask to pid {old.Pid} ended in {e.GetType().Name}; it is ended on time all the same"); }
    }

    // One read, given up on with the proof's own bound. A read that fails, hangs or blocks is "no proof yet".
    async Task<Proof?> ReadAsync(HostSeen host, CancellationToken reading, CancellationToken ct)
    {
        try { return await Off(() => hosts.ReadProof(host, reading), ProofWithin, ct).ConfigureAwait(false) is (true, { } answer) ? await answer.ConfigureAwait(false) : null; }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { return null; }
    }
}
