using System.IO.Compression;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class SlotPreparationTests
{
    // Stands in for SlotPreparation.Prepare, which is not on main yet: extracts the payload to its slot path.
    SlotPointer.Target PointerTarget(string name)
    {
        if (File.Exists(Package)) { File.Delete(Package); }
        MakePackage(extra: $"lib/app/{name}.txt");
        var package = Path.Combine(Root, "packages", name + ".nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        File.Copy(Package, package);
        using (var zip = ZipFile.OpenRead(package))
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("lib/app/", StringComparison.Ordinal)))
            {
                var file = Path.Combine(Slot, entry.FullName["lib/app/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                entry.ExtractToFile(file);
            }
        var relative = Path.Combine("slots", $"{Version}-{Digest.Hex.ToLowerInvariant()}");
        return new(new(relative, Version, Digest, "AgentBridgeApp/" + Version), $"packages/{name}.nupkg");
    }

    string PointerFile => Path.Combine(Root, "active-slot.json");
    string LegacyFile()
    {
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "current")).FullName, "AgentBridge.exe");
        File.WriteAllText(file, "legacy remains runnable");
        return file;
    }

    [Fact]
    public void Missing_pointer_does_not_activate_or_modify_legacy()
    {
        var legacy = LegacyFile();
        Assert.Null(new SlotPointer(Root).Read());
        Assert.Equal("legacy remains runnable", File.ReadAllText(legacy));
        Assert.False(File.Exists(PointerFile));
    }

    [Theory]
    [InlineData("{}", typeof(InvalidDataException))]
    [InlineData("""{"Current":null,"Current":null}""", typeof(JsonException))]
    [InlineData("""{"Current":{"Slot":{"RelativePath":"..\\outside","Version":"0.2.0","Digest":{"Algorithm":"sha256","Hex":"00"},"ManifestIdentity":"x"},"Package":"packages/a.nupkg"}}""", typeof(InvalidDataException))]
    [InlineData("""{"Current":null,"Extra":1}""", typeof(JsonException))]
    public void An_invalid_pointer_fails_closed_without_using_legacy(string pointer, Type error)
    {
        var legacy = LegacyFile();
        File.WriteAllText(PointerFile, pointer);
        Assert.Throws(error, () => new SlotPointer(Root).Read());
        File.WriteAllText(PointerFile, new string(' ', 8193));
        Assert.Throws<InvalidDataException>(() => new SlotPointer(Root).Read());
        Assert.Equal("legacy remains runnable", File.ReadAllText(legacy));
    }

    [Fact]
    public void A_pointer_whose_slot_no_longer_verifies_fails_closed()
    {
        var store = new SlotPointer(Root);
        var target = PointerTarget("new");
        store.Publish(target);
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "corrupt");
        Assert.Throws<InvalidDataException>(() => store.Read());
        File.Delete(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"));
        Assert.Throws<InvalidDataException>(() => store.Read());
    }

    [Fact]
    public void A_pointer_replace_mid_read_leaves_the_reader_on_one_generation()
    {
        var store = new SlotPointer(Root);
        var old = PointerTarget("old");
        store.Publish(old);
        using var reader = store.Read()!;
        var oldEntry = reader.EntryPoint("AgentBridge.exe");
        var next = PointerTarget("new");
        store.Publish(next);
        using var active = store.Read()!;
        Assert.Equal(old, reader.Target);
        Assert.Equal(oldEntry, reader.EntryPoint("AgentBridge.exe"));
        Assert.Equal("verified AgentBridge.exe", File.ReadAllText(oldEntry));
        Assert.Equal(next, active.Target);
        Assert.NotEqual(reader.Directory, active.Directory);
        Assert.Throws<InvalidDataException>(() => reader.EntryPoint("../outside.exe"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<IOException>(() => File.WriteAllText(oldEntry, "cannot change leased bytes"));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(reader.Directory, recursive: true));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fault_after_staging_preserves_the_old_authority(bool replacing)
    {
        var legacy = LegacyFile();
        var store = new SlotPointer(Root);
        if (replacing) { store.Publish(PointerTarget("old")); }
        var before = File.Exists(PointerFile) ? File.ReadAllBytes(PointerFile) : null;
        var target = PointerTarget("new");
        Assert.Throws<IOException>(() => store.Publish(target, () => throw new IOException("injected")));
        Assert.Equal(before, File.Exists(PointerFile) ? File.ReadAllBytes(PointerFile) : null);
        Assert.Equal("legacy remains runnable", File.ReadAllText(legacy));
        Assert.Empty(Directory.GetFiles(Root, ".active-slot-*.tmp"));
    }

    [Fact]
    public void A_constructed_receipt_is_not_verification_authority()
    {
        var target = PointerTarget("new");
        var forged = target with { Slot = target.Slot with { ManifestIdentity = "different/identity" } };
        Assert.Throws<InvalidDataException>(() => new SlotPointer(Root).Publish(forged));
        Assert.False(File.Exists(PointerFile));
    }

    [Theory]
    [InlineData("AgentBridge.exe")]
    [InlineData("unexpected.dll")]
    public void Altered_or_extra_slot_bytes_are_refused_before_publication(string name)
    {
        var target = PointerTarget("new");
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, name), "changed after preparation");
        Assert.Throws<InvalidDataException>(() => new SlotPointer(Root).Publish(target));
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void A_changed_cached_package_is_not_accepted_by_the_pointer_store()
    {
        var target = PointerTarget("new");
        File.AppendAllText(Path.Combine(Root, target.Package), "altered");
        Assert.Throws<PackageMismatchException>(() => new SlotPointer(Root).Publish(target));
        Assert.False(File.Exists(PointerFile));
    }

    [Theory]
    [InlineData("../outside.nupkg")]
    [InlineData("packages/../../outside.nupkg")]
    [InlineData("packages/other/name.nupkg")]
    public void Pointer_package_paths_cannot_escape_the_install_cache(string path)
    {
        var target = PointerTarget("new") with { Package = path };
        Assert.Throws<InvalidDataException>(() => new SlotPointer(Root).Publish(target));
        Assert.False(File.Exists(PointerFile));
    }

    [WindowsFact("File.Replace sharing semantics are Windows-only")]
    public void A_windows_replace_failure_keeps_the_existing_pointer_intact()
    {
        var store = new SlotPointer(Root);
        var old = PointerTarget("old");
        store.Publish(old);
        var next = PointerTarget("new");
        using (new FileStream(PointerFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => store.Publish(next));
        }
        using var active = store.Read()!;
        Assert.Equal(old, active.Target);
    }

    [Fact]
    public void Rollback_revalidates_and_restores_the_previous_slot_not_payload_bytes()
    {
        var store = new SlotPointer(Root);
        var old = PointerTarget("old");
        store.Publish(old);
        var next = PointerTarget("new");
        store.Publish(next);
        File.WriteAllText(Path.Combine(Root, old.Slot.RelativePath, "old.txt"), "changed");
        Assert.Throws<InvalidDataException>(() => store.Rollback());
        using (var unchanged = store.Read()!) { Assert.Equal(next, unchanged.Target); }
        File.WriteAllText(Path.Combine(Root, old.Slot.RelativePath, "old.txt"), "untrusted");
        store.Rollback();
        using var active = store.Read()!;
        Assert.Equal(old, active.Target);
        Assert.True(Directory.Exists(Path.Combine(Root, next.Slot.RelativePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rollback_or_publish_recovers_from_a_corrupt_current_without_resolving_it(bool rollback)
    {
        var store = new SlotPointer(Root);
        var previous = PointerTarget("previous");
        store.Publish(previous);
        var current = PointerTarget("current");
        store.Publish(current);
        var corrupt = Path.Combine(Root, current.Slot.RelativePath, "AgentBridge.exe");
        File.WriteAllText(corrupt, "corrupt");
        Assert.Throws<InvalidDataException>(() => store.Read());
        var expected = rollback ? previous : PointerTarget("healthy");
        if (rollback) { store.Rollback(); } else { store.Publish(expected); }
        using var active = store.Read()!;
        Assert.Equal(expected, active.Target);
        Assert.Equal("corrupt", File.ReadAllText(corrupt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_faults_keep_the_original_pointer_even_when_current_payload_is_corrupt(bool rollback)
    {
        var store = new SlotPointer(Root);
        store.Publish(PointerTarget("previous"));
        var current = PointerTarget("current");
        store.Publish(current);
        File.WriteAllText(Path.Combine(Root, current.Slot.RelativePath, "AgentBridge.exe"), "corrupt");
        var original = File.ReadAllBytes(PointerFile);
        var healthy = PointerTarget("healthy");
        Assert.Throws<IOException>(() =>
        {
            if (rollback) { store.Rollback(() => throw new IOException("injected recovery fault")); }
            else { store.Publish(healthy, () => throw new IOException("injected recovery fault")); }
        });
        Assert.Equal(original, File.ReadAllBytes(PointerFile));
        Assert.Throws<InvalidDataException>(() => store.Read());
    }
}
