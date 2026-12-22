using System.IO.Compression;
using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class SlotPreparationTests
{
    const string EntryDescription = "fixture helper [slot-apply-v1] [slot-entry-v1] [coordinator-v1]";
    // Turned on as a person would first: SlotMigration.Activate publishes nothing while slots are off (#7820).
    SlotMigration Migration(string? description = EntryDescription)
    {
        Directory.CreateDirectory(Root);
        if (!SlotActivation.IsOn(Root)) { Assert.Null(SlotActivation.Set(Root, true, () => null)); }
        return new(Root, HostwBundleTests.Target, _ => description);
    }

    (string File, PackageDigest Digest) MigrationPackage(string name, bool compressed = false)
    {
        if (File.Exists(Package)) { File.Delete(Package); }
        MakePackage(extra: $"lib/app/{name}.txt");
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json", ".exe" })
            { zip.GetEntry("lib/app/agent-bridge-hostw" + suffix)!.Delete(); }
            using var output = zip.CreateEntry("lib/app/agent-bridge-hostw.exe").Open();
            output.Write(HostwBundleTests.Bundle(compressed: compressed));
        }
        var digest = Digest;
        var file = Path.Combine(temp, name + ".nupkg");
        File.Copy(Package, file);
        return (file, digest);
    }

    string MigrationLegacy()
    {
        var legacy = LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        File.WriteAllText(Path.Combine(Root, "AgentBridge.exe"), "legacy execution stub");
        return legacy;
    }

    [Fact]
    public void Migration_preparation_installs_verified_aliases_but_never_activates_or_moves_legacy()
    {
        var legacy = MigrationLegacy();
        using var running = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read);
        var package = MigrationPackage("new");
        var target = Migration().Prepare(package.File, Version, package.Digest);
        Assert.False(File.Exists(PointerFile));
        Assert.Equal("legacy remains runnable", File.ReadAllText(legacy));
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(legacy, launch.Executable);
        var source = File.ReadAllBytes(Path.Combine(Root, target.Slot.RelativePath, "agent-bridge-hostw.exe"));
        Assert.Equal(source, File.ReadAllBytes(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.Equal(source, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.True(File.Exists(Path.Combine(Root, target.Package)));
    }

    [Fact]
    public void Bootstrap_provenance_is_immutable_and_idempotent_even_when_root_aliases_are_held()
    {
        MigrationLegacy();
        var old = MigrationPackage("old");
        var first = Migration().Prepare(old.File, Version, old.Digest);
        var ledger = File.ReadAllBytes(Path.Combine(Root, "stable-entry.json"));
        var alias = File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe"));
        using var app = new FileStream(Path.Combine(Root, "AgentBridge.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var host = new FileStream(Path.Combine(Root, "agent-bridge-hostw.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var newer = MigrationPackage("new", compressed: true);
        var second = Migration().Prepare(newer.File, Version, newer.Digest);
        Assert.NotEqual(first, second);
        Assert.Equal(second, Migration().Prepare(newer.File, Version, newer.Digest));
        Assert.Equal(ledger, File.ReadAllBytes(Path.Combine(Root, "stable-entry.json")));
        Assert.Equal(alias, File.ReadAllBytes(Path.Combine(Root, "AgentBridge.exe")));
        Assert.False(File.Exists(PointerFile));
    }

    [Theory]
    [InlineData("ledger")]
    [InlineData("host-alias")]
    [InlineData("app-alias")]
    public void Interrupted_bootstrap_preparation_recovers_without_publishing_a_pointer(string step)
    {
        var legacy = MigrationLegacy();
        var package = MigrationPackage("new");
        Assert.Throws<IOException>(() => Migration().Prepare(package.File, Version, package.Digest,
            at => { if (at == step) { throw new IOException("injected interruption"); } }));
        Assert.False(File.Exists(PointerFile));
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe")) { Assert.Equal(legacy, launch.Executable); }
        Migration().Prepare(package.File, Version, package.Digest);
        Assert.Equal("legacy remains runnable", File.ReadAllText(legacy));
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void Unverified_packages_never_install_a_root_bootstrap()
    {
        MigrationLegacy();
        var package = MigrationPackage("new");
        File.AppendAllText(package.File, "changed");
        Assert.Throws<PackageMismatchException>(() => Migration().Prepare(package.File, Version, package.Digest));
        Assert.False(File.Exists(Path.Combine(Root, "stable-entry.json")));
        Assert.False(File.Exists(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.Equal("legacy execution stub", File.ReadAllText(Path.Combine(Root, "AgentBridge.exe")));
    }

    [Fact]
    public void An_unsupported_helper_is_not_installed_as_a_bootstrap()
    {
        MigrationLegacy();
        var package = MigrationPackage("new");
        Assert.Throws<InvalidDataException>(() => Migration("fixture [coordinator-v1]").Prepare(package.File, Version, package.Digest));
        Assert.False(File.Exists(Path.Combine(Root, "stable-entry.json")));
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void An_unexpected_existing_root_helper_is_refused_not_overwritten()
    {
        MigrationLegacy();
        File.WriteAllText(Path.Combine(Root, "agent-bridge-hostw.exe"), "unexpected existing helper");
        var package = MigrationPackage("new");
        Assert.Throws<InvalidDataException>(() => Migration().Prepare(package.File, Version, package.Digest));
        Assert.Equal("unexpected existing helper", File.ReadAllText(Path.Combine(Root, "agent-bridge-hostw.exe")));
        Assert.False(File.Exists(PointerFile));
    }

    // U4 staging: deferred, before any extraction, while a writer intent or a transaction is pending or another writer
    // holds the lock; otherwise prepared, with the writer's lock let go before the switch is asked for.
    [Theory]
    [InlineData("writer-intent.json")]
    [InlineData("update-txn.json")]
    [InlineData(null)]
    public void Staging_defers_to_a_pending_update_or_another_writer(string? pending)
    {
        var package = MigrationPackage("new");
        Directory.CreateDirectory(Root);
        if (pending is not null) { File.WriteAllText(Path.Combine(Root, pending), "{}"); }
        using var other = new HeldElsewhere(pending is null ? Root : null);

        Assert.Throws<StagingDeferredException>(() => Migration().Stage(package.File, Version, package.Digest, TimeSpan.Zero));
        Assert.False(Directory.Exists(Path.Combine(Root, "slots")));
    }

    [Fact]
    public void Staging_prepares_the_slot_and_lets_the_writers_lock_go()
    {
        var package = MigrationPackage("new");

        using var staged = Migration().Stage(package.File, Version, package.Digest, TimeSpan.Zero);
        var target = staged.Target;

        Assert.True(File.Exists(Path.Combine(Root, target.Slot.RelativePath, "agent-bridge-hostw.exe")));
        Assert.False(File.Exists(PointerFile));
        using var free = new WriterIntent(Root).Lock(TimeSpan.Zero);
        Assert.NotNull(free);
    }

    // Refused while slots are off, before any extraction, as Activate is (#7820).
    [Fact]
    public void Staging_is_refused_while_slots_are_off()
    {
        var package = MigrationPackage("new");
        var migration = Migration();
        Assert.Null(SlotActivation.Set(Root, false, () => null));

        Assert.Throws<InvalidOperationException>(() => migration.Stage(package.File, Version, package.Digest, TimeSpan.Zero));
        Assert.False(Directory.Exists(Path.Combine(Root, "slots")));
    }

    // The staged slot comes back pinned: its folder cannot be deleted (as SlotPrune would) until the pin is let go.
    [WindowsFact("a leased file cannot be deleted on Windows")]
    public void The_staged_slot_is_pinned_until_it_is_let_go()
    {
        var package = MigrationPackage("new");
        var staged = Migration().Stage(package.File, Version, package.Digest, TimeSpan.Zero);
        var folder = Path.Combine(Root, staged.Target.Slot.RelativePath);

        Assert.ThrowsAny<IOException>(() => File.Delete(Path.Combine(folder, "agent-bridge-hostw.exe")));
        staged.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    // The writer's lock held by another thread for the test's length (the mutex is thread-owned).
    sealed class HeldElsewhere : IDisposable
    {
        readonly ManualResetEventSlim taken = new(), release = new();
        readonly Thread? thread;
        public HeldElsewhere(string? root)
        {
            if (root is null) { return; }
            thread = new Thread(() => { using var held = new WriterIntent(root).Lock(TimeSpan.FromSeconds(5)); taken.Set(); release.Wait(); });
            thread.Start();
            taken.Wait();
        }
        public void Dispose() { release.Set(); thread?.Join(); }
    }
}

