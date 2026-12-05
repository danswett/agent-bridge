using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class AppCiSbomTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "app-ci-sbom-" + Guid.NewGuid().ToString("N"));
    string Publish => Path.Combine(root, "publish with spaces");
    string Out => Path.Combine(root, "sbom");
    JsonObject manifest = null!;
    readonly StringWriter output = new();
    public AppCiSbomTests()
    {
        Directory.CreateDirectory(Path.Combine(Publish, "ThirdPartyNotices", "packages", "File", "1"));
        manifest = JsonNode.Parse("""{"schemaVersion":1,"version":"0.1.123","runtime":"win-x64","commit":"","files":[],"packages":[{"id":"Expr","version":"1","licenseType":"expression","licenseValue":"MIT","files":["SOURCE.txt"]},{"id":"File","version":"1","licenseType":"file","licenseValue":"LICENSE.md","files":["ThirdPartyNotices/packages/File/1/LICENSE.md"]},{"id":"Unknown","version":"1","files":["SOURCE.txt"]}],"projects":[{"id":"App","version":"1"}]}""")!.AsObject();
        manifest["commit"] = new string('a', 40);
        foreach (var file in new[] { "LICENSE.txt", "SOURCE.txt", "THIRD-PARTY-NOTICES.txt", "ThirdPartyNotices/packages/File/1/LICENSE.md" })
        {
            File.WriteAllText(Path.Combine(Publish, file), "verbatim " + file);
            manifest["files"]!.AsArray().Add(new JsonObject { ["path"] = file, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Publish, file)))) });
        }
    }
    void Save() => File.WriteAllText(Path.Combine(Publish, "ThirdPartyNotices", "manifest.json"), manifest.ToJsonString());
    string[] Args(string runtime = "win-x64") => ["--publish", Publish, "--version", "0.1.123", "--runtime", runtime, "--out", Out];
    int Scan(IReadOnlyList<string> args)
    {
        var runtime = args[4].Contains("win-arm64", StringComparison.Ordinal) ? "win-arm64" : "win-x64";
        Assert.Equal(new[] { "fs", "--format", "cyclonedx", "--output", Path.Combine(Out, $"agent-bridge-windows-{runtime}-0.1.123.cdx.json"), Publish }, args);
        File.WriteAllText(args[4], """{"bomFormat":"CycloneDX","serialNumber":"keep","components":[{"name":"Expr","version":"1","purl":"pkg:nuget/Expr@1"},{"name":"runtimepack.File","version":"1"},{"name":"App","version":"1"},{"name":"Expr","version":"1","licenses":[{"expression":"existing"}]},{"name":"Expr","version":"1","purl":"pkg:npm/Expr@1"},{"name":"Missing","version":"1"},{"name":"Unknown","version":"1"}]}""");
        return 0;
    }
    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    public void Scans_exact_publish_and_enriches_same_runtime_version_preserving_existing_fields(string runtime)
    {
        manifest["runtime"] = runtime;
        Save();
        Assert.Equal(0, AppCiSbom.Run(Args(runtime), output, Scan));
        var bom = JsonNode.Parse(File.ReadAllText(Path.Combine(Out, $"agent-bridge-windows-{runtime}-0.1.123.cdx.json")))!;
        Assert.Equal("keep", (string?)bom["serialNumber"]);
        var components = bom["components"]!.AsArray();
        Assert.Equal("MIT", (string?)components[0]!["licenses"]![0]!["expression"]);
        Assert.Equal("text/markdown", (string?)components[1]!["licenses"]![0]!["license"]!["text"]!["contentType"]);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("verbatim ThirdPartyNotices/packages/File/1/LICENSE.md")), (string?)components[1]!["licenses"]![0]!["license"]!["text"]!["content"]);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("verbatim LICENSE.txt")), (string?)components[2]!["licenses"]![0]!["license"]!["text"]!["content"]);
        Assert.Equal("existing", (string?)components[3]!["licenses"]![0]!["expression"]);
        Assert.Null(components[4]!["licenses"]);
        Assert.Equal("WARNING: SBOM licence remains UNKNOWN: missing/1; no matching distribution identity" + Environment.NewLine +
            "WARNING: SBOM licence remains UNKNOWN: unknown/1; no licence expression or declared file" + Environment.NewLine, output.ToString());
    }
    [Fact]
    public void Scanner_failure_preserves_exit_code_and_never_reads_notices()
        => Assert.Equal(19, AppCiSbom.Run(Args(), output, args => { Assert.True(Directory.Exists(Out)); return 19; }));
    [Theory]
    [InlineData("schema", "wrong schema")]
    [InlineData("version", "wrong schema")]
    [InlineData("runtime", "wrong schema")]
    [InlineData("commit", "wrong schema")]
    [InlineData("omitted", "omits LICENSE.txt")]
    [InlineData("duplicate", "duplicate distribution notice path")]
    [InlineData("hash", "hash mismatch")]
    [InlineData("missing", "missing notice file")]
    [InlineData("empty", "empty notice file")]
    [InlineData("escape", "notice path escapes")]
    [InlineData("rooted", "not a relative notice path")]
    [InlineData("package", "package has no bundled notices")]
    [InlineData("inventory", "package notice is not in the file inventory")]
    [InlineData("declared", "declared licence file is not in this package")]
    public void Licence_validation_failure_fails_the_step(string fault, string message)
    {
        var files = manifest["files"]!.AsArray();
        switch (fault)
        {
            case "schema": manifest["schemaVersion"] = 2; break;
            case "version": manifest["version"] = "wrong"; break;
            case "runtime": manifest["runtime"] = "wrong"; break;
            case "commit": manifest["commit"] = "wrong"; break;
            case "omitted": files.RemoveAt(0); break;
            case "duplicate": files.Add(files[0]!.DeepClone()); break;
            case "hash": files[0]!["sha256"] = new string('0', 64); break;
            case "missing": File.Delete(Path.Combine(Publish, "LICENSE.txt")); break;
            case "empty": File.WriteAllText(Path.Combine(Publish, "LICENSE.txt"), ""); break;
            case "escape": files.Add(new JsonObject { ["path"] = "../outside" }); break;
            case "rooted": files.Add(new JsonObject { ["path"] = Path.Combine(root, "outside") }); break;
            case "package": manifest["packages"]![0]!["files"] = new JsonArray(); break;
            case "inventory": manifest["packages"]![0]!["files"] = new JsonArray("absent"); break;
            case "declared": manifest["packages"]![1]!["files"] = new JsonArray("SOURCE.txt"); break;
        }
        Save();
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => AppCiSbom.Run(Args(), output, Scan)).Message);
    }
    [Theory]
    [InlineData("""{"bomFormat":"wrong","components":[{}]}""", "expected a populated")]
    [InlineData("""{"bomFormat":"CycloneDX","components":[]}""", "expected a populated")]
    [InlineData("""{"bomFormat":"CycloneDX","components":[{"name":"absent","version":"1"}]}""", "no distribution identities matched")]
    public void Invalid_or_unmatched_scanner_output_fails(string bom, string message)
    {
        Save();
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => AppCiSbom.Run(Args(), output,
            args => { File.WriteAllText(args[4], bom); return 0; })).Message);
    }
    [Fact]
    public void Linked_notice_directory_is_rejected()
    {
        var target = Path.Combine(root, "target");
        Directory.Move(Path.Combine(Publish, "ThirdPartyNotices"), target);
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                ["/c", "mklink", "/J", Path.Combine(Publish, "ThirdPartyNotices"), target])
            { CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(Path.Combine(Publish, "ThirdPartyNotices"), target);
        Save();
        Assert.Contains("linked notice path", Assert.Throws<InvalidOperationException>(() => AppCiSbom.Run(Args(), output, Scan)).Message);
        Directory.Delete(Path.Combine(Publish, "ThirdPartyNotices"));
    }
    public void Dispose() => Directory.Delete(root, true);
}
