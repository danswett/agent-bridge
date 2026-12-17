using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// ci.yml product's NuGet mirror (#4218): only a self-hosted (ab-ci) leg restores through the runner's mirror, with
// the config quality/nuget-mirror.ps1 writes (NuGetMirrorTests); every hosted leg's restore is as before, and a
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

    [Fact]
    public void Only_a_self_hosted_product_or_app_step_reads_the_runners_mirror_and_it_writes_the_tested_config()
    {
        var readers = Jobs().Children
            .SelectMany(job => Steps((YamlMappingNode)job.Value).Select(step => (Job: ((YamlScalarNode)job.Key).Value, Step: step)))
            .Where(s => (Scalar(s.Step, "run") ?? "").Contains("AGENT_BRIDGE_NUGET_SOURCE", StringComparison.Ordinal))
            .ToList();

        // product, and app, readied for the pool (#4104): its publish and vpk restore through the same mirror config.
        Assert.Equal(["app", "product"], readers.Select(r => r.Job).Order(StringComparer.Ordinal));
        foreach (var (_, step) in readers)
        {
            Assert.Equal("runner.environment == 'self-hosted'", Scalar(step, "if"));
            Assert.Contains("New-AbCiNuGetConfig", Scalar(step, "run"), StringComparison.Ordinal);
        }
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
