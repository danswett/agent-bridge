using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("ab-slots-").FullName;
    const string Version = "0.2.0";
    static readonly string[] Required = ["AgentBridge.exe", "AgentBridge.pri", "agent-bridge-host.exe",
        "agent-bridge-hostw.exe", "agent-bridge-injector.exe", "agent-bridge-host-hook.exe",
        "AgentBridge.dll", "AgentBridge.deps.json", "AgentBridge.runtimeconfig.json",
        "agent-bridge-host.dll", "agent-bridge-host.deps.json", "agent-bridge-host.runtimeconfig.json",
        "agent-bridge-hostw.dll", "agent-bridge-hostw.deps.json", "agent-bridge-hostw.runtimeconfig.json",
        "Assets/AgentBridge.ico", "Assets/AgentBridge.png", "Assets/Fonts/SlipgatesSans.ttc",
        "Assets/Fonts/SlipgatesSans-OFL.txt", "Assets/Fonts/SlipgatesMono.ttc", "Assets/Fonts/SlipgatesMono-OFL.txt",
        "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll", "dependency.dll"];
    string Root => Path.Combine(temp, "install");
    string Package => Path.Combine(temp, "release.nupkg");
    PackageDigest Digest => new(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Package))));
    string Slot => Path.Combine(Root, "slots", $"{Version}-{Digest.Hex.ToLowerInvariant()}");

    void MakePackage(string? omit = null, string? extra = null, int attributes = 0, string manifestVersion = Version)
    {
        using var zip = ZipFile.Open(Package, ZipArchiveMode.Create);
        foreach (var name in Required.Append("Assets/nested/resource.dat").Where(n => n != omit))
        {
            using var writer = new StreamWriter(zip.CreateEntry("lib/app/" + name).Open());
            writer.Write(name.EndsWith(".deps.json", StringComparison.Ordinal)
                ? """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"dependency.dll":{}}}}}}"""
                : "verified " + name);
        }
        using (var writer = new StreamWriter(zip.CreateEntry("release.nuspec").Open()))
        {
            writer.Write($"<package><metadata><id>AgentBridgeApp</id><version>{manifestVersion}</version></metadata></package>");
        }
        if (extra is not null)
        {
            var entry = zip.CreateEntry(extra);
            entry.ExternalAttributes = attributes;
            using var writer = new StreamWriter(entry.Open());
            writer.Write("untrusted");
        }
    }

    SlotPreparation.Prepared Prepare(string? version = null, PackageDigest? digest = null) =>
        SlotPreparation.Prepare(Root, version ?? Version, Package, digest ?? Digest, static v => v == " v0.2.0+build " ? Version : v);

    [Theory]
    [InlineData("../escape")]
    [InlineData(@"..\escape")]
    [InlineData("two/parts")]
    [InlineData(@"two\parts")]
    [InlineData("..")]
    [InlineData("0.2..0")]
    [InlineData("/absolute")]
    [InlineData(@"C:\absolute")]
    [InlineData(@"\\server\share")]
    [InlineData("0.2.0:stream")]
    [InlineData("0.0.0")]
    [InlineData("0.3.0")]
    public void Invalid_or_mismatched_release_identities_are_rejected_before_writing(string version)
    {
        MakePackage();
        Assert.Throws<InvalidDataException>(() => Prepare(version));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("lib/app/../escape")]
    [InlineData("lib/app/C:/escape")]
    [InlineData(@"lib/app/nested\escape")]
    [InlineData("/absolute")]
    [InlineData("lib/app/agentbridge.exe")]
    [InlineData("lib/app/link.__symlink")]
    public void Unsafe_or_case_colliding_archive_paths_are_rejected(string entry)
    {
        MakePackage(extra: entry);
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.False(Directory.Exists(Slot));
    }

    [Theory]
    [InlineData(0xA1FF0000)] // Unix symbolic link.
    [InlineData(0x00000400)] // Windows reparse point.
    public void Archive_links_are_not_extracted(uint attributes)
    {
        MakePackage(extra: "lib/app/link", attributes: unchecked((int)attributes));
        Assert.Throws<InvalidDataException>(() => Prepare());
    }

    [Theory]
    [MemberData(nameof(MissingFiles))]
    public void Incomplete_payloads_never_become_slots(string missing)
    {
        MakePackage(omit: missing);
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.False(Directory.Exists(Slot));
    }
    public static IEnumerable<object[]> MissingFiles => Required.Select(n => new object[] { n });

    [Fact]
    public void A_package_with_the_wrong_digest_never_becomes_a_slot()
    {
        MakePackage();
        Assert.Throws<PackageMismatchException>(() => Prepare(digest: new(PackageDigest.Sha256, new string('0', 64))));
        Assert.False(Directory.Exists(Root));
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
    public void Oversized_metadata_is_rejected_before_parsing(string name)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry(name)!;
            string text;
            using (var reader = new StreamReader(entry.Open())) { text = reader.ReadToEnd(); }
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text.PadRight(4 * 1024 * 1024 + 1));
        }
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

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
