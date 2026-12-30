using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// #7990: an installation activated by an older release keeps its first bootstrap's root aliases, which lack the stable
// entry's repair (slot-repair-v1). The person's Update startup files installs the current ones from the active slot's
// verified package, and still refuses whatever it cannot prove.
public sealed partial class SlotPreparationTests
{
    const string CurrentEntry = "fixture helper [slot-repair-v1] [slot-apply-v1] [slot-entry-v1] [coordinator-v1]";
    byte[]? olderImage;
    string Ledger => Path.Combine(Root, "stable-entry.json");

    // Images from before slot-repair-v1 carry only the older markers; every other image is current.
    SlotMigration Startup()
    {
        if (!SlotActivation.IsOn(Root)) { Assert.Null(SlotActivation.Set(Root, true, () => null)); }
        return new(Root, HostwBundleTests.Target, image =>
        {
            var at = image.Position;
            image.Position = 0;
            var hash = SHA256.HashData(image);
            image.Position = at;
            return olderImage is not null && hash.AsSpan().SequenceEqual(SHA256.HashData(olderImage)) ? EntryDescription : CurrentEntry;
        });
    }

    // Activated by a release whose image is older (older: true), then updated to a current release, which keeps the first
    // bootstrap's ledger and aliases. Returns the active slot.
    SlotPointer.Target ActivatedInstall(bool older = true)
    {
        MigrationLegacy();
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(temp, "profiles", "default")).FullName, "store.db"), "store and session state");
        var first = MigrationPackage("first");
        var origin = Startup().Activate(first.File, Version, first.Digest);
        if (older) { olderImage = File.ReadAllBytes(Path.Combine(Root, origin.Slot.RelativePath, "agent-bridge-hostw.exe")); }
        var current = MigrationPackage("current", compressed: true);
        return Startup().Activate(current.File, Version, current.Digest);
    }

    string Installed(SlotPointer.Target target) => Path.Combine(Root, target.Slot.RelativePath, "agent-bridge-hostw.exe");

    // Every file but the locks, by its bytes.
    Dictionary<string, string> Files(bool bootstrap = true) => Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetFileName(f) is not (".velopack_lock" or ".migration.lock" or ".startup.lock")
            && (bootstrap || Path.GetDirectoryName(f) != Root || Path.GetFileName(f) is not ("stable-entry.json" or "AgentBridge.exe" or "agent-bridge-hostw.exe")))
        .ToDictionary(f => Path.GetRelativePath(temp, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    [Fact]
    public void An_older_bootstrap_is_updated_from_the_active_slot_and_nothing_else_changes()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        Assert.True(startup.Older(Installed(target)));
        var before = Files(bootstrap: false);
        // The root app alias runs while the person presses: renamed aside, never overwritten.
        using (var running = new FileStream(Path.Combine(Root, "AgentBridge.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Assert.Null(startup.Rebootstrap(() => null, () => null));
            Assert.Equal(olderImage, ReadAll(running));
        }

        var image = File.ReadAllBytes(Installed(target));
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.Equal(target, JsonSerializer.Deserialize<SlotPointer.Target>(File.ReadAllText(Ledger)));
        Assert.False(startup.Older(Installed(target)));
        Assert.Equal(before, Files(bootstrap: false));
        Assert.Empty(Directory.GetFiles(Root, "*.rebootstrap-*"));
        // Pressing again changes nothing, and a later update keeps the new bootstrap as it kept the old one.
        var after = Files();
        Assert.Null(startup.Rebootstrap(() => null, () => null));
        Assert.Equal(after, Files());
        var next = MigrationPackage("next");
        Startup().Prepare(next.File, Version, next.Digest);
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.False(startup.Older(Installed(target)));
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("unreadable")]
    [InlineData("missing")]
    public void A_missing_alias_or_ledger_or_an_unreadable_ledger_is_older_and_a_slot_without_the_marker_is_not(string damage)
    {
        var target = ActivatedInstall(older: false);
        Assert.False(Startup().Older(Installed(target)));
        if (damage == "unreadable") { File.WriteAllText(Ledger, "{"); } else { File.Delete(damage == "alias" ? Path.Combine(Root, "agent-bridge-hostw.exe") : Ledger); }
        Assert.True(Startup().Older(Installed(target)));
        olderImage = File.ReadAllBytes(Installed(target));
        Assert.False(Startup().Older(Installed(target)));
    }

    static byte[] ReadAll(Stream stream)
    {
        stream.Position = 0;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [Fact]
    public void A_current_bootstrap_is_not_older_and_is_left_as_it_is()
    {
        var target = ActivatedInstall(older: false);
        var startup = Startup();
        Assert.False(startup.Older(Installed(target)));
        var before = Files();
        Assert.Null(startup.Rebootstrap(() => null, () => null));
        Assert.Equal(before, Files());
    }

    // #8406: nothing writes update-txn.json, so one left on disk must not hold the press. Before, a readable one refused
    // it as "an update is under way" and an unreadable one as "the update record can't be read", for good.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_leftover_update_record_does_not_refuse_updating_the_startup_files(bool readable)
    {
        var target = ActivatedInstall();
        LeftoverUpdateRecord.Write(Root, readable);

        Assert.Null(Startup().Rebootstrap(() => null, () => null));

        Assert.Equal(File.ReadAllBytes(Installed(target)), File.ReadAllBytes(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.Equal(target, JsonSerializer.Deserialize<SlotPointer.Target>(File.ReadAllText(Ledger)));
        Assert.False(Startup().Older(Installed(target)));
    }

    [Theory]
    [InlineData("agent", "only by a person")]
    [InlineData("host", "Stop the host in Settings")]
    [InlineData("install", "an update is being installed")]
    [InlineData("package", "can't be verified against its package")]
    [InlineData("ledger", "record of this installation's startup files can't be read")]
    [InlineData("no-ledger", "record of this installation's startup files is missing")]
    [InlineData("alias", "differ from their record")]
    [InlineData("starting", "runs or is starting from this installation")]
    [InlineData("moved", "can't be verified against its package")]
    public void An_unproven_precondition_still_refuses_and_changes_nothing(string unproven, string said)
    {
        var target = ActivatedInstall();
        string? canonical = null; // moved: a ledger naming its slot away from its canonical place; pinning refuses, preparing nothing there
        switch (unproven)
        {
            case "package": File.AppendAllText(Path.Combine(Root, target.Package), "changed"); break;
            case "ledger": File.WriteAllText(Ledger, "{"); break;
            case "alias": File.WriteAllText(Path.Combine(Root, "agent-bridge-hostw.exe"), "unexpected"); break;
            case "no-ledger": File.Delete(Ledger); break;
            case "moved": var o = JsonSerializer.Deserialize<SlotPointer.Target>(File.ReadAllText(Ledger))!; canonical = o.Slot.RelativePath;
                Directory.Move(Path.Combine(Root, canonical), Path.Combine(Root, "slots", "moved"));
                File.WriteAllText(Ledger, JsonSerializer.Serialize(o with { Slot = o.Slot with { RelativePath = Path.Combine("slots", "moved") } })); break;
        }
        using var launcher = unproven == "starting" ? SlotMigration.HoldForStart(Path.Combine(Root, target.Slot.RelativePath), TimeSpan.Zero)! : null;
        var before = Files();
        using var install = unproven == "install"
            ? new FileStream(Path.Combine(Root, "packages", ".velopack_lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;

        var why = Startup().Rebootstrap(() => unproven == "host" ? "a bridge host (pid 7) runs from this installation" : null,
            () => unproven == "agent" ? "agent session" : null);

        Assert.Contains(said, why, StringComparison.Ordinal);
        Assert.Equal(before, Files());
        if (unproven == "moved") { Assert.False(Directory.Exists(Path.Combine(Root, canonical!))); }
        Assert.True(Startup().Older(Installed(target)));
    }

    [Fact]
    public void Launchers_share_the_startup_lock_and_one_kept_from_it_by_a_press_starts_anyway()
    {
        var (payload, said) = (Path.Combine(Root, ActivatedInstall().Slot.RelativePath), new List<string>());
        using (var first = SlotMigration.HoldForStart(payload, TimeSpan.Zero)) using (var second = SlotMigration.HoldForStart(payload, TimeSpan.Zero)) { Assert.NotNull(first); Assert.NotNull(second); }
        using (new FileStream(Path.Combine(Root, ".startup.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { Assert.Null(SlotMigration.HoldForStart(payload, TimeSpan.FromMilliseconds(300), said.Add)); }
        Assert.Contains("started without the startup lock", Assert.Single(said), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agent-bridge-hostw.exe")]
    [InlineData("AgentBridge.exe")]
    public void An_interrupted_rebootstrap_stays_older_fails_closed_and_finishes_when_pressed_again(string step)
    {
        var target = ActivatedInstall();
        var startup = Startup();
        Assert.NotNull(startup.Rebootstrap(() => null, () => null, at => { if (at == step) { throw new IOException("injected interruption"); } }));

        Assert.True(startup.Older(Installed(target)));
        var next = MigrationPackage("next");
        Assert.Throws<InvalidDataException>(() => Startup().Prepare(next.File, Version, next.Digest));
        Assert.Null(startup.Rebootstrap(() => null, () => null));
        var image = File.ReadAllBytes(Installed(target));
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.False(startup.Older(Installed(target)));
        Assert.Empty(Directory.GetFiles(Root, "*.rebootstrap-*"));
    }

    byte[] Alias(string name) => File.ReadAllBytes(Path.Combine(Root, name));

    // ReplaceFile can rename the alias to its backup and then fail to move the copy in (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2).
    static void LosesTheAlias(string staged, string alias, string backup)
    {
        File.Move(alias, backup);
        throw new IOException("The replacement file could not be moved.");
    }

    [Fact]
    public void A_replace_that_loses_the_alias_puts_the_old_one_back_and_a_later_press_finishes()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        startup.replace = (s, a, b) => { if (a.EndsWith("AgentBridge.exe", StringComparison.Ordinal)) { LosesTheAlias(s, a, b); } File.Replace(s, a, b, true); };

        Assert.Contains("couldn't be checked or replaced", startup.Rebootstrap(() => null, () => null), StringComparison.Ordinal);

        Assert.Equal(olderImage, Alias("AgentBridge.exe"));
        Assert.True(startup.Older(Installed(target)));
        Assert.Null(Startup().Rebootstrap(() => null, () => null));
        Assert.Equal(File.ReadAllBytes(Installed(target)), Alias("AgentBridge.exe"));
    }

    [Fact]
    public void An_alias_a_failed_restore_left_missing_is_put_back_by_the_stable_entry_only_from_a_known_image()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        startup.replace = (s, a, b) => { if (a.EndsWith("AgentBridge.exe", StringComparison.Ordinal)) { LosesTheAlias(s, a, b); } File.Replace(s, a, b, true); };
        var restores = 0;
        startup.move = (from, to) => { if (from.EndsWith(".rebootstrap-old", StringComparison.Ordinal)) { restores++; throw new IOException("in use"); } File.Move(from, to); };

        Assert.NotNull(startup.Rebootstrap(() => null, () => null));
        Assert.Equal(5, restores);
        var alias = Path.Combine(Root, "AgentBridge.exe");
        Assert.False(File.Exists(alias));
        File.WriteAllText(Path.Combine(Root, "AgentBridge.exe.rebootstrap-old-stray.tmp"), "not a known image");

        var said = new List<string>();
        SlotMigration.RestoreAliases(Root, Path.Combine(Root, "agent-bridge-hostw.exe"), said.Add);

        Assert.Equal(olderImage, Alias("AgentBridge.exe"));
        Assert.Equal(["stable-entry restored AgentBridge.exe from AgentBridge.exe.rebootstrap-old"], said);
        Assert.Null(Startup().Rebootstrap(() => null, () => null));
        Assert.Equal(File.ReadAllBytes(Installed(target)), Alias("AgentBridge.exe"));
        Assert.Empty(Directory.GetFiles(Root, "*.rebootstrap-*"));
    }

    [Fact]
    public void A_copy_that_does_not_verify_in_place_is_replaced_by_the_old_image_never_deleted_first()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        var calls = 0;
        startup.replace = (s, a, b) =>
        {
            if (!a.EndsWith("AgentBridge.exe", StringComparison.Ordinal)) { File.Replace(s, a, b, true); return; }
            calls++;
            if (calls == 1) { File.Replace(s, a, b, true); File.WriteAllText(a, "damaged in place"); return; }
            // The rollback cannot replace either: the damaged copy stays as the alias, never a missing one.
            throw new IOException("in use");
        };

        Assert.Contains("couldn't be checked or replaced", startup.Rebootstrap(() => null, () => null), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(Root, "AgentBridge.exe")));
        Assert.Equal(olderImage, Alias("AgentBridge.exe.rebootstrap-old"));
        Assert.True(startup.Older(Installed(target)));

        // Its old image beside it proves only what the backup holds, so pressing again refuses and changes nothing.
        var before = Files();
        Assert.Contains("differ from their record", Startup().Rebootstrap(() => null, () => null), StringComparison.Ordinal);
        Assert.Equal(before, Files());
    }

    [Fact]
    public void A_copy_that_does_not_verify_in_place_is_rolled_back_by_replacing_it_with_the_old_image()
    {
        var rolled = ActivatedInstall();
        var back = Startup();
        var first = true;
        back.replace = (s, a, b) => { File.Replace(s, a, b, true); if (first && a.EndsWith("AgentBridge.exe", StringComparison.Ordinal)) { first = false; File.WriteAllText(a, "damaged in place"); } };
        Assert.NotNull(back.Rebootstrap(() => null, () => null));
        Assert.Equal(olderImage, Alias("AgentBridge.exe"));
        Assert.True(back.Older(Installed(rolled)));
    }

    [Fact]
    public void A_sharing_violation_while_replacing_is_retried()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        var refused = 0;
        startup.replace = (s, a, b) => { if (refused++ < 2) { throw new IOException("being scanned"); } File.Replace(s, a, b, true); };

        Assert.Null(startup.Rebootstrap(() => null, () => null));
        Assert.Equal(File.ReadAllBytes(Installed(target)), Alias("AgentBridge.exe"));
    }
}
