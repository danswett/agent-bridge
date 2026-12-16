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
        .Where(f => Path.GetFileName(f) is not (".velopack_lock" or ".migration.lock")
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
        Assert.Empty(Directory.GetFiles(Root, ".bootstrap-*"));
        // Pressing again changes nothing, and a later update keeps the new bootstrap as it kept the old one.
        var after = Files();
        Assert.Null(startup.Rebootstrap(() => null, () => null));
        Assert.Equal(after, Files());
        var next = MigrationPackage("next");
        Startup().Prepare(next.File, Version, next.Digest);
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.False(startup.Older(Installed(target)));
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
        Assert.Empty(Directory.GetFiles(Root, ".bootstrap-*"));
    }
}
