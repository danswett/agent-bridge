using System.Buffers.Binary;
using System.IO.Compression;
using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests
{
    SlotPreparation.Prepared Prepare(string? version = null, PackageDigest? digest = null) =>
        SlotPreparation.Prepare(Root, version ?? Version, Package, digest ?? Digest, static v => v == " v0.2.0+build " ? Version : v);

    public static TheoryData<string> InvalidVersions => new()
    {
        "../escape", @"..\escape", "two/parts", @"two\parts", "..", "0.2..0",
        "/absolute", @"C:\absolute", @"\\server\share", "0.2.0:stream", "0.0.0", "0.3.0"
    };
    [Theory]
    [MemberData(nameof(InvalidVersions))]
    public void Invalid_or_mismatched_release_identities_are_rejected_before_writing(string version)
    {
        MakePackage();
        Assert.Throws<InvalidDataException>(() => Prepare(version));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_package_with_the_wrong_digest_never_becomes_a_slot()
    {
        MakePackage();
        Assert.Throws<PackageMismatchException>(() => Prepare(digest: new(PackageDigest.Sha256, new string('0', 64))));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Either_feed_checksum_reuses_one_sha256_slot_and_retains_its_receipt()
    {
        MakePackage();
        var sha1 = new PackageDigest(PackageDigest.Sha1, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(Package))));
        var first = Prepare(digest: sha1);
        Assert.Equal(sha1, first.Digest);
        Assert.Equal(Path.Combine("slots", Path.GetFileName(Slot)), first.RelativePath);
        Assert.Equal(first.RelativePath, Prepare().RelativePath);
        Assert.Single(Directory.GetDirectories(Path.Combine(Root, "slots")));
    }

    [Fact]
    public void Staging_claims_never_adopt_an_existing_directory()
    {
        var existing = Directory.CreateDirectory(Path.Combine(temp, ".preparing-existing")).FullName;
        File.WriteAllText(Path.Combine(existing, "keep"), "existing");
        Assert.Throws<IOException>(() => SlotPreparation.ClaimStaging(existing));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(existing, "keep")));
    }

    [Fact]
    public void Failed_staging_permissions_clean_up_only_this_attempt()
    {
        MakePackage();
        var existing = Directory.CreateDirectory(Path.Combine(Root, "slots", ".preparing-existing")).FullName;
        File.WriteAllText(Path.Combine(existing, "keep"), "existing");
        Assert.Throws<IOException>(() => SlotPreparation.Prepare(Root, Version, Package, Digest, static v => v,
            path => { Directory.CreateDirectory(path); throw new IOException("Permission setup failed."); }));
        Assert.Equal(new[] { existing }, Directory.GetDirectories(Path.Combine(Root, "slots")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(existing, "keep")));
    }

    [Fact]
    public void Preparation_copies_the_entire_payload_without_touching_activation_or_legacy_current()
    {
        MakePackage(manifestVersion: " v0.2.0+build ");
        var current = Directory.CreateDirectory(Path.Combine(Root, "current")).FullName;
        var legacy = Path.Combine(current, "running.exe");
        var pointer = Path.Combine(Root, "active-slot.json");
        File.WriteAllText(legacy, "running legacy");
        File.WriteAllText(pointer, "existing pointer");
        using var pinLegacy = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pinPointer = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read);
        var prepared = Prepare();
        Assert.Equal(Path.Combine("slots", Path.GetFileName(Slot)), prepared.RelativePath);
        Assert.Equal(Version, prepared.Version);
        Assert.Equal(Digest, prepared.Digest);
        Assert.Equal("AgentBridgeApp/ v0.2.0+build ", prepared.ManifestIdentity);
        Assert.Equal(Required.Length + 1, Directory.GetFiles(Slot, "*", SearchOption.AllDirectories).Length);
        Assert.Equal("verified Assets/nested/resource.dat", File.ReadAllText(Path.Combine(Slot, "Assets", "nested", "resource.dat")));
        Assert.Equal(prepared, Prepare());
        Assert.Equal("existing pointer", File.ReadAllText(pointer));
        Assert.Equal("running legacy", File.ReadAllText(legacy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Existing_slots_with_different_or_extra_bytes_are_never_repaired_in_place(bool extra)
    {
        MakePackage();
        Prepare();
        var changed = Path.Combine(Slot, extra ? "unexpected.dll" : "AgentBridge.exe");
        File.WriteAllText(changed, "do not replace");
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.Equal("do not replace", File.ReadAllText(changed));
        Assert.False(File.Exists(Path.Combine(Root, "active-slot.json")));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Fact]
    public void Case_aliases_cannot_hide_a_missing_file_in_an_existing_slot()
    {
        MakePackage(extra: "lib/app/\u10D0");
        Prepare();
        File.Copy(Path.Combine(Slot, "\u10D0"), Path.Combine(Slot, "\u1C90"));
        File.Delete(Path.Combine(Slot, "dependency.dll"));
        Assert.Throws<InvalidDataException>(() => Prepare());
    }

    [Theory]
    [InlineData("release.nuspec")]
    [InlineData("lib/app/AgentBridge.deps.json")]
    [InlineData("lib/app/agent-bridge-hostw.runtimeconfig.json")]
    public void Oversized_metadata_is_rejected_before_parsing(string name)
    {
        MakePackage();
        string text;
        using (var zip = ZipFile.OpenRead(Package))
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            text = reader.ReadToEnd();
        }
        ReplaceEntry(name, System.Text.Encoding.UTF8.GetBytes(text.PadRight(4 * 1024 * 1024 + 1)), payload: false);
        Assert.Contains("metadata", Assert.Throws<InvalidDataException>(() => Prepare()).Message);
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void Archive_preflight_accepts_bounded_zip32_and_zip64_but_counts_actual_headers(int oversized, bool zip64)
    {
        MakePackage();
        if (oversized == 1)
        {
            using var zip = ZipFile.Open(Package, ZipArchiveMode.Update);
            for (var i = 0; i < 10001; i++) { zip.CreateEntry($"padding/{i}"); }
        }
        using (var file = File.Open(Package, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 22;
            var end = new byte[22]; file.ReadExactly(end); file.Position -= 22;
            var count = oversized switch { 1 or 3 => (ushort)1, 2 => (ushort)10001, _ => BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(10)) };
            if (zip64)
            {
                var at = file.Position;
                using var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(0x06064b50u); writer.Write(44L); writer.Write(0x002D002Du); writer.Write(0L);
                writer.Write((long)count); writer.Write((long)count);
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(12)));
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(16)));
                writer.Write(0x07064b50u); writer.Write(0u); writer.Write(at); writer.Write(1u);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), zip64 ? ushort.MaxValue : count);
            BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), zip64 ? ushort.MaxValue : count);
            if (oversized == 3) { file.Position -= 4; file.Write("PK\u0001\u0002"u8); BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)(file.Position - 4)); }
            file.Write(end);
        }
        if (oversized > 0) { var error = Assert.Throws<InvalidDataException>(() => Prepare()); if (oversized != 3) { Assert.Contains("entry limit", error.Message); } Assert.False(Directory.Exists(Root)); }
        else { Prepare(); Assert.True(Directory.Exists(Slot)); }
    }

    void ReplaceEntry(string name, byte[] contents, bool payload = true)
    {
        if (payload) name = "lib/app/" + name;
        using var zip = ZipFile.Open(Package, ZipArchiveMode.Update);
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name).Open();
        output.Write(contents);
    }

    [Theory]
    [InlineData("AgentBridge", "malformed")]
    [InlineData("agent-bridge-host", "malformed")]
    [InlineData("agent-bridge-hostw", "malformed")]
    [InlineData("AgentBridge", "framework")]
    [InlineData("agent-bridge-host", "framework")]
    [InlineData("agent-bridge-hostw", "framework")]
    [InlineData("AgentBridge", "frameworks")]
    [InlineData("AgentBridge", "missing")]
    [InlineData("AgentBridge", "shape")]
    [InlineData("AgentBridge", "duplicate")]
    [InlineData("AgentBridge", "version")]
    [InlineData("AgentBridge", "version-shape")]
    [InlineData("AgentBridge", "version-invalid")]
    [InlineData("agent-bridge-host", "member")]
    [InlineData("agent-bridge-hostw", "probing")]
    [InlineData("AgentBridge", "probing-array")]
    [InlineData("AgentBridge", "duplicate-name")]
    [InlineData("agent-bridge-host", "roll-forward")]
    [InlineData("agent-bridge-hostw", "roll-forward-shape")]
    [InlineData("AgentBridge", "properties-shape")]
    [InlineData("agent-bridge-host", "tfm-shape")]
    [InlineData("agent-bridge-hostw", "roll-patches")]
    [InlineData("AgentBridge", "roll-legacy")]
    public void Unbundled_runtime_configuration_must_be_valid_and_self_contained(string executable, string damage)
    {
        MakePackage();
        var config = damage switch
        {
            "malformed" => "not JSON", "missing" => """{"runtimeOptions":{}}""",
            "shape" => """{"runtimeOptions":null}""",
            "version" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}""",
            "version-shape" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":false}]}}""",
            "version-invalid" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"not-a-version"}]}}""",
            "member" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"version":"10.0.0"}]}}""",
            "probing" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"additionalProbingPaths":false}}""",
            "probing-array" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"additionalProbingPaths":["ok",false]}}""",
            "duplicate-name" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.NETCore.App","version":"10.0.1"}]}}""",
            "roll-forward" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"rollForward":"unknown"}}""",
            "roll-forward-shape" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"rollForward":false}}""",
            "properties-shape" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"configProperties":[]}}""",
            "tfm-shape" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"tfm":10}}""",
            "roll-patches" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"rollForward":"Minor","applyPatches":false}}""",
            "roll-legacy" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"rollForward":"Minor","rollForwardOnNoCandidateFx":1}}""",
            "duplicate" => """{"runtimeOptions":{},"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}""",
            _ => """{"runtimeOptions":{"POLICY":{},"includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}""".Replace("POLICY", damage)
        };
        ReplaceEntry(executable + ".runtimeconfig.json", System.Text.Encoding.UTF8.GetBytes(config));
        var error = Record.Exception(() => Prepare());
        Assert.True(error is InvalidDataException or System.Text.Json.JsonException, error?.ToString() ?? "Invalid runtime configuration was accepted.");
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_valid_archive_comment_can_end_with_footer_like_bytes()
    {
        MakePackage();
        using (var file = File.Open(Package, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 2;
            file.Write([4, 0]);
            file.Write("PK\u0005\u0006"u8);
        }
        Prepare();
        Assert.True(Directory.Exists(Slot));
    }

    [Theory]
    [InlineData(63, false)]
    [InlineData(65, true)]
    public void Actual_central_directory_bytes_are_bounded_even_when_the_footer_understates_them(int count, bool oversized)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
            for (var i = 0; i < count; i++) zip.CreateEntry($"padding/{i}").Comment = new string('x', 65535);
        if (oversized)
        {
            using var file = File.Open(Package, FileMode.Open, FileAccess.Write);
            file.Position = file.Length - 10;
            file.Write([1, 0, 0, 0]);
        }
        if (oversized)
        {
            Assert.Contains("directory byte limit", Assert.Throws<InvalidDataException>(() => Prepare()).Message);
            Assert.False(Directory.Exists(Root));
        }
        else { Prepare(); Assert.True(Directory.Exists(Slot)); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Sidecars_cannot_override_the_helpers_embedded_layout(bool bundled, bool incomplete)
    {
        MakePackage();
        var image = HostwBundleTests.Bundle(omit: incomplete ? "dependency.dll" : null);
        if (!bundled) BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x210), 0);
        ReplaceEntry("agent-bridge-hostw.exe", image);
        if (bundled) { Assert.Throws<InvalidDataException>(() => Prepare()); Assert.False(Directory.Exists(Root)); }
        else { Prepare(); Assert.True(Directory.Exists(Slot)); }
    }

    [Fact]
    public void Required_archive_names_are_published_at_their_canonical_paths()
    {
        MakePackage(omit: "agent-bridge-host.exe", extra: "lib/app/Agent-Bridge-Host.exe");
        ReplaceEntry("AgentBridge.deps.json", System.Text.Encoding.UTF8.GetBytes("""{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"Agent-Bridge-Host.exe":{}}}}}}"""));
        ReplaceEntry("agent-bridge-hostw.deps.json", System.Text.Encoding.UTF8.GetBytes("""{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"Dependency.dll":{}}}}}}"""));
        using (var zip = ZipFile.OpenRead(Package))
        {
            var required = SlotPreparation.Payload(zip, Version, static v => v).RequiredPaths;
            Assert.Contains("dependency.dll", required); Assert.Contains("Dependency.dll", required);
        }
        File.WriteAllText(Path.Combine(temp, "case-probe"), "");
        if (!File.Exists(Path.Combine(temp, "CASE-PROBE"))) { Assert.Throws<InvalidDataException>(() => Prepare()); return; }
        Prepare();
        Assert.Contains("agent-bridge-host.exe", Directory.GetFiles(Slot).Select(Path.GetFileName));
        Assert.Contains("dependency.dll", Directory.GetFiles(Slot).Select(Path.GetFileName));
        Assert.Equal(Prepare(), Prepare());
    }

    [Fact]
    public void Reuse_requires_the_canonical_paths_to_resolve_without_repair()
    {
        MakePackage();
        Prepare();
        var canonical = Path.Combine(Slot, "agent-bridge-host.exe");
        var alias = Path.Combine(Slot, "Agent-Bridge-Host.exe");
        File.Move(canonical, canonical + ".moving");
        File.Move(canonical + ".moving", alias);
        if (File.Exists(canonical)) Prepare();
        else Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.Contains("Agent-Bridge-Host.exe", Directory.GetFiles(Slot).Select(Path.GetFileName));
    }
}
