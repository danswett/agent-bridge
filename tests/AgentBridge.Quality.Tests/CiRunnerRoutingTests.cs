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
    // switches on, unadmitted; AB_CI_LINUX_PRODUCT off (and AB_CI_MAIN_LINUX unset) puts them back on hosted. Every pull request and fork stays hosted.
    // A release dispatch on main with use_ab_ci takes the release pool, whatever AB_CI_LINUX_PRODUCT says, while AB_CI_SELF_HOSTED is on.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "false", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "true", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", true, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "true", false, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "true", false, "ab-ci-release", "true")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "", false, "ab-ci-release", "true")]
    [InlineData("workflow_dispatch", "refs/heads/main", "false", "true", false, "ubuntu-latest", "true")]
    [InlineData("workflow_dispatch", "refs/heads/other", "true", "true", false, "ubuntu-latest", "true")]
    [InlineData("schedule", "refs/heads/main", "true", "true", false, "ubuntu-latest", "true")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", false, "ubuntu-latest", "true")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", true, "ubuntu-latest", "true")]
    public void Light_jobs_take_ab_ci_linux_only_for_a_main_push_with_the_linux_switch_on(
        string eventName, string gitRef, string enabled, string linuxEnabled, bool fork, string expected, string? useAbCi = null)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        foreach (var job in new[] { "light-node", "light-dotnet", "light-pwa" })
        {
            Assert.Equal(expected, Route(jobs, job, new Dictionary<string, string?>
            {
                ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["github.repository"] = "owner/repo",
                ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
                ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_LINUX_PRODUCT"] = linuxEnabled, ["inputs.use_ab_ci"] = useAbCi,
            }));
        }
        Assert.Equal("ubuntu-latest", ((YamlMappingNode)jobs["ha-integration"])["runs-on"].ToString());
    }

    // Dec 17: AB_CI_LINUX_PRODUCT was off for pull requests (#7594), so main's light jobs, Ubuntu shards queued 10-25
    // minutes on hosted behind pull-request jobs while ab-ci-linux sat idle. AB_CI_MAIN_LINUX is a main push's own switch for that
    // pool: only exactly 'true', only a push to main, only under the master switch. A pull request, a fork, another branch, the
    // schedule and a release dispatch route as they did without it.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "false", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "true", "", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "false", "", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "false", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "1", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "false", "true", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "false", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "false", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "false", "true", true, "ubuntu-latest")]
    [InlineData("pull_request", "refs/heads/main", "true", "false", "true", false, "ubuntu-latest")]
    [InlineData("schedule", "refs/heads/main", "true", "false", "true", false, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "false", "true", false, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "false", "true", false, "ab-ci-release", "true")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "false", "", false, "ab-ci-release", "true")]
    [InlineData("workflow_dispatch", "refs/heads/main", "false", "false", "true", false, "ubuntu-latest", "true")]
    public void With_AB_CI_MAIN_LINUX_a_main_push_s_light_jobs_take_ab_ci_linux_and_no_other_event_does(
        string eventName, string gitRef, string enabled, string linuxProduct, string mainLinux, bool fork, string expected, string? useAbCi = null)
    {
        var jobs = RepositoryJobs();
        foreach (var job in new[] { "light-node", "light-dotnet", "light-pwa" })
        {
            Assert.Equal(expected, Route(jobs, job, MainLinux(eventName, gitRef, enabled, linuxProduct, mainLinux, fork, useAbCi)));
        }
    }

    // Dec 21 (S55, SRE plan 17): AB_CI_LINUX_LIGHT_LABEL moves the light jobs, and only them, from ab-ci-linux to ab-ci-linux-light, a
    // label SRE gives Linux runners that take no product shard as well as ab-ci-linux ones. Only exactly 'true'; it reaches nothing the
    // light jobs didn't already reach (a pull request, a fork, another branch stay hosted; a release dispatch keeps ab-ci-release).
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "true", "true", false, "ab-ci-linux-light")]
    [InlineData("push", "refs/heads/main", "true", "", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "false", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "1", "true", false, "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "true", "", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "true", "true", false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", "true", true, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "true", "true", false, "ab-ci-release", "true")]
    public void With_AB_CI_LINUX_LIGHT_LABEL_a_main_push_s_light_jobs_take_ab_ci_linux_light(
        string eventName, string gitRef, string enabled, string lightLabel, string mainLinux, bool fork, string expected, string? useAbCi = null)
    {
        var jobs = RepositoryJobs();
        foreach (var job in new[] { "light-node", "light-dotnet", "light-pwa" })
        {
            var context = MainLinux(eventName, gitRef, enabled, "false", mainLinux, fork, useAbCi);
            context["vars.AB_CI_LINUX_LIGHT_LABEL"] = lightLabel;
            Assert.Equal(expected, Route(jobs, job, context));
        }
        Assert.DoesNotContain("ab-ci-linux-light", ((YamlMappingNode)jobs["product"])["runs-on"].ToString(), StringComparison.Ordinal);
    }

    // Mutation: the light label's pinned choice edited to another pool (a pull-request one, say) fails the routing lint.
    [Fact]
    public void Routing_lint_pins_the_linux_light_choice()
    {
        var yaml = RepositoryWorkflow();
        const string pinned = "vars.AB_CI_LINUX_LIGHT_LABEL == 'true' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux-light\"]'";
        Assert.Contains(pinned, yaml, StringComparison.Ordinal);
        Assert.Empty(RunnerRouting.Violations(yaml, "ci.yml"));
        var edited = yaml.Replace(pinned, "vars.AB_CI_LINUX_LIGHT_LABEL == 'true' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]'", StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(edited, "ci.yml"), p => p.Contains("job light-node ", StringComparison.Ordinal));
    }

    // ... and its listed Ubuntu shards do too: the list still needs the Windows list (the static kill switch) and never takes
    // shard 1. runner-pool's admission, the only way a pull request reaches ab-ci-linux, still needs AB_CI_LINUX_PRODUCT.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "false", "true", "7", "2,3", 2, "[]", "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "", "true", "7", "2,3", 3, "[]", "ab-ci-linux")]
    [InlineData("push", "refs/heads/main", "true", "false", "true", "7", "2,3", 4, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "true", "7", "1,2", 1, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "false", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "1", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "false", "true", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "true", "", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "false", "true", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "false", "true", "", "", 2, "[2,3]", "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "false", "true", "7", "2,3", 2, "[2,3]", "ubuntu-latest")]
    [InlineData("pull_request", "refs/heads/main", "true", "false", "true", "7", "2,3", 2, "[2,3]", "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", "", "7", "2,3", 2, "[2,3]", "ab-ci-linux")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", "true", "7", "2,3", 2, "[]", "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "false", "true", "7", "2,3", 2, "[2,3]", "ubuntu-latest")]
    public void With_AB_CI_MAIN_LINUX_a_main_push_s_listed_ubuntu_shards_take_ab_ci_linux_and_a_pull_request_never_does(
        string eventName, string gitRef, string enabled, string linuxProduct, string mainLinux, string windows, string linux, int shard, string admitted, string expected)
        => Assert.Equal(expected, ProductRoute(eventName, shard, enabled, "true", false, "ubuntu-latest", "true", true, admitted, linuxProduct,
            new() { ["github.ref"] = gitRef, ["vars.AB_CI_MAIN_LINUX"] = mainLinux, ["vars.AB_CI_MAIN_PUSH_SHARDS"] = windows,
                ["vars.AB_CI_MAIN_PUSH_LINUX_SHARDS"] = linux, ["inputs.use_ab_ci"] = eventName == "workflow_dispatch" ? "true" : null }));

    // ... but never coalesce: its token is actions: write, and a write token never runs on a reused machine that has run
    // pull-request code (#8300's review: turning AB_CI_LINUX_PRODUCT off cleans no history). It stays what it was: hosted,
    // three minutes, one script, no checkout, no action, that one permission, and no part of the verdict.
    [Fact]
    public void Coalesce_holds_a_write_token_so_it_stays_on_a_hosted_runner_whatever_the_switches_say()
    {
        var jobs = RepositoryJobs();
        var coalesce = (YamlMappingNode)jobs["coalesce"];
        Assert.Equal("ubuntu-latest", coalesce["runs-on"].ToString());
        Assert.Equal("3", coalesce["timeout-minutes"].ToString());
        Assert.Equal("true", coalesce["continue-on-error"].ToString());
        var step = (YamlMappingNode)Assert.Single(((YamlSequenceNode)coalesce["steps"]).Children);
        Assert.Equal(["env", "name", "run"], step.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal("actions: write", string.Join(", ", ((YamlMappingNode)coalesce["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}")));
        foreach (var gate in new[] { "quality-gate", "app-gate" })
        {
            Assert.DoesNotContain("coalesce", ((YamlSequenceNode)((YamlMappingNode)jobs[gate])["needs"]).Children.Select(n => n.ToString()));
        }
    }

    static YamlMappingNode RepositoryJobs()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
    }

    static Dictionary<string, string?> MainLinux(string eventName, string gitRef, string enabled, string linuxProduct, string mainLinux, bool fork, string? useAbCi) => new()
    {
        ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["github.repository"] = "owner/repo",
        ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
        ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_LINUX_PRODUCT"] = linuxProduct, ["vars.AB_CI_MAIN_LINUX"] = mainLinux, ["inputs.use_ab_ci"] = useAbCi,
    };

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

    // Dec 17 (hosted queue full, ab-ci-pr starved behind hosted runner-pool pickups): AB_CI_PR_STATIC_SHARDS sends exactly the
    // listed Windows shards of a same-repo pull request to ab-ci-pr, unadmitted, whatever the inventory or AB_CI_RUNNER_POOLS say;
    // the rest stay hosted. Forks, fixes-main, AB_CI_PR_SHARDS or the master switch off, and every push are unchanged.
    [Theory]
    [InlineData("pull_request", "5,6,7,8,9", "true", false, "", "true", "true", 5, "ab-ci-pr")]
    [InlineData("pull_request", "5,6,7,8,9", "true", false, "", "true", "true", 9, "ab-ci-pr")]
    [InlineData("pull_request", "5,6,7,8,9", "true", true, "", "true", "true", 4, "windows-latest")]
    [InlineData("pull_request", "5,6", "", false, "", "true", "true", 5, "ab-ci-pr")]
    [InlineData("pull_request", "5,6", "", false, "", "true", "true", 8, "windows-latest")]
    [InlineData("pull_request", "15", "true", true, "", "true", "true", 5, "windows-latest")]
    [InlineData("pull_request", "5,6", "true", false, "fixes-main", "true", "true", 5, "windows-latest")]
    [InlineData("pull_request", "5,6", "true", false, "hold,fixes-main", "true", "true", 5, "windows-latest")]
    [InlineData("pull_request", "5,6", "true", false, "", "", "true", 5, "windows-latest")]
    [InlineData("pull_request", "5,6", "true", false, "", "true", "false", 5, "windows-latest")]
    [InlineData("pull_request", "", "true", true, "", "true", "true", 5, "ab-ci-pr")]
    [InlineData("pull_request", "", "true", false, "", "true", "true", 5, "windows-latest")]
    [InlineData("push", "5,6", "true", true, "", "", "true", 4, "ab-ci-main")]
    [InlineData("push", "5,6", "true", false, "", "", "true", 5, "windows-latest")]
    public void A_pull_request_with_the_static_list_takes_exactly_its_listed_windows_shards(
        string eventName, string list, string pools, bool admitted, string labels, string prShards, string enabled, int shard, string expected)
        => Assert.Equal(expected, ProductRoute(eventName, shard, enabled, prShards, false, "windows-latest", pools, admitted, "[]",
            extra: new()
            {
                ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge", ["vars.AB_CI_PR_STATIC_SHARDS"] = list,
                ["github.event.pull_request.labels.*.name"] = labels,
            }));

    [Theory]
    [InlineData("pull_request", "5,6", false)]
    [InlineData("pull_request", "", true)]
    [InlineData("push", "5,6", true)]
    public void A_pull_request_with_the_static_list_skips_the_runner_inventory_and_its_key(string eventName, string list, bool runs)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(((YamlMappingNode)jobs["runner-pool"])["if"].ToString(), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge",
            ["vars.AB_CI_PR_STATIC_SHARDS"] = list,
        }));
    }

    [Fact]
    public void A_fork_pull_request_never_takes_the_static_list()
        => Assert.Equal("windows-latest", ProductRoute("pull_request", 5, "true", "true", true, "windows-latest", "true", true, "[]",
            extra: new() { ["github.ref"] = "refs/pull/1/merge", ["vars.AB_CI_PR_STATIC_SHARDS"] = "5" }));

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

    // Dec 16: a burst's shards took all six ab-ci-main runners while seven plans queued 8-33 min. With AB_CI_MAIN_SHARD_LABEL and
    // the static list, a main push's Windows shards also need ab-ci-main-shard, which SRE leaves off at least one ab-ci-main runner.
    // Without the static list (runner-pool's admission counts every ab-ci-main runner), a spill, or on a pull request, nothing changes.
    [Theory]
    [InlineData("push", "true", "7,5,6,8", "true", 7, "", "ab-ci-main-shard")]
    [InlineData("push", "true", "7,5,6,8", "", 7, "", "ab-ci-main-shard")]
    [InlineData("push", "true", "7,5,6,8", "true", 9, "", "windows-latest")]
    [InlineData("push", "", "7,5,6,8", "true", 7, "", "ab-ci-main")]
    [InlineData("push", "false", "7,5,6,8", "true", 7, "", "ab-ci-main")]
    [InlineData("push", "true", "", "", 7, "", "ab-ci-main")]
    [InlineData("push", "true", "7,5,6,8", "true", 7, "true", "windows-latest")]
    [InlineData("pull_request", "true", "7,5,6,8", "true", 8, "", "ab-ci-pr")]
    public void A_main_push_with_the_shard_label_leaves_unlabelled_main_runners_to_plan(
        string eventName, string label, string windows, string pools, int shard, string spill, string expected)
        => Assert.Equal(expected, ProductRoute(eventName, shard, "true", "true", false, "windows-latest", pools, eventName == "pull_request", "[]",
            extra: new()
            {
                ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge", ["vars.AB_CI_MAIN_PUSH_SHARDS"] = windows,
                ["vars.AB_CI_MAIN_SHARD_LABEL"] = label, ["needs.plan.outputs.main-spill"] = spill,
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
        Assert.Equal(expected, Route(jobs, "product-complete", new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge",
            ["github.repository"] = "owner/repo", ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? "owner/repo" : null,
            ["vars.AB_CI_SELF_HOSTED"] = "true", ["needs.plan.outputs.main-spill"] = spill,
        }));
    }

    // A main push's product-complete takes the release pool while plan read no release of main in flight, spilled or not; a release in
    // flight, or a failed read (empty), keeps the route it had: ab-ci-main, or hosted once spilled. Pull requests, other branches and the
    // master switch off stay hosted.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", "", "false", "ab-ci-release")]
    [InlineData("push", "refs/heads/main", "true", "true", "false", "ab-ci-release")]
    [InlineData("push", "refs/heads/main", "true", "", "true", "ab-ci-main")]
    [InlineData("push", "refs/heads/main", "true", "true", "true", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "true", "", "", "ab-ci-main")]
    [InlineData("push", "refs/heads/main", "true", "true", "", "ubuntu-latest")]
    [InlineData("push", "refs/heads/main", "false", "", "false", "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", "", "false", "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "", "false", "ubuntu-latest")]
    public void A_main_push_runs_product_complete_on_the_release_pool_while_no_release_is_in_flight(
        string eventName, string gitRef, string enabled, string spill, string release, string expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        Assert.Equal(expected, Route(jobs, "product-complete", new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["github.repository"] = "owner/repo",
            ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? "owner/repo" : null,
            ["vars.AB_CI_SELF_HOSTED"] = enabled, ["needs.plan.outputs.main-spill"] = spill, ["needs.plan.outputs.release"] = release,
        }));
    }

    // A release dispatched on main with use_ab_ci (the guard's one alternative, on by default) queues every Windows shard for the
    // release pool, admitted or not, whatever AB_CI_PR_SHARDS and AB_CI_RUNNER_POOLS say: never hosted, never ab-ci-main or
    // ab-ci-pr. AB_CI_SELF_HOSTED off (the master switch), unticked or another ref stays hosted; Ubuntu and Windows on Arm stay hosted.
    [Theory]
    [InlineData("refs/heads/main", "true", "true", "windows-latest", "true", "true", "ab-ci-release")]
    [InlineData("refs/heads/main", "true", "true", "windows-latest", "", "", "ab-ci-release")]
    [InlineData("refs/heads/main", "true", "true", "windows-latest", "false", "true", "ab-ci-release")]
    [InlineData("refs/heads/main", "true", "false", "windows-latest", "true", "true", "windows-latest")]
    [InlineData("refs/heads/main", null, "true", "windows-latest", "true", "true", "windows-latest")]
    [InlineData("refs/heads/other", "true", "true", "windows-latest", "true", "true", "windows-latest")]
    [InlineData("refs/heads/main", "true", "true", "windows-11-arm", "true", "true", "windows-11-arm")]
    [InlineData("refs/heads/main", "true", "true", "ubuntu-latest", "true", "true", "ubuntu-latest")]
    public void A_release_dispatch_with_use_ab_ci_queues_every_windows_shard_for_the_release_pool(
        string gitRef, string? useAbCi, string enabled, string os, string pools, string prShards, string expected)
    {
        foreach (var shard in os == "windows-latest" ? Enumerable.Range(1, 9) : new[] { 1, 2, 3, 4 })
        {
            foreach (var admitted in new[] { true, false })
            {
                Assert.Equal(expected, ProductRoute("workflow_dispatch", shard, enabled, prShards, false, os, pools, admitted, "[2,3,4]",
                    extra: new() { ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi, ["needs.plan.outputs.main-spill"] = "" }));
            }
        }
    }

    // ... and its Ubuntu shards listed in AB_CI_RELEASE_LINUX_SHARDS queue for the release pool's Linux runners, admitted or not,
    // whatever AB_CI_LINUX_PRODUCT says; shard 1 (the relay container) and unlisted shards stay hosted, as do AB_CI_SELF_HOSTED
    // off, unticked and another ref.
    [Theory]
    [InlineData("refs/heads/main", "true", "true", "2,4", 4, "ab-ci-release-linux")]
    [InlineData("refs/heads/main", "true", "true", "2,4", 2, "ab-ci-release-linux")]
    [InlineData("refs/heads/main", "true", "true", "4", 2, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", "1,2,3,4", 1, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", "", 4, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", null, 4, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "true", "14", 4, "ubuntu-latest")]
    [InlineData("refs/heads/main", "true", "false", "4", 4, "ubuntu-latest")]
    [InlineData("refs/heads/main", null, "true", "4", 4, "ubuntu-latest")]
    [InlineData("refs/heads/other", "true", "true", "4", 4, "ubuntu-latest")]
    public void A_release_dispatch_queues_its_listed_ubuntu_shards_for_the_release_pool(
        string gitRef, string? useAbCi, string enabled, string? listed, int shard, string expected)
    {
        foreach (var linuxEnabled in new[] { "true", "" })
        {
            foreach (var admitted in new[] { "[2,3,4]", "[]" })
            {
                Assert.Equal(expected, ProductRoute("workflow_dispatch", shard, enabled, "true", false, "ubuntu-latest", "true", true, admitted,
                    linuxEnabled, new() { ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi, ["needs.plan.outputs.main-spill"] = "",
                        ["vars.AB_CI_RELEASE_LINUX_SHARDS"] = listed }));
            }
        }
    }

    // AB_CI_MAIN_BORROW_PR: a main push's Windows shard on runner-pool's borrow list queues for ab-ci-pr, even under main-spill
    // (an idle PR runner beats the hosted queue); off the list it keeps main's pool, or hosted on a spill. The list never moves
    // a Linux shard or a release dispatch, which keeps ab-ci-release.
    [Theory]
    [InlineData("push", "windows-latest", true, "", "ab-ci-pr")]
    [InlineData("push", "windows-latest", true, "true", "ab-ci-pr")]
    [InlineData("push", "windows-latest", false, "", "ab-ci-main")]
    [InlineData("push", "windows-latest", false, "true", "windows-latest")]
    [InlineData("push", "ubuntu-latest", true, "", "ubuntu-latest")]
    [InlineData("workflow_dispatch", "windows-latest", true, "", "ab-ci-release")]
    // A runner-pool job that failed after its pool step still carries the borrow output (#8456 Q2): only a successful job lends.
    [InlineData("push", "windows-latest", true, "", "ab-ci-main", "failure")]
    [InlineData("push", "windows-latest", true, "true", "windows-latest", "failure")]
    public void A_borrowed_main_shard_queues_for_the_pr_pool(string eventName, string os, bool borrowed, string spill, string expected, string pool = "success")
        => Assert.Equal(expected, $"{ProductRoute(eventName, 5, "true", "true", false, os, "true", false, "[]", "",
            new() { ["github.ref"] = "refs/heads/main", ["inputs.use_ab_ci"] = "true", ["vars.AB_CI_MAIN_PUSH_SHARDS"] = "1,2,3,4,5,6,7,8,9",
                ["needs.plan.outputs.main-spill"] = spill, ["borrowReady"] = borrowed ? "true" : "false", ["needs.runner-pool.result"] = pool })}");

    // ... and no push or pull request reaches the release pool: a PR, same repo or fork, with every switch on.
    [Theory]
    [InlineData("pull_request", false)]
    [InlineData("pull_request", true)]
    [InlineData("push", false)]
    public void Only_a_release_dispatch_reaches_the_release_pool(string eventName, bool fork)
    {
        foreach (var os in new[] { "windows-latest", "ubuntu-latest" })
        {
            foreach (var shard in Enumerable.Range(1, 9))
            {
                Assert.DoesNotContain("ab-ci-release", $"{ProductRoute(eventName, shard, "true", "true", fork, os, "true", true, "[2,3,4]",
                    extra: new() { ["github.ref"] = eventName == "push" ? "refs/heads/main" : "refs/pull/1/merge", ["inputs.use_ab_ci"] = "true",
                        ["vars.AB_CI_RELEASE_LINUX_SHARDS"] = "2,3,4", ["vars.AB_CI_MAIN_PUSH_SHARDS"] = "7", ["vars.AB_CI_MAIN_PUSH_LINUX_SHARDS"] = "2,3,4" })}",
                    StringComparison.Ordinal);
            }
        }
    }

    // ... and that dispatch reads neither main-spill (it takes ab-ci-release, not main's pool) nor the runner inventory: it skips
    // the hosted runner-pool job. Unticked or another ref runs runner-pool, which reads no inventory for a dispatch.
    [Theory]
    [InlineData("workflow_dispatch", "true", "2", false)]
    [InlineData("workflow_dispatch", null, "2", false)]
    [InlineData("push", null, "2", true)]
    [InlineData("pull_request", "true", "2", false)]
    public void A_release_dispatch_never_reads_main_spill(string eventName, string? useAbCi, string ahead, bool expected)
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

    [Theory]
    [InlineData("refs/heads/main", "true", false)]
    [InlineData("refs/heads/main", null, true)]
    [InlineData("refs/heads/other", "true", true)]
    public void A_release_dispatch_with_use_ab_ci_skips_the_runner_inventory(string gitRef, string? useAbCi, bool runs)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var pool = (YamlMappingNode)jobs["runner-pool"];
        var step = ((YamlSequenceNode)pool["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "pool-credentials");
        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(pool["if"].ToString(), new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_dispatch", ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi, ["vars.AB_CI_MAIN_PUSH_SHARDS"] = "7",
        }));
        Assert.False(MergeRuleTests.IfExpression.Evaluate(step["if"].ToString(), new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_dispatch", ["github.ref"] = gitRef, ["inputs.use_ab_ci"] = useAbCi,
            ["vars.AB_CI_SELF_HOSTED"] = "true", ["github.repository"] = "owner/repo", ["github.event.pull_request.draft"] = null,
        }));
    }

    // plan and product-complete: ab-ci-main for a main push (product-complete not spilled), ab-ci-release for a release dispatch
    // on main with use_ab_ci while AB_CI_SELF_HOSTED is on; everything else, a pull request (same repo or fork) and the schedule
    // included, hosted.
    [Theory]
    [InlineData("push", "refs/heads/main", "true", null, false, "ab-ci-main")]
    [InlineData("push", "refs/heads/main", "false", null, false, "ubuntu-latest")]
    [InlineData("push", "refs/heads/other", "true", null, false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", false, "ubuntu-latest")]
    [InlineData("pull_request", "refs/pull/1/merge", "true", "true", true, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", "true", false, "ab-ci-release")]
    [InlineData("workflow_dispatch", "refs/heads/main", "false", "true", false, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/main", "true", null, false, "ubuntu-latest")]
    [InlineData("workflow_dispatch", "refs/heads/other", "true", "true", false, "ubuntu-latest")]
    [InlineData("schedule", "refs/heads/main", "true", "true", false, "ubuntu-latest")]
    public void Plan_and_product_complete_take_main_s_pool_on_a_push_and_the_release_pool_on_a_release_dispatch(
        string eventName, string gitRef, string enabled, string? useAbCi, bool fork, string expected)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        foreach (var job in new[] { "plan", "product-complete" })
        {
            Assert.Equal(expected, Route(jobs, job, new Dictionary<string, string?>
            {
                ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["github.repository"] = "owner/repo",
                ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
                ["vars.AB_CI_SELF_HOSTED"] = enabled, ["inputs.use_ab_ci"] = useAbCi, ["needs.plan.outputs.main-spill"] = "",
            }));
        }
    }

    // Dec 17 P0 (Fable's design, part 1): with AB_CI_PR_LIGHT a same-repo pull request's plan, product-complete and quality-gate
    // take the reserved light lane, ab-ci-pr-light, on the pull-request machines, so a full hosted queue no longer holds every run.
    // A fork, the master switch off or the variable unset stays hosted; no pull request ever reaches main's, the release's or the
    // Linux pool, whatever plan read about a release (product-complete's release pool) or use_ab_ci says; a push is unchanged.
    [Theory]
    [InlineData("pull_request", "true", "true", false, "false", "ab-ci-pr-light")]
    [InlineData("pull_request", "true", "true", false, "true", "ab-ci-pr-light")]
    [InlineData("pull_request", "true", "true", true, "false", "ubuntu-latest")]
    [InlineData("pull_request", "false", "true", false, "false", "ubuntu-latest")]
    [InlineData("pull_request", "true", "", false, "false", "ubuntu-latest")]
    [InlineData("pull_request", "true", "1", false, "false", "ubuntu-latest")]
    [InlineData("push", "true", "true", false, "true", "ab-ci-main")]
    [InlineData("schedule", "true", "true", false, "false", "ubuntu-latest")]
    public void With_AB_CI_PR_LIGHT_a_same_repo_pull_request_s_light_jobs_take_the_light_lane_and_never_main_s_or_the_release_s(
        string eventName, string enabled, string light, bool fork, string release, string expected)
    {
        var jobs = RepositoryJobs();
        foreach (var job in new[] { "plan", "product-complete", "quality-gate" })
        {
            Assert.Equal(expected, Route(jobs, job, new Dictionary<string, string?>
            {
                ["github.event_name"] = eventName, ["github.ref"] = eventName == "pull_request" ? "refs/pull/1/merge" : "refs/heads/main",
                ["github.repository"] = "owner/repo",
                ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
                ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_PR_LIGHT"] = light, ["inputs.use_ab_ci"] = "true",
                ["needs.plan.outputs.main-spill"] = "", ["needs.plan.outputs.release"] = release,
            }));
        }
    }

    // The light lane runs pull-request code on persistent machines, so exactly these three jobs can reach it, none holds a
    // secret or a write permission, no job that names a secret can self-host (runner-pool's App key stays hosted), and the
    // lane's label carries no ab-ci label, so no shard, smoke or inventory admission can take it.
    [Fact]
    public void The_light_lane_holds_no_secret_and_no_write_token_and_runner_pool_s_key_never_self_hosts()
    {
        var jobs = RepositoryJobs();
        var light = jobs.Children.Where(p => ((YamlMappingNode)p.Value).Children.TryGetValue("runs-on", out var r) && r.ToString().Contains("ab-ci-pr-light", StringComparison.Ordinal))
            .Select(p => p.Key.ToString()).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["plan", "product-complete", "quality-gate"], light);
        Assert.Contains("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-pr-light\"]'", RunnerRouting.PrLightPool, StringComparison.Ordinal);
        foreach (var (key, value) in jobs.Children)
        {
            var job = (YamlMappingNode)value;
            var text = Serialize(job);
            var selfHosts = RunnerRouting.MayRunSelfHosted(job, key.ToString(), "ci.yml");
            if (light.Contains(key.ToString()) || text.Contains("secrets.", StringComparison.Ordinal))
            {
                Assert.False(light.Contains(key.ToString()) && text.Contains("secrets.", StringComparison.Ordinal), $"{key} reaches the light lane and names a secret");
            }
            if (text.Contains("secrets.", StringComparison.Ordinal)) Assert.False(selfHosts, $"{key} names a secret and can self-host");
            if (light.Contains(key.ToString()) && job.Children.TryGetValue("permissions", out var permissions))
            {
                Assert.All(((YamlMappingNode)permissions).Children, p => Assert.Equal("read", p.Value.ToString()));
            }
        }
        Assert.Equal("ubuntu-latest", ((YamlMappingNode)jobs["runner-pool"])["runs-on"].ToString());
    }

    // Mutation: the light pool reached by anything but a pull request, or the light lane without the variable, fails the lint
    // or the route.
    [Theory]
    [InlineData("github.event_name == 'pull_request' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-pr-light\"]' || ", "'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-pr-light\"]' || ")]
    [InlineData("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-pr-light\"]'", "'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr-light\"]'")]
    public void Routing_lint_pins_the_light_lane_choice(string pinned, string edit)
    {
        var yaml = RepositoryWorkflow();
        Assert.Contains(pinned, yaml, StringComparison.Ordinal);
        var problems = RunnerRouting.Violations(yaml.Replace(pinned, edit, StringComparison.Ordinal), "ci.yml");
        foreach (var job in new[] { "plan", "product-complete", "quality-gate" })
        {
            Assert.Contains(problems, p => p.Contains($"job {job} ", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("product-complete")]
    [InlineData("quality-gate")]
    public void Without_AB_CI_PR_LIGHT_the_light_jobs_stay_hosted(string job)
    {
        var jobs = RepositoryJobs();
        var route = ((YamlMappingNode)jobs[job])["runs-on"].ToString();
        Assert.Contains(" || github.event_name == 'pull_request' && vars.AB_CI_PR_LIGHT == 'true') && ", route, StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.PrLightOn, route, StringComparison.Ordinal);
    }

    static string Serialize(YamlNode node)
    {
        var stream = new YamlStream(new YamlDocument(node));
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        return writer.ToString();
    }
    // The release pool is reached only through the guard or its one dispatch alternative.
    [Theory]
    [InlineData("((" + Guard + ") || " + RunnerRouting.Dispatch + ") && github.ref == 'refs/heads/main' && fromJSON(" + Control + ") || 'ubuntu-latest'", true)]
    [InlineData("((" + Guard + ") || " + RunnerRouting.Dispatch + ") && fromJSON(" + Linux + ") || 'ubuntu-latest'", true)]
    [InlineData("((" + Guard + ") || " + RunnerRouting.Dispatch + ") && github.ref == 'refs/heads/main' && fromJSON(" + RunnerRouting.CompletePools + ") || 'ubuntu-latest'", true)]
    [InlineData("vars.AB_CI_SELF_HOSTED == 'true' && github.ref == 'refs/heads/main' && fromJSON(" + RunnerRouting.CompletePools + ") || 'ubuntu-latest'", false)]
    [InlineData("vars.AB_CI_SELF_HOSTED == 'true' && github.ref == 'refs/heads/main' && fromJSON(" + Control + ") || 'ubuntu-latest'", false)]
    [InlineData("github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && fromJSON(" + Linux + ") || 'ubuntu-latest'", false)]
    [InlineData("((" + Guard + ") || github.event_name == 'workflow_dispatch') && fromJSON(" + Control + ") || 'ubuntu-latest'", false)]
    [InlineData(RunnerRouting.Dispatch + " && fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]') || 'ubuntu-latest'", false)]
    [InlineData("github.event_name == 'workflow_dispatch' && 'ab-ci-release' || 'ubuntu-latest'", false)]
    public void The_release_pool_needs_the_guard_or_the_dispatch_alternative(string route, bool allowed)
        => Assert.Equal(allowed, RunnerRouting.Violations(Workflow("${{ " + route + " }}", triggers: Dispatchable), "ci.yml").Count == 0);

    [Theory]
    [InlineData("plan")]
    [InlineData("product-complete")]
    [InlineData("light-dotnet")]
    public void Routing_lint_rejects_a_control_or_light_job_that_drops_the_guard(string job)
    {
        var yaml = RepositoryWorkflow();
        var guarded = "((" + Guard + ") || " + RunnerRouting.Dispatch + ") && ";
        var lines = yaml.Split('\n');
        var index = Array.FindIndex(lines, l => l.TrimEnd() == $"  {job}:");
        var at = Array.FindIndex(lines, index, l => l.TrimStart().StartsWith("runs-on:", StringComparison.Ordinal));
        Assert.Contains(guarded, lines[at], StringComparison.Ordinal);
        lines[at] = lines[at].Replace(guarded, "", StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(string.Join('\n', lines), "ci.yml"), p => p.Contains($"job {job} ", StringComparison.Ordinal));
    }

    const string Control = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'";
    const string Linux = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]'";
    const string Dispatchable = "on: { push: {}, pull_request: {}, workflow_dispatch: { inputs: { use_ab_ci: { type: boolean, default: true } } } }";

    // A job's runs-on with each pool list named by its last label, evaluated.
    static object? Route(YamlMappingNode jobs, string job, Dictionary<string, string?> context)
    {
        var route = ((YamlMappingNode)jobs[job])["runs-on"].ToString()[3..^2];
        foreach (var pool in new[] { "ab-ci-main", "ab-ci-linux", "ab-ci-linux-light", "ab-ci-release", "ab-ci-pr-light" })
        {
            route = route.Replace($"'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"{pool}\"]'", $"'{pool}'", StringComparison.Ordinal)
                .Replace($"'[\"self-hosted\",\"windows\",\"x64\",\"{pool}\"]'", $"'{pool}'", StringComparison.Ordinal)
                .Replace($"'[\"self-hosted\",\"linux\",\"x64\",\"{pool}\"]'", $"'{pool}'", StringComparison.Ordinal);
        }
        route = route.Replace("fromJSON(", "(", StringComparison.Ordinal);
        Assert.DoesNotContain("[", route, StringComparison.Ordinal);
        return MergeRuleTests.IfExpression.Value(route, context);
    }

    static object? ProductRoute(string eventName, int shard, string enabled, string prShards, bool fork,
        string os, string reserved, bool idle, string linux, string linuxEnabled = "true", Dictionary<string, string?>? extra = null)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var route = ((YamlMappingNode)jobs["product"])["runs-on"].ToString()[3..^2]
            .Replace("contains(fromJSON(needs.runner-pool.outputs.shards || '[]'), matrix.shard)", "poolReady == 'true'", StringComparison.Ordinal)
            .Replace("contains(fromJSON(needs.runner-pool.outputs.borrow || '[]'), matrix.shard)", "borrowReady == 'true'", StringComparison.Ordinal)
            .Replace("contains(fromJSON(needs.runner-pool.outputs.ubuntu-product || '[]'), matrix.shard)", "linuxReady == 'true'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]'", "'ab-ci-linux'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]'", "'ab-ci-release-linux'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"]'", "'ab-ci'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\",\"ab-ci-main-shard\"]'", "'ab-ci-main-shard'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'", "'ab-ci-main'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]'", "'ab-ci-pr'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]'", "'ab-ci-release'", StringComparison.Ordinal)
            .Replace("fromJSON(", "(", StringComparison.Ordinal);
        Assert.DoesNotContain("fromJSON", route, StringComparison.Ordinal);
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["matrix.shard"] = shard.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["matrix.os"] = os, ["vars.AB_CI_SELF_HOSTED"] = enabled, ["vars.AB_CI_PR_SHARDS"] = prShards,
            ["github.repository"] = "owner/repo",
            ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
            ["vars.AB_CI_RUNNER_POOLS"] = reserved, ["poolReady"] = idle ? "true" : "false", ["borrowReady"] = "false", ["needs.runner-pool.result"] = "success",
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
    [InlineData("(vars.AB_CI_LINUX_PRODUCT == 'true' || vars.AB_CI_MAIN_LINUX == 'true') && contains(", "contains(")]
    public void Routing_lint_pins_the_reserved_pools_and_hosted_overflow(string pinned, string edit)
    {
        var yaml = RepositoryWorkflow();
        Assert.Contains(pinned, yaml, StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(yaml.Replace(pinned, edit, StringComparison.Ordinal), "ci.yml"),
            p => p.Contains("hybrid", StringComparison.Ordinal));
    }

    [Theory]
    // Back to sending every PR shard to the pool, PR shards there without the owner's switch, or every PR shard there without inventory admission.
    [InlineData(" && (github.event_name == 'push' || github.event_name == 'workflow_dispatch' && vars.AB_CI_SELF_HOSTED == 'true' || github.event_name != 'workflow_dispatch' && (vars.AB_CI_PR_SHARDS == 'true' && (vars.AB_CI_RUNNER_POOLS == 'true' || vars.AB_CI_PR_STATIC_SHARDS != '' || matrix.shard == '8' || matrix.shard == '9')))", "")]
    [InlineData("vars.AB_CI_RUNNER_POOLS == 'true' || vars.AB_CI_PR_STATIC_SHARDS != ''", "vars.AB_CI_RUNNER_POOLS != 'true' || vars.AB_CI_PR_STATIC_SHARDS != ''")]
    // A static PR list that also reaches forks' or fixes-main's shards, or that admits more than it lists.
    [InlineData(" && !contains(github.event.pull_request.labels.*.name, 'fixes-main')", "")]
    [InlineData(" || !(github.event_name == 'pull_request'", " || (github.event_name == 'pull_request'")]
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
    [InlineData("ab-ci-main-shard")]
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
