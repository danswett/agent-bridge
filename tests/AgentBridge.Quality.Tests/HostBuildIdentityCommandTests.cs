using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace AgentBridge.Quality.Tests;

[CollectionDefinition("Host build identity", DisableParallelization = true)]
public sealed class HostBuildIdentityCollection;

[Collection("Host build identity")]
public sealed class HostBuildIdentityCommandTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "host-identity-" + Guid.NewGuid().ToString("N"));
    readonly string previous = Directory.GetCurrentDirectory();

    public HostBuildIdentityCommandTests()
    {
        Directory.CreateDirectory(root);
        Directory.SetCurrentDirectory(root);
    }

    [Theory]
    [InlineData("AgentBridgeRelease", "true", "release", false)]
    [InlineData("agentbridgerelease", "TRUE", "release", false)]
    [InlineData("AgentBridgeRelease", "false", "dev", false)]
    [InlineData("AgentBridgeRelease", null, "dev", false)]
    [InlineData("AgentBridgeRelease", " true", "dev", false)]
    [InlineData("OtherMetadata", "true", "dev", false)]
    [InlineData(null, null, "dev", false)]
    [InlineData("AgentBridgeRelease", "false", "release", true)]
    public void Reads_build_flavor_from_metadata_in_a_DLL_and_the_exact_package_entry(
        string? key, string? value, string expected, bool precedingRelease)
    {
        var dll = Path.Combine(root, "host, fixture.dll");
        File.WriteAllBytes(dll, Assembly(key, value, precedingRelease: precedingRelease));
        var package = Path.Combine(root, "fixture.NUPKG");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("lib/app/agent-bridge-host.dll").Open();
            entry.Write(File.ReadAllBytes(dll));
        }
        foreach (var path in new[] { dll, package, Path.GetFileName(dll), Path.GetFileName(package) })
        {
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["host-build-identity", "--path", path], output));
            Assert.Equal(expected + Environment.NewLine, output.ToString());
        }
    }

    [Theory]
    [InlineData("missing.dll")]
    [InlineData("missing.nupkg")]
    [InlineData("invalid.dll")]
    [InlineData("invalid.nupkg")]
    [InlineData("wrong-entry.nupkg")]
    [InlineData("wrong-case.nupkg")]
    [InlineData("invalid-entry.nupkg")]
    [InlineData("malformed-attribute.dll")]
    [InlineData("directory")]
    public void Unreadable_or_malformed_inputs_report_an_error_never_a_build_flavor(string name)
    {
        File.WriteAllText("invalid.dll", "not a PE");
        File.WriteAllText("invalid.nupkg", "not an archive");
        Directory.CreateDirectory("directory");
        File.WriteAllBytes("malformed-attribute.dll", Assembly("AgentBridgeRelease", "true", malformed: true));
        using (var zip = ZipFile.Open("wrong-entry.nupkg", ZipArchiveMode.Create))
            zip.CreateEntry("other/agent-bridge-host.dll");
        using (var zip = ZipFile.Open("wrong-case.nupkg", ZipArchiveMode.Create))
            zip.CreateEntry("lib/app/AGENT-BRIDGE-HOST.dll");
        using (var zip = ZipFile.Open("invalid-entry.nupkg", ZipArchiveMode.Create))
        using (var entry = new StreamWriter(zip.CreateEntry("lib/app/agent-bridge-host.dll").Open()))
            entry.Write("not a PE");
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["host-build-identity", "--path", name], output));
        Assert.StartsWith("host-build-identity: error:", output.ToString());
        Assert.DoesNotContain("release", output.ToString());
        Assert.DoesNotContain("dev", output.ToString());
    }

    [Fact]
    public void A_release_marker_in_a_different_package_entry_does_not_override_the_exact_dev_host()
    {
        var package = Path.Combine(root, "decoy.nupkg");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using (var decoy = zip.CreateEntry("other/agent-bridge-host.dll").Open())
                decoy.Write(Assembly("AgentBridgeRelease", "true"));
            using var host = zip.CreateEntry("lib/app/agent-bridge-host.dll").Open();
            host.Write(Assembly(null, null));
        }
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["host-build-identity", "--path", package], output));
        Assert.Equal("dev" + Environment.NewLine, output.ToString());
    }

    [Theory]
    [InlineData("after-key", false)]
    [InlineData("after-value", false)]
    [InlineData("partial-count", false)]
    [InlineData("nonzero-count", false)]
    [InlineData("trailing-data", false)]
    [InlineData("after-value", true)]
    public void Incomplete_or_invalid_metadata_tails_report_an_error_in_DLLs_and_packages(
        string corruption, bool precedingRelease)
    {
        var image = Assembly("AgentBridgeRelease", "true", writeMetadata: blob =>
        {
            blob.WriteUInt16(1);
            blob.WriteSerializedString("AgentBridgeRelease");
            if (corruption == "after-key") return;
            blob.WriteSerializedString("true");
            if (corruption == "after-value") return;
            if (corruption == "partial-count")
            {
                blob.WriteByte(0);
                return;
            }
            blob.WriteUInt16(corruption == "nonzero-count" ? (ushort)1 : (ushort)0);
            if (corruption == "trailing-data") blob.WriteByte(0);
        }, precedingRelease: precedingRelease);
        File.WriteAllBytes("malformed.dll", image);
        using (var zip = ZipFile.Open("malformed.nupkg", ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("lib/app/agent-bridge-host.dll").Open())
            entry.Write(image);
        foreach (var path in new[] { "malformed.dll", "malformed.nupkg" })
        {
            using var output = new StringWriter();
            Assert.Equal(2, Program.Run(["host-build-identity", "--path", path], output));
            Assert.Equal("host-build-identity: error: invalid managed assembly metadata." + Environment.NewLine,
                output.ToString());
        }
    }

    [Theory]
    [InlineData("Other")]
    [InlineData("")]
    public void Same_named_attributes_outside_System_Reflection_do_not_mark_a_release(string attributeNamespace)
    {
        File.WriteAllBytes("other.dll", Assembly("AgentBridgeRelease", "true", attributeNamespace: attributeNamespace));
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["host-build-identity", "--path", "other.dll"], output));
        Assert.Equal("dev" + Environment.NewLine, output.ToString());
    }

    [Theory]
    [InlineData()]
    [InlineData("--path")]
    [InlineData("--path", "")]
    [InlineData("--path", "one", "--path", "two")]
    [InlineData("--secret=fixture-secret")]
    [InlineData("fixture-secret")]
    [InlineData("--path", "--help")]
    public void Dedicated_parser_refuses_missing_duplicate_or_unknown_arguments_without_echoing_them(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["host-build-identity", .. args], output));
        Assert.Contains("host-build-identity: error:", output.ToString());
        Assert.DoesNotContain("fixture-secret", output.ToString());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_and_routing_work_outside_a_repository_without_loading_a_catalog(string help)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["host-build-identity", help], output));
        Assert.Contains("host-build-identity --path FILE", output.ToString());
        using var global = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], global));
        Assert.Contains("host-build-identity --path FILE", global.ToString());
    }

    static byte[] Assembly(string? key, string? value, bool malformed = false,
        Action<BlobBuilder>? writeMetadata = null, string attributeNamespace = "System.Reflection",
        bool precedingRelease = false)
    {
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString("fixture.dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        var assembly = md.AddAssembly(md.GetOrAddString("Fixture"), new Version(1, 0), default, default,
            (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        var runtime = md.AddAssemblyReference(md.GetOrAddString("System.Runtime"), new Version(10, 0),
            default, default, (AssemblyFlags)0, default);
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: true).Parameters(2,
            r => r.Void(), p => { p.AddParameter().Type().String(); p.AddParameter().Type().String(); });
        void Attribute(string name, string? first, string? second, Action<BlobBuilder>? write = null)
        {
            var type = md.AddTypeReference(runtime, md.GetOrAddString(attributeNamespace), md.GetOrAddString(name));
            var ctor = md.AddMemberReference(type, md.GetOrAddString(".ctor"), md.GetOrAddBlob(signature));
            var blob = new BlobBuilder();
            if (write is not null)
                write(blob);
            else
            {
                blob.WriteUInt16(malformed ? (ushort)0 : (ushort)1);
                blob.WriteSerializedString(first);
                blob.WriteSerializedString(second);
                blob.WriteUInt16(0);
            }
            md.AddCustomAttribute(assembly, ctor, md.GetOrAddBlob(blob));
        }
        Attribute("UnrelatedAttribute", "AgentBridgeRelease", "true");
        if (precedingRelease) Attribute("AssemblyMetadataAttribute", "AgentBridgeRelease", "true");
        if (key is not null) Attribute("AssemblyMetadataAttribute", key, value, writeMetadata);
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(md), new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(previous);
        Directory.Delete(root, recursive: true);
    }
}
