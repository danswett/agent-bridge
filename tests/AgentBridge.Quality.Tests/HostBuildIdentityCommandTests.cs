using System.IO.Compression;
using System.Diagnostics;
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

    [Theory, Trait("Category", "Process")]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task Packaging_consumes_the_native_identity_and_rejects_the_other_build_flavor(
        bool releaseMetadata, bool requestedRelease, bool accepted)
    {
        var publish = Path.Combine(root, "publish with spaces");
        Directory.CreateDirectory(publish);
        var dll = Path.Combine(publish, "agent-bridge-host.dll");
        File.WriteAllBytes(dll, Assembly("AgentBridgeRelease", releaseMetadata ? "true" : "false"));
        using var native = new StringWriter();
        Assert.Equal(0, Program.Run(["host-build-identity", "--path", dll], native));

        var (code, output) = await PackagingIdentity(publish, requestedRelease);
        Assert.Equal(accepted ? 0 : 1, code);
        if (accepted)
            Assert.Equal("IDENTITY:" + native.ToString().TrimEnd(), output.Trim());
        else
            Assert.Contains("not a " + (requestedRelease ? "release" : "dev") + " build", output);
    }

    [Fact, Trait("Category", "Process")]
    public async Task Packaging_stops_on_a_native_reader_failure_even_if_its_output_matches_the_requested_flavor()
    {
        var (code, output) = await PackagingIdentity(root, false,
            "function dotnet { $global:LASTEXITCODE = 2; 'dev' }; ");
        Assert.Equal(1, code);
        Assert.Contains("cannot read the host build identity", output);
        Assert.DoesNotContain("IDENTITY:", output);
    }

    [Fact, Trait("Category", "Process")]
    public async Task Packaging_rejects_unreadable_metadata_without_claiming_a_build_flavor()
    {
        File.WriteAllText(Path.Combine(root, "agent-bridge-host.dll"), "not a PE");
        var (code, output) = await PackagingIdentity(root, false);
        Assert.Equal(1, code);
        Assert.Contains("cannot read the host build identity", output);
        Assert.DoesNotContain("IDENTITY:", output);
    }

    [Theory]
    [InlineData(nameof(Packaging_consumes_the_native_identity_and_rejects_the_other_build_flavor))]
    [InlineData(nameof(Packaging_stops_on_a_native_reader_failure_even_if_its_output_matches_the_requested_flavor))]
    [InlineData(nameof(Packaging_rejects_unreadable_metadata_without_claiming_a_build_flavor))]
    public void Packaging_process_tests_are_excluded_from_the_in_process_ring(string name)
    {
        var method = typeof(HostBuildIdentityCommandTests).GetMethod(name)!;
        Assert.Contains(method.GetCustomAttributesData(), attribute =>
            attribute.AttributeType == typeof(TraitAttribute) &&
            attribute.ConstructorArguments[0].Value is "Category" &&
            attribute.ConstructorArguments[1].Value is "Process");
    }

    [Theory, Trait("Category", "Process")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_packaging_wait_terminates_the_owned_process_and_its_child(bool alreadyCancelled)
    {
        const string command = """
            $info = [Diagnostics.ProcessStartInfo]::new('pwsh')
            foreach ($arg in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 30')) {
                $info.ArgumentList.Add($arg)
            }
            $child = [Diagnostics.Process]::Start($info)
            $child.Id
            Start-Sleep -Seconds 30
            """;
        using var process = Process.Start(new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", command])
        {
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("pwsh did not start.");
        Process? child = null;
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var id = await process.StandardOutput.ReadLineAsync(startup.Token);
            child = Process.GetProcessById(int.Parse(id!));
            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            if (alreadyCancelled) cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WaitForPackagingExit(process, cancelled.Token));
            Assert.True(process.HasExited, "The cancelled wait left the packaging process running.");
            Assert.True(child.WaitForExit(5000), "The cancelled wait left the nested process running.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            if (child is not null)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
                child.Dispose();
            }
        }
    }

    static async Task<(int Code, string Output)> PackagingIdentity(string publish, bool release, string setup = "")
    {
        var repo = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var script = File.ReadAllText(Path.Combine(repo, "build", "pack-app.ps1"));
        var start = script.IndexOf("$identity = ", StringComparison.Ordinal);
        var end = script.IndexOf("$null = Get-AppNotices", start, StringComparison.Ordinal);
        var identity = script[start..end];
        Assert.Contains("host-build-identity --path", identity);
        Assert.DoesNotContain("host-identity.ps1", identity);
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var command = "$ErrorActionPreference = 'Stop'; $root = " + Quote(repo) +
            "; $publish = " + Quote(publish) + "; $Release = $" + (release ? "true" : "false") +
            "; " + setup + identity + "; 'IDENTITY:' + $identity";
        var info = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", command])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repo,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await WaitForPackagingExit(process, timeout.Token);
        return (process.ExitCode, await output + await error);
    }

    static async Task WaitForPackagingExit(Process process, CancellationToken cancellation)
    {
        try
        {
            await process.WaitForExitAsync(cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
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
