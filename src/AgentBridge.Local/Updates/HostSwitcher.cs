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
// One switcher serves every look on the machine: it is what knows a start from an earlier look has not returned.
public sealed class HostSwitcher(IHostProcesses hosts, Func<InstallState, InstallState, InstallState?> write, TimeProvider time, Action<string> log)
{
    // The old host is ended this long after it was asked, whatever it answered (#8397, decision D3).
    public static readonly TimeSpan HandOver = TimeSpan.FromSeconds(3);
    // The new host proves itself within this, or the previous version is started again.
    public static readonly TimeSpan ProofWithin = TimeSpan.FromSeconds(20);
    // A call into the machine that has not returned after this long is given up on (Off).
    public static readonly TimeSpan CallWithin = TimeSpan.FromSeconds(5);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    // Makes active-slot.json name the record just committed, its current and previous (Step.MovePointer's writer); false
    // when it could not. After the record, never before: a crash between the two leaves a pointer the next look moves.
    public Func<VersionRef, VersionRef?, bool>? MovePointer { get; init; }
    // Where a call into the machine runs: on the pool, never on the sequence. A call that blocks before it returns, or
    // a cancellation callback that blocks, then holds a pool thread and not a deadline. Tests run it in place.
    public Action<Action> Run { get; init; } = work => ThreadPool.UnsafeQueueUserWorkItem(_ => work(), null);

    // Every bound is measured on the clock that only goes forward (GetTimestamp): a wall clock set back mid-switch
    // would otherwise leave an old host unended for an hour, and one set forward would fail a healthy host's proof at
    // once. The wall clock is read for one thing, the time written beside a failed proof.
    // `halts` is the list the look that planned this switch saw (Observed.Halted), passed by every caller: a failed
    // proof never starts a version it halts again (#8876), judged by Reconcile's rule at the time the proof failed.
    public async Task<SwitchOutcome> RunAsync(string profile, InstallState state, VersionRef to, HostSeen? old, IReadOnlyList<Halt>? halts, CancellationToken ct = default)
    {
        // A release on trial, or (to is current) a host being put on the version the record already names.
        var trial = to != state.Current;
        var back = (trial ? state.Current : state.Previous) ?? to;
        // A copy, taken before the first await: the caller's list may change while the proof is awaited (#8889).
        Halt[]? planned = halts is null ? null : [.. halts];

        // The record first, and always: pending names the folder before anything runs from it, and a record that
        // cannot be written stops the switch here, before a host is touched. Without this write a machine whose record
        // could not take the failed-proof count would end and start its host on every look.
        if (write(state, trial ? state.OnTrial(to) : state) is not { } recorded)
        { return Said(SwitchResult.Unfinished, state, $"the record could not be written, so nothing was done to {profile}'s host", null, false, null); }

        var forced = false;
        long? gone = null;
        HostSeen? started;
        bool? oldAlive = old is null ? false : await AliveAsync(old).ConfigureAwait(false);
        if (oldAlive is null) { return Unsure(recorded, profile, old!, "nothing was done to it", false, null); }
        // Until the old host is asked, a cancel is heard and no host is touched; from the ask on it is not (Unstopped).
        ct.ThrowIfCancellationRequested();
        if (oldAlive == true && Reconcile.SameFolder(old!.Folder, to.Folder))
        {
            // An earlier run got this far and stopped: the host is already the one on trial, and only its proof is owed.
            started = old;
        }
        else
        {
            if (oldAlive == true && old is { } leaving)
            {
                var asked = time.GetTimestamp();
                // Not linked to ct (#8821 review): the hand-over runs its course whatever the caller does, and a cancellation
                // callback the host registered runs on the pool through Release, never on the thread that cancels ct.
                var asking = new CancellationTokenSource();
                _ = AskAsync(leaving, asking.Token);
                bool? stays;
                while ((stays = await AliveAsync(leaving).ConfigureAwait(false)) == true && HandOver - time.GetElapsedTime(asked) is { } left && left > TimeSpan.Zero)
                { await Task.Delay(left < Poll ? left : Poll, time, CancellationToken.None).ConfigureAwait(false); }
                Release(asking);
                if (stays is null) { return Unsure(recorded, profile, leaving, $"it was asked to hand over and {to.Version} was not started", false, null); }
                if (stays == true)
                {
                    forced = true;
                    log($"switch: {profile}'s host (pid {leaving.Pid}) had not left {HandOver.TotalSeconds:0} s after it was asked; ending it");
                    var ended = await Unstopped(() => hosts.End(leaving.Pid, leaving.Started)).ConfigureAwait(false);
                    if (ended is not (true, true))
                    {
                        return Said(SwitchResult.Unfinished, recorded, $"{profile}'s host (pid {leaving.Pid}) {NotEnded(ended.Returned)}, so {to.Version} was not started; "
                            + "the next look tries again", null, true, null);
                    }
                }
            }
            gone = time.GetTimestamp();
            var start = await StartAsync(profile, to).ConfigureAwait(false);
            // A start that may still happen: nothing is started beside it. The next look sees what runs.
            if (!start.Returned) { return Said(SwitchResult.Unfinished, recorded, $"starting {to.Version} {(start.Earlier ? StillStarting(profile) : NotBack)}; nothing is started over it, and the next look sees what runs", null, forced, null); }
            started = start.Value;
        }

        Proof? proof = null;
        var since = time.GetTimestamp();
        // Not linked to ct (#8821 review): the caller's cancellation reaches the read through the pool, so a blocking
        // cancellation callback ReadProof registered holds a pool thread, not the thread that cancels ct.
        var reading = new CancellationTokenSource();
        var bridged = ct.UnsafeRegister(_ => Run(() =>
        {
            try { reading.Cancel(); }
            catch (Exception e) when (e is AggregateException or ObjectDisposedException) { }
        }), null);
        // One read at a time: a read that never comes back is waited on, never asked again beside itself.
        Task<Proof?>? read = null;
        bool? up = started is not null;
        try
        {
            while (started is not null && (up = await AliveAsync(started).ConfigureAwait(false)) == true && ProofWithin - time.GetElapsedTime(since) is { } left && left > TimeSpan.Zero)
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
        }
        finally { bridged.Dispose(); Release(reading); }

        if (proof is { Serving: true })
        {
            TimeSpan? away = gone is { } wentAt ? time.GetElapsedTime(wentAt) : null;
            var relay = proof.RelayConnected ? "" : "; the relay is not connected yet";
            var unresolved = proof.Unresolved.Count == 0 ? "" : $"; not re-attached: {string.Join(", ", proof.Unresolved)}";
            if (!trial) { return Said(SwitchResult.Switched, recorded, $"{profile}'s host is on {to.Version}{relay}{unresolved}", away, forced, proof); }
            // One write: until it lands the machine is on the old version with a release on trial, after it on the new.
            return write(recorded, recorded with { Current = to, Previous = state.Current, Pending = null }) is { } committed
                ? Said(SwitchResult.Switched, committed, $"updated to {to.Version}{relay}{unresolved}{Pointed(committed)}", away, forced, proof)
                : Said(SwitchResult.Unfinished, recorded, $"{to.Version} is serving but the record could not be written; the next look reads its proof again", away, forced, proof);
        }

        // A bound that ran out was read with the host up: whether it still is, is asked once more.
        if (up == true && started is not null) { up = await AliveAsync(started).ConfigureAwait(false); }
        if (up is null) { return Unsure(recorded, to.Version, started!, "its proof is read again", forced, proof); }
        var why = started is null ? "could not be started"
            : up == false ? "exited before it proved itself"
            : proof is null ? $"gave no proof within {ProofWithin.TotalSeconds:0} s"
            : $"was not serving within {ProofWithin.TotalSeconds:0} s ({proof.Missing})";
        var failed = started is null ? (true, true) : await Unstopped(() => hosts.End(started.Pid, started.Started)).ConfigureAwait(false);
        if (failed is not (true, true))
        {
            // Two hosts of one profile cannot run, so the previous one is not started over it. Not counted: the next
            // look finds this host on the pending folder and reads its proof again.
            return Said(SwitchResult.Unfinished, recorded, $"{to.Version}'s host {why} and {NotEnded(failed.Item1)} (pid {started!.Pid}); the next look tries again", null, forced, proof);
        }
        if (Reconcile.HaltOn(planned, back, time.GetUtcNow()) is not null)
        {
            // Started again it would serve a halted release; with nothing running the next look plans what runs.
            var haltedAt = time.GetUtcNow();
            var held = write(recorded, recorded.WithFailedProof(to.Version, haltedAt));
            return Said(SwitchResult.Unfinished, held ?? recorded, $"could not switch to {to.Version}: its host {why}. {back.Version} is halted, so it was not "
                + "started again; the next look plans what runs"
                + (held is not null ? $" (failed proof {held.FailedProofsOf(to.Version, haltedAt)} of {InstallState.FailedProofLimit})"
                    : "; this failed proof could not be written to the record, so the next look is handed it to count"),
                null, forced, proof, held is null ? new(to.Version, 1, haltedAt) : null);
        }
        // The version that worked comes back before anything is written: the host being away is what a person sees.
        var returned = await StartAsync(profile, back).ConfigureAwait(false);
        TimeSpan? down = gone is { } at ? time.GetElapsedTime(at) : null;
        var failedAt = time.GetUtcNow();
        var counted = write(recorded, recorded.WithFailedProof(to.Version, failedAt));
        return Said(SwitchResult.Returned, counted ?? recorded, $"could not switch to {to.Version}: its host {why}. "
            + (returned is (true, not null, _) ? $"Still on {back.Version}, which was started again"
                : !returned.Returned ? $"Starting {back.Version} again {(returned.Earlier ? StillStarting(profile) : NotBack)}; the next look sees what runs"
                : $"{back.Version} could not be started again either; the next look starts it")
            + (counted is not null ? $" (failed proof {counted.FailedProofsOf(to.Version, failedAt)} of {InstallState.FailedProofLimit})"
                : "; this failed proof could not be written to the record, so the next look is handed it to count"),
            down, forced, proof, counted is null ? new(to.Version, 1, failedAt) : null);
    }

    string Pointed(InstallState committed)
    {
        try { return MovePointer is null || MovePointer(committed.Current, committed.Previous) ? "" : "; active-slot.json could not be moved yet, and the next look moves it"; }
        catch (Exception e) when (e is not OutOfMemoryException) { return $"; active-slot.json could not be moved yet ({e.GetType().Name}), and the next look moves it"; }
    }

    static readonly string NotBack = $"did not return within {CallWithin.TotalSeconds:0} s";
    static string StillStarting(string profile) => $"was not asked: a start of {profile}'s host from an earlier look has not returned";

    // A start given up on after CallWithin may still create a host. Until it returns, no other start of that profile
    // is made, by this look or a later one (#8821's review): two hosts of one profile cannot run.
    readonly Dictionary<string, Task> starting = new(StringComparer.Ordinal);
    async Task<(bool Returned, HostSeen? Value, bool Earlier)> StartAsync(string profile, VersionRef version)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (starting)
        {
            if (starting.TryGetValue(profile, out var earlier) && !earlier.IsCompleted) { return (false, null, true); }
            starting[profile] = mine.Task;
        }
        var (returned, value) = await Unstopped(() => { try { return hosts.Start(profile, version); } finally { mine.TrySetResult(); } }).ConfigureAwait(false);
        return (returned, value, false);
    }
    static string NotEnded(bool returned) => returned ? "could not be ended" : $"could not be ended (the call {NotBack})";

    // A call run off the sequence and waited for no longer than `within`. One that has not returned by then is
    // abandoned where it is: it is not cancelled (a blocked call hears nothing), its thread is the pool's until it
    // returns, and whatever it still does is seen by the next look, never acted on here. A call that throws, throws
    // here, as it did.
    async Task<(bool Returned, T? Value)> Off<T>(Func<T> call, TimeSpan within, CancellationToken ct)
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
                ct.ThrowIfCancellationRequested();
                return (false, default);
            }
        }
        return (true, await done.Task.ConfigureAwait(false));
    }

    // Whether a host runs, asked off the sequence like every call into the machine (#8821 review): null when the call
    // did not return within CallWithin, and then nothing is done on it.
    async Task<bool?> AliveAsync(HostSeen host) =>
        await Unstopped(() => hosts.Alive(host.Pid, host.Started)).ConfigureAwait(false) is (true, var alive) ? alive : null;

    SwitchOutcome Unsure(InstallState recorded, string whose, HostSeen host, string done, bool forced, Proof? proof) =>
        Said(SwitchResult.Unfinished, recorded, $"whether {whose}'s host (pid {host.Pid}) runs is not known (the call {NotBack}); {done}, and the next look tries again", null, forced, proof);

    // Ending or starting a host is never cancelled part-way: once the old host is asked to go, a cancel would leave
    // no host running. Each call is still bounded by CallWithin.
    Task<(bool Returned, T? Value)> Unstopped<T>(Func<T> call) => Off(call, CallWithin, CancellationToken.None);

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
