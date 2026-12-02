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
    [InlineData("push", 1, "true", false, "windows-latest", "ab-ci-main")]
    [InlineData("push", 4, "true", false, "windows-latest", "ab-ci-main")]
    [InlineData("pull_request", 1, "true", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 2, "true", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 3, "true", false, "windows-latest", "ab-ci-pr")]
    [InlineData("pull_request", 4, "true", false, "windows-latest", "ab-ci-pr")]
    [InlineData("push", 1, "true", false, "windows-latest", "windows-latest", false)]
    [InlineData("pull_request", 3, "true", false, "windows-latest", "windows-latest", false)]
    [InlineData("workflow_dispatch", 4, "true", false, "windows-latest", "windows-latest", false)]
    [InlineData("pull_request", 4, "true", true, "windows-latest", "windows-latest")]
    [InlineData("push", 4, "false", false, "windows-latest", "windows-latest")]
    [InlineData("pull_request", 4, "false", false, "windows-latest", "windows-latest")]
    [InlineData("push", 4, "true", false, "ubuntu-latest", "ubuntu-latest")]
    [InlineData("push", 1, "true", false, "windows-11-arm", "windows-11-arm")]
    public void Windows_product_uses_both_pools_without_admitting_forks_or_ignoring_the_off_switch(
        string eventName, int shard, string enabled, bool fork, string os, string expected, bool idle = true)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(RepositoryWorkflow()));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var route = ((YamlMappingNode)jobs["product"])["runs-on"].ToString()[3..^2]
            .Replace(RunnerRouting.ProductCapacity, "poolReady == 'true'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'", "'ab-ci-main'", StringComparison.Ordinal)
            .Replace("'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]'", "'ab-ci-pr'", StringComparison.Ordinal)
            .Replace("fromJSON(", "(", StringComparison.Ordinal);
        Assert.DoesNotContain("fromJSON", route, StringComparison.Ordinal);
        Assert.Equal(expected, MergeRuleTests.IfExpression.Value(route, new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["matrix.shard"] = shard.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["matrix.os"] = os, ["vars.AB_CI_SELF_HOSTED"] = enabled, ["github.repository"] = "owner/repo",
            ["github.event.pull_request.head.repo.full_name"] = fork ? "fork/repo" : "owner/repo",
            ["poolReady"] = idle ? "true" : "false",
        }));
    }

    [Fact]
    public void Routing_lint_rejects_sending_every_PR_shard_back_to_the_self_hosted_pool()
    {
        var yaml = RepositoryWorkflow();
        const string split = " && (github.event_name == 'push' || matrix.shard == '3' || matrix.shard == '4')";
        Assert.Contains(split, yaml, StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(yaml.Replace(split, "", StringComparison.Ordinal), "ci.yml"),
            p => p.Contains("hybrid", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ab-ci-main", "ab-ci")]
    [InlineData("ab-ci-pr", "ab-ci")]
    [InlineData(" && " + RunnerRouting.ProductCapacity, "")]
    public void Routing_lint_pins_the_reservation_and_hosted_overflow(string before, string after)
        => Assert.Contains(RunnerRouting.Violations(RepositoryWorkflow().Replace(before, after, StringComparison.Ordinal), "ci.yml"),
            p => p.Contains("hybrid", StringComparison.Ordinal));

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
