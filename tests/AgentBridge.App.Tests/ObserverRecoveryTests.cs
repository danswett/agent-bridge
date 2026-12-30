using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// U4 N3c: recovery's stop of the failed pair is true only once proven: the failed pair ended, nothing else running from its slot.
public sealed class ObserverRecoveryTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("observer-recovery-").FullName;
    readonly string outside = Directory.CreateTempSubdirectory("observer-recovery-outside-").FullName;
    static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly UpdateTransaction.Record Record = new(Txn, 3, UpdateTransaction.Phase.Recovering, "0.2.0", Next, null,
        new(100, 200, 101, 201), T.AddMinutes(1), RecoveryGeneration: 4);
    static string Exe(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");

    readonly Dictionary<int, IReadOnlyList<PeerProcess>> table = [];
    readonly List<string> acts = [];
    bool ends = true;

    public void Dispose() { Directory.Delete(root, recursive: true); Directory.Delete(outside, recursive: true); }

    void Pair(int host, int launcher, string folder, int alias = 1)
    {
        var dir = Path.Combine(root, folder);
        table[launcher] = [new(launcher, T.AddMinutes(1), Path.Combine(dir, Exe("agent-bridge-hostw"))), new(alias, T, Path.Combine(root, Exe("agent-bridge-hostw")))];
        table[host] = [new(host, T.AddMinutes(2), Path.Combine(dir, Exe("agent-bridge-host"))), table[launcher][0]];
    }

    ObserverRecovery Recovery => new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
        (pid, _) => { acts.Add($"end {pid}"); if (ends) { table.Remove(pid); aliasUp = aliasUp && pid != 1; } return ends; }, (pid, _) => table.ContainsKey(pid) || (pid == 1 && aliasUp)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };
    bool aliasUp = true;

    [Fact]
    public void The_failed_pair_is_ended_root_alias_and_launcher_first_and_proven_gone()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        Pair(100, 101, "current", alias: 2);

        Assert.True(Recovery.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301", "end 300"], acts);
        Assert.Equal([100, 101], table.Keys.Order());
    }

    [Fact]
    public void An_alias_not_proven_gone_keeps_its_launcher_for_the_retry()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid != 1) { table.Remove(pid); } return pid != 1; }, (pid, _) => table.ContainsKey(pid) || pid == 1) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };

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

        Assert.True(Recovery.StopFailedPair(Record));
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
        var actions = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; }, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };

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
        var actions = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; }, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };
        Assert.False(actions.StopFailedPair(Record));
        table[300] = reparented ? [table[300][0], new(5, T, Path.Combine(root, Exe("explorer")))] : [table[300][0]];
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailedPairFile), damaged);

        Assert.False(actions.StopFailedPair(Record));
        table.Remove(300);
        Assert.False(actions.StopFailedPair(Record));
        Assert.Single(Directory.GetFiles(root, "switch-failed-pair.damaged-g3-*.json"));
    }

    // A kept record that is a link is never followed: it counts as damaged, set aside, and what it points at is untouched.
    [Fact]
    public void A_linked_record_is_damaged_and_never_followed()
    {
        var target = Path.Combine(outside, "outside.json");
        File.WriteAllText(target, """{"Generation":3,"Processes":[],"EvidenceLost":false}""");
        try { File.CreateSymbolicLink(Path.Combine(root, ObserverRecovery.FailedPairFile), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Pair(300, 301, Next.Slot.RelativePath);

        Assert.False(Recovery.StopFailedPair(Record));
        Assert.Single(Directory.GetFiles(root, "switch-failed-pair.damaged-g3-*.json"));
        Assert.Equal("""{"Generation":3,"Processes":[],"EvidenceLost":false}""", File.ReadAllText(target));
    }

    // A launcher whose parent cannot be told (a root alias whose start is unknown) may sit under an alias still running:
    // nothing is ended, so that launcher is never orphaned behind it, and the stop stays unproven.
    [Fact]
    public void A_launcher_whose_alias_cannot_be_told_is_not_ended()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[301] = [table[301][0], table[301][1] with { StartedAt = null }];

        Assert.False(Recovery.StopFailedPair(Record));
        Assert.Empty(acts);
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

        Assert.True(Recovery.StopFailedPair(Record));
        Assert.Contains("end 300", acts);
    }

    [Fact]
    public void A_failed_pair_not_proven_gone_is_not_done()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        ends = false;

        Assert.False(Recovery.StopFailedPair(Record));
    }

    [Fact]
    public void A_process_that_cannot_be_told_keeps_the_stop_unproven_and_ends_nothing()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        table[999] = [new(999, T, null)];

        Assert.False(Recovery.StopFailedPair(Record));
        Assert.Empty(acts);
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
            Assert.False(Recovery.StopFailedPair(Record));
            Assert.Empty(acts);
        }

        Assert.True(Recovery.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301", "end 300"], acts);
    }

    // #10579 (CCR 5090385807): a kept record whose inspection fails (no permission, an I/O error) is never taken for an absent one: the stop
    // stays pending, nothing is written over it and nothing is ended.
    [Fact]
    public void A_kept_record_that_cannot_be_inspected_leaves_the_stop_pending()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var recovery = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); table.Remove(pid); return true; }, (pid, _) => table.ContainsKey(pid))
        { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T), Inspect = _ => throw new IOException("the device is not ready") };

        Assert.False(recovery.StopFailedPair(Record));
        Assert.Empty(acts);
        Assert.False(File.Exists(Path.Combine(root, ObserverRecovery.FailedPairFile)));
    }

    // #7343 review (Ht9bl): a launcher still running after its stop could restart its host, so the hosts wait for it.
    [Fact]
    public void A_launcher_not_proven_gone_keeps_its_host_for_the_retry()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var actions = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { acts.Add($"end {pid}"); if (pid != 301) { table.Remove(pid); } return pid != 301; }, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };

        Assert.False(actions.StopFailedPair(Record));
        Assert.Equal(["end 1", "end 301"], acts);
        Assert.Contains(300, table.Keys);
    }

    // #7343 review (Ht9cQ): a marker that cannot be read is never taken for absent (File.Exists says false on an access
    // error): a person's Stop may be there, so nothing is started.
    // the host it kept, whose launcher has gone, can no longer be told by its ancestry, and the stop is never proven.
    [Fact]
    public void A_kept_record_of_a_later_generation_never_proves_the_stop()
    {
        Pair(300, 301, Next.Slot.RelativePath);
        var refusals = 1;
        var actions = new ObserverRecovery(root, new InstallProcesses(root, () => [.. table.Keys], pid => table.GetValueOrDefault(pid) ?? []),
            (pid, _) => { if (pid == 300 && refusals-- > 0) { return false; } table.Remove(pid); return true; }, (pid, _) => table.ContainsKey(pid)) { Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T) };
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
