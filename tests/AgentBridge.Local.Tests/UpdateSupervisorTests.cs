using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class UpdateSupervisorTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-supervisor-").FullName;
    static readonly VersionRef Works = ReconcileTests.N, Broken = ReconcileTests.X;

    public void Dispose() => Directory.Delete(root, recursive: true);

    void Verified(VersionRef version)
    {
        Directory.CreateDirectory(Path.Combine(root, version.Folder));
        File.WriteAllText(Path.Combine(root, version.Folder) + ".verified.json", "{\"Target\":{}}");
    }

    // #6527 (one VM, Dec 8: "the host failed to start 3 times after the update", and the machine stayed on that release).
    // Each look is a new supervisor, as after a restart: the count lives only in the record on disk.
    [Fact]
    public void A_release_whose_host_fails_to_start_three_times_is_returned_from_each_time_then_held_until_its_hold_ends()
    {
        Verified(Works);
        Verified(Broken);
        var first = InstallStateFile.Write(root, null, new(Works, null, null, 0, [])).Written!;
        var machine = new FakeHostProcesses(first);
        machine.Run("default", Works);
        machine.CannotStart.Add(Broken.Version);
        var log = new List<string>();
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], Broken)),
            machine.Time, log.Add) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        for (var failed = 1; failed <= InstallState.FailedProofLimit; failed++)
        {
            Assert.Equal(new Step.Switch("default", Broken, machine.AliveNow.Single().Seen), Look());
            var record = InstallStateFile.Read(root).State!;
            Assert.Equal(Works, record.Current);
            Assert.Equal(failed, record.FailedProofsOf(Broken.Version, machine.Time.GetUtcNow()));
            Assert.Equal(Works, machine.AliveNow.Single().Version);
        }

        var held = Assert.IsType<Step.Nothing>(Look());
        Assert.NotNull(held.LookAgainAt);
        Assert.Equal(InstallState.FailedProofLimit, machine.Journal.Count(line => line.EndsWith($"start refused {Broken.Version}")));
        Assert.Equal(Works, machine.AliveNow.Single().Version);

        machine.Time.Advance(held.LookAgainAt!.Value - machine.Time.GetUtcNow() + TimeSpan.FromMinutes(1));
        Assert.IsType<Step.Switch>(Look());
        Assert.Equal(InstallState.FailedProofLimit + 1, machine.Journal.Count(line => line.EndsWith($"start refused {Broken.Version}")));
        Assert.Equal(Works, InstallStateFile.Read(root).State!.Current);
    }

    // #8398: once a switch is over, the look writes its line to the log and its record beside the install record.
    [Fact]
    public void A_look_that_switches_logs_the_switch_line_and_keeps_its_record_beside_the_install_record()
    {
        Verified(Works);
        Verified(Broken);
        var before = InstallStateFile.Write(root, null, new(Works, null, null, 0, [])).Written!;
        var machine = new FakeHostProcesses(before);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow(); return Task.CompletedTask; };
        machine.ProofOf[Broken.Version] = ran => Task.FromResult(ran >= TimeSpan.FromSeconds(6) ? FakeHostProcesses.Serving : null);
        machine.Run("default", Works);
        var log = new List<string>();

        machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], Broken)),
            machine.Time, log.Add) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        var path = InstallStateFile.SwitchPath(root, "default")!;
        var line = SwitchRecord.Summarize(SwitchRecord.Read(path)!).Line;
        Assert.StartsWith("switch: host away 6.0 s, slow (over 5 s) (hand-over 0.0 of 3:", line);
        Assert.Equal(line, Assert.Single(log, l => l.StartsWith("switch: host away", StringComparison.Ordinal)));
        Assert.Equal(line, SwitchRecord.Summarize(Assert.Single(SwitchRecord.History(path))).Line);
        Assert.Equal(Broken, InstallStateFile.Read(root).State!.Current);
    }

    // The record lost after an update (damaged, or never written by an older launcher): the look rebuilds it from the
    // verified folders and the host's own folder, and touches no host.
    [Fact]
    public void A_look_with_no_record_rebuilds_it_from_the_folder_its_host_runs_from_and_starts_nothing()
    {
        Verified(Works);
        Verified(Broken);
        var machine = new FakeHostProcesses(new(Works, null, null, 0, []));
        machine.Run("default", Works);

        var step = machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.RebuildState>(step);
        var record = InstallStateFile.Read(root).State!;
        Assert.Equal((Works, Broken), (record.Current, record.Pending));
        Assert.DoesNotContain(machine.Effects, e => e.StartsWith("start") || e.StartsWith("end"));
    }

    // #10777: a repair whose host fails its proof falls back only to a folder the look saw verify. The previous version's
    // folder is there but its verification is not, so current is started again instead.
    [Fact]
    public void A_failed_repair_never_starts_a_previous_version_whose_folder_the_look_did_not_see_verify()
    {
        Directory.CreateDirectory(Path.Combine(root, Works.Folder));
        Verified(Broken);
        var before = InstallStateFile.Write(root, null, new(Broken, Works, null, 0, [])).Written!;
        var machine = new FakeHostProcesses(before);
        machine.Run("default", Works);
        machine.ProofOf[Broken.Version] = _ => Task.FromResult<Proof?>(null);

        var step = machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.Switch>(step);
        Assert.DoesNotContain($"start {Works.Version}", machine.Effects);
        Assert.Equal(Broken, Assert.Single(machine.AliveNow).Version);
    }

    // Q36 on #10399: 255 orphan folders listed first hid current's, and the look wrote a return to 0.1.3.
    [Fact]
    public void A_look_over_more_version_folders_than_it_reads_decides_nothing_and_leaves_the_record()
    {
        Verified(ReconcileTests.Old);
        Verified(Works);
        for (var i = 0; i < 255; i++) { Directory.CreateDirectory(Path.Combine(root, "slots", $"0.0.{i:D3}")); }
        var before = InstallStateFile.Write(root, null, new(Works, ReconcileTests.Old, null, 0, [])).Written!;
        var machine = new FakeHostProcesses(before);
        machine.Run("default", Works);

        var step = machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.Nothing>(step);
        var after = InstallStateFile.Read(root).State!;
        Assert.Equal((Works, ReconcileTests.Old, before.Generation), (after.Current, after.Previous, after.Generation));
        Assert.DoesNotContain(machine.Effects, e => e.StartsWith("start") || e.StartsWith("end"));
    }
}
