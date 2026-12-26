using System.IO.Compression;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class SlotPreparationTests
{
    SlotPointer.Target PointerTarget(string name)
    {
        if (File.Exists(Package)) { File.Delete(Package); }
        MakePackage(extra: $"lib/app/{name}.txt");
        var package = Path.Combine(Root, "packages", name + ".nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        File.Copy(Package, package);
        // Prepared as an update prepares a slot, so the pointer's revalidation meets what preparation made.
        return new(SlotPreparation.Prepare(Root, Version, package, Digest, static v => v), $"packages/{name}.nupkg");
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
        Assert.Equal(SidecarImage(), File.ReadAllBytes(oldEntry));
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

    [Fact]
    public void A_receipt_preparation_keeps_under_its_SHA1_digest_is_published_and_read()
    {
        MakePackage(extra: "lib/app/sha1.txt");
        var package = Path.Combine(Root, "packages", "sha1.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        File.Copy(Package, package);
        var sha1 = new PackageDigest(PackageDigest.Sha1, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(package))));
        SlotPointer.Target target = new(SlotPreparation.Prepare(Root, Version, package, sha1, static v => v), "packages/sha1.nupkg");
        var store = new SlotPointer(Root);

        store.Publish(target);

        using var read = store.Read()!;
        Assert.Equal(target, read.Target);
    }

    [Fact]
    public void A_slot_preparation_would_refuse_is_never_published_however_its_bytes_match()
    {
        MakePackage(extra: "lib/app/refused.txt");
        ReplaceEntry("agent-bridge-host.exe", "not an executable"u8.ToArray());
        var package = Path.Combine(Root, "packages", "refused.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(package)!);
        File.Copy(Package, package);
        // Extracted byte for byte, with a receipt made to match, as preparation never would.
        using (var zip = ZipFile.OpenRead(package))
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("lib/app/", StringComparison.Ordinal)))
            {
                var file = Path.Combine(Slot, entry.FullName["lib/app/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                entry.ExtractToFile(file);
            }
        SlotPointer.Target target = new(new(Path.Combine("slots", $"{Version}-{Digest.Hex.ToLowerInvariant()}"), Version, Digest, "AgentBridgeApp/" + Version), "packages/refused.nupkg");

        Assert.ThrowsAny<Exception>(() => new SlotPointer(Root).Publish(target));
        Assert.False(File.Exists(PointerFile));
    }

    // Pruning (SlotPrune): fake slots, since only the pointer's and ledger's metadata are read.
    string PruneSlot(int minor, char hash)
    {
        var name = $"0.{minor}.0-{new string(hash, 64)}";
        var folder = Directory.CreateDirectory(Path.Combine(Root, "slots", name, "nested")).FullName;
        File.WriteAllText(Path.Combine(folder, "agent-bridge-host.exe"), "image");
        File.WriteAllText(Path.Combine(folder, "..", "AgentBridge.exe"), "image");
        return name;
    }

    static SlotPointer.Target PruneTarget(string name) =>
        new(new("slots/" + name, name[..name.IndexOf('-')], new(PackageDigest.Sha256, new string('a', 64)), "AgentBridgeApp/x"), "packages/a.nupkg");

    string[] Pruned(string? state = null)
    {
        Directory.CreateDirectory(Path.Combine(Root, "packages"));
        Assert.Null(SlotActivation.Set(Root, state != "off", () => null));
        string[] slots = [PruneSlot(1, 'a'), PruneSlot(2, 'b'), PruneSlot(3, 'c'), PruneSlot(4, 'd')];
        if (state != "no-ledger") { File.WriteAllText(Path.Combine(Root, "stable-entry.json"), state == "damaged-ledger" ? "{" : JsonSerializer.Serialize(PruneTarget(slots[0]))); }
        // A Claude entry, as setup writes it, still runs the second slot's host; any other profile pinned nothing.
        var claude = Path.Combine(Root, "claude.json");
        File.WriteAllText(claude, JsonSerializer.Serialize(new { mcpServers = new { slipgates = new { command = Path.Combine(Root, "slots", slots[1], "agent-bridge-host.exe") } } }));
        if (state != "no-pins") { AgentBridge.Host.Core.Updates.SlotPins.Pin(Root, Path.Combine(Root, "other"), [Path.Combine(Root, "missing.json")], _ => { }); }
        if (state == "mcp") { AgentBridge.Host.Core.Updates.SlotPins.Pin(Root, Path.Combine(Root, "profile"), [claude], _ => { }); }
        if (state != "no-pointer")
        {
            File.WriteAllText(PointerFile, state == "damaged-pointer" ? "{}"
                : JsonSerializer.Serialize(new { Current = PruneTarget(slots[3]), Previous = PruneTarget(slots[2]), Generation = 2 }));
        }
        if (state is "leftover" or "leftover-unreadable") { LeftoverUpdateRecord.Write(Root, state == "leftover"); }
        Directory.CreateDirectory(Path.Combine(Root, "slots", "notes"));
        Directory.CreateDirectory(Path.Combine(Root, "slots", ".preparing-x"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "slots", ".retired-old")).FullName, "f"), "");
        using var held = state switch
        {
            "install-lock" => File.Open(Path.Combine(Root, "packages", ".velopack_lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
            "migration-lock" => File.Open(Path.Combine(Root, ".migration.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
            "running" => File.Open(Path.Combine(Root, "slots", slots[1], "nested", "agent-bridge-host.exe"), FileMode.Open, FileAccess.Read, FileShare.Read),
            _ => null,
        };
        var lines = new List<string>();
        SlotPrune.Run(Root, lines.Add);
        Assert.True(lines.Count <= 3, string.Join("\n", lines));
        return Directory.GetDirectories(Path.Combine(Root, "slots")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
    }

    [Fact]
    public void Pruning_keeps_the_active_previous_and_bootstrap_slots_and_deletes_older_ones()
    {
        var kept = Pruned();
        Assert.Contains(".preparing-x", kept);
        Assert.Contains("notes", kept);
        Assert.DoesNotContain(kept, name => name.StartsWith(".retired-", StringComparison.Ordinal));
        var slots = kept.Where(name => name.StartsWith("0.", StringComparison.Ordinal)).Select(name => name[..5]).ToArray();
        // Elsewhere no slot is proven unused, so none is deleted.
        Assert.Equal(OperatingSystem.IsWindows() ? ["0.1.0", "0.3.0", "0.4.0"] : ["0.1.0", "0.2.0", "0.3.0", "0.4.0"], slots);
        var lines = new List<string>();
        SlotPrune.Run(Root, lines.Add);
        Assert.Equal(kept, Directory.GetDirectories(Path.Combine(Root, "slots")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(OperatingSystem.IsWindows() ? 0 : 1, lines.Count);
    }

    // #8570 review (Copilot, Q12): a retired slot's cached package goes with it; a package any kept slot (pointer, ledger,
    // an MCP registration) or a held one still needs stays, and so does anything not named as a cached slot package.
    [Theory]
    [InlineData(null), InlineData("mcp"), InlineData("leftover")]
    public void Pruning_reclaims_the_cached_packages_of_slots_that_are_gone(string? state)
    {
        var packages = Directory.CreateDirectory(Path.Combine(Root, "packages")).FullName;
        string Package(char hash) => Path.Combine(packages, $"slot-SHA256-{new string(hash, 64)}{SlotMigration.Kept}");
        foreach (var hash in "abcdef") { File.WriteAllText(Package(hash), "package"); }
        File.WriteAllText(Path.Combine(packages, "other" + SlotMigration.Kept), "");
        File.WriteAllText(Path.Combine(packages, $"slot-SHA256-{new string('e', 64)}.nupkg"), "");
        string[] left;
        using (new FileStream(Package('f'), FileMode.Open, FileAccess.Read, FileShare.Read)) { left = Pruned(state); }
        var retired = OperatingSystem.IsWindows() && state is null or "leftover";
        Assert.Equal(!retired, left.Any(name => name.StartsWith("0.2.0-", StringComparison.Ordinal)));
        Assert.Equal(!retired, File.Exists(Package('b')));
        Assert.False(File.Exists(Package('e')));
        Assert.True(new[] { 'a', 'c', 'd' }.All(hash => File.Exists(Package(hash))));
        // Only Windows refuses to delete a file another handle holds.
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(Package('f')));
        Assert.True(File.Exists(Path.Combine(packages, "other" + SlotMigration.Kept)));
        Assert.True(File.Exists(Path.Combine(packages, $"slot-SHA256-{new string('e', 64)}.nupkg")));
    }

    // #8406: nothing writes update-txn.json, so one left on disk must not hold pruning. Before, a readable one skipped
    // every prune ("an update is recorded") and an unreadable one threw, which skipped it as well: slots piled up for good.
    [Theory]
    [InlineData("leftover"), InlineData("leftover-unreadable")]
    public void A_leftover_update_record_does_not_stop_pruning(string state)
    {
        if (!OperatingSystem.IsWindows()) { return; } // elsewhere no slot is proven unused, so none is deleted either way
        var slots = Pruned(state).Where(name => name.StartsWith("0.", StringComparison.Ordinal)).Select(name => name[..5]).ToArray();
        Assert.Equal(["0.1.0", "0.3.0", "0.4.0"], slots);
    }

    [Theory]
    [InlineData("off"), InlineData("install-lock"), InlineData("migration-lock")]
    [InlineData("no-pointer"), InlineData("damaged-pointer"), InlineData("damaged-ledger"), InlineData("running")]
    [InlineData("no-ledger"), InlineData("no-pins")]
    public void Pruning_deletes_nothing_when_it_cannot_prove_a_slot_unneeded(string state)
    {
        var kept = Pruned(state);
        Assert.Equal(4, kept.Count(name => name.StartsWith("0.", StringComparison.Ordinal)));
    }

    // Claude's and Codex's MCP entries are written only at setup: a slot one still runs is kept, whatever the pointer says.
    [Fact]
    public void Pruning_keeps_a_slot_an_agents_MCP_entry_still_runs()
    {
        var slots = Pruned("mcp").Where(name => name.StartsWith("0.", StringComparison.Ordinal)).Select(name => name[..5]).ToArray();
        Assert.Equal(["0.1.0", "0.2.0", "0.3.0", "0.4.0"], slots);
        Assert.Equal([$"0.2.0-{new string('b', 64)}"], Directory.GetFiles(Path.Combine(Root, "slots", ".pins")).SelectMany(File.ReadAllLines).Distinct());
    }

    [Fact]
    public void Pruning_never_follows_a_link()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "AgentBridge.exe"), "image");
        Directory.CreateDirectory(Path.Combine(Root, "slots"));
        foreach (var name in new[] { $"0.0.9-{new string('e', 64)}", ".retired-link" })
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                ["/c", "mklink", "/J", Path.Combine(Root, "slots", name), outside]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        var kept = Pruned();
        Assert.Contains($"0.0.9-{new string('e', 64)}", kept);
        Assert.Contains(".retired-link", kept);
        Assert.True(File.Exists(Path.Combine(outside, "AgentBridge.exe")));
        foreach (var name in new[] { $"0.0.9-{new string('e', 64)}", ".retired-link" }) { Directory.Delete(Path.Combine(Root, "slots", name)); }
    }
}