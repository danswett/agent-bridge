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
    static string Route(YamlMappingNode job, string eventName, string branch, string enabled = "true", string? useAbCi = null, string? releaseRunner = null)
    {
        var route = job["runs-on"].ToString();
        if (!route.StartsWith("${{", StringComparison.Ordinal)) return route;
        route = route[3..^2]
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'", "'ab-ci-main'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]'", "'ab-ci-release'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]'", "'ab-ci-release-linux'", StringComparison.Ordinal)
            .Replace("fromJSON(", "(", StringComparison.Ordinal);
        return Assert.IsType<string>(MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = branch,
            ["github.repository"] = "owner/repo", ["vars.AB_CI_SELF_HOSTED"] = enabled,
            ["github.event.pull_request.head.repo.full_name"] = "owner/repo", ["inputs.use_ab_ci"] = useAbCi,
            ["vars.AB_CI_RELEASE_RUNNER"] = releaseRunner,
        }));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("quality-gate")]
    public void Main_control_jobs_do_not_wait_for_hosted_PR_capacity(string name)
    {
        var job = Job("ci.yml", name);
        Assert.Equal("ab-ci-main", Route(job, "push", "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "pull_request", "refs/pull/42/merge"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main"));
        // A release dispatch (use_ab_ci) takes the release pool for plan (#7666); quality-gate stays hosted there (#7487: main's own
        // pool only for a push to main) unless AB_CI_RELEASE_RUNNER moves the release's gates to the pool's Linux runners.
        Assert.Equal(name == "plan" ? "ab-ci-release" : "ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main", useAbCi: "true"));
        Assert.Equal(name == "plan" ? "ab-ci-release" : "ab-ci-release-linux",
            Route(job, "workflow_dispatch", "refs/heads/main", useAbCi: "true", releaseRunner: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "pull_request", "refs/heads/main"));
        Assert.Equal("ubuntu-latest", Route(job, "push", "refs/heads/topic"));
        Assert.Equal("ubuntu-latest", Route(job, "push", "refs/heads/main", "false"));
    }

    [Theory]
    [InlineData("app-gate")]
    public void Release_gates_take_the_release_pool_only_on_a_release_dispatch_with_the_switch_on(string name)
    {
        var job = Job("ci.yml", name);
        Assert.Equal("ab-ci-release-linux", Route(job, "workflow_dispatch", "refs/heads/main", useAbCi: "true", releaseRunner: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main", useAbCi: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main", releaseRunner: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/main", "false", "true", "true"));
        Assert.Equal("ubuntu-latest", Route(job, "workflow_dispatch", "refs/heads/topic", useAbCi: "true", releaseRunner: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "push", "refs/heads/main", releaseRunner: "true"));
        Assert.Equal("ubuntu-latest", Route(job, "pull_request", "refs/pull/42/merge", releaseRunner: "true"));
    }

    // Q11 R2 P1 on #8262: publish-gate is on the shipping chain, so it stays hosted even with the release runner on.
    [Fact]
    public void Publish_gate_stays_hosted_on_a_release_dispatch_with_the_switch_on()
        => Assert.Equal("ubuntu-latest", Route(Job("ci.yml", "publish-gate"), "workflow_dispatch", "refs/heads/main", useAbCi: "true", releaseRunner: "true"));

    [Theory]
    [InlineData("backstop")]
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
    public void The_merge_rule_App_key_stays_on_a_fresh_hosted_runner()
    {
        var job = Job("merge-rule.yml", "evaluate");
        foreach (var eventName in new[] { "pull_request_target", "workflow_run", "status", "schedule", "workflow_dispatch" })
            foreach (var enabled in new[] { "true", "false", "" })
                Assert.Equal("ubuntu-latest", Route(job, eventName, "refs/heads/main", enabled));
        Assert.Equal("merge-rule", job["environment"].ToString());
    }

    [Fact]
    public void The_trusted_main_exception_cannot_admit_the_privileged_evaluator()
    {
        var workflow = Workflow("merge-rule.yml");
        var evaluator = (YamlMappingNode)((YamlMappingNode)workflow["jobs"])["evaluate"];
        evaluator.Children[new YamlScalarNode("runs-on")] = new YamlScalarNode(RunnerRouting.TrustedMainControl);
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(workflow)).Save(writer, false);
        Assert.Contains(RunnerRouting.Violations(writer.ToString(), "merge-rule.yml"),
            problem => problem.Contains("job evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public void PR_cancellation_does_not_cancel_main_or_the_running_merge_rule_writer()
    {
        var ci = (YamlMappingNode)Workflow("ci.yml")["concurrency"];
        var cancel = ci["cancel-in-progress"].ToString()[3..^2];
        foreach (var eventName in new[] { "push", "pull_request", "workflow_dispatch" })
            Assert.Equal(eventName == "pull_request", MergeRuleTests.IfExpression.Evaluate(cancel,
                new Dictionary<string, string?> { ["github.event_name"] = eventName }));
        Assert.StartsWith("always() &&", Job("merge-rule.yml", "evaluate")["if"].ToString(), StringComparison.Ordinal);
        var writer = (YamlMappingNode)Job("merge-rule.yml", "evaluate")["concurrency"];
        Assert.Equal("false", writer["cancel-in-progress"].ToString());
        Assert.Equal("max", writer["queue"].ToString());
    }

    [Theory]
    [InlineData("ci.yml", "plan")]
    [InlineData("ci.yml", "quality-gate")]
    [InlineData("merge-rule.yml", "backstop")]
    public void Reused_control_runners_isolate_state_without_stopping_other_jobs_build_servers(string file, string name)
    {
        var steps = ((YamlSequenceNode)Job(file, name)["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var init = steps.FindIndex(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("NUGET_PACKAGES=", StringComparison.Ordinal));
        Assert.True(init >= 0);
        // The gate checks out, and so builds, only to explain a failure.
        Assert.Equal((name == "quality-gate" ? "contains(needs.*.result, 'failure') && " : "") + "runner.environment == 'self-hosted'", steps[init]["if"].ToString());
        Assert.Equal("pwsh", steps[init]["shell"].ToString());
        foreach (var setting in new[] { "RUNNER_TEMP", "NUGET_HTTP_CACHE_PATH=", "NUGET_PLUGINS_CACHE_PATH=", "DOTNET_CLI_HOME=", "MSBUILDDISABLENODEREUSE=1",
            "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0", "DOTNET_GENERATE_ASPNET_CERTIFICATE=false", "DOTNET_NOLOGO=1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1", "git clean -ffdx" })
            Assert.Contains(setting, steps[init]["run"].ToString(), StringComparison.Ordinal);
        var firstDotnet = steps.FindIndex(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("dotnet ", StringComparison.Ordinal));
        Assert.True(init < firstDotnet);
        Assert.All(steps.Where(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("git clean", StringComparison.Ordinal)),
            step => Assert.True(steps.IndexOf(step) < firstDotnet, "Cleanup must not delete the built native backstop."));
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("run", out var run)
            && run.ToString().Contains("dotnet build-server shutdown", StringComparison.Ordinal));
        foreach (var step in steps.Where(s => s.Children.TryGetValue("run", out var run)
            && (run.ToString().Contains("dotnet run ", StringComparison.Ordinal)
                || run.ToString().Contains("dotnet build ", StringComparison.Ordinal))))
            Assert.Contains("--disable-build-servers", step["run"].ToString(), StringComparison.Ordinal);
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
    [InlineData("if: github.event_name == 'schedule'", "if: github.event_name != ''")]
    [InlineData("ref: main", "ref: main\n          repository: other/repo")]
    [InlineData("git clean -ffdx", "echo '${{ github.event.pull_request.title }}'")]
    public void The_trusted_main_exception_never_admits_a_PR_checkout_or_a_widened_route(string before, string after)
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml");
        var yaml = File.ReadAllText(path);
        Assert.Empty(RunnerRouting.Violations(yaml, "merge-rule.yml"));
        Assert.Contains(before, yaml, StringComparison.Ordinal);
        Assert.NotEmpty(RunnerRouting.Violations(yaml.Replace(before, after, StringComparison.Ordinal), "merge-rule.yml"));
        Assert.NotEmpty(RunnerRouting.Violations(yaml, "untrusted.yml"));
    }

    [Theory]
    [InlineData("ref: main", "ref: ${{ github.event.pull_request.head.sha }}")]
    [InlineData("persist-credentials: false", "persist-credentials: true")]
    [InlineData("github.ref == 'refs/heads/main'", "github.ref != ''")]
    [InlineData("if: github.event_name == 'schedule' && vars.AB_CI_LANE_YIELD == 'true'", "if: vars.AB_CI_LANE_YIELD == 'true'")]
    [InlineData("if: github.event_name == 'schedule' && vars.AB_CI_LANE_YIELD == 'true'", "if: github.event_name == 'schedule'")]
    [InlineData("  yield:", "  other:")]
    [InlineData("--repository \"$GITHUB_REPOSITORY\"", "--repository ${{ github.repository }}")]
    public void The_lane_yield_job_takes_main_s_pool_only_as_pinned(string before, string after)
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "main-lane-yield.yml");
        var yaml = File.ReadAllText(path);
        Assert.Empty(RunnerRouting.Violations(yaml, "main-lane-yield.yml"));
        Assert.Contains(before, yaml, StringComparison.Ordinal);
        Assert.NotEmpty(RunnerRouting.Violations(yaml.Replace(before, after, StringComparison.Ordinal), "main-lane-yield.yml"));
        // Neither file's if admits the other's job.
        Assert.NotEmpty(RunnerRouting.Violations(yaml, "merge-rule.yml"));
    }
}
