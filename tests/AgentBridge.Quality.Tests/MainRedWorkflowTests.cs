using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class MainRedWorkflowTests
{
    static YamlMappingNode Workflow()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "main-red.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static YamlMappingNode Step(YamlMappingNode[] steps, string field, string value) =>
        Assert.Single(steps, step => step.Children.TryGetValue(field, out var actual) && actual.ToString() == value);

    [Fact]
    public void Workflow_builds_and_runs_the_native_command_with_the_completed_run_environment()
    {
        var job = (YamlMappingNode)((YamlMappingNode)Workflow()["jobs"])["detect"];
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var checkout = Step(steps, "uses", "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1");
        var setup = Step(steps, "uses", "actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73");
        var build = Step(steps, "name", "Build native quality tool");
        var record = Step(steps, "name", "Record main CI state on GitHub only");
        Assert.Equal(new[] { checkout, setup, build, record }, steps);
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll main-red --run-id \"$RUN_ID\" --repository \"$REPOSITORY\"",
            record["run"].ToString());
        Assert.Equal(new[] { "GH_TOKEN=${{ github.token }}", "RUN_ID=${{ github.event.workflow_run.id }}", "REPOSITORY=${{ github.repository }}" },
            ((YamlMappingNode)record["env"]).Children.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal("10.0.x", ((YamlMappingNode)setup["with"])["dotnet-version"].ToString());
        Assert.Equal("dotnet build tools/AgentBridge.Quality -c Release -m:1", build["run"].ToString());
        Assert.All(new[] { build, record }, step => Assert.Equal("bash", step["shell"].ToString()));
        Assert.All(steps, step => Assert.False(step.Children.ContainsKey("continue-on-error") ||
            step.Children.ContainsKey("if") || step.Children.ContainsKey("permissions")));
    }

    [Fact]
    public void Privileged_completion_workflow_uses_only_trusted_main_and_preserves_its_authority()
    {
        var workflow = Workflow();
        var trigger = (YamlMappingNode)((YamlMappingNode)workflow["on"])["workflow_run"];
        Assert.Equal(new[] { "CI" }, ((YamlSequenceNode)trigger["workflows"]).Children.Select(n => n.ToString()));
        Assert.Equal(new[] { "completed" }, ((YamlSequenceNode)trigger["types"]).Children.Select(n => n.ToString()));
        Assert.Equal(new[] { "main" }, ((YamlSequenceNode)trigger["branches"]).Children.Select(n => n.ToString()));
        Assert.Single(((YamlMappingNode)workflow["on"]).Children);
        Assert.Equal(new[] { "contents=read" }, ((YamlMappingNode)workflow["permissions"]).Children.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal("${{ github.event.workflow_run.event == 'push' && 'main-red' || format('main-red-{0}', github.run_id) }}", ((YamlMappingNode)workflow["concurrency"])["group"].ToString());
        Assert.Equal("false", ((YamlMappingNode)workflow["concurrency"])["cancel-in-progress"].ToString());
        var job = (YamlMappingNode)((YamlMappingNode)workflow["jobs"])["detect"];
        Assert.Equal("github.event.workflow_run.event == 'push' && github.event.workflow_run.head_branch == 'main'", job["if"].ToString());
        Assert.Equal("ubuntu-latest", job["runs-on"].ToString());
        Assert.Equal("5", job["timeout-minutes"].ToString());
        Assert.Equal(new[] { "contents=read", "actions=read", "issues=write", "pull-requests=read" },
            ((YamlMappingNode)job["permissions"]).Children.Select(p => $"{p.Key}={p.Value}"));
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var checkout = (YamlMappingNode)Step(steps, "uses", "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1")["with"];
        Assert.Equal("main", checkout["ref"].ToString());
        Assert.Equal("false", checkout["persist-credentials"].ToString());
        Assert.Equal(2, checkout.Children.Count);
    }
}
