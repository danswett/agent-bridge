using System.IO.Compression;
using System.Security.Cryptography;
using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests
{
    SlotPreparation.Prepared Prepare(Action? beforePublish = null) =>
        SlotPreparation.Prepare(Root, Package, Version, Digest, static v => v, beforePublish);

    string[] Snapshot() => Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(Root, path) + (Directory.Exists(path) ? "/"
            : ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).Order().ToArray();

    [Theory]
    [InlineData(PackageDigest.Sha256)]
    [InlineData(PackageDigest.Sha1)]
    public void Complete_digest_bound_slots_publish_without_touching_legacy_or_activation(string algorithm)
    {
        MakePackage();
        Directory.CreateDirectory(Path.Combine(Root, "current"));
        File.WriteAllText(Path.Combine(Root, "current", "keep"), "legacy");
        File.WriteAllText(Path.Combine(Root, "active-slot.json"), "prior pointer");
        var bytes = File.ReadAllBytes(Package);
        var digest = new PackageDigest(algorithm, Convert.ToHexString(
            algorithm == PackageDigest.Sha1 ? SHA1.HashData(bytes) : SHA256.HashData(bytes)));
        var result = SlotPreparation.Prepare(Root, Package, Version, digest, static v => v);
        Assert.Equal(Path.Combine("slots", Version + "-" + digest.Hex.ToLowerInvariant()), result.RelativePath);
        Assert.Equal("AgentBridgeApp/" + Version, result.ManifestIdentity);
        Assert.Equal(digest, result.Digest);
        Assert.Equal("verified dependency.dll", File.ReadAllText(Path.Combine(Root, result.RelativePath, "dependency.dll")));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(Root, "current", "keep")));
        Assert.Equal("prior pointer", File.ReadAllText(Path.Combine(Root, "active-slot.json")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Root, "slots"), ".preparing-*"));
    }

    [Fact]
    public void Matching_existing_slots_are_revalidated_without_rewriting_their_files()
    {
        MakePackage();
        var first = Prepare();
        var before = Snapshot();
        using var pinned = File.Open(Path.Combine(Slot, "AgentBridge.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(first, Prepare());
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("file")]
    public void Invalid_existing_slots_are_never_repaired_or_replaced(string damage)
    {
        MakePackage();
        if (damage == "file")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Slot)!);
            File.WriteAllText(Slot, "keep");
        }
        else
        {
            Prepare();
            var file = Path.Combine(Slot, "dependency.dll");
            if (damage == "changed") File.WriteAllText(file, "changed");
            else if (damage == "missing") File.Delete(file);
            else File.WriteAllText(Path.Combine(Slot, "unexpected.dll"), "extra");
        }
        var before = Snapshot();
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void A_duplicate_case_insensitive_match_cannot_hide_a_missing_dependency()
    {
        MakePackage();
        Prepare();
        File.Delete(Path.Combine(Slot, "dependency.dll"));
        using var zip = ZipFile.OpenRead(Package);
        var payload = SlotPreparation.Payload(zip, Version, static v => v);
        var error = Assert.Throws<InvalidDataException>(() => SlotPreparation.Validate(Slot, payload.Files,
            directory => directory == Slot
                ? Directory.EnumerateFileSystemEntries(directory).Append(Path.Combine(Slot, "aGENTbRIDGE.EXE"))
                : Directory.EnumerateFileSystemEntries(directory)));
        Assert.Contains("duplicate", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(Slot, "dependency.dll")));
    }

    [Fact]
    public void A_competing_complete_publisher_is_revalidated_and_the_losing_stage_is_removed()
    {
        MakePackage();
        SlotPreparation.Prepared? winner = null;
        var result = Prepare(() => winner = Prepare());
        Assert.Equal(winner, result);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Root, "slots"), ".preparing-*"));
    }

    [Fact]
    public void A_partial_winning_directory_is_refused_without_repair_and_the_losing_stage_is_removed()
    {
        MakePackage();
        Assert.Throws<InvalidDataException>(() => Prepare(() =>
        {
            Directory.CreateDirectory(Slot);
            File.WriteAllText(Path.Combine(Slot, "keep"), "partial winner");
        }));
        Assert.Equal(["keep"], Directory.GetFiles(Slot).Select(Path.GetFileName));
        Assert.Equal("partial winner", File.ReadAllText(Path.Combine(Slot, "keep")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Root, "slots"), ".preparing-*"));
    }

    [Fact]
    public void A_wrong_package_checksum_creates_no_slot_directory()
    {
        MakePackage();
        var expected = Digest;
        File.AppendAllText(Package, "changed");
        Assert.Throws<PackageMismatchException>(() =>
            SlotPreparation.Prepare(Root, Package, Version, expected, static v => v));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void An_incomplete_package_creates_no_slot_directory()
    {
        MakePackage(omit: "dependency.dll");
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("0.2.0/child")]
    public void Unsafe_release_identities_cannot_name_a_slot(string version)
    {
        MakePackage();
        Assert.Throws<InvalidDataException>(() =>
            SlotPreparation.Prepare(Root, Package, version, Digest, static v => v));
        Assert.False(Directory.Exists(Root));
    }
}
