using Xunit;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// agent-bridge is a public repository and the ab-ci runners persist (quality/README.md, "CI: speed, runners and what
// gates main"): a self-hosted job may run only for a push or a pull request whose head is this repository, and never
// for a fork or a pull_request_target. A workflow that routes to them without that guard fails here, so the guard
// cannot be dropped by a later edit.
public sealed class CiRunnerRoutingTests
{
    const string Guard = "vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository)";

    [Theory]
    [InlineData("push", 1, "true", "", false, "windows-latest", "ab-ci-main")]
    [InlineData("push", 4, "true", "", false, "windows-latest", "ab-ci-main")]
    [InlineData("push", 9, "true", "", false, "windows-latest", "ab-ci-main")]
    [InlineData("pull_request", 1, "true", "true", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 2, "true", "true", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 7, "true", "true", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 8, "true", "true", false, "windows-latest", "ab-ci-pr")]
    [InlineData("pull_request", 9, "true", "true", false, "windows-latest", "ab-ci-pr")]
    [InlineData("pull_request", 9, "true", "true", true, "windows-latest", "windows-latest")]
    [InlineData("push", 4, "false", "", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 9, "false", "true", false, "windows-latest", "windows-latest")]
    [InlineData("push", 4, "true", "", false, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("push", 1, "true", "", false, "windows-11-arm", "windows-11-arm")]
    // Main has ab-ci to itself unless the owner turns AB_CI_PR_SHARDS on: every PR shard runs hosted, none skipped.
    [InlineData("pull_request", 8, "true", "", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 9, "true", "", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 9, "true", "false", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 9, "true", "1", false, "windows-latest", "windows-latest")]
    // #5034, with AB_CI_RUNNER_POOLS on: main and opted-in PR shards each take their own pool, only while idle; a PR takes any admitted shard.
    [InlineData("push", 1, "true", "", false, "windows-latest", "ab-ci-main", "true")]
    [InlineData("push", 4, "true", "", false, "windows-latest", "windows-latest", "true", false)]
    [InlineData("push", 9, "true", "", false, "windows-latest", "ab-ci-main", "true")]
    [InlineData("pull_request", 8, "true", "true", false, "windows-latest", "ab-ci-pr", "true")]
    [InlineData("pull_request", 9, "true", "true", false, "windows-latest", "windows-latest", "true", false)]
    [InlineData("pull_request", 1, "true", "true", false, "windows-latest", "ab-ci-pr", "true")]
    [InlineData("pull_request", 7, "true", "true", false, "windows-latest", "ab-ci-pr", "true")]
    [InlineData("pull_request", 7, "true", "true", false, "windows-latest", "windows-latest", "true", false)]
    [InlineData("pull_request", 7, "true", "", false, "windows-latest", "windows-latest", "true")]
    [InlineData("pull_request", 8, "true", "", false, "windows-latest", "windows-latest", "true")]
    [InlineData("pull_request", 9, "true", "true", true, "windows-latest", "windows-latest", "true")]
    [InlineData("push", 4, "false", "", false, "windows-latest", "windows-latest", "true")]
    public void Windows_product_uses_both_pools_without_admitting_forks_or_ignoring_the_off_switch(
        string eventName, int shard, string enabled, string prShards, bool fork, string os, string expected, string reserved = "", bool idle = true)
        => Assert.Equal(expected, ProductRoute(eventName, shard, enabled, prShards, fork, os, reserved, idle, "[]"));

    [Theory]
    [InlineData("push", 1, "true", false, "[1,2,3,4]", "ubuntu-latest")]
    [InlineData("pull_request", 1, "true", false, "[1,2,3,4]", "ubuntu-latest")]
    [InlineData("push", 2, "true", false, "[2,3]", "ab-ci-linux")]
    [InlineData("push", 2, "true", false, "[2,3]", "ubuntu-latest", "")]
    [InlineData("push", 3, "true", false, "[2,3]", "ubuntu-latest", "false")]
    [InlineData("pull_request", 2, "true", false, "[2,3]", "ubuntu-latest", "1")]
    [InlineData("pull_request", 3, "true", false, "[2,3]", "ubuntu-latest", "false")]
    [InlineData("push", 4, "true", false, "[2,3]", "ubuntu-latest")]
    [InlineData("pull_request", 2, "true", false, "[2,3]", "ab-ci-linux")]
    [InlineData("pull_request", 2, "true", true, "[2,3]", "ubuntu-latest")]
    [InlineData("push", 1, "false", false, "[2,3]", "ubuntu-latest")]
    [InlineData("push", 2, "false", false, "[2,3]", "ubuntu-latest")]
    [InlineData("push", 1, "true", false, "[]", "ubuntu-latest")]
    [InlineData("workflow_dispatch", 1, "true", false, "[1]", "ubuntu-latest")]
    public void Ubuntu_product_uses_only_admitted_idle_linux_capacity_and_keeps_hosted_overflow(
        string eventName, int shard, string enabled, bool fork, string admitted, string expected, string linuxEnabled = "true")
        => Assert.Equal(expected, ProductRoute(eventName, shard, enabled, "", fork, "ubuntu-latest", "", true, admitted, linuxEnabled));

    // Eng ruling (Dec 14): light-node, light-dotnet and light-pwa take ab-ci-linux only for a push to main with both
    // switches on, unadmitted; AB_CI_LINUX_PRODUCT off puts them back on hosted. Every pull request and fork stays hosted.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "false", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "true", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", true, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "true", false, "ubuntu-latest")]
    public void Light_jobs_take_ab_ci_linux_only_for_a_main_push_with_the_linux_switch_on(
        string eventName, string gitRef, string enabled, string linuxEnabled, bool fork, string expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        foreach (var job in new[] { "light-node", "light-dotnet", "light-pwa" })
        {
            var route = ((YamlMappingNode)jobs[job])["runs-on"].ToString()[3..^2]
                .Replace("fromJSON('[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]')", "'ab-ci-linux'", StringComparison.Ordinal);
            Assert.DoesNotContain("fromJSON", route, StringComparison.Ordinal);
            Assert.Equal(expected, MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
            {
                ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["github.repository"] = "owner/repo",
                ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
                ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_LINUX_PRODUCT"] = linuxEnabled,
            }));
        }
        Assert.Equal("ubuntu-latest", ((YamlMappingNode)jobs["ha-integration"])["runs-on"].ToString());
    }

    // Eng ruling Dec 14: a main push with AB_CI_MAIN_PUSH_SHARDS skips the hosted runner-pool check and sends exactly the
    // listed shards to ab-ci-main (AB_CI_MAIN_PUSH_LINUX_SHARDS: ab-ci-linux, never shard 1), whatever the inventory said.
    // Unset, another branch, a pull request, a fork or the master switch off admit nothing from the lists; without the
    // Windows list (the kill switch) the Linux list admits nothing either.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "7,5,6,8", "", 7, "windows-latest", "ab-ci-main")]
    [InlineData("push", "refs/heads/main", "true", "7,5,6,8", "", 8, "windows-latest", "ab-ci-main")]
    [InlineData("push", "refs/heads/main", "true", "7,5,6,8", "", 9, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/main", "true", "17", "", 7, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/main", "true", "7, 5", "", 5, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/main", "true", "", "", 7, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/other", "true", "7", "", 7, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/main", "false", "7", "2", 7, "windows-latest", "windows-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "7", "2", 7, "windows-latest", "windows-latest")]
    [InlineData("push", "refs/heads/main", "true", "7", "2,3", 2, "ubuntu-latest", "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "7", "2,3", 4, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "7", "1,2", 1, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "7", "", 2, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "", "2,3", 2, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "", "2", 2, "ubuntu-latest", "ubuntu-latest")]
    public void A_main_push_takes_the_static_shard_lists_and_nothing_else_does(
        string eventName, string gitRef, string enabled, string windows, string linux, int shard, string os, string expected)
        => Assert.Equal(expected, ProductRoute(eventName, shard, enabled, "", false, os, "true", false, "[]",
            extra: new() { ["github.ref"] = gitRef, ["vars.AB_CI_MAIN_PUSH_SHARDS"] = windows, ["vars.AB_CI_MAIN_PUSH_LINUX_SHARDS"] = linux }));

    // Burst spill (Dec 15): a main push plan spilled sends its Windows shards and product-complete hosted, whether the
    // shard came from the static list, runner-pool's admission or no AB_CI_RUNNER_POOLS; Linux lists, pull requests and an unspilled push are unchanged.
    [Theory]
    [InlineData("push", "true", "7,5,6,8", "", 7, "windows-latest", false, "true", "windows-latest")]
    [InlineData("push", "true", "7,5,6,8", "", 7, "windows-latest", false, "", "ab-ci-main")]
    [InlineData("push", "true", "7,5,6,8", "", 7, "windows-latest", false, "false", "ab-ci-main")]
    [InlineData("push", "true", "", "", 7, "windows-latest", true, "true", "windows-latest")]
    [InlineData("push", "true", "", "", 7, "windows-latest", true, "", "ab-ci-main")]
    [InlineData("push", "", "", "", 7, "windows-latest", false, "true", "windows-latest")]
    [InlineData("push", "", "", "", 7, "windows-latest", false, "", "ab-ci-main")]
    [InlineData("push", "true", "7", "2,3", 2, "ubuntu-latest", false, "true", "ab-ci-linux")]
    [InlineData("pull_request", "", "", "", 8, "windows-latest", false, "", "ab-ci-pr")]
    [InlineData("pull_request", "true", "", "", 8, "windows-latest", true, "", "ab-ci-pr")]
    public void A_spilled_main_push_runs_its_windows_shards_hosted(
        string eventName, string pools, string windows, string linux, int shard, string os, bool admitted, string spill, string expected)
        => Assert.Equal(expected, ProductRoute(eventName, shard, "true", "true", false, os, pools, admitted, "[]",
            extra: new()
            {
                ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge", ["vars.AB_CI_MAIN_PUSH_SHARDS"] = windows,
                ["vars.AB_CI_MAIN_PUSH_LINUX_SHARDS"] = linux, ["needs.plan.outputs.main-spill"] = spill,
            }));

    [Theory]
    [InlineData("push", "true", "ubuntu-latest")]
    [InlineData("push", "", "ab-ci-main")]
    [InlineData("pull_request", "", "ubuntu-latest")]
    public void A_spilled_main_push_runs_product_complete_hosted(string eventName, string spill, string expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var route = ((YamlMappingNode)jobs["product-complete"])["runs-on"].ToString()[3..^2]
            .Replace("fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]')", "'ab-ci-main'", StringComparison.Ordinal);
        Assert.DoesNotContain("fromJSON", route, StringComparison.Ordinal);
        Assert.Equal(expected, MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge",
            ["github.repository"] = "owner/repo", ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? "owner/repo" : null,
            ["vars.AB_CI_SELF_HOSTED"] = "true", ["needs.plan.outputs.main-spill"] = spill,
        }));
    }

    // Dec 15 (Chief ruling): a release dispatched on main with use_ab_ci (the guard's one alternative, on by default) routes as a
    // main push does: admitted idle ab-ci-main, the rest hosted. Unticked, another ref, or a shard not admitted stays hosted.
    [Theory]
    [InlineData("refs/heads/main", "true", "true", 7, "windows-latest", true, "ab-ci-main")]
    [InlineData("refs/heads/main", "true", "true", 7, "windows-latest", false, "windows-latest")]
    [InlineData("refs/heads/main", null, "true", 7, "windows-latest", true, "windows-latest")]
    [InlineData("refs/heads/other", "true", "true", 7, "windows-latest", true, "windows-latest")]
    // The master switch off holds even for a re-run that reuses an earlier admission.
    [InlineData("refs/heads/main", "true", "false", 7, "windows-latest", true, "windows-latest")]
    // The pull request switch doesn't apply: admitted shards take ab-ci-main as a push's do.
    [InlineData("refs/heads/main", "true", "true", 7, "windows-latest", true, "ab-ci-main", "true", "[]", "false")]
    [InlineData("refs/heads/main", "true", "true", 7, "windows-latest", true, "ab-ci-main", "", "[]", "")]
    [InlineData("refs/heads/main", "true", "true", 7, "windows-latest", true, "windows-latest", "true", "[]", "true", "true")]
    [InlineData("refs/heads/main", "true", "true", 1, "windows-11-arm", true, "windows-11-arm")]
    [InlineData("refs/heads/main", "true", "true", 2, "ubuntu-latest", true, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", 2, "ubuntu-latest", true, "ubuntu-latest", "true", "[2,3,4]")]
    // Without AB_CI_RUNNER_POOLS a dispatch still needs admission: shards 8-9 don't take ab-ci-pr unadmitted as a pull request's do.
    [InlineData("refs/heads/main", "true", "true", 8, "windows-latest", false, "windows-latest", "")]
    [InlineData("refs/heads/main", "true", "true", 9, "windows-latest", false, "windows-latest", "false")]
    [InlineData("refs/heads/main", "true", "true", 8, "windows-latest", true, "ab-ci-main", "")]
    public void A_release_dispatch_with_use_ab_ci_takes_admitted_idle_main_runners(string gitRef, string? useAbCi, string enabled, int shard,
        string os, bool admitted, string expected, string pools = "true", string linux = "[]", string prShards = "true", string spill = "")
        => Assert.Equal(expected, ProductRoute("workflow_dispatch", shard, enabled, prShards, false, os, pools, admitted, linux,
            extra: new() { ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi, ["needs.plan.outputs.main-spill"] = spill }));

    // ... and spills hosted when main's pool is backed up, as a push does.
    [Theory]
    [InlineData("workflow_dispatch", "true", "2", true)]
    [InlineData("workflow_dispatch", null, "2", false)]
    [InlineData("workflow_dispatch", "true", "", false)]
    [InlineData("push", null, "2", true)]
    [InlineData("pull_request", "true", "2", false)]
    public void A_release_dispatch_with_use_ab_ci_reads_main_spill_as_a_push_does(string eventName, string? useAbCi, string ahead, bool expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var step = ((YamlSequenceNode)((YamlMappingNode)jobs["plan"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "main-spill");
        Assert.Equal(expected, MergeRuleTests.IfExpression.Evaluate(step["if"].ToString(), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = "refs/heads/main", ["inputs.use_ab_ci"] = useAbCi,
            ["vars.AB_CI_MAIN_SPILL_AHEAD"] = ahead,
        }));
    }

    // ... and only that dispatch reads the runner inventory for its admission; unticked, another ref, or AB_CI_SELF_HOSTED off
    // (the master switch, so admission is empty and every shard runs hosted) reads none.
    [Theory]
    [InlineData("refs/heads/main", "true", true)]
    [InlineData("refs/heads/main", null, false)]
    [InlineData("refs/heads/other", "true", false)]
    [InlineData("refs/heads/main", "true", false, "false")]
    public void A_release_dispatch_with_use_ab_ci_reads_the_runner_inventory(string gitRef, string? useAbCi, bool expected, string selfHosted = "true")
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var step = ((YamlSequenceNode)((YamlMappingNode)jobs["runner-pool"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "pool-credentials");
        Assert.Equal(expected, MergeRuleTests.IfExpression.Evaluate(step["if"].ToString(), new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_dispatch", ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi,
            ["vars.AB_CI_SELF_HOSTED"] = selfHosted, ["github.repository"] = "owner/repo", ["github.event.pull_request.draft"] = null,
        }));
    }

    // ... and its product-complete runs on ab-ci-main as a main push's does, unless unticked, off main, the master switch is off or plan spilled.
    [Theory]
    [InlineData("refs/heads/main", "true", "true", "", "ab-ci-main")]
    [InlineData("refs/heads/main", null, "true", "", "ubuntu-latest")]
    [InlineData("refs/heads/other", "true", "true", "", "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "false", "", "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", "true", "ubuntu-latest")]
    public void A_release_dispatch_with_use_ab_ci_runs_product_complete_on_main_runners(string gitRef, string? useAbCi, string selfHosted, string spill, string expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var route = ((YamlMappingNode)jobs["product-complete"])["runs-on"].ToString()[3..^2]
            .Replace("fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]')", "'ab-ci-main'", StringComparison.Ordinal);
        Assert.Equal(expected, MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_dispatch", ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi,
            ["github.repository"] = "owner/repo", ["vars.AB_CI_SELF_HOSTED"] = selfHosted, ["needs.plan.outputs.main-spill"] = spill,
        }));
    }

    static object? ProductRoute(string eventName, int shard, string enabled, string prShards, bool fork,
        string os, string reserved, bool idle, string linux, string linuxEnabled = "true", Dictionary<string, string?>? extra = null)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var route = ((YamlMappingNode)jobs["product"])["runs-on"].ToString()[3..^2]
            .Replace("contains(fromJSON(needs.runner-pool.outputs.shards || '[]'), matrix.shard)", "poolReady == 'true'", StringComparison.Ordinal)
            .Replace("contains(fromJSON(needs.runner-pool.outputs.ubuntu-product || '[]'), matrix.shard)", "linuxReady == 'true'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]'", "'ab-ci-linux'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"]'", "'ab-ci'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'", "'ab-ci-main'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]'", "'ab-ci-pr'", StringComparison.Ordinal)
            .Replace("fromJSON(", "(", StringComparison.Ordinal);
        Assert.DoesNotContain("fromJSON", route, StringComparison.Ordinal);
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["matrix.shard"] = shard.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["matrix.os"] = os, ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_PR_SHARDS"] = prShards,
            ["github.repository"] = "owner/repo",
            ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
            ["vars.AB_CI_RUNNER_POOLS"] = reserved, ["poolReady"] = idle ? "true" : "false",
            ["vars.AB_CI_LINUX_PRODUCT"] = linuxEnabled,
            ["linuxReady"] = System.Text.Json.JsonSerializer.Deserialize<int[]>(linux)!.Contains(shard) ? "true" : "false",
        };
        foreach (var (key, value) in extra ?? []) context[key] = value;
        return MergeRuleTests.IfExpression.Value(route, context);
    }

    [Theory]
    [InlineData("\"ab-ci-main\"", "\"ab-ci\"")]
    [InlineData("\"ab-ci-pr\"", "\"ab-ci\"")]
    [InlineData(" && " + RunnerRouting.ProductCapacity, "")]
    [InlineData("vars.AB_CI_LINUX_PRODUCT == 'true' && ", "")]
    public void Routing_lint_pins_the_reserved_pools_and_hosted_overflow(string pinned, string edit)
    {
        var yaml = RepositoryWorkflow();
        Assert.Contains(pinned, yaml, StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(yaml.Replace(pinned, edit, StringComparison.Ordinal), "ci.yml"),
            p => p.Contains("hybrid", StringComparison.Ordinal));
    }

    [Theory]
    // Back to sending every PR shard to the pool, PR shards there without the owner's switch, or every PR shard there without inventory admission.
    [InlineData(" && (github.event_name == 'push' || github.event_name == 'workflow_dispatch' && vars.AB_CI_SELF_HOSTED == 'true' || github.event_name != 'workflow_dispatch' && (vars.AB_CI_PR_SHARDS == 'true' && (vars.AB_CI_RUNNER_POOLS == 'true' || matrix.shard == '8' || matrix.shard == '9')))", "")]
    [InlineData("vars.AB_CI_RUNNER_POOLS == 'true' || matrix.shard == '8'", "vars.AB_CI_RUNNER_POOLS != 'true' || matrix.shard == '8'")]
    [InlineData("vars.AB_CI_PR_SHARDS == 'true' && ", "")]
    public void Routing_lint_rejects_giving_PR_shards_the_self_hosted_pool_without_the_switch(string pinned, string edit)
    {
        var yaml = RepositoryWorkflow();
        Assert.Contains(pinned, yaml, StringComparison.Ordinal);
        Assert.Empty(RunnerRouting.Violations(yaml, "ci.yml"));
        Assert.Contains(RunnerRouting.Violations(yaml.Replace(pinned, edit, StringComparison.Ordinal), "ci.yml"),
            p => p.Contains("hybrid", StringComparison.Ordinal));
    }

    static string RepositoryWorkflow() => File.ReadAllText(Path.Combine(
        ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));

    static string Workflow(string runsOn, string triggers = "on: [push, pull_request]", string extra = "") => $$"""
        name: ci
        {{triggers}}
        jobs:
          product:
            runs-on: {{runsOn}}
            {{extra}}
            steps:
              - run: echo hi
        """;

    [Fact]
    public void A_self_hosted_job_with_the_whole_guard_is_allowed()
    {
        var yaml = Workflow($"${{{{ {Guard} && fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"]') || 'windows-latest' }}}}");

        Assert.Empty(RunnerRouting.Violations(yaml, "ci.yml"));
    }

    [Theory]
    [InlineData("[self-hosted, windows, x64, ab-ci]")]
    [InlineData("ab-ci")]
    [InlineData("${{ vars.AB_CI_SELF_HOSTED == 'true' && 'ab-ci' || 'windows-latest' }}")]
    public void A_self_hosted_job_without_the_guard_is_a_violation_that_names_the_job(string runsOn)
    {
        var violations = RunnerRouting.Violations(Workflow(runsOn), "ci.yml");

        var one = Assert.Single(violations);
        Assert.Contains("ci.yml", one);
        Assert.Contains("job product", one);
    }

    // Both pieces of the guard appearing somewhere is not a guard: the label must be reachable only through it.
    [Theory]
    [InlineData("${{ github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository || true && 'ab-ci' || 'windows-latest' }}")]
    [InlineData("${{ vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository) || 'ab-ci' }}")]
    [InlineData("${{ 'ab-ci' && vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository) }}")]
    [InlineData("${{ (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository) && 'ab-ci' || 'windows-latest' }}")]
    [InlineData("${{ vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' && github.event.pull_request.head.repo.full_name == github.repository) && 'ab-ci' || 'windows-latest' }}")]
    public void A_runs_on_that_has_the_pieces_but_not_the_exact_guard_in_front_of_the_label_is_a_violation(string runsOn)
    {
        Assert.NotEmpty(RunnerRouting.Violations(Workflow(runsOn), "ci.yml"));
    }

    [Fact]
    public void The_guard_is_read_whatever_the_spacing_and_may_sit_inside_a_larger_condition()
    {
        var spaced = Workflow("${{ vars.AB_CI_SELF_HOSTED   ==  'true' &&   (github.event_name == 'push'    ||   github.event.pull_request.head.repo.full_name == github.repository) && 'ab-ci' || 'windows-latest' }}");
        Assert.Empty(RunnerRouting.Violations(spaced, "ci.yml"));

        // The fallback matrix.os must resolve to hosted labels (fail closed), so this matrix is spelled out.
        var inner = Workflow($"${{{{ (matrix.os == 'windows-latest' && {Guard}) && fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"]') || matrix.os }}}}",
            extra: "strategy: { matrix: { os: [ubuntu-latest, windows-latest] } }");
        Assert.Empty(RunnerRouting.Violations(inner, "ci.yml"));
    }

    [Fact]
    public void A_guard_that_checks_the_event_but_not_the_head_repository_is_a_violation()
    {
        var yaml = Workflow("${{ github.event_name == 'push' && 'ab-ci' || 'windows-latest' }}");

        Assert.NotEmpty(RunnerRouting.Violations(yaml, "ci.yml"));
    }

    [Fact]
    public void A_workflow_that_can_run_for_pull_request_target_never_has_a_self_hosted_job_even_guarded()
    {
        var yaml = Workflow($"${{{{ {Guard} && 'ab-ci' || 'windows-latest' }}}}", triggers: "on: [push, pull_request_target]");

        var violations = RunnerRouting.Violations(yaml, "ci.yml");

        Assert.Contains(violations, v => v.Contains("pull_request_target"));
    }

    [Fact]
    public void A_matrix_chosen_runner_is_held_to_the_guard_when_the_workflow_names_ab_ci_anywhere()
    {
        var yaml = """
            name: ci
            on: [push, pull_request]
            jobs:
              plan:
                runs-on: ubuntu-latest
                outputs:
                  os: ${{ steps.p.outputs.os }}
                steps:
                  - id: p
                    run: echo "os=[\"ab-ci\"]" >> "$GITHUB_OUTPUT"
              product:
                needs: plan
                strategy:
                  matrix:
                    os: ${{ fromJSON(needs.plan.outputs.os) }}
                runs-on: ${{ matrix.os }}
                steps:
                  - run: echo hi
            """;

        var violations = RunnerRouting.Violations(yaml, "ci.yml");

        Assert.Contains(violations, v => v.Contains("job product"));
    }

    [Fact]
    public void Workflows_that_only_use_hosted_runners_are_untouched_whatever_their_triggers()
    {
        Assert.Empty(RunnerRouting.Violations(Workflow("windows-latest", triggers: "on: [pull_request_target]"), "x.yml"));
        Assert.Empty(RunnerRouting.Violations(Workflow("${{ matrix.os }}", extra: "strategy: { matrix: { os: [ubuntu-latest, windows-latest] } }"), "x.yml"));
    }

    [Fact]
    public void Every_workflow_in_the_repository_passes()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }

        var violations = Directory.EnumerateFiles(Path.Combine(root, ".github", "workflows"), "*.y*ml").Where(f => f.EndsWith(".yml", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal))
            .SelectMany(file => RunnerRouting.Violations(File.ReadAllText(file), Path.GetFileName(file))).ToList();

        Assert.Empty(violations);
    }
}
