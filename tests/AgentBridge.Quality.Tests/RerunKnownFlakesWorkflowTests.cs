using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class RerunKnownFlakesWorkflowTests
{
    static YamlMappingNode Workflow()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "rerun-known-flakes.yml"))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Job => (YamlMappingNode)((YamlMappingNode)Workflow()["jobs"])["rerun"];
    static YamlMappingNode[] Steps => ((YamlSequenceNode)Job["steps"]).Children.Cast<YamlMappingNode>().ToArray();

    [Fact]
    public void The_native_rerunner_builds_trusted_source_before_using_only_the_existing_workflow_token()
    {
        var steps = Steps;
        var checkout = steps.Single(s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal));
        var settings = (YamlMappingNode)checkout["with"];
        Assert.Equal("false", settings["persist-credentials"].ToString());
        Assert.False(settings.Children.ContainsKey("ref"));
        var setup = steps.Single(s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal));
        Assert.Equal("10.0.x", ((YamlMappingNode)setup["with"])["dotnet-version"].ToString());
        var build = steps.Single(s => s.Children.TryGetValue("run", out var run) &&
            run.ToString() == "dotnet build tools/AgentBridge.Quality -c Release -m:1");
        Assert.True(Array.IndexOf(steps, checkout) < Array.IndexOf(steps, setup));
        Assert.True(Array.IndexOf(steps, setup) < Array.IndexOf(steps, build));
        Assert.True(Array.IndexOf(steps, build) < steps.Length - 1);
        Assert.False(build.Children.ContainsKey("if"));
        Assert.False(build.Children.ContainsKey("env"));
        var invoke = steps[^1];
        Assert.Equal("bash", invoke["shell"].ToString());
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll rerun-known-flakes --run-id \"$RUN_ID\" --repository \"$REPOSITORY\"",
            invoke["run"].ToString());
        var env = (YamlMappingNode)invoke["env"];
        Assert.Equal(["GH_TOKEN", "REPOSITORY", "RUN_ID"], env.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal("${{ github.token }}", env["GH_TOKEN"].ToString());
        Assert.Equal("${{ github.event.workflow_run.id }}", env["RUN_ID"].ToString());
        Assert.Equal("${{ github.repository }}", env["REPOSITORY"].ToString());
    }

    [Fact]
    public void Build_and_rerun_failures_propagate_without_a_PowerShell_wrapper()
    {
        foreach (var step in Steps)
        {
            Assert.False(step.Children.ContainsKey("continue-on-error"));
            if (step.Children.TryGetValue("shell", out var shell)) Assert.Equal("bash", shell.ToString());
            if (!step.Children.TryGetValue("run", out var run)) continue;
            Assert.StartsWith("dotnet ", run.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("||", run.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("pwsh", run.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
