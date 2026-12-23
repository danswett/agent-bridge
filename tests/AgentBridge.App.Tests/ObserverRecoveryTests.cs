using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Transport.Tests;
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

        // The root alias now runs: no second start while the previous pair comes up; done once it runs.
        table[1] = [new(1, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        Assert.False(actions.StartPreviousPair(Record));
        Pair(100, 101, "current");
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

    // A root alias that came up while the lock was awaited is seen again under it: no second one is started.
    [Fact]
    public void A_root_alias_started_while_the_lock_is_awaited_is_not_started_again()
    {
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Ending(() => table[1] = [new(1, T, Path.Combine(root, Exe("agent-bridge-hostw")))]) }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
    }

    // A root alias that launched the previous pair and exited while the lock was awaited: the pair is seen again under
    // it, so that start is done and no second one is made (7Hh2ZY).
    [Fact]
    public void A_previous_pair_started_while_the_lock_is_awaited_is_done_and_not_started_again()
    {
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => true, starts.Add, (pid, _) => table.ContainsKey(pid)) { Time = new Ending(() => Pair(100, 101, "current", alias: 2)) }.Actions;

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

    ObserverRecovery.Journal Journal => JsonSerializer.Deserialize<ObserverRecovery.Journal>(File.ReadAllBytes(Path.Combine(root, ObserverRecovery.FailuresFile)))!;

    [Fact]
    public void A_failure_is_accounted_once_per_generation()
    {
        var actions = Actions;

        actions.Account(Record);
        actions.Account(Record);
        actions.Account(Record with { Generation = 5 });

        Assert.False(Journal.HistoryLost);
        Assert.Equal([new ObserverRecovery.Failure("0.2.0", 3, T), new ObserverRecovery.Failure("0.2.0", 5, T)], Journal.Failures);
    }

    // Earlier failures that cannot be read are not forgotten: the new journal says they were lost, and the bytes are kept.
    [Theory]
    [InlineData("{damaged")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"HistoryLost":false,"Failures":null}""")]
    [InlineData("""{"HistoryLost":false,"Failures":[null]}""")]
    [InlineData("""{"Failures":[]}""")]
    [InlineData("""{"HistoryLost":false,"Failures":[{"Generation":2}]}""")]
    public void A_damaged_journal_is_kept_aside_and_its_loss_recorded(string damaged)
    {
        var actions = Actions;
        actions.Account(Record with { Generation = 2 });
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailuresFile), damaged);

        actions.Account(Record);

        Assert.True(Journal.HistoryLost);
        Assert.Equal([new ObserverRecovery.Failure("0.2.0", 3, T)], Journal.Failures);
        Assert.Single(Directory.GetFiles(root, "switch-failures.damaged-*.json"));
    }

    // A crash after the damaged journal was set aside, before the new one: the loss is still recorded.
    [Fact]
    public void A_loss_survives_a_crash_between_setting_aside_and_replacing()
    {
        File.WriteAllText(Path.Combine(root, "switch-failures.damaged-1.json"), "{damaged");

        Actions.Account(Record);

        Assert.True(Journal.HistoryLost);
    }

    // The update's own watchdog and observer run the root image: they are no root alias, so the previous pair is started
    // once, while they stay alive.
    [Fact]
    public void The_updates_own_processes_on_the_root_image_do_not_hold_the_start()
    {
        table[7] = [new(7, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        table[8] = [new(8, T.AddMinutes(1), Path.Combine(root, Exe("agent-bridge-hostw")))];
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (_, _) => true, starts.Add, control: (pid, started) => (pid, started) == (7, T.UtcTicks) || (pid, started) == (8, T.AddMinutes(1).UtcTicks))
        { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) }.Actions;

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Single(starts);
    }

    // A launcher under a root-image parent whose start cannot be read, or under a parent whose image cannot be told, may
    // sit under an alias still running: the stop is not proven, and the launcher is not orphaned behind it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_launcher_whose_alias_cannot_be_told_keeps_the_stop_unproven(bool rootImage)
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[301] = [table[301][0], new(1, null, rootImage ? Path.Combine(root, Exe("agent-bridge-hostw")) : "agent-bridge-hostw")];

        Assert.False(Actions.StopFailedPair(Record));
        Assert.DoesNotContain("end 301", acts);
        Assert.DoesNotContain("end 300", acts);
    }

    // A loss set aside stays recorded: a main record without the member, or one saying nothing was lost, never clears it.
    [Theory]
    [InlineData("""{"Generation":3,"Processes":[]}""")]
    [InlineData("""{"Generation":3,"Processes":[],"EvidenceLost":false}""")]
    public void A_recorded_loss_is_never_cleared_by_the_main_record(string main)
    {
        File.WriteAllText(Path.Combine(root, "switch-failed-pair.damaged-g3-1.json"), "{damaged");
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailedPairFile), main);

        Assert.False(Actions.StopFailedPair(Record));
        Assert.False(Actions.StopFailedPair(Record));
    }

    // Recovery's start never outlives the transaction's deadline: one passed while the census ran starts nothing and
    // leaves this switch's marker standing.
    [Fact]
    public void Past_the_deadline_nothing_is_cleared_or_started()
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T.AddSeconds(59));
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (_, _) => true, starts.Add, control: (_, _) => { time.Advance(TimeSpan.FromSeconds(2)); return true; }) { Time = time }.Actions;
        table[7] = [new(7, T, Path.Combine(root, Exe("agent-bridge-hostw")))];

        Assert.False(actions.StartPreviousPair(Record));
        Assert.Empty(starts);
        Assert.True(File.Exists(marker));
    }

    // A legacy pair that outlived the switch's deadline is the previous pair still running: this switch's marker is
    // cleared all the same (left standing it would stop its restarts and refuse the next switch); a person's stays.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_switchs_own_marker_is_cleared_when_the_previous_pair_already_runs(bool ours)
    {
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, ours ? LegacySwitch.MarkerText(3) : "stopped by a person");
        Pair(100, 101, "current");

        Assert.True(Actions.StartPreviousPair(Record));
        Assert.Equal(!ours, File.Exists(marker));
        Assert.Empty(starts);
    }

    // The doubt is not forgotten by a retry whose census cannot be read: the kept launcher is still not ended.
    [Fact]
    public void A_retry_with_an_unreadable_census_still_ends_no_launcher()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[301] = [table[301][0], new(1, null, Path.Combine(root, Exe("agent-bridge-hostw")))];
        var actions = Actions;
        Assert.False(actions.StopFailedPair(Record));
        table[999] = [new(999, T, null)];

        Assert.False(actions.StopFailedPair(Record));
        Assert.DoesNotContain("end 301", acts);
        Assert.DoesNotContain("end 300", acts);
    }

    // Stops begun near the deadline: none is begun past it (here each end takes five seconds), so recovery terminalizes on
    // time instead of ending processes after its budget.
    [Fact]
    public void No_stop_is_begun_past_the_deadline()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T.AddSeconds(59));
        var actions = new ObserverRecovery(root, profile, "work", new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); table.Remove(pid); aliasUp = aliasUp && pid != 1; time.Advance(TimeSpan.FromSeconds(5)); return true; }, starts.Add,
            (pid, _) => table.ContainsKey(pid) || (pid == 1 && aliasUp)) { Time = time }.Actions;

        Assert.False(actions.StopFailedPair(Record));
        Assert.Equal(["end 1"], acts);
    }

    // A launcher named in another case is still one on Windows: its root alias is ended first and proven gone.
    [WindowsFact("launcher image names compare case-insensitively on Windows")]
    public void A_launcher_image_in_another_case_is_still_a_launcher_on_windows()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[301] = [new(301, T.AddMinutes(1), Path.Combine(root, Next.Slot.RelativePath, "AGENT-BRIDGE-HOSTW.EXE")), table[301][1]];
        table[300] = [table[300][0], table[301][0]];

        Assert.True(Actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301", "end 300"], acts);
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
