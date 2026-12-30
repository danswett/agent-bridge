using AgentBridge.App.Core;
using Xunit;

// Dec 18, 2026: Velopack's download deleted the active slot's cached package (every other *.nupkg in packages\), after
// which the slot could be neither verified nor repaired, the stable entry started the release from before slots, and no
// update installed.
public sealed partial class SlotPreparationTests
{
    // What UpdateManager.DownloadUpdatesAsync leaves of the packages folder (CleanPackagesExcept, Velopack 1.2.161).
    void Sweep()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(Root, "packages"), "*.nupkg")) { File.Delete(file); }
    }

    SlotPointer.Target Activated(string name)
    {
        if (!File.Exists(Path.Combine(Root, "Update.exe"))) { MigrationLegacy(); }
        var package = MigrationPackage(name);
        return Migration().Activate(package.File, Version, package.Digest);
    }

    // The installation as a release before this one left it: packages, and all that names them, under *.nupkg.
    void AsAnOlderReleaseLeftIt()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(Root, "packages"), "*" + SlotMigration.Kept)) { File.Move(file, Path.ChangeExtension(file, ".nupkg")); }
        foreach (var file in Directory.GetFiles(Path.Combine(Root, "slots"), "*.verified.json").Append(PointerFile).Append(Path.Combine(Root, "stable-entry.json")))
        { File.WriteAllText(file, File.ReadAllText(file).Replace(SlotMigration.Kept, ".nupkg", StringComparison.Ordinal)); }
    }

    string Named() => File.ReadAllText(PointerFile) + File.ReadAllText(Path.Combine(Root, "stable-entry.json"));

    [Fact]
    public void A_download_sweep_leaves_the_active_slot_launchable_repairable_and_updatable()
    {
        var target = Activated("first");
        Sweep();
        Assert.True(File.Exists(Path.Combine(Root, target.Package)));
        using (var strict = new SlotPointer(Root).Read()) { Assert.Equal(target, strict!.Target); }
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "tampered");
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add)) { Assert.Equal(target, launch.Target); }
        Assert.StartsWith("stable-entry repair: ", Assert.Single(logs));
        var next = Activated("second");
        Sweep();
        using var after = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add);
        Assert.Equal(next, after.Target);
        Assert.Single(logs);
    }

    [Fact]
    public void A_package_an_older_release_cached_is_moved_once_and_what_names_it_follows()
    {
        var first = Activated("first");
        var second = Activated("second");
        AsAnOlderReleaseLeftIt();
        var generation = new SlotPointer(Root).Generation();
        var logs = new List<string>();
        Assert.Null(SlotMigration.Relocate(Root, logs.Add));
        Assert.Equal("slot packages: moved out of the downloader's reach", Assert.Single(logs));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
        Assert.Equal(generation, new SlotPointer(Root).Generation());
        Assert.Equal(new[] { second, first }, new SlotPointer(Root).Targets());
        Assert.Equal(first, SlotMigration.Ledger(Path.Combine(Root, "stable-entry.json")));
        var named = Named();
        Sweep();
        Assert.Null(SlotMigration.Relocate(Root, logs.Add));
        Assert.Equal(named, Named());
        Assert.Single(logs);
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add)) { Assert.Equal(second, launch.Target); }
        Assert.Single(logs);
        using (var rollback = new SlotPointer(Root).Pin(first)) { }
        Assert.Equal(Activated("third"), new SlotPointer(Root).Targets()[0]);
    }

    sealed class Stopped : Exception;

    [Theory]
    [InlineData("copied", false)]
    [InlineData("copied", true)]
    [InlineData("pointer", false)]
    public void A_move_that_stops_part_way_leaves_every_reference_naming_a_file_that_is_there(string at, bool swept)
    {
        var target = Activated("first");
        AsAnOlderReleaseLeftIt();
        Assert.Throws<Stopped>(() => SlotMigration.Relocate(Root, checkpoint: step => { if (step == at) { throw new Stopped(); } }));
        Assert.Equal(at == "copied", File.ReadAllText(PointerFile).Contains(".nupkg", StringComparison.Ordinal));
        Assert.Contains(".nupkg", File.ReadAllText(Path.Combine(Root, "stable-entry.json")), StringComparison.Ordinal);
        if (!swept)
        {
            using (var strict = new SlotPointer(Root).Read()) { Assert.Equal(target.Slot, strict!.Target.Slot); }
            using (var origin = new SlotPointer(Root).Pin(SlotMigration.Ledger(Path.Combine(Root, "stable-entry.json")))) { }
        }
        // The copy an interrupted run made is taken up, even once the sweep has had the old file.
        else { Sweep(); }
        Assert.Null(SlotMigration.Relocate(Root));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
        using var read = new SlotPointer(Root).Read();
        Assert.Equal(target, read!.Target);
    }

    // #8768: a move stopped after the copy leaves the pointer naming *.nupkg; pruning keeps the copy, which is then the
    // slot's only repair source once its folder and the old file are gone.
    [Fact]
    public void Pruning_after_a_stopped_move_keeps_the_copy_the_pointer_will_name()
    {
        var target = Activated("first");
        AsAnOlderReleaseLeftIt();
        Assert.Throws<Stopped>(() => SlotMigration.Relocate(Root, checkpoint: step => { if (step == "copied") { throw new Stopped(); } }));
        Directory.Delete(Path.Combine(Root, target.Slot.RelativePath), recursive: true);
        Assert.Null(SlotActivation.Set(Root, true, () => null));
        AgentBridge.Host.Core.Updates.SlotPins.Pin(Root, Path.Combine(Root, "other"), [Path.Combine(Root, "missing.json")], _ => { });
        var lines = new List<string>();
        SlotPrune.Run(Root, lines.Add);
        Assert.Empty(lines);
        Assert.True(File.Exists(Path.Combine(Root, target.Package)));
        Sweep();
        Assert.Null(SlotMigration.Relocate(Root));
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", _ => { });
        Assert.Equal(target, launch.Target);
    }

    // #8858: a copy kept only because its name is derived from a *.nupkg the pointer names is kept only while its bytes
    // are that slot's; one that is not is no repair source, so it goes, said in the log only once it is gone: a reader
    // that shares read access lets the check pass but blocks the delete on Windows, so the copy waits for the next start.
    [Theory]
    [InlineData(false), InlineData(true)]
    public void Pruning_deletes_a_derived_copy_that_is_not_its_slots_bytes(bool held)
    {
        if (held && !OperatingSystem.IsWindows()) return;
        var target = Activated("first");
        AsAnOlderReleaseLeftIt();
        File.WriteAllText(Path.Combine(Root, target.Package), "corrupt");
        Directory.Delete(Path.Combine(Root, target.Slot.RelativePath), recursive: true);
        Assert.Null(SlotActivation.Set(Root, true, () => null));
        AgentBridge.Host.Core.Updates.SlotPins.Pin(Root, Path.Combine(Root, "other"), [Path.Combine(Root, "missing.json")], _ => { });
        var lines = new List<string>();
        using (var reader = held ? new FileStream(Path.Combine(Root, target.Package), FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        { SlotPrune.Run(Root, lines.Add); }
        Assert.Equal(held, File.Exists(Path.Combine(Root, target.Package)));
        Assert.Equal(held, lines.Any(line => line.Contains("left for the next start", StringComparison.Ordinal)));
        if (held) { Assert.DoesNotContain(lines, line => line.Contains("not its slot's bytes", StringComparison.Ordinal)); return; }
        Assert.True(File.Exists(Path.Combine(Root, Path.ChangeExtension(target.Package, ".nupkg"))));
        Assert.Contains(lines, line => line.Contains(Path.GetFileName(target.Package), StringComparison.Ordinal) && line.Contains("not its slot's bytes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("migration"), InlineData("install")]
    public void Nothing_is_moved_and_no_download_is_allowed_while_a_migration_or_an_install_is_under_way(string busy)
    {
        Activated("first");
        AsAnOlderReleaseLeftIt();
        var before = Named();
        using (var held = new FileStream(Path.Combine(Root, busy == "install" ? Path.Combine("packages", ".velopack_lock") : ".migration.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var logs = new List<string>();
            var why = SlotMigration.Relocate(Root, logs.Add);
            Assert.NotNull(why);
            Assert.Equal($"slot packages: not moved out of the downloader's reach yet ({why})", Assert.Single(logs));
        }
        Assert.Equal(before, Named());
        Assert.Null(SlotMigration.Relocate(Root));
        // Nothing left that a sweep could take: a package already gone, or a pointer that can't be read, holds up no download.
        Sweep();
        File.WriteAllText(PointerFile, "{");
        Assert.Null(SlotMigration.Relocate(Root));
    }

    // #8406: nothing writes update-txn.json, so a leftover one, readable or not, must not keep the packages in the
    // downloader's reach (Platform runs Relocate before every download).
    [Theory]
    [InlineData(true), InlineData(false)]
    public void A_leftover_update_record_does_not_stop_the_packages_moving(bool readable)
    {
        Activated("first");
        AsAnOlderReleaseLeftIt();
        LeftoverUpdateRecord.Write(Root, readable);
        Assert.Null(SlotMigration.Relocate(Root));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
    }

    // #8385: a scanner or a backup holding the old file is not "gone already": nothing is downloaded until it is moved.
    [Theory]
    [InlineData("package"), InlineData("relocator")]
    public void A_package_that_is_held_or_a_second_relocation_downloads_nothing_and_changes_nothing(string held)
    {
        var target = Activated("first");
        AsAnOlderReleaseLeftIt();
        var before = Named();
        var old = Path.ChangeExtension(Path.Combine(Root, target.Package), ".nupkg");
        if (held == "package") { using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.None)) { Assert.NotNull(SlotMigration.Relocate(Root)); } }
        // The second of two at once is refused by the first one's locks, and the first still finishes.
        else { Assert.Null(SlotMigration.Relocate(Root, checkpoint: step => { if (step == "copied") { Assert.NotNull(SlotMigration.Relocate(Root)); Assert.Equal(before, Named()); } })); }
        Assert.Equal(held == "package", before == Named());
        Assert.True(File.Exists(old));
        Assert.Null(SlotMigration.Relocate(Root));
        Sweep();
        using var read = new SlotPointer(Root).Read();
        Assert.Equal(target, read!.Target);
    }

    // #8570 review (Copilot): what is moved is decided under the locks, so a release published after the cheap first look
    // and before the locks are taken is moved too, never left as a *.nupkg for the sweep.
    [Fact]
    public void A_release_published_while_the_locks_are_awaited_is_moved_too()
    {
        Activated("first");
        AsAnOlderReleaseLeftIt();
        SlotPointer.Target? second = null;
        Assert.Null(SlotMigration.Relocate(Root, checkpoint: step =>
        {
            if (step == "looked" && second is null) { second = Activated("second"); AsAnOlderReleaseLeftIt(); }
        }));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
        Sweep();
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(second, launch.Target);
    }

    // #8570 review (Copilot): an active package another program holds is busy, so the launch waits for it and never
    // starts the previous release in its place.
    [Fact]
    public void A_busy_active_package_never_starts_the_previous_slot()
    {
        Activated("first");
        var second = Activated("second");
        var logs = new List<string>();
        using (new FileStream(Path.Combine(Root, second.Package), FileMode.Open, FileAccess.Read, FileShare.None))
        { Assert.StartsWith("Slot package busy: ", Assert.Throws<PackageMismatchException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add)).Message); }
        Assert.DoesNotContain(logs, line => line.StartsWith("stable-entry fallback: ", StringComparison.Ordinal));
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(second, launch.Target);
    }

    // #8485: a slot's kept verification names the package by the name the pointer now gives it, so the host still
    // trusts the slot and a lost package still starts from it, also after a move that stopped part way.
    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_moved_package_keeps_its_slots_verification(bool interrupted)
    {
        var target = Activated("first");
        AsAnOlderReleaseLeftIt();
        if (interrupted) { Assert.Throws<Stopped>(() => SlotMigration.Relocate(Root, checkpoint: step => { if (step == "pointer") { throw new Stopped(); } })); }
        Assert.Null(SlotMigration.Relocate(Root));
        var record = File.ReadAllText(Path.Combine(Root, target.Slot.RelativePath) + ".verified.json");
        Assert.Contains(target.Package, record, StringComparison.Ordinal);
        Assert.DoesNotContain(".nupkg", record, StringComparison.Ordinal);
        File.Delete(Path.Combine(Root, target.Package));
        var logs = new List<string>();
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add);
        Assert.Equal(target, launch.Target);
        Assert.StartsWith($"stable-entry: slot {Version} has lost its package (", Assert.Single(logs));
    }

    [Fact]
    public void A_previous_slot_alone_is_moved_and_a_kept_name_is_one_a_deployed_launcher_accepts()
    {
        var first = Activated("first");
        AsAnOlderReleaseLeftIt();
        var second = Activated("second");
        Assert.Null(SlotMigration.Relocate(Root));
        Sweep();
        Assert.Equal(new[] { second, first }, new SlotPointer(Root).Targets());
        using (var rollback = new SlotPointer(Root).Pin(first)) { }
        // The whole rule a root launcher applies to a pointer's package (CheckReference, SafeRelative). The launchers
        // deployed at v0.1.14857 and v0.1.15178 apply this same rule, which has no say on the extension but refuses
        // any other folder: why the kept name stays in packages\.
        SlotPointer.CheckReference(second);
        Assert.True(SlotPayloadRules.SafeRelative(second.Package) && second.Package.Split('/') is ["packages", _] && second.Package.EndsWith(SlotMigration.Kept));
        Assert.Throws<InvalidDataException>(() => SlotPointer.CheckReference(second with { Package = "slot-" + second.Package }));
        // A package whose bytes have changed is not worth keeping: said, not copied, and no download waits for it.
        AsAnOlderReleaseLeftIt();
        File.AppendAllText(Path.ChangeExtension(Path.Combine(Root, second.Package), ".nupkg"), "changed");
        var logs = new List<string>();
        Assert.Null(SlotMigration.Relocate(Root, logs.Add));
        Assert.Contains(logs, line => line.EndsWith("is no longer its slot's bytes, so it is not kept", StringComparison.Ordinal));
        Assert.Contains(".nupkg", File.ReadAllText(PointerFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_another_program_holds_is_busy_not_missing_and_is_tried_again()
    {
        var target = Activated("first");
        var package = Path.Combine(Root, target.Package);
        var hold = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Delay(700).ContinueWith(_ => hold.Dispose());
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe")) { Assert.Equal(target, launch.Target); }
        await release;
        using (new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.None))
        { Assert.StartsWith("Slot package busy: ", Assert.Throws<PackageMismatchException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe")).Message); }
        Assert.True(Directory.Exists(Path.Combine(Root, target.Slot.RelativePath)));
    }
    [Fact]
    public void A_slot_whose_package_is_gone_starts_from_its_kept_verification_and_still_updates()
    {
        var legacy = Path.Combine(Root, "current", "AgentBridge.exe");
        var target = Activated("first");
        File.Delete(Path.Combine(Root, target.Package));
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add))
        {
            Assert.Equal(target, launch.Target);
            Assert.NotEqual(legacy, launch.Executable);
        }
        Assert.StartsWith($"stable-entry: slot {Version} has lost its package (", Assert.Single(logs));
        // The coordinator's read stays strict, and an update no longer needs the first bootstrap's package.
        Assert.Throws<PackageMismatchException>(() => new SlotPointer(Root).Read());
        var next = Activated("second");
        using var after = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(next, after.Target);
    }

    // The fleet, Dec 18, 2026: slots {first bootstrap, active, target already prepared by a failed try}, the pointer's
    // previous and the ledger both naming the first bootstrap, and its package the only one gone (the download's sweep
    // took it once no launcher held it; the active slot's was held and stayed). Every install then stopped at the
    // ledger's pin with "Slot package no longer matches its release digest.", on each retry, for a correct target.
    [Fact]
    public void An_update_installs_when_only_the_first_bootstraps_package_is_gone_and_the_active_slots_is_there()
    {
        var first = Activated("first");
        var active = Activated("second");
        Assert.Equal(first, SlotMigration.Ledger(Path.Combine(Root, "stable-entry.json")));
        Assert.Equal([active, first], new SlotPointer(Root).Targets());
        File.Delete(Path.Combine(Root, first.Package));
        Assert.True(File.Exists(Path.Combine(Root, active.Package)));
        var package = MigrationPackage("third");
        var prepared = Migration().Prepare(package.File, Version, package.Digest);
        Assert.Equal(prepared, Migration().Activate(package.File, Version, package.Digest));
        using var after = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(prepared, after.Target);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("dropped-in")]
    [InlineData("other-record")]
    [InlineData("no-record")]
    public void A_package_gone_and_files_that_do_not_match_their_record_fail_closed_never_into_legacy(string damage)
    {
        var target = Activated("first");
        Assert.True(File.Exists(Path.Combine(Root, "current", "AgentBridge.exe")));
        File.Delete(Path.Combine(Root, target.Package));
        var slot = Path.Combine(Root, target.Slot.RelativePath);
        var record = slot + ".verified.json";
        switch (damage)
        {
            case "tampered": File.WriteAllText(Path.Combine(slot, "AgentBridge.exe"), "tampered"); break;
            case "dropped-in": File.WriteAllText(Path.Combine(slot, "dropped.txt"), "stray"); break;
            case "no-record": File.Delete(record); break;
            default:
                var hash = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(record), "\"Sha256\":\"([0-9A-F]{64})\"").Groups[1].Value;
                File.WriteAllText(record, File.ReadAllText(record).Replace(hash, new string('0', 64)));
                break;
        }
        var logs = new List<string>();
        var refused = Assert.Throws<PackageMismatchException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add));
        Assert.StartsWith("Slot package missing: repair needed (", refused.Message);
        Assert.DoesNotContain(logs, line => line.Contains("legacy", StringComparison.Ordinal));
        // Nor is an update prepared over a first bootstrap that can no longer be proven.
        var package = MigrationPackage("second");
        Assert.True(SlotPointer.Damaged(Assert.ThrowsAny<Exception>(() => Migration().Prepare(package.File, Version, package.Digest))));
    }

    [Fact]
    public void A_first_bootstrap_package_that_is_there_but_changed_is_still_refused()
    {
        var target = Activated("first");
        // Same length, different bytes: the kept verification alone would not see it.
        var bytes = File.ReadAllBytes(Path.Combine(Root, target.Package));
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(Root, target.Package), bytes);
        var package = MigrationPackage("second");
        Assert.Throws<PackageMismatchException>(() => Migration().Prepare(package.File, Version, package.Digest));
    }

    [Fact]
    public void A_kept_verification_others_can_write_does_not_stand_in_for_a_package_that_is_gone()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var target = Activated("first");
        File.Delete(Path.Combine(Root, target.Package));
        var record = new FileInfo(Path.Combine(Root, target.Slot.RelativePath) + ".verified.json");
        var acl = record.GetAccessControl();
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null),
            System.Security.AccessControl.FileSystemRights.Write, System.Security.AccessControl.AccessControlType.Allow));
        record.SetAccessControl(acl);
        Assert.Throws<PackageMismatchException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe"));
    }
}
