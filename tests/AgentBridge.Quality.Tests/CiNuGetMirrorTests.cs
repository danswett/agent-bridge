using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// ci.yml product's NuGet mirror (#4218): only a self-hosted (ab-ci) leg restores through the runner's mirror, with
// the native config, byte-identical to quality/nuget-mirror.ps1 (NuGetMirrorTests); every hosted restore is as before, and a
// self-hosted leg's NuGet packages never share a cache key with the hosted Windows leg's.
public class CiNuGetMirrorTests
{
    static YamlMappingNode Jobs(string file = "ci.yml")
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", file);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(path)));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
    }

    static string? Scalar(YamlMappingNode node, string key)
        => node.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar ? scalar.Value : null;

    static List<YamlMappingNode> Steps(YamlMappingNode job)
        => job.Children.TryGetValue(new YamlScalarNode("steps"), out var steps) && steps is YamlSequenceNode list
            ? list.Children.OfType<YamlMappingNode>().ToList() : [];

    [Fact]
    public void Smoke_generates_the_strict_config_with_the_signed_native_tool_before_any_restore()
    {
        var job = (YamlMappingNode)Jobs("ab-ci-smoke.yml").Children[new YamlScalarNode("smoke")];
        var permissions = (YamlMappingNode)job.Children[new YamlScalarNode("permissions")];
        Assert.Equal("read", Scalar(permissions, "actions"));
        var steps = Steps(job);
        var delivery = Assert.Single(steps, s => Scalar(s, "uses") == "./.github/actions/quality-tool");
        Assert.Equal("runner.environment == 'self-hosted'", Scalar(delivery, "if"));
        var inputs = (YamlMappingNode)delivery.Children[new YamlScalarNode("with")];
        Assert.Equal("false", Scalar(inputs, "allow-build"));
        Assert.Null(Scalar(inputs, "commit")); // The action defaults to the immutable checked-out github.sha.
        var mirror = Assert.Single(steps, s => (Scalar(s, "run") ?? "").Contains("nuget-mirror-config", StringComparison.Ordinal));
        Assert.Equal("runner.environment == 'self-hosted'", Scalar(mirror, "if"));
        Assert.Equal("pwsh", Scalar(mirror, "shell"));
        var run = Scalar(mirror, "run")!;
        Assert.Contains("$env:AGENT_BRIDGE_NUGET_SOURCE | agent-bridge-quality nuget-mirror-config --mode ab-ci --out $cfg", run);
        Assert.Contains("[guid]::NewGuid()", run);
        Assert.Contains("if ($LASTEXITCODE) { exit $LASTEXITCODE }", run);
        Assert.Contains("\"RestoreConfigFile=$cfg\", \"NUGET_MIRROR_CONFIG=$cfg\"", run);
        Assert.True(run.IndexOf("exit $LASTEXITCODE", StringComparison.Ordinal) < run.IndexOf("Add-Content", StringComparison.Ordinal));
        Assert.True(steps.IndexOf(delivery) < steps.IndexOf(mirror));
        Assert.All(steps.Where(s => (Scalar(s, "run") ?? "").Contains("dotnet ", StringComparison.Ordinal)),
            s => Assert.True(steps.IndexOf(mirror) < steps.IndexOf(s)));
        Assert.DoesNotContain(steps, s => (Scalar(s, "run") ?? "").Contains("nuget-mirror.ps1", StringComparison.Ordinal));
        var tools = Assert.Single(steps, s => (Scalar(s, "run") ?? "").StartsWith("dotnet tool restore", StringComparison.Ordinal));
        Assert.Contains("'--configfile', $env:NUGET_MIRROR_CONFIG", Scalar(tools, "run"));
    }

    // A gate builds only to explain a failure, so its mirror step waits for one too.
    static string MirrorIf(string job) => job is "quality-gate" or "app-gate"
        ? "contains(needs.*.result, 'failure') && runner.environment == 'self-hosted'"
        : "runner.environment == 'self-hosted'";

    [Fact]
    public void Only_a_self_hosted_plan_product_app_or_light_dotnet_step_reads_the_runners_mirror_and_it_writes_the_tested_config()
    {
        var readers = Jobs().Children
            .SelectMany(job => Steps((YamlMappingNode)job.Value).Select(step => (Job: ((YamlScalarNode)job.Key).Value, Step: step)))
            .Where(s => (Scalar(s.Step, "run") ?? "").Contains("AGENT_BRIDGE_NUGET_SOURCE", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(["app", "app-gate", "app-pack", "light-dotnet", "plan", "product", "product-complete", "quality-gate"], readers.Select(r => r.Job).Order(StringComparer.Ordinal));
        foreach (var (job, step) in readers)
        {
            Assert.Equal(MirrorIf(job!), Scalar(step, "if"));
            Assert.Contains("nuget-mirror-config --mode ab-ci", Scalar(step, "run"), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ci.yml", "product")]
    [InlineData("ci.yml", "app-pack")]
    [InlineData("ci.yml", "app")]
    [InlineData("ci.yml", "plan")]
    [InlineData("ci.yml", "product-complete")]
    [InlineData("ci.yml", "quality-gate")]
    [InlineData("merge-rule.yml", "backstop")]
    public void Mirror_generation_bootstraps_without_packages_and_refuses_before_exporting_restore_settings(string file, string name)
    {
        var steps = Steps((YamlMappingNode)Jobs(file).Children[new YamlScalarNode(name)]);
        var mirror = Assert.Single(steps, s => (Scalar(s, "run") ?? "").Contains("AGENT_BRIDGE_NUGET_SOURCE", StringComparison.Ordinal));
        var run = Scalar(mirror, "run")!;
        Assert.Equal(MirrorIf(name), Scalar(mirror, "if"));
        Assert.Equal("pwsh", Scalar(mirror, "shell"));
        Assert.Null(Scalar(mirror, "continue-on-error"));
        Assert.Contains("[guid]::NewGuid()", run);
        var buildFlags = name is "plan" or "backstop" or "quality-gate" ? " --disable-build-servers" : "";
        Assert.Contains($"dotnet run --project tools/AgentBridge.QualityBootstrap -c Release{buildFlags} -- nuget-mirror-config --mode ab-ci --source-env AGENT_BRIDGE_NUGET_SOURCE --out $cfg", run);
        Assert.DoesNotContain("$env:AGENT_BRIDGE_NUGET_SOURCE", run);
        Assert.Contains("if ($LASTEXITCODE) { exit $LASTEXITCODE }", run);
        Assert.Contains("\"RestoreConfigFile=$cfg\", \"NUGET_MIRROR_CONFIG=$cfg\"", run);
        Assert.True(run.IndexOf("exit $LASTEXITCODE", StringComparison.Ordinal) < run.IndexOf("Add-Content", StringComparison.Ordinal));
        Assert.DoesNotContain(steps, s => (Scalar(s, "run") ?? "").Contains("nuget-mirror.ps1", StringComparison.Ordinal));
        Assert.All(steps.Where(s => s != mirror && (Scalar(s, "run") ?? "").Contains("dotnet ", StringComparison.Ordinal)),
            s => Assert.True(steps.IndexOf(mirror) < steps.IndexOf(s)));

        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var project = File.ReadAllText(Path.Combine(root, "tools", "AgentBridge.QualityBootstrap", "AgentBridge.QualityBootstrap.csproj"));
        Assert.DoesNotContain("PackageReference", project);
        Assert.Contains("NugetMirrorConfigCommand.cs", project);
    }

    [Theory]
    [InlineData("ci.yml", "product")]
    [InlineData("ci.yml", "app-pack")]
    [InlineData("ci.yml", "app")]
    [InlineData("ci.yml", "plan")]
    [InlineData("ci.yml", "product-complete")]
    [InlineData("ci.yml", "quality-gate")]
    [InlineData("merge-rule.yml", "backstop")]
    [Trait("Category", "Process")]
    public async Task A_native_refusal_fails_the_actual_mirror_step_without_exporting_settings(string file, string name)
    {
        var steps = Steps((YamlMappingNode)Jobs(file).Children[new YamlScalarNode(name)]);
        var run = Scalar(Assert.Single(steps, s => (Scalar(s, "run") ?? "").Contains("AGENT_BRIDGE_NUGET_SOURCE", StringComparison.Ordinal)), "run")!;
        var folder = Fixture.ScratchFolder();
        try
        {
            var start = new ProcessStartInfo("pwsh")
            {
                WorkingDirectory = ChangedFiles.RepoRoot(AppContext.BaseDirectory),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.Environment["RUNNER_TEMP"] = folder;
            start.Environment["GITHUB_ENV"] = Path.Combine(folder, "exports");
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "outputs");
            start.Environment["AGENT_BRIDGE_NUGET_SOURCE"] = "https://packagefeedproxy.microsoft.io/feed";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                "function dotnet { $global:LASTEXITCODE = 2 }\n" + run })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 2, await output + await error);
            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void The_hosted_tool_restore_is_unchanged_and_the_nuget_cache_key_is_per_runner_kind()
    {
        var steps = Steps((YamlMappingNode)Jobs().Children[new YamlScalarNode("product")]);

        // Hosted: the same command and shell as before; its condition only adds what is always true on a hosted runner.
        var hosted = Assert.Single(steps, s => Scalar(s, "run") == "dotnet tool restore");
        Assert.Null(Scalar(hosted, "shell"));
        Assert.Equal("env.DOTNET_TARGET != '' && env.NUGET_MIRROR_CONFIG == ''", Scalar(hosted, "if"));
        var selfHosted = Assert.Single(steps, s => (Scalar(s, "run") ?? "").StartsWith("dotnet tool restore --configfile", StringComparison.Ordinal));
        Assert.Equal("env.DOTNET_TARGET != '' && env.NUGET_MIRROR_CONFIG != ''", Scalar(selfHosted, "if"));

        var cache = steps.Single(s => Scalar(s, "id") == "nuget");
        var with = (YamlMappingNode)cache.Children[new YamlScalarNode("with")];
        Assert.Contains("runner.environment == 'self-hosted' && 'ab-ci-' || ''", Scalar(with, "key"), StringComparison.Ordinal);
        Assert.Contains("runner.environment == 'self-hosted' && 'ab-ci-' || ''", Scalar(with, "restore-keys"), StringComparison.Ordinal);
    }
}
