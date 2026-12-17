using System.Reflection;
using Xunit;

namespace AgentBridge.Quality.Tests;

// Fail closed (R8b, Quality B221/B222): a runner is hosted only when every value it can take resolves to a known
// GitHub-hosted label. A matrix counts when its values (include: too) are literals, or built from literals alone,
// or it is the one named key, ci.yml product's fromJSON(needs.plan.outputs.product-os), whose values this file pins.
public sealed class CiRunnerResolutionTests
{
    const string Guard = "vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository)";
    const string ProductMatrix = "${{ fromJSON(needs.plan.outputs.product-os) }}";

    static string Workflow(string runsOn, string matrix = "", string job = "product", string triggers = "on: [push, pull_request]")
    {
        var strategy = matrix.Length > 0 ? "strategy: { matrix: " + matrix + " }" : "";
        return $$"""
            name: ci
            {{triggers}}
            jobs:
              {{job}}:
                {{strategy}}
                runs-on: {{runsOn}}
                steps:
                  - run: echo hi
            """;
    }

    static IReadOnlyList<string> Check(string yaml, string file = "ci.yml") => RunnerRouting.Violations(yaml, file);

    [Theory]
    [InlineData("ubuntu-24.04")]
    [InlineData("windows-11-arm")]
    [InlineData("windows-2025")]
    [InlineData("macos-15")]
    [InlineData("[ubuntu-latest]")]
    [InlineData("${{ github.event_name == 'push' && 'windows-latest' || 'ubuntu-latest' }}")]
    [InlineData("${{ fromJSON('[\"ubuntu-latest\"]') }}")]
    public void Known_hosted_labels_pass(string runsOn) => Assert.Empty(Check(Workflow(runsOn)));

    [Theory]
    [InlineData("my-runner")]
    [InlineData("[windows, x64]")]
    // An allowlist of hosted forms, not "windows-anything": a self-hosted pool can carry labels like these.
    [InlineData("windows-x64")]
    [InlineData("windows-gpu")]
    [InlineData("${{ github.event_name == 'push' && 'my-runner' || 'ubuntu-latest' }}")]
    [InlineData("${{ fromJSON('[\"my-runner\"]') }}")]
    [InlineData("${{ format('{0}-latest', 'ubuntu') }}")]
    public void An_unknown_label_or_a_value_this_check_cannot_resolve_fails_closed(string runsOn) => Assert.NotEmpty(Check(Workflow(runsOn)));

    [Theory]
    [InlineData("{ os: [ubuntu-latest, windows-latest] }", true)]
    [InlineData("{ os: [ubuntu-latest, ab-ci] }", false)]
    [InlineData("{ os: [ubuntu-latest, my-runner] }", false)]
    [InlineData("{ os: [ubuntu-latest], include: [{ os: ab-ci }] }", false)]
    [InlineData("{ include: [{ os: windows-latest }, { os: ubuntu-latest, extra: 1 }] }", true)]
    [InlineData("{ os: '${{ fromJSON(needs.other.outputs.os) }}' }", false)]
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', '{\\\"os\\\":\\\"windows-latest\\\"}')) }}\" }", true)]
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', vars.ROW)) }}\" }", false)]
    // A read only in a condition chooses among literal rows: hosted when they all are, never a way to name a runner.
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', vars.ON == 'true' && needs.plan.outputs.x != 'true' && '{\\\"os\\\":\\\"windows-11-arm\\\"}' || '')) }}\" }", true)]
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', vars.ON == 'true' && '{\\\"os\\\":\\\"ab-ci\\\"}' || '')) }}\" }", false)]
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', vars.ON == 'true' && vars.ROW || '')) }}\" }", false)]
    [InlineData("{ include: \"${{ fromJSON(format('[{0}]', vars.ROW || '{\\\"os\\\":\\\"windows-latest\\\"}')) }}\" }", false)]
    // A && returns a falsy condition itself: where nothing follows it, an unset var could rewrite the row (os from o{0}s).
    [InlineData("{ os: [windows-latest], include: \"${{ fromJSON(format('[{{\\\"o{0}s\\\":\\\"ab-ci\\\"}}]', vars.ON && 'x')) }}\" }", false)]
    // B226: any read of something the workflow doesn't hold makes the matrix self-hosted-capable.
    [InlineData("{ include: \"${{ fromJSON(inputs.rows) }}\" }", false)]
    [InlineData("{ include: \"${{ fromJSON(github.event.inputs.rows) }}\" }", false)]
    [InlineData("{ include: \"${{ fromJSON(env.ROWS) }}\" }", false)]
    [InlineData("{ os: ['${{ secrets.RUNNER }}'] }", false)]
    // B421 P2-1: a built include is parsed, not scraped. GitHub reads keys case-insensitively and JSON decodes escapes,
    // so an array or object value, an "OS" key or an escaped "os" key is read too, and an unreadable row fails.
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"os\\\":[\\\"ab-ci\\\"]}]') }}\" }", false)]
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"os\\\":{\\\"x\\\":\\\"ab-ci\\\"}}]') }}\" }", false)]
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"OS\\\":\\\"ab-ci\\\"}]') }}\" }", false)]
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"\\\\u006fs\\\":\\\"ab-ci\\\"}]') }}\" }", false)]
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"OS\\\":\\\"windows-latest\\\"}]') }}\" }", true)]
    [InlineData("{ os: [ubuntu-latest], include: \"${{ fromJSON('not json') }}\" }", false)]
    [InlineData("{ os: [ubuntu-latest], include: [{ OS: ab-ci }] }", false)]
    [InlineData("{ os: [ubuntu-latest], OS: [ab-ci] }", false)]
    public void A_matrix_runner_is_hosted_only_when_every_value_resolves(string matrix, bool hosted)
        => Assert.Equal(hosted, Check(Workflow("${{ matrix.os }}", matrix)).Count == 0);

    [Fact]
    public void Only_ci_yml_product_reads_the_named_product_os_key_as_hosted()
    {
        var matrix = "{ os: '" + ProductMatrix + "' }";
        Assert.Empty(Check(Workflow("${{ matrix.os }}", matrix)));
        Assert.NotEmpty(Check(Workflow("${{ matrix.os }}", matrix, job: "other")));
        Assert.NotEmpty(Check(Workflow("${{ matrix.os }}", matrix), "perf.yml"));
    }

    [Theory]
    // The self-hosted value is a literal label or fromJSON of a literal list, nothing computed.
    [InlineData("${{ " + Guard + " && vars.POOL || 'windows-latest' }}")]
    [InlineData("${{ " + Guard + " && format('{0}', 'ab-ci') || 'windows-latest' }}")]
    [InlineData("${{ " + Guard + " && matrix.os || 'windows-latest' }}")]
    public void The_pool_value_must_be_a_literal(string runsOn) => Assert.NotEmpty(Check(Workflow(runsOn, "{ os: [windows-latest, ab-ci] }")));

    // R8b: a run by hand on main with use_ab_ci may take the pool before AB_CI_SELF_HOSTED flips, as the one alternative
    // to the guard, exactly: (guard) || dispatch on main && inputs.use_ab_ci.
    const string Dispatch = "github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.use_ab_ci";

    [Theory]
    [InlineData("${{ (" + Guard + " || " + Dispatch + ") && 'ab-ci' || 'windows-latest' }}", true)]
    [InlineData("${{ (matrix.os == 'windows-latest' && (" + Guard + " || " + Dispatch + ")) && fromJSON('[\"self-hosted\",\"ab-ci\"]') || 'windows-latest' }}", true)]
    [InlineData("${{ " + Dispatch + " && 'ab-ci' || 'windows-latest' }}", false)]
    [InlineData("${{ (" + Guard + " || github.event_name == 'workflow_dispatch' && inputs.use_ab_ci) && 'ab-ci' || 'windows-latest' }}", false)]
    [InlineData("${{ (" + Guard + " || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main') && 'ab-ci' || 'windows-latest' }}", false)]
    [InlineData("${{ (" + Guard + " || inputs.use_ab_ci) && 'ab-ci' || 'windows-latest' }}", false)]
    [InlineData("${{ (" + Guard + " || " + Dispatch + " || true) && 'ab-ci' || 'windows-latest' }}", false)]
    public void A_dispatch_on_main_with_use_ab_ci_is_the_one_alternative_to_the_guard(string runsOn, bool allowed)
        => Assert.Equal(allowed, Check(Workflow(runsOn, triggers: BooleanInput)).Count == 0);

    const string BooleanInput = "on: { push: {}, pull_request: {}, workflow_dispatch: { inputs: { use_ab_ci: { type: boolean, default: false } } } }";

    // B421 P3: use_ab_ci must be a boolean input. As a string, 'false' is non-empty and so true in an expression: a run by
    // hand that says no would still take the pool. Undeclared, it is always empty, and the alternative is a typo.
    [Theory]
    [InlineData(BooleanInput, true)]
    [InlineData("on: { push: {}, workflow_dispatch: { inputs: { use_ab_ci: { type: string } } } }", false)]
    [InlineData("on: { push: {}, workflow_dispatch: { inputs: { use_ab_ci: { default: false } } } }", false)]
    [InlineData("on: { push: {}, workflow_dispatch: {} }", false)]
    [InlineData("on: [push, pull_request]", false)]
    public void Use_ab_ci_must_be_a_boolean_workflow_dispatch_input(string triggers, bool allowed)
        => Assert.Equal(allowed, Check(Workflow("${{ (" + Guard + " || " + Dispatch + ") && 'ab-ci' || 'windows-latest' }}", triggers: triggers)).Count == 0);

    // The named key's chain: ci.yml product's matrix and plan's product-os binding are pinned by CiPlan; the binding's
    // literals are CiPlan.ProductRunners; the native producer is pinned by ProductOsPin. All of it must be hosted.
    [Fact]
    public void The_product_os_values_are_the_hosted_allowlist()
    {
        string[] allowlist = ["ubuntu-latest", "windows-latest", "windows-11-arm"];
        Assert.Equal(allowlist, RunnerRouting.ProductRunners);
        var ciPlan = (string[])typeof(RunnerRouting).Assembly.GetType("AgentBridge.Quality.CiPlan")!
            .GetField("ProductRunners", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.Equal(allowlist, ciPlan);

        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        Assert.Empty(RunnerRouting.ProductOsProblems(root));
        // Every write of product-os is pinned by ProductOsPinTests (the parser, not the text).
    }

    // R8b P2: include in any other spelling, or a YAML merge key (<<) in a job, its matrix or a row, can carry an ab-ci row
    // this check would otherwise not read: each fails closed.
    [Theory]
    [InlineData("{ os: [ubuntu-latest], Include: [{ os: ab-ci }] }")]
    [InlineData("{ os: [ubuntu-latest], INCLUDE: [{ os: ab-ci }] }")]
    [InlineData("{ os: [ubuntu-latest], include: [{ <<: *row }] }")]
    [InlineData("{ os: [ubuntu-latest], <<: *rows }")]
    public void Include_in_another_spelling_or_through_a_merge_key_fails_closed(string matrix) => Assert.NotEmpty(Check($$$"""
        name: ci
        on: [push]
        jobs:
          anchors:
            runs-on: ubuntu-latest
            strategy: { matrix: { a: [&row { os: ab-ci }], b: [&rows { include: [{ os: ab-ci }] }] } }
            steps:
              - run: echo hi
          product:
            strategy: { matrix: {{{matrix}}} }
            runs-on: ${{ matrix.os }}
            steps:
              - run: echo hi
        """));

    // R8c (#4306 P3-1): a merge key at the root or under jobs: brings in jobs this check never reads.
    [Theory]
    [InlineData("<<: *base\nname: ci\non: [push]\njobs:\n  product:\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo hi\n")]
    [InlineData("name: ci\non: [push]\njobs:\n  <<: *base\n  product:\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo hi\n")]
    public void A_merge_key_at_the_root_or_under_jobs_fails_closed(string rest)
        => Assert.NotEmpty(Check("x-base: &base { ab: { runs-on: ab-ci, steps: [{ run: echo hi }] } }\n" + rest.Replace("\\n", "\n")));
    // R4zzB858 P3: an include row's own merge-key check, apart from the job's: the matrix itself is not hosted.
    [Fact]
    public void An_include_row_with_a_merge_key_makes_the_matrix_not_hosted() => Assert.Contains(Check($$$"""
        name: ci
        on: [push]
        jobs:
          anchors: { runs-on: ubuntu-latest, strategy: { matrix: { a: [&row { os: windows-latest }] } }, steps: [{ run: echo hi }] }
          product: { strategy: { matrix: { os: [ubuntu-latest], include: [{ <<: *row }] } }, runs-on: "${{ matrix.os }}", steps: [{ run: echo hi }] }
        """), p => p.Contains("matrix.os is reached without it", StringComparison.Ordinal));
    [Fact]
    public void A_job_that_takes_its_runner_through_a_merge_key_fails_closed() => Assert.NotEmpty(Check("""
        name: ci
        on: [push]
        jobs:
          anchors:
            runs-on: ubuntu-latest
            strategy: { matrix: { a: [&base { runs-on: ab-ci }] } }
            steps:
              - run: echo hi
          product:
            <<: *base
            steps:
              - run: echo hi
        """));
}
