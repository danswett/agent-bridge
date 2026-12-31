using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// U4 N3c: recovery's actions are each true only once proven: the failed pair ended, the previous pair running.
public sealed class ObserverRecoveryTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("observer-recovery-").FullName;
    readonly string profile = Directory.CreateTempSubdirectory("observer-recovery-profile-").FullName;
    static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly UpdateTransaction.Record Record = new(Txn, 3, UpdateTransaction.Phase.Recovering, "0.2.0", Next, null,
        new(100, 200, 101, 201), T.AddMinutes(1), RecoveryGeneration: 4);
    static string Exe(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");

    readonly Dictionary<int, IReadOnlyList<PeerProcess>> table = [];
    readonly List<string> acts = [];
    readonly List<ProcessStartInfo> starts = [];
    bool ends = true;

    public void Dispose() { Directory.Delete(root, recursive: true); Directory.Delete(profile, recursive: true); }

    void Pair(int host, int launcher, string folder, int alias = 1)
    {
        var dir = Path.Combine(root, folder);
        table[launcher] = [new(launcher, T.AddMinutes(1), Path.Combine(dir, Exe("agent-bridge-hostw"))), new(alias, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        table[host] = [new(host, T.AddMinutes(2), Path.Combine(dir, Exe("agent-bridge-host"))), table[launcher][0]];
    }

    UpdateReconciler.RecoveryActions Actions => new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
        (pid, _) => { acts.Add($"end {pid}"); if (ends) { table.Remove(pid); aliasUp = aliasUp && pid != 1; } return ends; }, starts.Add,
        (pid, _) => table.ContainsKey(pid) || (pid == 1 && aliasUp)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;
    bool aliasUp = true;

    [Fact]
    public void The_failed_pair_is_ended_root_alias_and_launcher_first_and_proven_gone()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        Pair(100, 101, "current", alias: 2);

        Assert.True(Actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301", "end 300"], acts);
        Assert.Equal([100, 101], table.Keys.Order());
    }

    [Fact]
    public void An_alias_not_proven_gone_keeps_its_launcher_for_the_retry()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid != 1) { table.Remove(pid); } return pid != 1; }, starts.Add, (pid, _) => table.ContainsKey(pid) || pid == 1) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;

        Assert.False(actions.StopFailedPair(Record));
        Assert.Equal(["end 1"], acts);
        Assert.False(actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 1"], acts);
    }

    // Agents' sessions run the host's image from the failed slot as helpers (an MCP server under node): recovery ends the
    // failed pair, never them.
    [Fact]
    public void Helpers_running_the_failed_slots_image_are_left_running()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[400] = [new(400, T.AddMinutes(3), Path.Combine(root, Next.Slot.RelativePath, Exe("agent-bridge-host"))), new(401, T, Path.Combine(root, Exe("node")))];

        Assert.True(Actions.StopFailedPair(Record));
        Assert.DoesNotContain("end 400", acts);
        Assert.Contains(400, table.Keys);
    }

    // The launcher ended but its host did not: once its parent has gone its ancestry no longer tells it, but it was
    // identified before, so the retry still ends it.
    [Fact]
    public void A_host_whose_launcher_already_ended_is_still_ended_on_the_retry()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var refusals = 1;
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; },
            starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;

        Assert.False(actions.StopFailedPair(Record));
        table[300] = [table[300][0]];
        Assert.True(actions.StopFailedPair(Record));
        // The retry's census cannot tell the orphaned host's parent: the launcher, already gone, is not ended again.
        Assert.Equal(["end 1", "end 301", "end 300", "end 1", "end 300"], acts);
        Assert.Empty(table);
    }

    // A kept record damaged after a partial stop: the host whose launcher has gone can no longer be told, so the stop is
    // never proven from ancestry (even where the host was reparented to an ordinary program), and recovery ends terminal.
    [Theory]
    [InlineData(false, "{damaged")]
    [InlineData(true, "{damaged")]
    [InlineData(true, """{"Processes":[{"Id":300,"Started":1,"Kind":"host"}]}""")]
    [InlineData(true, """{"Generation":3,"Processes":[{"Id":300}]}""")]
    [InlineData(true, """{"Generation":3,"Processes":[{"Id":300,"Started":1,"Kind":"host"}],"EvidenceLost":true,"EvidenceLost":false}""")]
    public void A_damaged_kept_record_never_proves_the_stop(bool reparented, string damaged)
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var refusals = 1;
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; }, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;
        Assert.False(actions.StopFailedPair(Record));
        table[300] = reparented ? [table[300][0], new(5, T, Path.Combine(root, Exe("explorer")))] : [table[300][0]];
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailedPairFile), damaged);

        Assert.False(actions.StopFailedPair(Record));
        table.Remove(300);
        Assert.False(actions.StopFailedPair(Record));
        Assert.Single(Directory.GetFiles(root, "switch-failed-pair.damaged-g3-*.json"));
    }

    // A record or journal that is a link is never followed: it counts as damaged, set aside, and what it points at is untouched.
    [Fact]
    public void A_linked_record_or_journal_is_damaged_and_never_followed()
    {
        var outside = Path.Combine(profile, "outside.json");
        File.WriteAllText(outside, """{"Generation":3,"Processes":[],"EvidenceLost":false}""");
        try { File.CreateSymbolicLink(Path.Combine(root, ObserverRecovery.FailedPairFile), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        File.CreateSymbolicLink(Path.Combine(root, ObserverRecovery.FailuresFile), outside);
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = Actions;

        Assert.False(actions.StopFailedPair(Record));
        actions.Account(Record);
        Assert.Single(Directory.GetFiles(root, "switch-failed-pair.damaged-g3-*.json"));
        Assert.Single(Directory.GetFiles(root, "switch-failures.damaged-*.json"));
        Assert.True(JsonSerializer.Deserialize<ObserverRecovery.Journal>(File.ReadAllBytes(Path.Combine(root, ObserverRecovery.FailuresFile)))!.HistoryLost);
        Assert.Equal("""{"Generation":3,"Processes":[],"EvidenceLost":false}""", File.ReadAllText(outside));
    }

    [Fact]
    public void A_journal_with_a_duplicate_member_is_damaged()
    {
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailuresFile),
            """{"HistoryLost":true,"HistoryLost":false,"Failures":[]}""");

        Actions.Account(Record);
        Assert.Single(Directory.GetFiles(root, "switch-failures.damaged-*.json"));
        Assert.True(JsonSerializer.Deserialize<ObserverRecovery.Journal>(File.ReadAllBytes(Path.Combine(root, ObserverRecovery.FailuresFile)))!.HistoryLost);
    }

    ObserverRecovery.Journal ReadJournal() =>
        JsonSerializer.Deserialize<ObserverRecovery.Journal>(File.ReadAllBytes(Path.Combine(root, ObserverRecovery.FailuresFile)))!;

    // #10585 (CCR 5112424890): a generation accounted again (by the same recovery, or a fresh one after a restart) is counted
    // once; a later generation is added beside it, and earlier failures are kept.
    [Fact]
    public void Each_generation_is_accounted_once_and_earlier_failures_are_kept()
    {
        var actions = Actions;
        actions.Account(Record);
        actions.Account(Record);
        Actions.Account(Record);
        Actions.Account(Record with { Generation = 4 });
        Actions.Account(Record with { Generation = 4 });

        var journal = ReadJournal();
        Assert.False(journal.HistoryLost);
        Assert.Equal([3, 4], journal.Failures.Select(f => f.Generation));
        Assert.All(journal.Failures, f => Assert.Equal(Record.Release, f.Release));
    }

    // #10585 (CCR 5112424890): a journal missing beside damaged evidence (a crash after it was set aside) says history was lost,
    // and keeps saying so as failures are added.
    [Fact]
    public void A_journal_missing_beside_damaged_evidence_keeps_history_lost()
    {
        File.WriteAllText(Path.Combine(root, "switch-failures.damaged-1.json"), "{damaged");

        Actions.Account(Record);
        Assert.True(ReadJournal().HistoryLost);
        Actions.Account(Record with { Generation = 4 });

        var journal = ReadJournal();
        Assert.True(journal.HistoryLost);
        Assert.Equal([3, 4], journal.Failures.Select(f => f.Generation));
    }

    // The launcher's id reused between the census and the look at its parent: that parent is no alias of the failed pair.
    [Fact]
    public void A_launcher_whose_id_was_reused_has_an_unknown_alias()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var install = new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []);

        Assert.Equal((true, table[301][1]), install.RootAliasAbove(table[301][0]));
        Assert.Equal((false, null), install.RootAliasAbove(table[301][0] with { StartedAt = T }));
    }

    // A host running from the failed slot is ended even when its launcher runs from elsewhere.
    [Fact]
    public void A_failed_slots_host_under_another_folders_launcher_is_ended()
    {
        table[300] = [new(300, T.AddMinutes(2), Path.Combine(root, Next.Slot.RelativePath, Exe("agent-bridge-host"))), new(101, T.AddMinutes(1), Path.Combine(root, "current", Exe("agent-bridge-hostw")))];

        Assert.True(Actions.StopFailedPair(Record));
        Assert.Contains("end 300", acts);
    }

    [Fact]
    public void A_failed_pair_not_proven_gone_is_not_done()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        ends = false;

        Assert.False(Actions.StopFailedPair(Record));
    }

    [Fact]
    public void A_process_that_cannot_be_told_keeps_the_stop_unproven_and_ends_nothing()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[999] = [new(999, T, null)];

        Assert.False(Actions.StopFailedPair(Record));
        Assert.Empty(acts);
    }

    [Fact]
    public void The_previous_pair_is_started_once_through_the_root_alias_clearing_only_this_switchs_marker()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var actions = Actions;

        Assert.False(actions.StartPreviousPair(Record));
        var started = Assert.Single(starts);
        // As a switch's: its first launcher leaves a Stop standing, even one a person writes after it started.
        Assert.Equal((Path.Combine(root, Exe("agent-bridge-hostw")), "switch"), (started.FileName, started.Environment[HostLauncherContract.StableEntryVariable]));
        Assert.False(File.Exists(marker));

        // The root alias now runs, by this profile's record: no second start while the previous pair comes up; done once
        // the pair under the profile's recorded launcher runs.
        table[1] = [new(1, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        Recorded(HostLauncherContract.RootAliasRecord, 1, T);
        Assert.False(actions.StartPreviousPair(Record));
        Pair(100, 101, "current");
        Recorded(HostLauncherContract.LauncherRecord, 101, T.AddMinutes(1));
        Assert.True(actions.StartPreviousPair(Record));
        Assert.Single(starts);
    }

    // A late or retried recovery runs on its own reserve (RecoveryDeadline), past the update's original deadline: both
    // actions still act and are proven within it, and refuse once that reserve has run out too.
    [Theory]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public void A_recovery_past_the_original_deadline_acts_within_its_own_reserve(int reserveMinutes, bool acts)
    {
        var late = Record with { UpdateDeadline = T.AddMinutes(-2), RecoveryDeadline = T.AddMinutes(reserveMinutes) };
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = Actions;

        Assert.Equal(acts, actions.StopFailedPair(late));
        List<string> ended = acts ? ["end 1", "end 301", "end 300"] : [];
        Assert.Equal(ended, this.acts);

        Assert.False(actions.StartPreviousPair(late));
        Assert.Equal(acts ? 1 : 0, starts.Count);
    }

    // The pair seen before the marker's lock is proven again once it is held: one that ended while the lock was awaited
    // is no previous pair started, so the step stays pending (for the start path's next look) whether or not a person's
    // Stop stands.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_previous_pair_that_ends_while_the_lock_is_awaited_is_not_done(bool personsStop)
    {
        Pair(100, 101, "current", alias: 2);
        Recorded(HostLauncherContract.LauncherRecord, 101, T.AddMinutes(1));
        if (personsStop) { File.WriteAllText(Path.Combine(profile, HostLauncherContract.StopMarker), "stopped by a person"); }
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Ending(() => { table.Remove(100); table.Remove(101); }) }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // The clock's first read comes after the pair is first seen: the pair ends there.
    sealed class Ending(Action end) : TimeProvider
    {
        Action? pending = end;
        public override DateTimeOffset GetUtcNow() { Interlocked.Exchange(ref pending, null)?.Invoke(); return T; }
    }

    // #9661: the fence's lock can be had after the deadline has passed (LockStopMarker times out only on a failed try):
    // no stop marker is stood then, nor anything ended.
    [Fact]
    public void A_fence_whose_lock_comes_past_the_deadline_stands_no_marker()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); return true; }, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Late() }.Actions;

        Assert.False(actions.StopFailedPair(Record));
        Assert.False(File.Exists(Path.Combine(profile, HostLauncherContract.StopMarker)));
        Assert.Empty(acts);
    }

    // #9661: the recorded root alias supervising the previous pair (one that outlived the cutoff) is not ended: that
    // launcher's next restart goes to it, and none would be left to start the pair again.
    [Fact]
    public void The_root_alias_of_a_surviving_previous_pair_is_not_ended()
    {
        Pair(300, 301, Next.Slot.RelativePath, alias: 2);
        Pair(100, 101, "current");
        Recorded(HostLauncherContract.RootAliasRecord, 1, T);

        Assert.True(Actions.StopFailedPair(Record));
        Assert.Equal(["end 2", "end 301", "end 300"], acts);
    }

    sealed class Late : TimeProvider
    {
        int calls;
        public override DateTimeOffset GetUtcNow() => ++calls == 1 ? T : T.AddMinutes(2);
    }

    [Fact]
    public void A_persons_stop_is_honoured_and_nothing_is_started()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, "stopped by a person");

        // Not done: no previous pair serves, so recovery ends terminal with its transaction kept.
        Assert.False(Actions.StartPreviousPair(Record));

        Assert.Equal("stopped by a person", File.ReadAllText(marker));
        Assert.Empty(starts);
    }

    // r5091735054: a person's Stop written unlocked (MarkStopped past its lock wait) just before the fence stands its marker
    // is not overwritten, so it is never taken for this switch's own and cleared: nothing is started.
    [Fact]
    public void A_stop_written_unlocked_while_the_fence_stands_its_marker_is_kept()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { table.Remove(pid); return true; }, starts.Add, (pid, _) => table.ContainsKey(pid))
        { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T), BeforeFencePublish = () => File.WriteAllText(marker, "stopped by a person") }.Actions;

        Assert.True(actions.StopFailedPair(Record));
        Assert.False(actions.StartPreviousPair(Record));

        Assert.Equal("stopped by a person", File.ReadAllText(marker));
        Assert.Empty(starts);
    }

    // Q18 P2 (U4c note): a person's Stop written between the look at this switch's marker and its delete (an app whose
    // wait for the lock ran out writes it unlocked, and swallows a write that fails) is neither erased nor refused; nor is
    // it put back over one written since it was set aside. The newest Stop stands, alone, and nothing is started.
    [Theory]
    [InlineData(null, "stopped by a person")]
    [InlineData("stopped again", "stopped again")]
    public void A_stop_written_while_this_switchs_marker_is_cleared_stands(string? newer, string stands)
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
        {
            Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
            BetweenReadAndDelete = () => File.WriteAllText(marker, "stopped by a person"),
            BeforePutBack = () => { if (newer is not null) { File.WriteAllText(marker, newer); } },
        }.Actions;

        Assert.False(actions.StartPreviousPair(Record));

        Assert.Equal(stands, File.ReadAllText(marker));
        Assert.Empty(starts);
        Assert.Equal([HostLauncherContract.StopMarker, HostLauncherContract.StopMarkerLock], Directory.GetFiles(profile).Select(Path.GetFileName).Order());
    }

    // #10585 (CCR 5112424866): while a person's Stop is set aside to be read, a live launcher still finds itself stopped
    // (LauncherFiles.Stopped), so its restart checks never start a host in that window.
    [Fact]
    public void A_stop_set_aside_while_this_switchs_marker_is_cleared_still_stops_a_live_launcher()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        using var launcher = new AgentBridge.HostLauncher.LauncherFiles(profile, _ => { });
        bool? stoppedMeanwhile = null;
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
        {
            Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
            BetweenReadAndDelete = () => File.WriteAllText(marker, "stopped by a person"),
            BeforePutBack = () => stoppedMeanwhile = launcher.Stopped(),
        }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.True(stoppedMeanwhile);
        Assert.Equal("stopped by a person", File.ReadAllText(marker));
        Assert.True(launcher.Stopped());
    }

    // #10585 (CCR 5090754379): the marker is read sharing write and delete, so an app's unlocked Stop written meanwhile is not refused.
    [Fact]
    public void A_stop_written_while_the_marker_is_read_is_not_refused_and_stands()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var written = false;
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
        {
            Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
            WhileMarkerOpen = () => { try { File.WriteAllText(marker, "stopped by a person"); written = true; } catch (IOException) { } },
        }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.True(written);
        Assert.Equal("stopped by a person", File.ReadAllText(marker));
        Assert.Empty(starts);
    }

    // #10585 (CCR 5090754421): a person's Stop left set aside (a crash mid-clear, or a put-back that failed) is still their Stop on the
    // retry: put back, and nothing is started.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stop_left_set_aside_still_stands_on_the_retry(bool crashed)
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        if (crashed) { File.WriteAllText($"{marker}.0a.clearing", "stopped by a person"); }
        else
        {
            File.WriteAllText(marker, LegacySwitch.MarkerText(3));
            var failing = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
                (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
            {
                Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
                BetweenReadAndDelete = () => File.WriteAllText(marker, "stopped by a person"),
                BeforePutBack = () => throw new IOException("the put-back failed"),
            }.Actions;
            Assert.False(failing.StartPreviousPair(Record));
            Assert.False(File.Exists(marker));
        }

        Assert.False(Actions.StartPreviousPair(Record));
        Assert.Equal("stopped by a person", File.ReadAllText(marker));
        Assert.Empty(starts);
        Assert.Equal([HostLauncherContract.StopMarker, HostLauncherContract.StopMarkerLock], Directory.GetFiles(profile).Select(Path.GetFileName).Order());
    }

    // #10585 (Q40): two Stops left set aside (an older one, and a newer one this switch's clear caught before its put-back failed)
    // are settled newest first on the retry: the newer Stop stands, and only the older is dropped.
    [Fact]
    public void Of_two_stops_left_set_aside_the_newer_stands_on_the_retry()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var older = $"{marker}.0.clearing";
        File.WriteAllText(older, "stopped by a person");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-1));
        var failing = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
        {
            Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
            BeforeSwap = () => File.WriteAllText(marker, "stopped again, later"),
            BeforePutBack = () => throw new IOException("the put-back failed"),
        }.Actions;
        Assert.False(failing.StartPreviousPair(Record));
        Assert.False(File.Exists(marker));

        Assert.False(Actions.StartPreviousPair(Record));
        Assert.Equal("stopped again, later", File.ReadAllText(marker));
        Assert.Empty(starts);
        Assert.Equal([HostLauncherContract.StopMarker, HostLauncherContract.StopMarkerLock], Directory.GetFiles(profile).Select(Path.GetFileName).Order());
    }

    // #10585 (CCR 5094654868): a Stop written after this switch's marker was compared, before the set-aside one replaces it, is the
    // newer token and stands; the older one set aside is dropped.
    [Fact]
    public void A_stop_written_after_the_compare_is_not_replaced_by_the_one_set_aside()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        File.WriteAllText($"{marker}.0a.clearing", "stopped by a person");
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid))
        {
            Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T),
            BeforeSwap = () => File.WriteAllText(marker, "stopped again, later"),
        }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Equal("stopped again, later", File.ReadAllText(marker));
        Assert.Empty(starts);
        Assert.Equal([HostLauncherContract.StopMarker, HostLauncherContract.StopMarkerLock], Directory.GetFiles(profile).Select(Path.GetFileName).Order());
    }

    // A launcher whose root alias cannot be told (its start unknown) may sit under an alias still running: nothing is
    // ended, so that launcher is never orphaned behind it, and the stop stays unproven.
    [Fact]
    public void A_launcher_whose_alias_cannot_be_told_is_not_ended()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[301] = [table[301][0], table[301][1] with { StartedAt = null }];

        Assert.False(Actions.StopFailedPair(Record));
        Assert.Empty(acts);
    }

    // A root alias that came up while the lock was awaited is seen again under it: no second one is started.
    [Fact]
    public void A_root_alias_started_while_the_lock_is_awaited_is_not_started_again()
    {
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Ending(() => { table[1] = [new(1, T, Path.Combine(root, Exe("agent-bridge-hostw")))]; Recorded(HostLauncherContract.RootAliasRecord, 1, T); }) }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // A root alias that launched the previous pair and exited while the lock was awaited: the pair is seen again under
    // it, so that start is done and no second one is made (7Hh2ZY).
    [Fact]
    public void A_previous_pair_started_while_the_lock_is_awaited_is_done_and_not_started_again()
    {
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Ending(() => { Pair(100, 101, "current", alias: 2); Recorded(HostLauncherContract.LauncherRecord, 101, T.AddMinutes(1)); }) }.Actions;

        Assert.True(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // A kept record another process holds open leaves the stop pending, ending nothing: it never escapes the step.
    [Fact]
    public void A_kept_record_held_open_leaves_the_stop_pending()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var path = Path.Combine(root, ObserverRecovery.FailedPairFile);
        File.WriteAllText(path, JsonSerializer.Serialize(new ObserverRecovery.FailedPair(Record.Generation, [], false)));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(Actions.StopFailedPair(Record));
            Assert.Empty(acts);
        }

        Assert.True(Actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301", "end 300"], acts);
    }

    // A start that fails (the image gone, access refused) leaves the step pending for the next pass, never escapes it.
    [Fact]
    public void A_start_that_fails_leaves_the_step_pending()
    {
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, _ => throw new System.ComponentModel.Win32Exception(2), (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
    }

    // A stop marker another process holds open (a scanner, a backup) leaves the step pending: it never escapes it.
    [Fact]
    public void A_stop_marker_held_open_leaves_the_start_pending()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(Actions.StartPreviousPair(Record));
            Assert.Empty(starts);
        }

        Assert.False(Actions.StartPreviousPair(Record));
        Assert.Single(starts);
        Assert.False(File.Exists(marker));
    }

    // #10579 (CCR 5090385807): a kept record whose inspection fails (no permission, an I/O error) is never taken for an absent one: the stop
    // stays pending, nothing is written over it and nothing is ended.
    [Fact]
    public void A_kept_record_that_cannot_be_inspected_leaves_the_stop_pending()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var recovery = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); table.Remove(pid); return true; }, starts.Add, (pid, _) => table.ContainsKey(pid))
        { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T), Inspect = _ => throw new IOException("the device is not ready") }.Actions;

        Assert.False(recovery.StopFailedPair(Record));
        Assert.Empty(acts);
        Assert.False(File.Exists(Path.Combine(root, ObserverRecovery.FailedPairFile)));
    }

    // #7343 review (Ht9bl): a launcher still running after its stop could restart its host, so the hosts wait for it.
    [Fact]
    public void A_launcher_not_proven_gone_keeps_its_host_for_the_retry()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid != 301) { table.Remove(pid); } return pid != 301; }, starts.Add,
            (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;

        Assert.False(actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301"], acts);
        Assert.Contains(300, table.Keys);
    }

    // #7343 review (Ht9cQ): a marker that cannot be read is never taken for absent (File.Exists says false on an access
    // error): a person's Stop may be there, so nothing is started.
    [Fact]
    public void A_stop_marker_that_cannot_be_read_leaves_the_start_pending()
    {
        Directory.CreateDirectory(Path.Combine(profile, HostLauncherContract.StopMarker));

        Assert.False(Actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // #7343 review (Hvexr): generations only grow, so a kept record naming a later one is damaged evidence, never stale:
    // the host it kept, whose launcher has gone, can no longer be told by its ancestry, and the stop is never proven.
    [Fact]
    public void A_kept_record_of_a_later_generation_never_proves_the_stop()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var refusals = 1;
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; }, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;
        Assert.False(actions.StopFailedPair(Record));
        table[300] = [table[300][0], new(5, T, Path.Combine(root, Exe("explorer")))];
        var path = Path.Combine(root, ObserverRecovery.FailedPairFile);
        var kept = JsonSerializer.Deserialize<ObserverRecovery.FailedPair>(File.ReadAllBytes(path))!;
        File.WriteAllText(path, JsonSerializer.Serialize(kept with { Generation = Record.Generation + 1 }));

        Assert.False(actions.StopFailedPair(Record));
        Assert.Contains(300, table.Keys);
        Assert.Single(Directory.GetFiles(root, "switch-failed-pair.damaged-g3-*.json"));
    }

    // #7343 review (Hvexy): a legacy switch timed out after the old host exited but before its launcher saw the stop: no
    // pair and no root alias run, but clearing the marker would let that launcher restart its host beside the root alias's
    // pair. The step waits, the marker standing, until the recorded old launcher (pid and start) has gone.
    [Fact]
    public void The_previous_pair_waits_for_the_recorded_old_launcher_before_clearing_the_marker()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        table[Record.OldPair.LauncherPid] = [new(Record.OldPair.LauncherPid, T, Path.Combine(root, "current", Exe("agent-bridge-hostw"))), new(5, T, Path.Combine(root, Exe("explorer")))];
        var actions = Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
        Assert.Equal(LegacySwitch.MarkerText(3), File.ReadAllText(marker));

        table.Remove(Record.OldPair.LauncherPid);
        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Without_the_stop_markers_lock_nothing_is_started()
    {
        using var held = HostLauncherContract.LockStopMarker(profile, TimeSpan.Zero);

        Assert.False(Actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // This profile's record of a launcher or root alias (HostLauncherContract), by pid and exact start.
    void Recorded(string name, int pid, DateTimeOffset started) =>
        File.WriteAllText(Path.Combine(profile, name), HostLauncherContract.FormatLauncher(pid, started.UtcDateTime));

    ObserverRecovery Recovery(Func<int, long, bool> end) => new(root, profile, "work",
        new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []), end, starts.Add,
        (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };

    // #9651 IFXav: off Windows (no HostJob) the failed slot's launcher starts a replacement host while the stop runs, which
    // outlives it, reparented. Launches are fenced first, by recovery's own marker, which that host looks for and stops on;
    // while it still holds the profile nothing is started, and once it has let go the previous pair is.
    [Fact]
    public void A_host_restarted_during_the_stop_is_fenced_and_nothing_starts_while_it_holds_the_profile()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        var fenced = new List<bool>();
        FileStream? orphan = null;
        var actions = Recovery((pid, _) =>
        {
            fenced.Add(File.Exists(marker));
            if (pid == 301) { orphan ??= new(Path.Combine(profile, HostLauncherContract.HostLockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            table.Remove(pid);
            return true;
        }).Actions;
        try
        {
            Assert.True(actions.StopFailedPair(Record));
            Assert.Equal([true, true, true], fenced);
            Assert.Equal(LegacySwitch.MarkerText(Record.Generation), File.ReadAllText(marker));
            Assert.False(actions.StartPreviousPair(Record));
            Assert.Empty(starts);
        }
        finally { orphan?.Dispose(); }

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);
        Assert.False(File.Exists(marker));
    }

    // #9651 IFXbI: the profile's root alias that has resolved the failed slot but not yet started its launcher is under no
    // launcher, yet is the profile's by its record: it is ended, and the stop is unproven while it runs.
    [Fact]
    public void An_in_flight_root_alias_is_ended_by_the_profiles_record_before_the_stop_is_proven()
    {
        table[7] = [new(7, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        Recorded(HostLauncherContract.RootAliasRecord, 7, T);
        var refusals = 1;
        var actions = Recovery((pid, _) => { acts.Add($"end {pid}"); if (pid == 7 && refusals-- > 0) { return false; } table.Remove(pid); return true; }).Actions;

        Assert.False(actions.StopFailedPair(Record));
        Assert.True(actions.StopFailedPair(Record));
        Assert.Equal(["end 7", "end 7"], acts);
    }

    // #9651 IFXbZ: another profile's pair from the same folder is not this profile's previous pair, nor does another
    // profile's root alias hold back its start; only the pair under this profile's recorded launcher is.
    [Fact]
    public void Only_the_pair_under_this_profiles_recorded_launcher_is_its_previous_pair()
    {
        Pair(110, 111, "current", alias: 2);
        table[2] = [new(2, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        // This profile's record names a launcher of its own that no longer runs: the other profile's pair is still not its.
        Recorded(HostLauncherContract.LauncherRecord, 999, T.AddMinutes(1));
        var actions = Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);

        Recorded(HostLauncherContract.LauncherRecord, 111, T.AddMinutes(1));
        Assert.True(actions.StartPreviousPair(Record));
        Assert.Single(starts);
    }

    // A root alias record that cannot be read (part-written) may name one still running: the stop stays unproven, and no
    // second alias is started beside it.
    [Fact]
    public void A_root_alias_record_that_cannot_be_read_keeps_the_stop_unproven_and_starts_nothing()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        File.WriteAllText(Path.Combine(profile, HostLauncherContract.RootAliasRecord), "part-");
        var actions = Actions;

        Assert.False(actions.StopFailedPair(Record));
        table.Clear();
        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // #9651 IFXcA: the recorded old host outlived its launcher (started outside HostJob): nothing is cleared or started
    // until it, too, has gone.
    [Fact]
    public void The_previous_pair_waits_for_the_recorded_old_host_too()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        table[Record.OldPair.HostPid] = [new(Record.OldPair.HostPid, T, Path.Combine(root, "current", Exe("agent-bridge-host"))), new(5, T, Path.Combine(root, Exe("explorer")))];
        var actions = Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
        Assert.Equal(LegacySwitch.MarkerText(3), File.ReadAllText(marker));

        table.Remove(Record.OldPair.HostPid);
        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);
    }

    // #9651 IHO-D: a root alias recovery started died after starting its launcher, before that launcher held its record or
    // started a host: the orphaned launcher is no pair, yet serves; no second alias is started beside it.
    [Fact]
    public void A_launcher_left_by_a_root_alias_that_died_holds_the_start_back()
    {
        table[121] = [new(121, T.AddMinutes(1), Path.Combine(root, "current", Exe("agent-bridge-hostw")))];
        var actions = Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);

        table.Remove(121);
        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);
    }

    // The real end: only the exact process (pid and start) is ended; another start under the pid is left alone.
    [Fact]
    [Trait("Category", "Process")]
    public void The_real_end_ends_only_the_exact_process()
    {
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") : new ProcessStartInfo("sleep", "60");
        (info.UseShellExecute, info.CreateNoWindow, info.RedirectStandardOutput) = (false, true, true);
        using var child = Process.Start(info)!;
        try
        {
            var started = child.StartTime.ToUniversalTime().Ticks;
            Assert.True(ObserverRecovery.End(child.Id, started + 1, () => TimeSpan.FromSeconds(5)));
            Assert.False(child.HasExited);
            Assert.True(ObserverRecovery.End(child.Id, started, () => TimeSpan.FromSeconds(5)));
            Assert.True(child.WaitForExit(5000));
        }
        finally { if (!child.HasExited) { child.Kill(); } }
    }
}
