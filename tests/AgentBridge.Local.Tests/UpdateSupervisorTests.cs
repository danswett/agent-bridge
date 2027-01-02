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

    // #10799: 32 proofs owed by profiles a person has since stopped filled the record, and nothing would ever prove them,
    // so the repair of a listed profile's missing host could not be written. A full record makes room from unlisted profiles.
    [Fact]
    public void Owed_proofs_of_profiles_no_longer_listed_do_not_stop_a_missing_host_being_repaired()
    {
        Verified(Works);
        string[] stopped = [.. Enumerable.Range(1, InstallStateFile.MostOwedProofs).Select(i => $"stopped{i:D2}")];
        var before = InstallStateFile.Write(root, null, new InstallState(Works) with { Unproven = stopped }).Written!;
        var machine = new FakeHostProcesses(before);

        Assert.Equal(new Step.Switch("default", Works, null), Look(machine));
        Assert.Equal(("default", Works), (Assert.Single(machine.AliveNow).Seen.Profile, machine.AliveNow.Single().Version));
        // Room for the one new debt came from the oldest stopped profile's, and default has since proved itself.
        Assert.Equal(stopped[1..], InstallStateFile.Read(root).State!.Unproven);
    }

    // A profile missing from one look may only be missing from what was observed: while the record has room, its debt stays.
    [Fact]
    public void An_unlisted_profiles_owed_proof_survives_a_look_while_the_record_has_room()
    {
        Verified(Works);
        var before = InstallStateFile.Write(root, null, new InstallState(Works) with { Unproven = ["unseen"] }).Written!;
        var machine = new FakeHostProcesses(before);

        Assert.Equal(new Step.Switch("default", Works, null), Look(machine));
        Assert.Equal("default", Assert.Single(machine.AliveNow).Seen.Profile);
        Assert.Equal(["unseen"], InstallStateFile.Read(root).State!.Unproven);
    }

    // A folder with one file, its package, and the kept verification SlotPointer.Remember writes for them, then `damage`.
    void Payload(VersionRef version, string damage = "")
    {
        var folder = Path.Combine(root, version.Folder);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        var kept = damage.Contains("cached") ? "q" : "p";
        if (!damage.Contains("gone")) { File.WriteAllText(Path.Combine(root, "packages", kept + ".nupkg"), damage.Contains("length") ? "package2" : "package"); }
        var bytes = "the host"u8.ToArray();
        File.WriteAllBytes(Path.Combine(folder, "lib", "host.dll"), bytes);
        string Target(string? manifest, string package) => $$"""{"Slot":{"RelativePath":"{{version.Folder}}","Version":"{{version.Version}}","Digest":{"Algorithm":"SHA256","Hex":"{{version.PackageSha256}}"}{{(manifest is null ? "" : $",\"ManifestIdentity\":\"{manifest}\"")}}},"Package":"packages/{{package}}.nupkg"}""";
        if (damage.Contains("pointer") || damage.Contains("mid-check")) { File.WriteAllText(Path.Combine(root, damage.Contains("mid-check") ? "pointer.later" : "active-slot.json"), $$"""{"Current":{{Target(damage.Contains("drifted") ? "renamed" : "m", "p")}},"Generation":1}"""); }
        File.WriteAllText(folder + ".verified.json", $$"""
            {"Target":{{Target(damage.Contains("manifest") ? null : damage.Contains("surrogate") ? "\\uD800" : "m", kept)}},"PackageLength":7,
            "Files":[{"Name":"lib/host.dll","Length":{{bytes.Length}},"Sha256":"{{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}}"}],
            "Required":[{{(damage.Contains("required") ? "\"lib/gone.dll\"" : "")}}]}
            """);
        if (damage == "a file differs") { File.WriteAllText(Path.Combine(folder, "lib", "host.dll"), "the hosT"); }
        if (damage.Contains("directory")) { Directory.CreateDirectory(Path.Combine(folder, "stray")); }
    }

    // Works is current with no previous. Its host exits at once, or, held, cannot be started.
    FakeHostProcesses OnlyWorks(bool held)
    {
        var machine = new FakeHostProcesses(new(Works));
        InstallStateFile.Write(root, null, new(Works, null, null, 0, held ? [new(Works.Version, InstallState.FailedProofLimit, machine.Time.GetUtcNow())] : []));
        (held ? machine.CannotStart : machine.ExitsAtStart).Add(Works.Version);
        return machine;
    }

    Step Look(FakeHostProcesses machine) => machine.Pump(new UpdateSupervisor(root, machine,
        _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], null)),
        machine.Time, _ => { }) { Poll = TimeSpan.FromMilliseconds(10), Calls = machine.Calls.Run }.LookAsync());

    // #10783: the look trusts a kept verification, so a Current damaged after it was verified, with nothing to go back to,
    // was switched to and started again on every look and never prepared. Once its host fails to prove (counted), or is
    // refused at its start, its payload is checked again, as a launch's PinVerified checks it (Q43 on #10800), and a
    // payload that no longer passes loses its verification.
    [Theory]
    [InlineData("a file differs", false)]
    [InlineData("a file differs", true)]
    [InlineData("a required path is missing", false)]
    [InlineData("the package is not the length verified", false)]
    [InlineData("a directory holds no expected file", false)]
    [InlineData("the package is gone", false)]
    [InlineData("the target names no manifest", false)]
    [InlineData("the target drifted from the pointer's", false)]
    [InlineData("the target holds a lone surrogate", false)]
    [InlineData("the kept target names a cached package the pointer does not", false)]
    [InlineData("the package is gone and a drifted launch target appears mid-check", false)]
    public void A_damaged_current_with_its_verification_kept_and_no_previous_is_prepared_once_its_host_fails(string damage, bool held)
    {
        Payload(Works, damage);
        var machine = OnlyWorks(held);
        // The pointer appears on its second read: a check that read it twice accepted what neither read matched.
        var reads = 0;
        InstallStateFile.BeforeOpen.Value = path => { if (path.EndsWith("active-slot.json") && ++reads == 2 && damage.Contains("mid-check")) { File.Move(Path.Combine(root, "pointer.later"), path); } };

        Assert.IsType(held ? typeof(Step.StartHost) : typeof(Step.Switch), Look(machine));
        Assert.Equal(new Step.Prepare(Works), Look(machine));
        Assert.False(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
    }

    // Checked again, a payload that still matches keeps its verification: a host that fails for another reason is not
    // a reason to download the release again. Nor is a lost package, when the pointer vouches for the verification: a
    // launch starts from it then.
    [Theory]
    [InlineData("")]
    [InlineData("the package is gone, and the pointer names the kept target")]
    [InlineData("the package is gone, and the pointer names the kept target but is held open")]
    public void A_current_whose_host_fails_but_whose_payload_still_matches_keeps_its_verification(string damage)
    {
        Payload(Works, damage);
        var machine = OnlyWorks(held: false);

        // Unreadable for now (only Windows refuses the read) is not absent: nothing is dropped, and the next look reads it.
        using (damage.Contains("held open") ? new FileStream(Path.Combine(root, "active-slot.json"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        { Assert.IsType<Step.Switch>(Look(machine)); }
        Assert.IsType<Step.Switch>(Look(machine));
        Assert.True(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
    }

    // A held Current whose start keeps being refused is checked once for the failure that held it, not hashed again on
    // every look: a payload damaged after that check waits for the next counted failure.
    [Fact]
    public void A_held_current_whose_payload_matched_is_not_checked_again_on_the_next_look_for_the_same_failure()
    {
        Payload(Works);
        var machine = OnlyWorks(held: true);

        Assert.IsType<Step.StartHost>(Look(machine));
        File.WriteAllText(Path.Combine(root, Works.Folder, "lib", "host.dll"), "the hosT");
        Assert.IsType<Step.StartHost>(Look(machine));
        Assert.True(File.Exists(Path.Combine(root, Works.Folder) + ".verified.json"));
    }

    // A verification that could not be removed is not marked checked: the next look checks and removes it, and the held
    // Current is prepared without waiting for its hold to end. (Only Windows refuses the delete of a file held open.)
    [Fact]
    public void A_stale_verification_that_could_not_be_removed_is_removed_by_a_later_look()
    {
        Payload(Works, "a file differs");
        var machine = OnlyWorks(held: true);
        using (new FileStream(Path.Combine(root, Works.Folder) + ".verified.json", FileMode.Open, FileAccess.Read, FileShare.Read))
        { Assert.IsType<Step.StartHost>(Look(machine)); }

        Assert.Contains(new Step.Prepare(Works), new[] { Look(machine), Look(machine) });
    }

    // #10811: the switch checks the release's folder before the old host is asked to leave. One that no longer matches its
    // kept verification is not switched to, the old host is left serving, and the look prepares the release again.
    [Fact]
    public void A_release_whose_payload_no_longer_matches_is_prepared_again_and_its_old_host_left_serving()
    {
        Verified(Works);
        Payload(Broken, "a file differs");
        var before = InstallStateFile.Write(root, null, new(Works, null, null, 0, [])).Written!;
        var machine = new FakeHostProcesses(before);
        var old = machine.Run("default", Works);
        machine.FailsVerification.Add(Broken.Version);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], Broken)),
            machine.Time, _ => { }) { Calls = machine.Calls.Run }.LookAsync());

        var stateFile = Path.Combine(root, InstallStateFile.FileName);
        var written = File.ReadAllBytes(stateFile);
        Assert.IsType<Step.Switch>(Look());
        // The pin comes before the record write: a refused one leaves the record as it was, byte for byte.
        Assert.Equal(written, File.ReadAllBytes(stateFile));
        Assert.Equal(new Step.Prepare(Broken), Look());
        Assert.Equal(old, Assert.Single(machine.AliveNow).Seen);
    }

    // Q44 on #10813: a release checked once for a counted failure (rechecked.txt names it) and damaged since. Its refused
    // pin counts nothing, so that memo would skip the check for ever and the same switch be planned and refused each look.
    [Fact]
    public void A_refused_pin_checks_the_folder_again_even_when_its_last_failure_was_already_checked()
    {
        Verified(Works);
        Payload(Broken);
        var failure = new FailedProof(Broken.Version, 1, new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero));   // an hour before the fake clock
        var before = InstallStateFile.Write(root, null, new(Works, null, null, 0, [failure])).Written!;
        InstallStateFile.MarkRechecked(root, Broken, failure);
        File.WriteAllText(Path.Combine(root, Broken.Folder, "lib", "host.dll"), "the hosT");
        var machine = new FakeHostProcesses(before);
        var old = machine.Run("default", Works);
        machine.FailsVerification.Add(Broken.Version);
        var stateFile = Path.Combine(root, InstallStateFile.FileName);
        var written = File.ReadAllBytes(stateFile);
        Step Look() => machine.Pump(new UpdateSupervisor(root, machine,
            _ => Task.FromResult(new UpdateSupervisor.Seen(["default"], [.. machine.AliveNow.Select(p => p.Seen)], Broken)),
            machine.Time, _ => { }) { Calls = machine.Calls.Run }.LookAsync());

        Assert.IsType<Step.Switch>(Look());
        Assert.Equal(written, File.ReadAllBytes(stateFile));
        Assert.False(File.Exists(Path.Combine(root, Broken.Folder) + ".verified.json"));
        Assert.Equal(new Step.Prepare(Broken), Look());
        Assert.Equal(old, Assert.Single(machine.AliveNow).Seen);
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
