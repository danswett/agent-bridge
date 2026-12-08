using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class CiMainPriorityTests
{
    static YamlMappingNode Workflow(string file)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", file))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Job(string file, string name) => (YamlMappingNode)((YamlMappingNode)Workflow(file)["jobs"])[name];
    static string Route(YamlMappingNode job, string eventName, string branch, string enabled = "true")
    {
        var route = job["runs-on"].ToString();
        if (!route.StartsWith("${{", StringComparison.Ordinal)) return route;
        route = route[3..^2]
            .Replace("fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]')", "'ab-ci-main'", StringComparison.Ordinal);
        return Assert.IsType<string>(MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = branch,
            ["github.repository"] = "owner/repo", ["vars.AB_CI_SELF_HOSTED"] = enabled,
            ["github.event.pull_request.head.repo.full_name"] = "owner/repo",
        }));
    }

    [Theory]
    [InlineData("plan")]
    public void Main_control_jobs_do_not_wait_for_hosted_PR_capacity(string name)
    {
        var job = Job("ci.yml", name);
        Assert.Equal("ab-ci-main", Route(job, "push", "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "pull_request", "refs/pull/42/merge"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "pull_request", "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "push", "refs/heads/topic"));
        Assert.Equal("ubuntu-latest", Route(job, "push", "refs/heads/main", "false"));
    }

    [Theory]
    [InlineData("backstop")]
    [InlineData("evaluate")]
    public void Only_main_sourced_merge_rule_jobs_use_the_reserved_control_pool(string name)
    {
        var job = Job("merge-rule.yml", name);
        foreach (var eventName in new[] { "pull_request_target", "workflow_run", "status", "schedule", "workflow_dispatch" })
            Assert.Equal("ab-ci-main", Route(job, eventName, "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/topic"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_run", "refs/heads/main", ""));
        var checkout = Assert.Single(((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>(),
            s => s.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal));
        Assert.Equal("main", ((YamlMappingNode)checkout["with"])["ref"].ToString());
        Assert.Equal("false", ((YamlMappingNode)checkout["with"])["persist-credentials"].ToString());
    }

    [Fact]
    public void PR_cancellation_does_not_cancel_main_or_the_serial_merge_rule_writer()
    {
        var ci = (YamlMappingNode)Workflow("ci.yml")["concurrency"];
        var cancel = ci["cancel-in-progress"].ToString()[3..^2];
        foreach (var eventName in new[] { "push", "pull_request", "workflow_dispatch" })
            Assert.Equal(eventName == "pull_request", MergeRuleTests.IfExpression.Evaluate(cancel,
                new Dictionary<string, string?> { ["github.event_name"] = eventName }));
        var merge = Workflow("merge-rule.yml");
        Assert.Equal("false", ((YamlMappingNode)merge["concurrency"])["cancel-in-progress"].ToString());
        var writer = (YamlMappingNode)Job("merge-rule.yml", "evaluate")["concurrency"];
        Assert.Equal("false", writer["cancel-in-progress"].ToString());
        Assert.Equal("max", writer["queue"].ToString());
    }

    [Fact]
    public void Reused_plan_runners_isolate_state_before_building_and_stop_build_servers()
    {
        var steps = ((YamlSequenceNode)Job("ci.yml", "plan")["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var init = steps.FindIndex(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("NUGET_PACKAGES=", StringComparison.Ordinal));
        Assert.True(init >= 0);
        foreach (var setting in new[] { "RUNNER_TEMP", "NUGET_HTTP_CACHE_PATH=", "NUGET_PLUGINS_CACHE_PATH=", "DOTNET_CLI_HOME=", "MSBUILDDISABLENODEREUSE=1",
            "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0", "DOTNET_GENERATE_ASPNET_CERTIFICATE=false", "DOTNET_NOLOGO=1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1", "git clean -ffdx" })
            Assert.Contains(setting, steps[init]["run"].ToString(), StringComparison.Ordinal);
        Assert.True(init < steps.FindIndex(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("dotnet ", StringComparison.Ordinal)));
        Assert.Equal("always()", steps[^1]["if"].ToString());
        Assert.Equal("dotnet build-server shutdown", steps[^1]["run"].ToString());
    }

    [Fact]
    public void The_evaluator_uses_runner_owned_state_without_writing_the_environment_file()
    {
        var job = Job("merge-rule.yml", "evaluate");
        var env = (YamlMappingNode)job["env"];
        Assert.Equal("0", env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"].ToString());
        Assert.Equal("false", env["DOTNET_GENERATE_ASPNET_CERTIFICATE"].ToString());
        foreach (var key in new[] { "MSBUILDDISABLENODEREUSE", "DOTNET_NOLOGO", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE" })
            Assert.Equal("1", env[key].ToString());
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();
        foreach (var step in steps.Where(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("dotnet ", StringComparison.Ordinal)))
            foreach (var key in new[] { "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH", "DOTNET_CLI_HOME" })
                Assert.StartsWith("${{ runner.temp }}/", ((YamlMappingNode)step["env"])[key].ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("GITHUB_ENV", StringComparison.Ordinal));
        var mirror = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "mirror");
        Assert.Contains("\"config=$cfg\" >> $env:GITHUB_OUTPUT", mirror["run"].ToString(), StringComparison.Ordinal);
        var build = Assert.Single(steps, s => s.Children.TryGetValue("name", out var name) && name.ToString() == "Build main's evaluator");
        Assert.Equal("${{ steps.mirror.outputs.config }}", ((YamlMappingNode)build["env"])["RestoreConfigFile"].ToString());
        Assert.Equal("always()", steps[^1]["if"].ToString());
        Assert.Equal("dotnet build-server shutdown", steps[^1]["run"].ToString());
    }

    [Fact]
    public void Main_control_pool_qualification_requires_the_GitHub_CLI()
    {
        var steps = ((YamlSequenceNode)Job("ab-ci-smoke.yml", "smoke")["steps"]).Children.Cast<YamlMappingNode>();
        var script = Assert.Single(steps, s => s.Children.TryGetValue("name", out var name)
            && name.ToString() == "Who runs this, and where the tools resolve")["run"].ToString();
        var required = Assert.Single(script.Split('\n'), line => line.Contains("$missing = @(", StringComparison.Ordinal));
        Assert.Contains("'gh'", required, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ref: main", "ref: ${{ github.event.pull_request.head.sha }}")]
    [InlineData("persist-credentials: false", "persist-credentials: true")]
    [InlineData("github.ref == 'refs/heads/main'", "github.ref != ''")]
    [InlineData("ref: main", "ref: main\n          repository: other/repo")]
    [InlineData("run: sleep 45", "run: echo '${{ github.event.pull_request.title }}'")]
    [InlineData("environment: merge-rule", "environment: other")]
    public void The_trusted_main_exception_never_admits_a_PR_checkout_or_a_widened_route(string before, string after)
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml");
        var yaml = File.ReadAllText(path);
        Assert.Empty(RunnerRouting.Violations(yaml, "merge-rule.yml"));
        Assert.Contains(before, yaml, StringComparison.Ordinal);
        Assert.NotEmpty(RunnerRouting.Violations(yaml.Replace(before, after, StringComparison.Ordinal), "merge-rule.yml"));
        Assert.NotEmpty(RunnerRouting.Violations(yaml, "untrusted.yml"));
    }
}
