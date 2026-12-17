using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.QualityBootstrap;

namespace AgentBridge.Quality.Tests;

public class QualityBootstrapTests
{
    const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Pin = "1.3.6.1.4.1.311.97.1.2.3.4";

    [Fact]
    public void The_offline_mirror_command_uses_the_same_generator_without_delivery_inputs()
    {
        var root = Fixture.ScratchFolder();
        try
        {
            const string source = "HTTPS://PACKAGEFEEDPROXY.MICROSOFT.IO/a/../nuget/v3/index.json\r\n";
            var native = Path.Combine(root, "native.config");
            var bootstrap = Path.Combine(root, "bootstrap.config");
            Assert.Equal(0, NugetMirrorConfigCommand.Run(["--mode", "ab-ci", "--out", native],
                new StringWriter(), new StringReader(source)));
            Assert.Equal(0, BootstrapProgram.RunCommand(["nuget-mirror-config", "--mode", "ab-ci", "--out", bootstrap],
                new StringWriter(), new StringReader(source)));
            Assert.Equal(File.ReadAllBytes(native), File.ReadAllBytes(bootstrap));
            Assert.Equal(2, BootstrapProgram.RunCommand(["nuget-mirror-config", "--mode", "ab-ci", "--out", bootstrap],
                new StringWriter(), new StringReader(source)));
        }
        finally { Fixture.Delete(root); }
    }

    [Theory]
    [InlineData("nuget-mirror-config", "https://synthetic:secret@packagefeedproxy.microsoft.io/feed")]
    [InlineData("nuget-mirror-config", "")]
    [InlineData("unknown", "https://packagefeedproxy.microsoft.io/feed")]
    public void Offline_command_refusals_never_create_a_config_or_disclose_input(string command, string source)
    {
        var root = Fixture.ScratchFolder();
        try
        {
            using var output = new StringWriter();
            Assert.Equal(2, BootstrapProgram.RunCommand([command, "--mode", "ab-ci", "--out", Path.Combine(root, "refused.config")],
                output, new StringReader(source)));
            Assert.DoesNotContain("synthetic", output.ToString());
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Fixture.Delete(root); }
    }

    sealed class Fake(string scenario) : IBootstrapSource
    {
        public int Downloads;
        public JsonDocument Read(string path) => JsonDocument.Parse(path.Contains("/runs/", StringComparison.Ordinal)
            ? JsonSerializer.Serialize(new
            {
                path = scenario == "workflow" ? "wrong" : ".github/workflows/quality-tool.yml",
                @event = scenario == "event" ? "pull_request" : "push",
                head_sha = scenario == "sha" ? "wrong" : Commit
            })
            : JsonSerializer.Serialize(new
            {
                artifacts = scenario == "missing" ? [] : new[] {
                new { id = 7, name = "quality-win-x64-" + Commit, expired = scenario == "expired",
                    workflow_run = new { id = 8, head_sha = Commit, head_branch = scenario == "branch" ? "feature" : "main" } } }
            }));
        public void Download(string path, string destination)
        {
            Downloads++;
            if (scenario == "corrupt") { File.WriteAllBytes(destination, [0, 1, 2]); return; }
            using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
            byte[] bytes = [1, 2, 3];
            using (var writer = new StreamWriter(archive.CreateEntry("SHA256").Open()))
                writer.Write(Convert.ToHexStringLower(SHA256.HashData(bytes)));
            using (var stream = archive.CreateEntry("agent-bridge-quality.exe").Open())
                stream.Write(scenario == "hash" ? [4, 5, 6] : bytes);
            if (scenario == "extra") archive.CreateEntry("../evil.dll");
        }
        public SignatureEvidence Inspect(string path) => new(scenario != "signature", scenario != "timestamp",
            scenario == "publisher" ? [] : scenario == "code-signing" ? [Pin, Bootstrap.PublicTrust] :
            scenario == "public-trust" ? [Pin, Bootstrap.CodeSigning] : [Pin, Bootstrap.PublicTrust, Bootstrap.CodeSigning],
            scenario == "commit" ? "0.1.0+wrong" : "0.1.0+" + Commit);
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("missing", "missing")]
    [InlineData("expired", "missing")]
    [InlineData("branch", "missing")]
    [InlineData("workflow", "provenance")]
    [InlineData("event", "provenance")]
    [InlineData("sha", "provenance")]
    [InlineData("hash", "hash")]
    [InlineData("signature", "signature")]
    [InlineData("timestamp", "timestamp")]
    [InlineData("publisher", "publisher")]
    [InlineData("code-signing", "publisher")]
    [InlineData("public-trust", "publisher")]
    [InlineData("commit", "commit")]
    [InlineData("extra", "contents")]
    [InlineData("corrupt", "contents")]
    public void Downloads_are_exposed_only_after_every_trust_check(string scenario, string? cause)
    {
        var root = Fixture.ScratchFolder();
        try
        {
            var source = new Fake(scenario);
            if (cause is null)
                Assert.True(File.Exists(Path.Combine(Bootstrap.Get(source, "owner/repo", Commit, Pin, root), "agent-bridge-quality.exe")));
            else
            {
                Assert.Equal(cause, Assert.Throws<BootstrapRefusal>(() => Bootstrap.Get(source, "owner/repo", Commit, Pin, root)).Cause);
                Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            }
            Assert.Equal(scenario is "missing" or "expired" or "branch" or "workflow" or "event" or "sha" ? 0 : 1, source.Downloads);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Invalid_publisher_input_is_rejected_before_provider_access()
    {
        var source = new Fake("valid");
        Assert.Equal("publisher", Assert.Throws<BootstrapRefusal>(() =>
            Bootstrap.Get(source, "owner/repo", Commit, Bootstrap.PublicTrust, Path.GetTempPath())).Cause);
        Assert.Equal(0, source.Downloads);
    }

    [Theory]
    [InlineData("valid", "false", 0, true)]
    [InlineData("missing", "false", 1, false)]
    [InlineData("hash", "false", 1, false)]
    [InlineData("missing", "true", 0, false)]
    [InlineData("hash", "true", 0, false)]
    [InlineData("corrupt", "false", 1, false)]
    [InlineData("corrupt", "true", 0, false)]
    [InlineData("pin", "true", 0, false)]
    [InlineData("valid", "invalid", 1, false)]
    public void Caller_outputs_and_exit_preserve_strict_and_exact_source_fallback_policy(string scenario, string allowBuild, int code, bool exposed)
    {
        var root = Fixture.ScratchFolder();
        try
        {
            var inputs = new Dictionary<string, string>
            {
                ["RUNNER_OS"] = "Windows",
                ["RUNNER_ARCH"] = "X64",
                ["GITHUB_REPOSITORY"] = "owner/repo",
                ["QUALITY_COMMIT"] = Commit,
                ["QUALITY_EKU"] = scenario == "pin" ? "" : Pin,
                ["RUNNER_TEMP"] = root,
                ["QUALITY_ALLOW_BUILD"] = allowBuild,
                ["GITHUB_OUTPUT"] = Path.Combine(root, "output"),
                ["GITHUB_PATH"] = Path.Combine(root, "path")
            };
            using var error = new StringWriter();
            Assert.Equal(code, BootstrapProgram.Run(new Fake(scenario), name => inputs.GetValueOrDefault(name), error, true));
            Assert.Equal(exposed, File.Exists(inputs["GITHUB_OUTPUT"]));
            Assert.Equal(exposed, File.Exists(inputs["GITHUB_PATH"]));
            if (scenario != "valid") Assert.Contains("cause=" + (scenario == "corrupt" ? "contents" : scenario == "pin" ? "publisher" : scenario), error.ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
