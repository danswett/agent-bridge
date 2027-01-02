namespace AgentBridge.Local.Updates;

// Switched: the host from `to` proved itself, and the record says so. Returned: it did not; the version that worked was
// started again and the failed proof counted. Unfinished: the sequence stopped where the next look goes on from,
// including a failed proof whose previous host could not be started again or whose count could not be written.
// Unverified: `to`'s folder failed its check before the old host was asked to leave, so no host was touched or counted.
public enum SwitchResult { Switched, Returned, Unfinished, Unverified }

// State is the record as this run left it. HostAway is from the old host being gone to the new one proving itself
// (or, returned, to the previous one being started); null when no host was started here. Measured is the switch's
// record (#8398): its phases from the same instants, for SwitchRecord; null when no host was touched.
public sealed record SwitchOutcome(SwitchResult Result, InstallState State, string Said, TimeSpan? HostAway, bool EndedByForce, Proof? Proof,
    SwitchEntry? Measured = null);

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
    // A normal switch leaves the host away no longer than this (#8397, D8). One that proves itself later, inside
    // ProofWithin, stays switched and is reported as slow: slowness is never a reason to go back (#10749, decision d1 = c).
    public static readonly TimeSpan AwayTarget = TimeSpan.FromSeconds(5);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    // Where the two host calls are made: never on the sequence itself, which a call that does not return would hold past
    // both deadlines (#9510, Q35). The tests make them on threads they count, so the fake clock waits for each to land.
    public Action<Action> Calls { get; init; } = call => ThreadPool.QueueUserWorkItem(_ => call());

    // `verifies` is the observation's answer for a version folder: a fallback that failed verification is never started,
    // and `to` itself, which was just run, is started again instead (#10777).
    public async Task<SwitchOutcome> RunAsync(string profile, InstallState state, VersionRef to, HostSeen? old, Func<VersionRef, bool> verifies, CancellationToken ct = default)
    {
        // A release on trial, or (to is current) a host being put on the version the record already names.
        var trial = to != state.Current;
        var back = (trial ? state.Current : state.Previous) is { } fallback && verifies(fallback) ? fallback : to;

        // An earlier run got as far as the start and stopped: the host is already the one on trial, and only its proof is owed.
        var resumed = old is not null && Reconcile.SameFolder(old.Folder, to.Folder) && hosts.Alive(old.Pid, old.Started);

        // Checked and held before anything else: a folder that no longer verifies is never switched to, the record is left
        // as it was, and the new version's check never runs while no host serves (#10811; the rollback below still pins
        // the previous version after a failed proof, while none does). It is reported as Reconcile reports such a
        // folder, and not counted: no host of it ran. The pin changes nothing a host or the record holds.
        IDisposable? pinned = null;
        if (!resumed && (pinned = hosts.Pin(to)) is null)
        {
            return Said(SwitchResult.Unverified, state, $"could not switch to {to.Version}: the folder of {to.Version} is missing or fails verification, "
                + $"so {profile}'s host was left as it is", null, false, null);
        }
        // Let go on every way out before Start; once handed to Start, the lease is the host's for its life.
        using var held = pinned is null ? null : new Held(pinned);

        // The record next, and always: pending names the folder before anything runs from it, and a record that
        // cannot be written stops the switch here, before a host is touched. Without this write a machine whose record
        // could not take the failed-proof count would end and start its host on every look.
        // A host put back on current is named as owing its proof until it gives it, so a run cut short still leaves that said.
        if (write(state, trial ? state.OnTrial(to) : state.Owing(profile)) is not { } recorded)
        { return Said(SwitchResult.Unfinished, state, $"the record could not be written, so nothing was done to {profile}'s host", null, false, null); }

        var forced = false;
        long? gone = null;
        // Each mark is taken with the timestamp beside it, so the record's numbers are this sequence's own.
        var measured = new SwitchEntry { Cause = trial ? "update" : "repair", By = "supervisor", From = old?.Version, To = to.Version,
            Layout = SwitchRecord.LayoutOf(to.Folder) };
        void Mark(string phase) => measured = measured.With(phase, SwitchRecord.Now(time));
        HostSeen? started;
        if (held is null)
        {
            started = old;
        }
        else
        {
            if (old is not null && hosts.Alive(old.Pid, old.Started))
            {
                // Elapsed time, never the wall clock: a clock set back or forward must not move either deadline (#9510).
                var asked = time.GetTimestamp();
                Mark(SwitchRecord.Asked);
                var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // The clock runs from before the ask, and the host is watched while the ask is made: one that leaves while
                // the ask still blocks is gone from then, not from when the ask returns (#9510).
                _ = Off(() => AskAsync(old, asking.Token));
                try
                {
                    while (hosts.Alive(old.Pid, old.Started) && HandOver - time.GetElapsedTime(asked) is { } left && left > TimeSpan.Zero)
                    { await Task.Delay(left < Poll ? left : Poll, time, ct).ConfigureAwait(false); }
                }
                // Cancel runs the ask's callbacks where it is called: one that blocks or throws would hold or end the switch
                // at its deadline (#10777). So it is called off the sequence, and the source lives until it has returned.
                finally { _ = Task.Run(() => { try { asking.Cancel(); } catch (Exception e) when (e is not OutOfMemoryException) { } finally { asking.Dispose(); } }); }
                if (hosts.Alive(old.Pid, old.Started))
                {
                    forced = true;
                    log($"switch: {profile}'s host (pid {old.Pid}) had not left {HandOver.TotalSeconds:0} s after it was asked; ending it");
                    if (!hosts.End(old.Pid, old.Started))
                    {
                        return Said(SwitchResult.Unfinished, recorded, $"{profile}'s host (pid {old.Pid}) could not be ended, so {to.Version} was not started; "
                            + "the next look tries again", null, true, null, measured);
                    }
                }
            }
            gone = time.GetTimestamp();
            Mark(SwitchRecord.Exited);
            started = hosts.Start(profile, to, held.Take());
            if (started is not null) { Mark(SwitchRecord.Started); }
        }

        Proof? proof = null;
        var since = time.GetTimestamp();
        while (started is not null && hosts.Alive(started.Pid, started.Started) && ProofWithin - time.GetElapsedTime(since) is { } left && left > TimeSpan.Zero)
        {
            proof = await ReadAsync(started, left, ct).ConfigureAwait(false) ?? proof;
            if (proof is { Serving: true }) { break; }
            left = ProofWithin - time.GetElapsedTime(since);
            if (left > TimeSpan.Zero) { await Task.Delay(left < Poll ? left : Poll, time, ct).ConfigureAwait(false); }
        }

        // A proof counts only from a host that still runs once it is read: one that exited during the read proved
        // nothing (#9510, Q35).
        if (proof is { Serving: true } && hosts.Alive(started!.Pid, started.Started))
        {
            Mark(SwitchRecord.Proved);
            TimeSpan? away = gone is { } wentAt ? time.GetElapsedTime(wentAt) : null;
            // d1 = c (#10749): later than the 5 s a normal switch takes, but proved inside the 20 s, so it stands; it is said.
            var slow = away > AwayTarget ? FormattableString.Invariant($"; slow: the host was away {away.Value.TotalSeconds:0.0} s (over {AwayTarget.TotalSeconds:0} s)") : "";
            var relay = proof.RelayConnected ? "" : "; the relay is not connected yet";
            var unresolved = proof.Unresolved.Count == 0 ? "" : $"; not re-attached: {string.Join(", ", proof.Unresolved)}";
            // One write: until it lands the machine is on the old version with a release on trial, after it on the new.
            var proven = (trial ? recorded with { Current = to, Previous = state.Current, Pending = null } : recorded).Proved(profile);
            return write(recorded, proven) is { } committed
                ? Said(SwitchResult.Switched, committed, (trial ? $"updated to {to.Version}" : $"{profile}'s host is on {to.Version}") + slow + relay + unresolved, away, forced, proof, measured)
                : Said(SwitchResult.Unfinished, recorded, $"{to.Version} is serving but the record could not be written; the next look reads its proof again", away, forced, proof, measured);
        }

        var why = started is null ? "could not be started"
            : !hosts.Alive(started.Pid, started.Started) ? "exited before it proved itself"
            : proof is null ? $"gave no proof within {ProofWithin.TotalSeconds:0} s"
            : $"was not serving within {ProofWithin.TotalSeconds:0} s ({proof.Missing})";
        if (started is not null && !hosts.End(started.Pid, started.Started))
        {
            // Two hosts of one profile cannot run, so the previous one is not started over it. Not counted: the next
            // look finds this host on the pending folder and reads its proof again.
            return Said(SwitchResult.Unfinished, recorded, $"{to.Version}'s host {why} and could not be ended (pid {started.Pid}); the next look tries again", null, forced, proof, measured);
        }
        // The version that worked comes back before anything is written: the host being away is what a person sees. It
        // counts as back only while it runs: one that exits at once leaves no host at all (#9510, Q35).
        var returned = hosts.Pin(back) is { } again ? hosts.Start(profile, back, again) : null;
        var isBack = returned is not null && hosts.Alive(returned.Pid, returned.Started);
        if (isBack) { Mark(SwitchRecord.Returned); }
        TimeSpan? down = gone is { } at ? time.GetElapsedTime(at) : null;
        // Returned only when both happened: the previous host runs and the count is on disk. A count that is not written
        // would let every look try the release again without end, so that is said and left to the next look.
        var counted = write(recorded, recorded.WithFailedProof(to.Version, time.GetUtcNow()));
        var failed = $"could not switch to {to.Version}: its host {why}. ";
        var running = isBack ? $"Still on {back.Version}, which was started again"
            : returned is not null ? $"{back.Version} was started again but exited at once; the next look starts it"
            : $"{back.Version} could not be started again either; the next look starts it";
        if (counted is null)
        {
            return Said(SwitchResult.Unfinished, recorded, failed + running + "; the failed proof could not be counted, so the next look tries again", down, forced, proof, measured);
        }
        return Said(isBack ? SwitchResult.Returned : SwitchResult.Unfinished, counted, failed + running
            + $" (failed proof {counted.FailedProofsOf(to.Version, time.GetUtcNow())} of {InstallState.FailedProofLimit})", down, forced, proof, measured);
    }

    SwitchOutcome Said(SwitchResult result, InstallState state, string said, TimeSpan? away, bool forced, Proof? proof, SwitchEntry? measured = null)
    {
        log("switch: " + said);
        return new(result, state, said, away, forced, proof, measured is null ? null : measured with { Result = result.ToString().ToLowerInvariant() });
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
        try { return await Off(() => hosts.ReadProof(host, ct)).Unwrap().WaitAsync(left, time, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { return null; }
    }

    Task<T> Off<T>(Func<T> call)
    {
        var made = new TaskCompletionSource<T>();
        Calls(() => { try { made.SetResult(call()); } catch (Exception e) { made.SetException(e); } });
        return made.Task;
    }

    sealed class Held(IDisposable lease) : IDisposable
    {
        IDisposable? lease = lease;
        public IDisposable Take() { var taken = lease!; lease = null; return taken; }
        public void Dispose() { lease?.Dispose(); lease = null; }
    }
}
