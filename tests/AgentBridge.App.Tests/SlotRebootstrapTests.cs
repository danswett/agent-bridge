using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// #7990: an installation activated by an older release keeps its first bootstrap's root aliases, which lack the stable
// entry's repair (slot-repair-v1). It is found older, and the re-bootstrap's gates refuse whatever they cannot prove.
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
        .Where(f => Path.GetFileName(f) is not (".velopack_lock" or ".migration.lock")
            && (bootstrap || Path.GetDirectoryName(f) != Root || Path.GetFileName(f) is not ("stable-entry.json" or "AgentBridge.exe" or "agent-bridge-hostw.exe")))
        .ToDictionary(f => Path.GetRelativePath(temp, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    [Fact]
    public void An_older_bootstrap_is_found_older_and_every_gate_is_proven_before_anything_changes()
    {
        var target = ActivatedInstall();
        var startup = Startup();
        Assert.True(startup.Older(Installed(target)));
        var before = Files();

        Assert.Contains("only checks its startup files", startup.Rebootstrap(() => null, () => null), StringComparison.Ordinal);

        Assert.Equal(before, Files());
        Assert.True(startup.Older(Installed(target)));
    }

    [Fact]
    public void A_missing_alias_or_an_unreadable_ledger_is_older_and_a_slot_without_the_marker_is_not()
    {
        var target = ActivatedInstall();
        File.Delete(Path.Combine(Root, "agent-bridge-hostw.exe"));
        Assert.True(Startup().Older(Installed(target)));
        File.WriteAllText(Ledger, "{");
        Assert.True(Startup().Older(Installed(target)));
        olderImage = File.ReadAllBytes(Installed(target));
        Assert.False(Startup().Older(Installed(target)));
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

    [Theory]
    [InlineData("agent", "only by a person")]
    [InlineData("host", "Stop the host in Settings")]
    [InlineData("install", "an update is being installed")]
    [InlineData("transaction", "update record can't be read")]
    [InlineData("package", "can't be verified against its package")]
    [InlineData("ledger", "record of this installation's startup files can't be read")]
    [InlineData("alias", "differ from their record")]
    public void An_unproven_precondition_still_refuses_and_changes_nothing(string unproven, string said)
    {
        var target = ActivatedInstall();
        switch (unproven)
        {
            case "transaction": File.WriteAllText(Path.Combine(Root, "update-txn.json"), "{}"); break;
            case "package": File.AppendAllText(Path.Combine(Root, target.Package), "changed"); break;
            case "ledger": File.WriteAllText(Ledger, "{"); break;
            case "alias": File.WriteAllText(Path.Combine(Root, "agent-bridge-hostw.exe"), "unexpected"); break;
        }
        var before = Files();
        using var install = unproven == "install"
            ? new FileStream(Path.Combine(Root, "packages", ".velopack_lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;

        var why = Startup().Rebootstrap(() => unproven == "host" ? "a bridge host (pid 7) runs from this installation" : null,
            () => unproven == "agent" ? "agent session" : null);

        Assert.Contains(said, why, StringComparison.Ordinal);
        Assert.Equal(before, Files());
        Assert.True(Startup().Older(Installed(target)));
    }
}
