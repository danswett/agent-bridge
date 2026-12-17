using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class HaltsUploadWorkflowTests
{
    [Fact]
    [Trait("Category", "Process")]
    public async Task The_offline_upload_suite_uses_one_executable_when_dotnet_discovery_returns_multiple_paths()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var folder = Fixture.ScratchFolder();
        try
        {
            var suite = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "quality")).FullName, "test-halts-upload.ps1");
            File.Copy(Path.Combine(root, "quality", "test-halts-upload.ps1"), suite);
            var workflows = Directory.CreateDirectory(Path.Combine(folder, ".github", "workflows")).FullName;
            File.Copy(Path.Combine(root, ".github", "workflows", "halts-upload.yml"), Path.Combine(workflows, "halts-upload.yml"));
            var tool = Directory.CreateDirectory(Path.Combine(folder, "tools", "AgentBridge.Quality", "bin", "Release", "net10.0")).FullName;
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
            {
                if (Path.GetExtension(file) is ".dll" or ".json")
                    File.Copy(file, Path.Combine(tool, Path.GetFileName(file)));
            }
            const string command = """
                $ErrorActionPreference = 'Stop'
                function Get-Command([string]$Name, [string]$CommandType) {
                    $first = Microsoft.PowerShell.Core\Get-Command $Name -CommandType $CommandType | Select-Object -First 1
                    $first
                    [pscustomobject]@{ Source = 'not-the-selected-dotnet' }
                    [pscustomobject]@{ Source = 'another-dotnet-path' }
                }
                & $env:UPLOAD_SUITE
                """;
            var start = new System.Diagnostics.ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", command])
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Environment = { ["UPLOAD_SUITE"] = suite }
            };
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await output + await error);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void The_validator_and_policy_come_from_one_fresh_main_checkout_without_persisted_credentials()
    {
        var steps = Steps("halts-upload.yml", "upload");
        var main = Assert.Single(steps, s => Field(s, "id") == "main");
        var resolve = Field(main, "run")!;
        Assert.Contains("git/ref/heads/main", resolve);
        Assert.Contains("^[0-9a-f]{40}$", resolve);
        Assert.Contains("GITHUB_OUTPUT", resolve);
        Assert.Equal("bash", Field(main, "shell"));
        var checkout = Assert.Single(steps, s => Field(s, "uses")?.StartsWith("actions/checkout@", StringComparison.Ordinal) == true);
        var options = (YamlMappingNode)checkout.Children[new YamlScalarNode("with")];
        Assert.Equal("${{ steps.main.outputs.sha }}", Field(options, "ref"));
        Assert.Equal("false", Field(options, "persist-credentials"));
        Assert.True(steps.IndexOf(main) < steps.IndexOf(checkout));
        Assert.Null(Field(main, "continue-on-error"));
        Assert.Null(Field(checkout, "continue-on-error"));
    }

    [Fact]
    public void The_native_tool_is_built_before_validation_and_validation_precedes_all_release_access()
    {
        var steps = Steps("halts-upload.yml", "upload");
        var build = steps.FindIndex(s => Field(s, "run")?.TrimEnd() == "dotnet build tools/AgentBridge.Quality -c Release");
        var upload = Assert.Single(steps, s => Field(s, "run")?.Contains("gh release upload", StringComparison.Ordinal) == true);
        var run = Field(upload, "run")!;
        const string validate = "dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll validate-halt-list --path ops/halts.json";
        Assert.True(build >= 0 && build < steps.IndexOf(upload));
        Assert.Null(Field(steps[build], "continue-on-error"));
        Assert.Contains(validate + "\nif ($LASTEXITCODE) { exit $LASTEXITCODE }", run);
        Assert.True(run.IndexOf(validate, StringComparison.Ordinal) < run.IndexOf("Get-HaltPolicyTag", StringComparison.Ordinal));
        Assert.True(run.IndexOf(validate, StringComparison.Ordinal) < run.IndexOf("Copy-Item", StringComparison.Ordinal));
        Assert.DoesNotContain("validate-halt-list.ps1", run);
        Assert.DoesNotContain("Assert-ReleaseHaltList", run);
        Assert.DoesNotContain("contents/", run);
        var env = (YamlMappingNode)upload.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ steps.main.outputs.sha }}", Field(env, "POLICY_COMMIT"));
        Assert.Equal("${{ github.token }}", Field(env, "GH_TOKEN"));
        Assert.Null(Field(upload, "continue-on-error"));
        var sdk = Assert.Single(steps, s => Field(s, "uses")?.StartsWith("actions/setup-dotnet@", StringComparison.Ordinal) == true);
        Assert.True(steps.IndexOf(sdk) < build);
        Assert.Equal("10.0.404", Field((YamlMappingNode)sdk.Children[new YamlScalarNode("with")], "dotnet-version"));
        var cache = Assert.Single(steps, s => Field(s, "uses")?.StartsWith("actions/cache/restore@", StringComparison.Ordinal) == true);
        Assert.True(steps.IndexOf(cache) < build);
        var cacheOptions = (YamlMappingNode)cache.Children[new YamlScalarNode("with")];
        var buildEnv = (YamlMappingNode)steps[build].Children[new YamlScalarNode("env")];
        Assert.Equal(Field(cacheOptions, "path"), Field(buildEnv, "NUGET_PACKAGES"));
    }

    [Theory]
    [InlineData("uses", "actions/setup-dotnet@")]
    [InlineData("uses", "actions/cache/restore@")]
    [InlineData("run", "dotnet build tools/AgentBridge.Quality -c Release")]
    public void The_offline_upload_suite_provisions_its_native_validator_in_the_light_job(string field, string command)
    {
        var step = Assert.Single(Steps("ci.yml", "light-dotnet"),
            s => Field(s, field)?.StartsWith(command, StringComparison.Ordinal) == true &&
                Field(s, "if")?.Contains("'halts-upload-test'", StringComparison.Ordinal) == true);
        Assert.Null(Field(step, "continue-on-error"));
    }

    static List<YamlMappingNode> Steps(string workflow, string job)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", workflow))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var selected = (YamlMappingNode)jobs.Children[new YamlScalarNode(job)];
        return ((YamlSequenceNode)selected.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode node, string name) =>
        node.Children.TryGetValue(new YamlScalarNode(name), out var value) ? value.ToString() : null;
}
