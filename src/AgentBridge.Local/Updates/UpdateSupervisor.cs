namespace AgentBridge.Local.Updates;

// #6527 (epic #8397): one look of the supervisor, the first caller of Reconcile and HostSwitcher. Before it, a host that
// failed to start after an update was only said ("the host failed to start 3 times after the update", on one VM, Dec 8) and
// the machine stayed on the release that broke it. Here every look reads the record and the verified version folders
// from disk, so nothing is remembered between looks but the record: a release whose host does not prove itself is left
// for the version that worked, the failure is counted on disk, and after three the release is held. What is not on disk
// (the profiles meant to run, their hosts, the release offered) comes from `observe`. A Prepare or a Nothing is handed
// back: the caller owns downloads and when to look again.
public sealed class UpdateSupervisor(string root, IHostProcesses hosts, Func<CancellationToken, Task<UpdateSupervisor.Seen>> observe,
    TimeProvider time, Action<string> log)
{
    public sealed record Seen(IReadOnlyList<string> Profiles, IReadOnlyList<HostSeen> Hosts, VersionRef? Offered);

    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    // HostSwitcher's Calls, handed on when set: tests count the switch's calls so the fake clock waits for each to land.
    public Action<Action>? Calls { get; init; }

    public async Task<Step> LookAsync(CancellationToken ct = default)
    {
        var (read, state, _) = InstallStateFile.Read(root);
        var seen = await observe(ct).ConfigureAwait(false);
        var adoptable = read == StateRead.Ok ? null : InstallStateFile.Adopt(root, seen.Hosts.FirstOrDefault(h => h.Folder is not null)?.Folder);
        List<FolderSeen> folders;
        // Unreadable is not empty: no folders would make current "not verified" and send the machine back a version.
        try { folders = [.. InstallStateFile.VerifiedFolders(root).Select(f => new FolderSeen(f, true))]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log($"supervisor: the version folders could not be read ({e.GetType().Name}); nothing is done this look");
            return new Step.Nothing("the version folders could not be read");
        }
        var step = Reconcile.Next(new(read, state, adoptable, folders, seen.Profiles, seen.Hosts, seen.Offered, time.GetUtcNow()));
        // A record too full for a new owed proof makes room from the profiles this look did not see listed (#10799).
        InstallState? Write(InstallState? expected, InstallState next) => this.Write(expected, next.Fitting(seen.Profiles));
        switch (step)
        {
            case Step.RebuildState rebuild:
                Write(null, rebuild.State);
                break;
            case Step.ReturnToPrevious back:
                log($"supervisor: returning to the previous version: {back.Why}");
                Write(state!, Reconcile.Returned(state!));
                break;
            case Step.StartHost start:
                if ((hosts.Pin(start.Version) is { } pinned ? hosts.Start(start.Profile, start.Version, pinned) : null) is null)
                {
                    log($"supervisor: {start.Profile}'s host could not be started from {start.Version.Version}");
                    Recheck(start.Version, state!);
                }
                break;
            case Step.Switch to:
                var switcher = Calls is { } calls ? new HostSwitcher(hosts, Write, time, log) { Poll = Poll, Calls = calls }
                    : new HostSwitcher(hosts, Write, time, log) { Poll = Poll };
                // A fallback is started only from a folder this look saw verify (#10777).
                var outcome = await switcher.RunAsync(to.Profile, state!, to.To, to.Old,
                    v => folders.Any(f => f.Verifies && Reconcile.SameFolder(f.Version.Folder, v.Folder)), ct).ConfigureAwait(false);
                Measure(to.Profile, outcome.Measured);
                // A host put back on current that failed its proof, and was counted: its payload may be why (#10783).
                var now = time.GetUtcNow();
                if (to.To == state!.Current && outcome.State.FailedProofsOf(to.To.Version, now) > state.FailedProofsOf(to.To.Version, now)) { Recheck(to.To, outcome.State); }
                // A folder whose kept verification no longer holds loses it, so the next look prepares it instead of
                // planning the same switch again (#10811). Always checked afresh: a refused pin counts no failure, so the
                // memo of the last one checked would skip it on every look (Q44 on #10813).
                if (outcome.Result == SwitchResult.Unverified) { Recheck(to.To, outcome.State, afresh: true); }
                break;
            case Step.Nothing nothing:
                log($"supervisor: {nothing.Why}");
                break;
        }
        return step;
    }

    // The look trusts a kept verification; a current whose host failed is checked against it again, and a payload that no
    // longer matches loses it, so the next look prepares the folder instead of starting it again (#10783). Once per
    // counted failure: a start refused again under the same hold is not hashed again.
    void Recheck(VersionRef current, InstallState counted, bool afresh = false)
    {
        var failure = counted.FailedProofs.FirstOrDefault(p => p.Version == current.Version);
        if (!afresh && failure is not null && InstallStateFile.Rechecked(root, current, failure)) { return; }
        var verifies = InstallStateFile.Reverify(root, current);
        // Marked only once nothing is left to do for this failure: a verification that could not be removed is tried again.
        var done = verifies == true || verifies == false && InstallStateFile.ForgetVerification(root, current);
        if (failure is not null && done) { InstallStateFile.MarkRechecked(root, current, failure); }
        switch (verifies)
        {
            case false:
                log(done
                    ? $"supervisor: the folder of {current.Version} no longer matches its verification, which is removed so the folder is not started again"
                    : $"supervisor: the folder of {current.Version} no longer matches its verification, which could not be removed; the next look tries again");
                break;
            case null:
                log($"supervisor: the folder of {current.Version} could not be read to check it again");
                break;
        }
    }

    InstallState? Write(InstallState? expected, InstallState next)
    {
        var (written, why) = InstallStateFile.Write(root, expected, next);
        if (written is null) { log($"supervisor: the record could not be written: {why}"); }
        return written;
    }

    // #8398: the switch's line in the log, and its record beside the install record, written once the switch is over so
    // no step of it waits for them. One that cannot be written is a measurement lost, and said.
    void Measure(string profile, SwitchEntry? measured)
    {
        if (measured is null) { return; }
        log(SwitchRecord.Summarize(measured).Line);
        if (InstallStateFile.SwitchPath(root, profile) is not { } path || !SwitchRecord.Write(path, measured) || !SwitchRecord.Append(path, measured))
        { log($"switch: not measured: {profile}'s switch record could not be written"); }
    }
}
