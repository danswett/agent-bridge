using System.IO.Compression;
using System.Xml;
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
    string Package => Path.Combine(temp, "release.nupkg");

    void MakePackage(string? omit = null, string? extra = null, int attributes = 0, string manifestVersion = Version, string? deps = null)
    {
        using var zip = ZipFile.Open(Package, ZipArchiveMode.Create);
        foreach (var name in Required.Append("Assets/nested/resource.dat").Where(n => n != omit))
        {
            using var writer = new StreamWriter(zip.CreateEntry("lib/app/" + name).Open());
            writer.Write(name.EndsWith(".deps.json", StringComparison.Ordinal)
                ? deps ?? """{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"dependency.dll":{}}}}}}"""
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
    public void Unsafe_or_case_colliding_archive_paths_are_rejected(string entry)
    {
        MakePackage(extra: entry);
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Contains("unsafe archive entry", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0xA1FF0000)] // Unix symbolic link.
    [InlineData(0x00000400)] // Windows reparse point.
    public void Archive_links_are_not_extracted(uint attributes)
    {
        MakePackage(extra: "lib/app/link", attributes: unchecked((int)attributes));
        Assert.Throws<InvalidDataException>(ReadPayload);
    }

    [Theory]
    [MemberData(nameof(MissingFiles))]
    public void Incomplete_payloads_are_rejected(string missing)
    {
        MakePackage(omit: missing);
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Contains("missing or empty " + missing, failure.Message, StringComparison.Ordinal);
    }
    public static IEnumerable<object[]> MissingFiles => Required.Select(n => new object[] { n });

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

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
