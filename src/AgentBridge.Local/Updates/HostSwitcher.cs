namespace AgentBridge.Local.Updates;

// Switched: the host from `to` proved itself, and the record says so. Returned: it did not; the version that worked was
// started again and the failed proof counted. Unfinished: the sequence stopped where the next look goes on from.
public enum SwitchResult { Switched, Returned, Unfinished }

// State is the record as this run left it. HostAway is from the old host being gone to the new one proving itself
// (or, returned, to the previous one being started); null when no host was started here.
public sealed record SwitchOutcome(SwitchResult Result, InstallState State, string Said, TimeSpan? HostAway, bool EndedByForce, Proof? Proof);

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
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    // Moves active-slot.json to the version just committed (Step.MovePointer's writer); false when it could not.
    // After the record, never before: a crash between the two leaves a pointer the next look moves.
    public Func<VersionRef, bool>? MovePointer { get; init; }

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
        DateTimeOffset? gone = null;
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
                var asked = time.GetUtcNow();
                using var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = AskAsync(old, asking.Token);
                while (hosts.Alive(old.Pid, old.Started) && HandOver - (time.GetUtcNow() - asked) is { } left && left > TimeSpan.Zero)
                { await Task.Delay(left < Poll ? left : Poll, time, ct).ConfigureAwait(false); }
                asking.Cancel();
                if (hosts.Alive(old.Pid, old.Started))
                {
                    forced = true;
                    log($"switch: {profile}'s host (pid {old.Pid}) had not left {HandOver.TotalSeconds:0} s after it was asked; ending it");
                    if (!hosts.End(old.Pid, old.Started))
                    {
                        return Said(SwitchResult.Unfinished, recorded, $"{profile}'s host (pid {old.Pid}) could not be ended, so {to.Version} was not started; "
                            + "the next look tries again", null, true, null);
                    }
                }
            }
            gone = time.GetUtcNow();
            started = hosts.Start(profile, to);
        }

        Proof? proof = null;
        var since = time.GetUtcNow();
        while (started is not null && hosts.Alive(started.Pid, started.Started) && ProofWithin - (time.GetUtcNow() - since) is { } left && left > TimeSpan.Zero)
        {
            proof = await ReadAsync(started, left, ct).ConfigureAwait(false) ?? proof;
            if (proof is { Serving: true }) { break; }
            left = ProofWithin - (time.GetUtcNow() - since);
            if (left > TimeSpan.Zero) { await Task.Delay(left < Poll ? left : Poll, time, ct).ConfigureAwait(false); }
        }

        if (proof is { Serving: true })
        {
            TimeSpan? away = gone is { } wentAt ? time.GetUtcNow() - wentAt : null;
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
        if (started is not null && !hosts.End(started.Pid, started.Started))
        {
            // Two hosts of one profile cannot run, so the previous one is not started over it. Not counted: the next
            // look finds this host on the pending folder and reads its proof again.
            return Said(SwitchResult.Unfinished, recorded, $"{to.Version}'s host {why} and could not be ended (pid {started.Pid}); the next look tries again", null, forced, proof);
        }
        if (Reconcile.HaltOn(planned, back, time.GetUtcNow()) is not null)
        {
            // Started again it would serve a halted release; with nothing running the next look plans what runs.
            var held = write(recorded, recorded.WithFailedProof(to.Version, time.GetUtcNow())) ?? recorded;
            return Said(SwitchResult.Unfinished, held, $"could not switch to {to.Version}: its host {why}. {back.Version} is halted, so it was not "
                + $"started again; the next look plans what runs (failed proof {held.FailedProofsOf(to.Version, time.GetUtcNow())} of {InstallState.FailedProofLimit})",
                null, forced, proof);
        }
        // The version that worked comes back before anything is written: the host being away is what a person sees.
        var returned = hosts.Start(profile, back);
        TimeSpan? down = gone is { } at ? time.GetUtcNow() - at : null;
        var counted = write(recorded, recorded.WithFailedProof(to.Version, time.GetUtcNow())) ?? recorded;
        return Said(SwitchResult.Returned, counted, $"could not switch to {to.Version}: its host {why}. "
            + (returned is not null ? $"Still on {back.Version}, which was started again"
                : $"{back.Version} could not be started again either; the next look starts it")
            + $" (failed proof {counted.FailedProofsOf(to.Version, time.GetUtcNow())} of {InstallState.FailedProofLimit})", down, forced, proof);
    }

    string Pointed(VersionRef to)
    {
        try { return MovePointer is null || MovePointer(to) ? "" : "; active-slot.json could not be moved yet, and the next look moves it"; }
        catch (Exception e) when (e is not OutOfMemoryException) { return $"; active-slot.json could not be moved yet ({e.GetType().Name}), and the next look moves it"; }
    }

    SwitchOutcome Said(SwitchResult result, InstallState state, string said, TimeSpan? away, bool forced, Proof? proof)
    {
        log("switch: " + said);
        return new(result, state, said, away, forced, proof);
    }

    // Never awaited by the sequence: an ask that hangs, throws or is refused costs nothing but its log line.
    async Task AskAsync(HostSeen old, CancellationToken ct)
    {
        try { await hosts.AskHandOver(old, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"switch: the hand-over ask to pid {old.Pid} ended in {e.GetType().Name}; it is ended on time all the same"); }
    }

    // One read, bounded by what is left of the 20 s. A read that fails or hangs is "no proof yet".
    async Task<Proof?> ReadAsync(HostSeen host, TimeSpan left, CancellationToken ct)
    {
        try { return await hosts.ReadProof(host, ct).WaitAsync(left, time, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { return null; }
    }
}
