namespace AgentBridge.Quality.Tests;

/// <summary>
/// The two lanes (S2, #4104): ci.yml is the FAST lane, full.yml the FULL lane that never gates a merge. A suite says which in
/// <c>lane</c> (fast when absent), and the validators read both workflows.
/// </summary>
public class LaneTests
{
    static string Suite(string id, string where, string? lane = null) => $"""
          - id: {id}
            validation_plan: native
            kind: ui
            ring: 1
            select: always
            platforms: [browser]
            runner: hosted
            command: see the workflow
            where: {where}
            status: exists
        {(lane is null ? "" : "    lane: " + lane)}
        """ + "\n";

    static Catalog Catalog(params string[] suites) => AgentBridge.Quality.Catalog.Parse("suites:\n" + string.Concat(suites));

    static IEnumerable<string> Lane(Catalog catalog) => catalog.Validate(_ => 1).Where(p => p.Kind == "lane").Select(p => p.Message);

    [Fact]
    public void A_suite_without_a_lane_is_fast_and_an_unknown_lane_is_reported()
    {
        var catalog = Catalog(Suite("a", "ci.yml light"), Suite("b", "ci.yml light", "fast"), Suite("c", "ci.yml light", "slow"));

        Assert.Equal(["fast", "fast", "slow"], catalog.Suites.Select(s => s.Lane ?? "fast"));
        Assert.Equal(["suite c has lane 'slow', not one of fast, full, so it counts as fast"], Lane(catalog));
    }

    [Fact]
    public void A_full_suite_runs_in_full_yml_only_and_a_fast_suite_never_does()
    {
        var catalog = Catalog(
            Suite("full-ok", "full.yml spikes, full.yml pwa-ui", "full"),
            Suite("full-in-ci", "ci.yml spikes", "full"),
            Suite("full-both", "ci.yml light, full.yml app-pack", "full"),
            Suite("full-nowhere", "perf.yml perf", "full"),
            Suite("fast-in-full", "full.yml app-pack"),
            Suite("fast-ok", "ci.yml light"),
            Suite("fast-other", "perf.yml perf", "fast"));

        Assert.Equal([
            "suite full-in-ci is lane full, but its where names ci.yml: the FULL lane's jobs are full.yml's",
            "suite full-both is lane full, but its where names ci.yml: the FULL lane's jobs are full.yml's",
            "suite full-nowhere is lane full, but its where names no full.yml job",
            "suite fast-in-full is lane fast (the default), but its where names full.yml: mark it lane: full",
        ], Lane(catalog));
    }

    // A full.yml that is as it should be, and one defect at a time.
    const string GoodRaw = """
        name: Full
        on:
          push:
            branches: [main]
          schedule:
            - cron: '17 * * * *'
          workflow_dispatch:
        jobs:
          trigger:
            runs-on: ubuntu-latest
            outputs:
              ok: ${{ github.event_name == 'workflow_dispatch' || (github.event_name == 'push' && github.ref == 'refs/heads/main' && steps.commit.outputs.tested != '') }}
            steps: [{ run: echo }]
          spikes:
            needs: trigger
            if: needs.trigger.outputs.ok == 'true'
            runs-on: ubuntu-latest
            steps:
              - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                with:
                  ref: ${{ needs.trigger.outputs.tested }}
                  persist-credentials: false
          app-pack:
            needs: trigger
            if: needs.trigger.outputs.ok == 'true'
            runs-on: windows-latest
            steps:
              - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                with:
                  ref: ${{ needs.trigger.outputs.tested }}
                  persist-credentials: false
          full-gate:
            needs: [trigger, spikes, app-pack]
            if: always()
            runs-on: ubuntu-latest
            steps:
              - env:
                  NEEDS: ${{ toJSON(needs) }}
                run: echo "$NEEDS"
        """;

    // A raw string takes the file's line endings, and these tests edit it by its LF text: a Windows checkout has CRLF.
    static readonly string Good = GoodRaw.ReplaceLineEndings("\n");

    static IEnumerable<string> FullLane(string yaml) =>
        AgentBridge.Quality.FullLane.Check(Catalog(Suite("a", "full.yml spikes, full.yml app-pack, full.yml full-gate", "full")), yaml).Select(p => $"{p.Kind}: {p.Message}");

    [Fact]
    public void A_full_workflow_with_its_gate_and_no_merge_trigger_passes()
    {
        Assert.Empty(FullLane(Good));
    }

    [Theory]
    [InlineData("  workflow_dispatch:\n", "  workflow_dispatch:\n  pull_request:\n", "pull_request")]
    [InlineData("  workflow_dispatch:\n", "  workflow_dispatch:\n  workflow_run:\n    workflows: [CI]\n", "workflow_run")]
    [InlineData("  workflow_dispatch:\n", "  workflow_dispatch:\n  merge_group:\n", "merge_group")]
    [InlineData("  workflow_dispatch:\n", "  workflow_dispatch:\n  pull_request_target:\n", "pull_request_target")]
    public void A_full_workflow_that_can_run_for_a_pull_request_or_after_ci_is_refused_since_it_runs_beside_main_pushes_and_never_gates_a_merge(string from, string to, string trigger)
    {
        var problems = FullLane(Good.Replace(from, to));

        Assert.Equal([$"full-lane: full.yml triggers on {trigger}, but the FULL lane runs only on push, schedule and workflow_dispatch"], problems);
    }

    // A push runs it beside main's FAST run (owner ruling A, Dec 13), so only main's.
    [Theory]
    [InlineData("    branches: [main]\n", "    branches: [main, release]\n")]
    [InlineData("    branches: [main]\n", "    branches: ['**']\n")]
    [InlineData("    branches: [main]\n", "    branches: [main]\n    paths: [pwa/**]\n")]
    [InlineData("  push:\n    branches: [main]\n", "  push:\n")]
    public void A_full_workflow_pushed_from_anything_but_main_is_refused(string from, string to)
    {
        Assert.Equal(["full-lane: full.yml's push trigger must be exactly branches: [main]"], FullLane(Good.Replace(from, to)));
    }

    [Fact]
    public void The_gate_must_exist_need_every_other_job_run_always_and_read_the_needs()
    {
        Assert.Equal(["full-lane: full.yml has no full-gate job"],
            FullLane(Good.Replace("full-gate:", "the-gate:")).Where(p => p.Contains("no full-gate job", StringComparison.Ordinal)));
        Assert.Equal(["full-lane: full.yml full-gate doesn't need app-pack"],
            FullLane(Good.Replace("needs: [trigger, spikes, app-pack]", "needs: [trigger, spikes]")));
        Assert.Equal(["full-lane: full.yml full-gate's if: isn't always(), so a failed or skipped job would skip the gate instead of failing it"],
            FullLane(Good.Replace("if: always()", "if: success()")));
        Assert.Equal(["full-lane: full.yml full-gate reads no toJSON(needs), so it cannot tell a skipped job from a passed one"],
            FullLane(Good.Replace("${{ toJSON(needs) }}", "x")));
    }

    // The trigger always runs, so full-gate always has its answer to read and says why there was nothing to test.
    [Fact]
    public void The_trigger_always_runs()
    {
        Assert.Equal(["full-lane: full.yml's trigger has if: github.event_name == 'push'; it must always run, so full-gate can say why there was nothing to test"],
            FullLane(Good.Replace("  trigger:\n", "  trigger:\n    if: github.event_name == 'push'\n")));
        Assert.Equal(["full-lane: full.yml full-gate's if: isn't always(), so a failed or skipped job would skip the gate instead of failing it"],
            FullLane(Good.Replace("if: always()", "if: always() && needs.trigger.result != 'skipped'")));
    }

    // The one exception (#7477): the gate stands aside only for a trigger cancelled after it named the newer tip, never for a looser form.
    [Theory]
    [InlineData("always() && !(needs.trigger.result == 'cancelled' && needs.trigger.outputs.superseded != '')", true)]
    [InlineData("${{ always() && !(needs.trigger.result == 'cancelled' &&  needs.trigger.outputs.superseded != '') }}", true)]
    [InlineData("always() && needs.trigger.outputs.superseded == ''", false)]
    [InlineData("always() && needs.trigger.result != 'cancelled'", false)]
    [InlineData("always() && !(needs.trigger.result == 'cancelled' || needs.trigger.outputs.superseded != '')", false)]
    public void The_gate_stands_aside_only_for_a_trigger_cancelled_after_naming_the_newer_tip(string condition, bool accepted)
    {
        var problems = FullLane(Good.Replace("if: always()", $"if: \"{condition}\""));
        if (accepted) Assert.Empty(problems);
        else Assert.Equal(["full-lane: full.yml full-gate's if: isn't always(), so a failed or skipped job would skip the gate instead of failing it"], problems);
    }

    // The commit under test: the jobs run only for a run by hand or a push to main whose FAST run the trigger found, and check out the commit it verified.
    [Theory]
    [InlineData("github.event_name == 'push' && ", "event_name == 'push'")]
    [InlineData(" && github.ref == 'refs/heads/main'", "ref == 'refs/heads/main'")]
    [InlineData(" && steps.commit.outputs.tested != ''", "tested != ''")]
    public void The_trigger_job_must_test_the_event_the_branch_and_the_commit_it_found(string drop, string named)
    {
        var problems = FullLane(Good.Replace(drop, ""));

        var problem = Assert.Single(problems);
        Assert.StartsWith("full-lane: full.yml's trigger ok output doesn't test ", problem);
        Assert.Contains(named, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_workflow_without_a_trigger_job_or_whose_ok_has_no_run_by_hand_branch_is_refused()
    {
        Assert.Equal(["full-lane: full.yml has no trigger job, the one that says whether there is a push to main or a run by hand to test"],
            FullLane(Good.Replace("  trigger:", "  other:")).Where(p => p.Contains("no trigger job", StringComparison.Ordinal)));
        Assert.Single(FullLane(Good.Replace("github.event_name == 'workflow_dispatch' || ", "")));
    }

    [Fact]
    public void Every_job_but_the_trigger_and_the_gate_must_need_the_trigger_and_run_only_when_it_says_ok()
    {
        Assert.Equal(["full-lane: full.yml job spikes doesn't need trigger"],
            FullLane(ReplaceNth(Good, "needs: trigger", "needs: app-pack", 1)));
        Assert.Equal(["full-lane: full.yml job app-pack's if: isn't needs.trigger.outputs.ok == 'true', so it could run when the trigger said no"],
            FullLane(ReplaceNth(Good, "if: needs.trigger.outputs.ok == 'true'", "if: always()", 2)));
    }

    [Theory]
    [InlineData("ref: ${{ needs.trigger.outputs.tested }}", "# no ref", "has no ref")]
    [InlineData("ref: ${{ needs.trigger.outputs.tested }}", "ref: ${{ github.sha }}", "checks out ")]
    [InlineData("ref: ${{ needs.trigger.outputs.tested }}", "ref: main", "checks out ")]
    [InlineData("persist-credentials: false", "persist-credentials: true", "persist-credentials")]
    public void A_checkout_must_be_the_commit_the_run_tested_and_keep_no_credentials(string from, string to, string named)
    {
        var problems = FullLane(ReplaceNth(Good, from, to, 1));

        var problem = Assert.Single(problems);
        Assert.Contains(named, problem, StringComparison.Ordinal);
    }

    // The nth occurrence only, so a sample edit does not depend on its indentation.
    static string ReplaceNth(string text, string from, string to, int n)
    {
        var at = -1;
        for (var i = 0; i < n; i++)
            at = text.IndexOf(from, at + 1, StringComparison.Ordinal);
        return at < 0 ? throw new InvalidOperationException($"occurrence {n} of '{from}' is not in the sample") : text[..at] + to + text[(at + from.Length)..];
    }
    [Fact]
    public void A_full_workflow_with_no_jobs_is_refused()
    {
        Assert.Equal(["full-lane: full.yml has no jobs"], FullLane("name: Full\non: workflow_dispatch\n"));
    }

    [Fact]
    public void Completeness_reads_full_yml_too_so_a_job_no_suite_names_and_a_full_job_missing_from_it_are_reported()
    {
        var catalog = Catalog(Suite("a", "full.yml spikes, full.yml app-pack, full.yml full-gate", "full"));
        var inputs = (string yaml, IReadOnlyList<string> jobs) => new Completeness.Inputs(
            [], new Dictionary<string, IReadOnlyList<string>> { ["full.yml"] = jobs }, [], FullWorkflow: yaml);
        var graph = new ProjectGraph([]);

        var clean = Completeness.Check(catalog, graph, inputs(Good, ["spikes", "app-pack", "full-gate"]))
            .Where(p => p.Kind is "workflow-job" or "full-lane" or "lane").Select(p => p.Message);
        var stray = Completeness.Check(catalog, graph, inputs(Good, ["spikes", "app-pack", "full-gate", "extra"]))
            .Where(p => p.Kind is "workflow-job" or "full-lane" or "lane").Select(p => p.Message);
        var missing = Completeness.Check(catalog, graph, inputs(Good, ["spikes", "full-gate"]))
            .Where(p => p.Kind is "workflow-job" or "full-lane" or "lane").Select(p => p.Message);

        Assert.Empty(clean);
        Assert.Equal(["full.yml job extra isn't named in any suite's where:"], stray);
        Assert.Equal(["suite a says it runs in full.yml job app-pack, which doesn't exist"], missing);
    }
}
