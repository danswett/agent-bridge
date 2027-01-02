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

    // A folder with one file, its package, and the kept verification SlotPointer.Remember writes for them; `damaged`
    // then changes the file.
    void Payload(VersionRef version, bool damaged, string required = "")
    {
        var folder = Path.Combine(root, version.Folder);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        File.WriteAllText(Path.Combine(root, "packages", "p.nupkg"), "package");
        var bytes = "the host"u8.ToArray();
        File.WriteAllBytes(Path.Combine(folder, "lib", "host.dll"), bytes);
        File.WriteAllText(folder + ".verified.json", $$"""
            {"Target":{"Slot":{"RelativePath":"{{version.Folder}}"},"Package":"packages/p.nupkg"},"PackageLength":7,
            "Files":[{"Name":"lib/host.dll","Length":{{bytes.Length}},"Sha256":"{{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}}"}],"Required":[{{required}}]}
            """);
        if (damaged) { File.WriteAllText(Path.Combine(folder, "lib", "host.dll"), "the hosT"); }
    }

    // Q43 on #10800: the re-check refuses exactly what a launch's PinVerified refuses, not only a file that differs.
    [Theory]
    [InlineData("a required path is missing")]
    [InlineData("the package is not the length verified")]
    [InlineData("a directory holds no expected file")]
    public void A_current_a_launch_would_refuse_is_prepared_once_its_host_fails(string damage)
    {
        Payload(Works, damaged: false, required: damage.Contains("required") ? "\"lib/gone.dll\"" : "");
        if (damage.Contains("package")) { File.WriteAllText(Path.Combine(root, "packages", "p.nupkg"), "package2"); }
        if (damage.Contains("directory")) { Directory.CreateDirectory(Path.Combine(root, Works.Folder, "stray")); }
        var machine = new FakeHostProcesses(new(Works));
        InstallStateFile.Write(root, null, new(Works));
        machine.ExitsAtStart.Add(Works.Version);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.Switch>(Look());
        Assert.Equal(new Step.Prepare(Works), Look());
    }

    // #10783: the look trusts a kept verification, so a Current damaged after it was verified, with nothing to go back to,
    // was switched to and started again on every look and never prepared. Once its host fails to prove (counted), or is
    // refused at its start, its payload is checked again; a payload that no longer matches loses its verification.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_damaged_current_with_its_verification_kept_and_no_previous_is_prepared_once_its_host_fails(bool held)
    {
        Payload(Works, damaged: true);
        var machine = new FakeHostProcesses(new(Works));
        InstallStateFile.Write(root, null, new(Works, null, null, 0, held ? [new(Works.Version, InstallState.FailedProofLimit, machine.Time.GetUtcNow())] : []));
        (held ? machine.CannotStart : machine.ExitsAtStart).Add(Works.Version);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType(held ? typeof(Step.StartHost) : typeof(Step.Switch), Look());
        Assert.Equal(new Step.Prepare(Works), Look());
        Assert.False(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
    }

    // Checked again, a payload that still matches keeps its verification: a host that fails for another reason is not
    // a reason to download the release again.
    [Fact]
    public void A_current_whose_host_fails_but_whose_payload_still_matches_keeps_its_verification()
    {
        Payload(Works, damaged: false);
        var machine = new FakeHostProcesses(new(Works));
        InstallStateFile.Write(root, null, new(Works));
        machine.ExitsAtStart.Add(Works.Version);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.Switch>(Look());
        Assert.IsType<Step.Switch>(Look());
        Assert.True(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
    }

    // A held Current whose start keeps being refused is checked once for the failure that held it, not hashed again on
    // every look: a payload damaged after that check waits for the next counted failure.
    [Fact]
    public void A_held_current_whose_payload_matched_is_not_checked_again_on_the_next_look_for_the_same_failure()
    {
        Payload(Works, damaged: false);
        var machine = new FakeHostProcesses(new(Works));
        InstallStateFile.Write(root, null, new(Works, null, null, 0, [new(Works.Version, InstallState.FailedProofLimit, machine.Time.GetUtcNow())]));
        machine.CannotStart.Add(Works.Version);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
            machine.Time, _ => { }) { Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.StartHost>(Look());
        File.WriteAllText(Path.Combine(root, Works.Folder, "lib", "host.dll"), "the hosT");
        Assert.IsType<Step.StartHost>(Look());
        Assert.True(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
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
