using YamlDotNet.RepresentationModel;
using Xunit;

namespace AgentBridge.Quality.Tests;

// #4104: ci.yml's app job is made ready for a reused ab-ci machine, which can't reach nuget.org and keeps what a job leaves behind.
// Its runner is unchanged here: these read the real workflow, and try the routing it is being readied for on a copy of it.
public sealed class CiAppReuseTests
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static string Ci => File.ReadAllText(Path.Combine(Root, ".github", "workflows", "ci.yml")).ReplaceLineEndings("\n");

    static List<YamlMappingNode> AppSteps()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(Ci));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        return ((YamlSequenceNode)((YamlMappingNode)jobs["app-pack"])["steps"]).Children.Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode step, string key) => step.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : null;

    [Fact]
    public void App_installs_vpk_in_a_folder_of_its_own_through_the_runners_mirror_never_as_a_global_tool()
    {
        var run = string.Join('\n', AppSteps().Select(s => Field(s, "run") ?? ""));
        Assert.DoesNotContain("tool install -g", run, StringComparison.Ordinal);
        Assert.Contains("dotnet tool install vpk --version 1.2.161 --tool-path $tools", run, StringComparison.Ordinal);
        Assert.Contains("'--configfile', $env:NUGET_MIRROR_CONFIG", run, StringComparison.Ordinal);
        Assert.Contains("$tools | Add-Content $env:GITHUB_PATH", run, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("app-pack")]
    public void The_app_job_would_meet_the_reused_machine_rules_and_the_routing_guard_if_its_runner_took_the_pool(string job)
    {
        // The change that is still to come, made on a copy: app's runs-on takes the pool behind the guard, for the x64 leg only.
        var ci = Ci;
        // This job's own runs-on line, whatever it reads today (app's x64 leg joins on Linux once promoted, slice 6b).
        var at = ci.IndexOf("\n    runs-on: ", ci.IndexOf($"\n  {job}:\n", StringComparison.Ordinal), StringComparison.Ordinal) + 1;
        var end = ci.IndexOf('\n', at) + 1;
        var routed = ci[..at]
            + $"    runs-on: ${{{{ (matrix.runner == 'windows-latest' && {RunnerRouting.Guard}) && fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"]') || matrix.runner }}}}\n"
            + ci[end..];
        string? ReadAction(string path) => File.Exists(Path.Combine(Root, path, "action.yml")) ? File.ReadAllText(Path.Combine(Root, path, "action.yml")) : null;

        Assert.Empty(CachePolicy.Violations(routed, ReadAction));
        Assert.Empty(RunnerRouting.Violations(routed, "ci.yml"));
    }
}
