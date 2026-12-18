using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using AgentBridge.App.Core;
using AgentBridge.Host.Delivery.Staging;
using Xunit;

public sealed partial class SlotPreparationTests : IDisposable
{
    // The verified-slot fixture must not inherit unrelated shared TEMP write grants.
    readonly string temp = PrivateFolder.Ensure(OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ab-slots-" + Guid.NewGuid().ToString("N"))
        : Directory.CreateTempSubdirectory("ab-slots-").FullName);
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

    static byte[] SidecarImage()
    {
        var image = HostwBundleTests.Bundle();
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x210), 0);
        return image;
    }

    void MakePackage(string? omit = null, string? extra = null, int attributes = 0, string manifestVersion = Version, string native = "", string[]? also = null, string? deps = null)
    {
        using var zip = ZipFile.Open(Package, ZipArchiveMode.Create);
        foreach (var name in Required.Append("Assets/nested/resource.dat").Concat(also ?? []).Where(n => n != omit))
        {
            using var output = zip.CreateEntry("lib/app/" + name).Open();
            if (name == "createdump.exe") { continue; }
            if (name.EndsWith(".exe", StringComparison.Ordinal)) { output.Write(SidecarImage()); continue; }
            using var writer = new StreamWriter(output);
            writer.Write(name.EndsWith(".deps.json", StringComparison.Ordinal)
                ? deps ?? """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"dependency.dll":{}}NATIVE}}}}""".Replace("NATIVE", native)
                : name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal) ? """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"additionalProbingPaths":["packages"]}}"""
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

    void ReadPayload()
    {
        using var zip = ZipFile.OpenRead(Package);
        SlotPreparation.Payload(zip, Version, static v => v == " v0.2.0+build " ? Version : v);
    }

    [Theory]
    [InlineData("lib/app/../escape")]
    [InlineData("lib/app/C:/escape")]
    [InlineData(@"lib/app/nested\escape")]
    [InlineData("/absolute")]
    [InlineData("lib/app/agentbridge.exe")]
    [InlineData("lib/app/link.__symlink")]
    [InlineData("lib/app/AgentBridge.runtimeconfig.dev.json")]
    [InlineData("lib/app/AGENT-BRIDGE-HOST.runtimeconfig.dev.json")]
    [InlineData("lib/app/agent-bridge-hostw.runtimeconfig.dev.json")]
    public void Unsafe_or_case_colliding_archive_paths_are_rejected(string entry)
    {
        MakePackage(extra: entry);
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.True(failure.Message.Contains("unsafe archive entry", StringComparison.Ordinal)
            || failure.Message.Contains("development runtime configurations", StringComparison.Ordinal), failure.Message);
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.False(Directory.Exists(Slot));
    }

    [Theory]
    [InlineData("lib/app/Assets")]
    [InlineData("lib/app/aSSETS")]
    [InlineData("lib/app/Assets/Fonts")]
    [InlineData("lib/app/assets/fonts")]
    public void Payload_files_cannot_also_be_ancestor_directories(string entry)
    {
        MakePackage(extra: entry);
        Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("lib/app/Asset")]
    [InlineData("lib/app/Assets/")]
    public void Shared_name_prefixes_and_explicit_directories_remain_valid(string entry)
    {
        MakePackage(extra: entry);
        ReadPayload();
    }

    [Theory]
    [InlineData(0xA1FF0000)] // Unix symbolic link.
    [InlineData(0x00000400)] // Windows reparse point.
    public void Archive_links_are_not_extracted(uint attributes)
    {
        MakePackage(extra: "lib/app/link", attributes: unchecked((int)attributes));
        Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Throws<InvalidDataException>(() => Prepare());
    }

    [Theory]
    [MemberData(nameof(MissingFiles))]
    public void Incomplete_payloads_never_become_slots(string missing)
    {
        MakePackage(omit: missing);
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Contains("missing or empty " + missing.Replace('/', Path.DirectorySeparatorChar), failure.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.False(Directory.Exists(Slot));
    }
    public static IEnumerable<object[]> MissingFiles => Required.Select(n => new object[] { n });

    // Release packaging omits the crash dumper that the SDK's deps.json lists (first slot install of 0.1.14553).
    [Fact]
    public void An_absent_crash_dumper_listed_as_native_does_not_block_a_slot()
    {
        MakePackage(native: ""","native":{"createdump.exe":{}}""");
        ReadPayload();
        Prepare();
        Assert.False(File.Exists(Path.Combine(Slot, "createdump.exe")));
    }

    [Fact]
    public void An_empty_crash_dumper_or_another_missing_native_asset_is_still_incomplete()
    {
        MakePackage(native: ""","native":{"createdump.exe":{}}""", also: ["createdump.exe"]);
        Assert.Contains("createdump.exe", Assert.Throws<InvalidDataException>(ReadPayload).Message);
        MakePackageAgain(native: ""","native":{"clrgc.dll":{}}""");
        Assert.Contains("clrgc.dll", Assert.Throws<InvalidDataException>(ReadPayload).Message);
    }

    void MakePackageAgain(string native) { File.Delete(Package); MakePackage(native: native); }

    [Theory]
    [InlineData(Version)]
    [InlineData(" v0.2.0+build ")]
    public void Complete_acyclic_runtime_dependencies_accept_matching_release_identities(string manifestVersion)
    {
        MakePackage(manifestVersion: manifestVersion,
            deps: """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"dependencies":{"other":"1.0"}},"other/1.0":{"runtime":{"dependency.dll":{}}}}}}""");

        ReadPayload();
    }

    [Fact]
    public void Release_manifests_with_document_type_declarations_are_refused()
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            zip.GetEntry("release.nuspec")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("release.nuspec").Open());
            writer.Write($"<!DOCTYPE package><package><metadata><id>AgentBridgeApp</id><version>{Version}</version></metadata></package>");
        }

        Assert.Throws<XmlException>(ReadPayload);
    }

    [Theory]
    [InlineData("AgentBridge", false)]
    [InlineData("agent-bridge-host", false)]
    [InlineData("agent-bridge-hostw", false)]
    [InlineData("AgentBridge", true)]
    [InlineData("agent-bridge-host", true)]
    [InlineData("agent-bridge-hostw", true)]
    public void Missing_or_cyclic_runtime_dependencies_are_refused(string executable, bool cyclic)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            zip.GetEntry("lib/app/" + executable + ".deps.json")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("lib/app/" + executable + ".deps.json").Open());
            writer.Write(cyclic
                ? """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"dependencies":{"other":"1.0"}},"other/1.0":{"dependencies":{"app":"1.0"}}}}}"""
                : """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"dependencies":{"Missing":"1.0"}}}}}""");
        }

        var failure = Assert.Throws<InvalidDataException>(ReadPayload);

        Assert.Contains(cyclic ? "Cyclic runtime dependency" : "Missing runtime dependency: Missing", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.2.0")]
    [InlineData(" v0.2.0+build ")]
    public void A_complete_payload_has_a_release_bound_receipt(string manifestVersion)
    {
        MakePackage(manifestVersion: manifestVersion);
        using var zip = ZipFile.OpenRead(Package);
        var payload = SlotPreparation.Payload(zip, Version, static v => v == " v0.2.0+build " ? Version : v);
        Assert.Equal("AgentBridgeApp/" + manifestVersion, payload.Identity);
        Assert.Equal(Required.Length + 1, payload.Files.Count);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_manifest_for_another_release_is_refused()
    {
        MakePackage(manifestVersion: "0.3.0");
        Assert.Throws<InvalidDataException>(ReadPayload);
    }

    [Theory]
    [InlineData("architecture")]
    [InlineData("dependency")]
    [InlineData("duplicate-json")]
    public void Invalid_runtime_closures_are_refused(string damage)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            zip.GetEntry("lib/app/agent-bridge-host.deps.json")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("lib/app/agent-bridge-host.deps.json").Open());
            writer.Write(damage switch
            {
                "architecture" => """{"runtimeTarget":{"name":"net10/win-arm64"},"targets":{"net10/win-arm64":{}}}""",
                "dependency" => """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"dependencies":{"missing":"1.0"}}}}}""",
                _ => """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{},"targets":{}}"""
            });
        }
        if (damage == "duplicate-json") Assert.Throws<System.Text.Json.JsonException>(ReadPayload);
        else Assert.Throws<InvalidDataException>(ReadPayload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_sidecar_free_helper_requires_the_shared_closed_bundle_verifier(bool complete)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json", ".exe" })
                zip.GetEntry("lib/app/agent-bridge-hostw" + suffix)!.Delete();
            using var helper = zip.CreateEntry("lib/app/agent-bridge-hostw.exe").Open();
            helper.Write(HostwBundleTests.Bundle(omit: complete ? null : "dependency.dll"));
        }
        if (complete) Assert.Equal(Prepare(), Prepare());
        else Assert.Throws<InvalidDataException>(() => Prepare());
    }

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
