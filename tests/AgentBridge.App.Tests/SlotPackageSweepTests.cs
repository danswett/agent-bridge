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
        Assert.True(SlotMigration.Relocate(Root, logs.Add));
        Assert.Equal("slot packages: moved out of the downloader's reach", Assert.Single(logs));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
        Assert.Equal(generation, new SlotPointer(Root).Generation());
        Assert.Equal(new[] { second, first }, new SlotPointer(Root).Targets());
        Assert.Equal(first, SlotMigration.Ledger(Path.Combine(Root, "stable-entry.json")));
        var named = Named();
        Sweep();
        Assert.True(SlotMigration.Relocate(Root, logs.Add));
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
        Assert.True(SlotMigration.Relocate(Root));
        Assert.DoesNotContain(".nupkg", Named(), StringComparison.Ordinal);
        using var read = new SlotPointer(Root).Read();
        Assert.Equal(target, read!.Target);
    }

    [Theory]
    [InlineData("migration")]
    [InlineData("update")]
    public void Nothing_is_moved_and_no_download_is_allowed_while_a_migration_or_an_update_is_under_way(string busy)
    {
        Activated("first");
        AsAnOlderReleaseLeftIt();
        var before = Named();
        using (var held = busy == "migration" ? new FileStream(Path.Combine(Root, ".migration.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null)
        {
            if (held is null) { File.WriteAllText(Path.Combine(Root, "update-txn.json"), "{"); }
            var logs = new List<string>();
            Assert.False(SlotMigration.Relocate(Root, logs.Add));
            Assert.StartsWith("slot packages: not moved out of the downloader's reach yet (", Assert.Single(logs));
        }
        Assert.Equal(before, Named());
        File.Delete(Path.Combine(Root, "update-txn.json"));
        Assert.True(SlotMigration.Relocate(Root));
        // Nothing left that a sweep could take: a package already gone, or a pointer that can't be read, holds up no download.
        Sweep();
        File.WriteAllText(PointerFile, "{");
        Assert.True(SlotMigration.Relocate(Root));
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
