namespace AgentBridge.Quality.Tests;

public class CiPlanTests
{
    // ci.yml's wiring to the plan as the repository has it, cut down to two gated jobs.
    const string Wired = """
        concurrency:
          group: ${{ format('{0}-{1}', github.workflow, github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && (inputs.critical-release || inputs.release == 'dev' || inputs.release == 'train') && 'release' || github.ref == 'refs/heads/main' && github.event_name == 'push' && github.run_attempt == '1' && (vars.AB_CI_MAIN_LANES == '2' && ((endsWith(github.run_number, '1') || endsWith(github.run_number, '3') || endsWith(github.run_number, '5') || endsWith(github.run_number, '7') || endsWith(github.run_number, '9')) && 'main-b' || 'main-a') || vars.AB_CI_MAIN_LANES == '3' && ((endsWith(github.run_number, '0') || endsWith(github.run_number, '1') || endsWith(github.run_number, '2') || endsWith(github.run_number, '3')) && 'main-a' || (endsWith(github.run_number, '4') || endsWith(github.run_number, '5') || endsWith(github.run_number, '6')) && 'main-b' || 'main-c')) || github.run_id) }}
          cancel-in-progress: ${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}
        jobs:
          plan:
            outputs:
              whole-ring: ${{ steps.whole-ring.outputs.whole-ring }}
              release-skip: ${{ vars.AB_CI_RELEASE_SKIP == 'true' && steps.release-evidence.outputs.release-skip || '[]' }}
              suites: ${{ steps.select.outputs.suites }}
              product-os: ${{ steps.whole-ring.outputs.whole-ring == 'true' && (contains(fromJSON(vars.AB_CI_RELEASE_SKIP == 'true' && steps.release-evidence.outputs.release-skip || '[]'), 'product-x64') && (inputs.release == 'train' && '[]' || '["windows-11-arm"]') || (github.event_name == 'pull_request' || github.event_name == 'push' || github.event_name == 'workflow_dispatch' && inputs.release == 'train') && '["ubuntu-latest","windows-latest"]' || '["ubuntu-latest","windows-latest","windows-11-arm"]') || steps.select.outputs.product-os }}
              product: ${{ steps.select.outputs.product }}
              ha-integration: ${{ steps.select.outputs.ha-integration }}
              app: ${{ steps.select.outputs.app }}
            steps:
              - id: whole-ring
              - id: select
                env:
                  JOBS: product ha-integration app
          product:
            needs: plan
            if: (needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.product == 'true') && needs.plan.outputs.product-os != '[]'
            strategy:
              matrix:
                os: ${{ fromJSON(needs.plan.outputs.product-os) }}
            runs-on: ${{ matrix.os }}
            env:
              SUITES: ${{ needs.plan.outputs.suites }}
              WHOLE_RING: ${{ needs.plan.outputs.whole-ring }}
            steps:
              - name: The NativeAOT transport
                if: runner.os == 'Windows' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))
          ha-integration:
            needs: plan
            if: needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration == 'true'
          app:
            needs: plan
            if: needs.plan.outputs.app == 'true'
          relay-image-sarif:
            needs: product
          quality-gate:
            needs: [plan, product, ha-integration, app]
            if: always()
            outputs:
              app: ${{ needs.app.result }}
          publish-gate:
            needs: [quality-gate]
            if: >-
              !cancelled() && github.event_name == 'push'
              && needs.quality-gate.result == 'success' && needs.quality-gate.outputs.app == 'success'
        """;

    const string StepIf = "runner.os == 'Windows' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))";
    const string StepProblem = "ci.yml job product step \"The NativeAOT transport\" must run in the whole ring whatever the plan selected: " +
        "its if: must be [runner.os == 'Windows|Linux|macOS' && ][!cancelled() && ](env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), '...') || ...)";

    static IEnumerable<string> Check(string yaml) => CiPlan.Check(Fixture.Catalog(), yaml).Select(p => p.Message);

    // Every main push runs at once, never replaced or cancelled (owner P0, Dec 12: main pushes waited
    // 18 minutes for the previous run); a pull request's newer push cancels its older run.
    [Theory]
    [InlineData("|| github.run_id)", "|| 'ci-main')", false)]
    [InlineData("|| github.run_id)", "|| github.sha)", false)]
    [InlineData("format('{0}-{1}', github.workflow,", "github.event_name == 'push' && 'ci-main' || format('{0}-{1}', github.workflow,", false)]
    [InlineData("cancel-in-progress: ${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}", "cancel-in-progress: true", false)]
    [InlineData("cancel-in-progress: ${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}", "cancel-in-progress: false", false)]
    [InlineData("concurrency:", "x-concurrency:", false)]
    [InlineData("format('{0}-{1}', github.workflow,", "format('{0}-{1}',   github.workflow,", true)]
    public void Ci_concurrency_gives_every_main_push_its_own_run_and_never_cancels_it(string from, string to, bool fine)
    {
        Assert.Contains(from, Wired, StringComparison.Ordinal);
        var problems = Check(Wired.Replace(from, to, StringComparison.Ordinal));
        string[] expected = fine ? [] : [
            "ci.yml's concurrency isn't group ${{ format('{0}-{1}', github.workflow, github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && (inputs.critical-release || inputs.release == 'dev' || inputs.release == 'train') && 'release' || github.ref == 'refs/heads/main' && github.event_name == 'push' && github.run_attempt == '1' && (vars.AB_CI_MAIN_LANES == '2' && ((endsWith(github.run_number, '1') || endsWith(github.run_number, '3') || endsWith(github.run_number, '5') || endsWith(github.run_number, '7') || endsWith(github.run_number, '9')) && 'main-b' || 'main-a') || vars.AB_CI_MAIN_LANES == '3' && ((endsWith(github.run_number, '0') || endsWith(github.run_number, '1') || endsWith(github.run_number, '2') || endsWith(github.run_number, '3')) && 'main-a' || (endsWith(github.run_number, '4') || endsWith(github.run_number, '5') || endsWith(github.run_number, '6')) && 'main-b' || 'main-c')) || github.run_id) }}"
            + " with cancel-in-progress ${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}"];

        Assert.Equal(expected, problems);
    }

    [Fact]
    public void The_wired_fixture_has_no_problems_so_each_test_below_shows_one_drift()
    {
        Assert.Empty(Check(Wired));
        Assert.Empty(Check(Wired.Replace(StepIf, "${{ !cancelled() && ( env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'protocol') || contains(fromJSON(env.SUITES), 'transport') ) }}")));
    }

    [Fact]
    public void A_step_that_tests_for_a_suite_the_catalog_lacks_is_reported()
    {
        var problems = Check(Wired.Replace("'transport'", "'transport-aot'"));

        Assert.Equal(["ci.yml job product step \"The NativeAOT transport\" runs when suite transport-aot is selected, but the catalog has no such suite"], problems);
    }

    [Fact]
    public void A_step_that_tests_for_a_suite_running_in_another_job_is_reported()
    {
        var problems = Check(Wired.Replace("'transport'", "'ha-integration'"));

        Assert.Equal(["ci.yml job product step \"The NativeAOT transport\" runs when suite ha-integration is selected, but that suite's where: doesn't name ci.yml product"], problems);
    }

    [Fact]
    public void A_step_whose_suite_names_only_the_workflow_file_is_reported_since_the_plan_gates_jobs_by_name()
    {
        var catalog = Fixture.Catalog();
        catalog.Suites.Single(s => s.Id == "transport").Where = "ci.yml";

        var problems = CiPlan.Check(catalog, Wired).Select(p => p.Message);

        Assert.Equal(["ci.yml job product step \"The NativeAOT transport\" runs when suite transport is selected, but that suite's where: doesn't name ci.yml product"], problems);
    }

    [Theory]
    [InlineData("runner.os == 'Windows' && contains(fromJSON(env.SUITES), 'transport')")]
    // Actions reads function and context names in any case; the check holds them to one spelling.
    [InlineData("runner.os == 'Windows' && contains(fromJson(env.SUITES), 'transport')")]
    [InlineData("runner.os == 'Windows' && (env.WHOLE_RING == 'true' || contains(fromJSON(ENV.suites), 'transport'))")]
    // A bypass that's there but can't bypass: the whole ring would still skip it unless protocol is selected.
    [InlineData("runner.os == 'Windows' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport')) && contains(fromJSON(env.SUITES), 'protocol')")]
    [InlineData("runner.os == 'Windows' && (github.event_name != 'pull_request' || contains(fromJSON(env.SUITES), 'transport'))")]
    [InlineData("runner.os == 'Windows' && env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport')")]
    // The old main bypass: every push to main would run the step again, whatever its plan selected.
    [InlineData("runner.os == 'Windows' && (github.event_name != 'pull_request' || env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))")]
    // Guards that hold nowhere: two OSes, or one no runner has.
    [InlineData("runner.os == 'Windows' && runner.os == 'Linux' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))")]
    [InlineData("runner.os == 'Windwos' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))")]
    // The plan's suites read straight from needs, not through env.SUITES.
    [InlineData("runner.os == 'Windows' && github.event_name == 'pull_request' && contains(fromJSON(needs.plan.outputs.suites), 'transport')")]
    public void A_suite_gated_step_the_whole_ring_could_skip_or_main_would_always_run_is_reported(string condition)
    {
        Assert.Equal([StepProblem], Check(Wired.Replace(StepIf, condition)));
    }

    [Fact]
    public void A_job_with_suite_gated_steps_must_be_handed_the_plans_whole_ring_output()
    {
        var problems = Check(Wired.Replace("WHOLE_RING: ${{ needs.plan.outputs.whole-ring }}", "WHOLE_RING: ${{ needs.plan.outputs.whole_ring }}"));

        Assert.Equal(["ci.yml job product has steps that run when a suite is selected, but its env WHOLE_RING isn't ${{ needs.plan.outputs.whole-ring }}"], problems);
    }

    [Fact]
    public void The_plans_suites_reach_steps_only_as_SUITES_bound_to_the_plan()
    {
        Assert.Equal(["ci.yml job product has steps that run when a suite is selected, but its env SUITES isn't ${{ needs.plan.outputs.suites }}"],
            Check(Wired.Replace("SUITES: ${{ needs.plan.outputs.suites }}", "SUITES: '[]'")));
        // The plan's own output must come from the selection, or every selective PR skips the steps.
        Assert.Equal(["ci.yml plan's output suites is ${{ steps.select.outputs.test-projects }}, not ${{ steps.select.outputs.suites }}"],
            Check(Wired.Replace("suites: ${{ steps.select.outputs.suites }}", "suites: ${{ steps.select.outputs.test-projects }}")));
        Assert.Equal(["ci.yml plan has no output suites"],
            Check(Wired.Replace("suites: ${{ steps.select.outputs.suites }}", "")));
        // A step's own env would win over its job's.
        Assert.Equal(["ci.yml job product step \"The NativeAOT transport\" env sets SUITES, which only a job's env may set, as SUITES, from the plan"],
            Check(Wired.Replace("contains(fromJSON(env.SUITES), 'transport'))\n", "contains(fromJSON(env.SUITES), 'transport'))\n        env:\n          SUITES: '[]'\n")
                .Replace("contains(fromJSON(env.SUITES), 'transport'))\r\n", "contains(fromJSON(env.SUITES), 'transport'))\r\n        env:\r\n          SUITES: '[]'\r\n")));
        // An alias would let a step test the suites without the step checks seeing it.
        Assert.Equal(["ci.yml job product env PICKED reads the plan's suites, which steps may read only as SUITES"],
            Check(Wired.Replace("SUITES: ${{ needs.plan.outputs.suites }}", "SUITES: ${{ needs.plan.outputs.suites }}\n      PICKED: ${{ needs['plan'].outputs.suites }}")));
    }

    [Fact]
    public void A_gated_job_the_plans_jobs_list_leaves_out_is_reported_and_so_is_a_listed_job_nothing_gates()
    {
        Assert.Equal(
            ["ci.yml job ha-integration is gated on the plan, but the plan's JOBS doesn't list it, so it would never run on a pull request"],
            Check(Wired.Replace("JOBS: product ha-integration", "JOBS: product")));
        Assert.Equal(
            ["ci.yml plan's JOBS lists spikes, but no job of that name is gated on it"],
            Check(Wired.Replace("JOBS: product ha-integration", "JOBS: product ha-integration spikes")));
    }

    [Fact]
    public void A_gated_output_that_is_missing_or_bound_to_another_value_is_reported()
    {
        Assert.Equal(["ci.yml plan has no output ha-integration"],
            Check(Wired.Replace("ha-integration: ${{ steps.select.outputs.ha-integration }}", "")));
        // A typo exports an empty value, which the job and quality-gate would both read as not selected.
        Assert.Equal(["ci.yml plan's output ha-integration is ${{ steps.select.outputs.ha-integraton }}, not ${{ steps.select.outputs.ha-integration }}"],
            Check(Wired.Replace("${{ steps.select.outputs.ha-integration }}", "${{ steps.select.outputs.ha-integraton }}")));
        Assert.Equal(["ci.yml plan's output whole-ring is ${{ steps.select.outputs.whole-ring }}, not ${{ steps.whole-ring.outputs.whole-ring }}"],
            Check(Wired.Replace("${{ steps.whole-ring.outputs.whole-ring }}", "${{ steps.select.outputs.whole-ring }}")));
    }

    [Theory]
    // Gated on another job's output: quality-gate couldn't tell whether it had to run.
    [InlineData("needs.plan.outputs.ha-integration == 'true'", "needs.plan.outputs.product == 'true'")]
    // Skipped on a whole-ring run.
    [InlineData("needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration", "needs.plan.outputs.ha-integration")]
    // The old main bypass: every push to main would run the job again, whatever its plan selected.
    [InlineData("if: needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration", "if: github.event_name != 'pull_request' || needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration")]
    [InlineData("|| needs.plan.outputs.ha-integration == 'true'", "|| needs.plan.outputs.ha-integration == 'true' && needs.plan.outputs.product == 'true'")]
    // A bare read, or the index syntax, without the comparison the gate shape has.
    [InlineData("|| needs.plan.outputs.ha-integration == 'true'", "|| needs.plan.outputs.ha-integration")]
    [InlineData("|| needs.plan.outputs.ha-integration == 'true'", "|| needs['plan'].outputs['ha-integration'] == 'true'")]
    public void A_gated_job_whose_if_isnt_exactly_the_gate_shape_is_reported(string from, string to)
    {
        var problems = Check(Wired.Replace(from, to));

        Assert.Equal(["ci.yml job ha-integration is gated on the plan, but its if: isn't exactly: needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration == 'true'"], problems);
    }

    [Fact]
    public void A_job_reading_the_plan_bare_is_still_held_to_the_plans_jobs_and_outputs()
    {
        var problems = Check(Wired
            .Replace("|| needs.plan.outputs.ha-integration == 'true'", "|| needs.plan.outputs.ha-integration")
            .Replace("JOBS: product ha-integration", "JOBS: product")
            .Replace("ha-integration: ${{ steps.select.outputs.ha-integration }}", ""));

        Assert.Equal([
            "ci.yml job ha-integration is gated on the plan, but its if: isn't exactly: needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration == 'true'",
            "ci.yml job ha-integration is gated on the plan, but the plan's JOBS doesn't list it, so it would never run on a pull request",
            "ci.yml plan has no output ha-integration",
        ], problems);
    }

    [Fact]
    public void A_check_job_missing_from_the_gate_is_reported_whether_or_not_it_reads_the_plan()
    {
        const string Problem = " isn't in quality-gate's needs, so its result wouldn't count (only attest, publish, publish-gate, relay-image-sarif, ring-drift, sign may stay out)";

        Assert.Equal(["ci.yml job ha-integration" + Problem], Check(Wired.Replace("needs: [plan, product, ha-integration, app]", "needs: [plan, product, app]")));
        Assert.Equal(["ci.yml job lint" + Problem], Check(Wired.Replace("  quality-gate:", "  lint:\n    runs-on: ubuntu-latest\n  quality-gate:")));
        // Downstream of the gate, it could fail after the gate passed.
        Assert.Equal(["ci.yml job lint" + Problem], Check(Wired.Replace("  quality-gate:", "  lint:\n    needs: quality-gate\n  quality-gate:")));
    }

    [Theory]
    [InlineData("needs: [quality-gate]", "needs: [plan, product, ha-integration]", "ci.yml delivery job publish-gate must need exactly [quality-gate]")]
    [InlineData("&& needs.quality-gate.result == 'success'", "&& needs.product.result == 'success'", "ci.yml publish-gate's if: doesn't require needs.quality-gate.result == 'success' (as one of its top-level && conditions, with no || and no ${{ }} inside)")]
    [InlineData("&& needs.quality-gate.result == 'success'", "&& needs.quality-gate.result == 'success' || always()", "ci.yml publish-gate's if: doesn't require needs.quality-gate.result == 'success' (as one of its top-level && conditions, with no || and no ${{ }} inside)")]
    // Inside a negation it's always true, not required.
    [InlineData("&& needs.quality-gate.result == 'success'", "&& !(false && needs.quality-gate.result == 'success' && false)", "ci.yml publish-gate's if: doesn't require needs.quality-gate.result == 'success' (as one of its top-level && conditions, with no || and no ${{ }} inside)")]
    public void A_publish_gate_that_doesnt_stand_on_quality_gate_is_reported(string from, string to, string problem)
    {
        Assert.Equal([problem], Check(Wired.Replace(from, to)));
    }

    // On main the app job runs only when selected; a run that skipped it must publish nothing.
    [Theory]
    [InlineData(" && needs.quality-gate.outputs.app == 'success'", "", "ci.yml publish-gate's if: doesn't require needs.quality-gate.outputs.app == 'success' (as one of its top-level && conditions), so a run that skipped the app would publish")]
    [InlineData("needs.quality-gate.outputs.app == 'success'", "needs.quality-gate.outputs.app != 'failure'", "ci.yml publish-gate's if: doesn't require needs.quality-gate.outputs.app == 'success' (as one of its top-level && conditions), so a run that skipped the app would publish")]
    [InlineData("needs.quality-gate.outputs.app == 'success'", "!(false && needs.quality-gate.outputs.app == 'success' && false)", "ci.yml publish-gate's if: doesn't require needs.quality-gate.outputs.app == 'success' (as one of its top-level && conditions), so a run that skipped the app would publish")]
    [InlineData("app: ${{ needs.app.result }}", "app: success", "ci.yml quality-gate's output app isn't exactly ${{ needs.app.result }} (or ${{ steps.app.outputs.result }} with a step id app), so publish-gate can't tell this run built the app")]
    [InlineData("app: ${{ needs.app.result }}", "apps: ${{ needs.app.result }}", "ci.yml quality-gate's output app isn't exactly ${{ needs.app.result }} (or ${{ steps.app.outputs.result }} with a step id app), so publish-gate can't tell this run built the app")]
    [InlineData("app: ${{ needs.app.result }}", "app: ${{ steps.app.outputs.result }}", "ci.yml quality-gate's output app isn't exactly ${{ needs.app.result }} (or ${{ steps.app.outputs.result }} with a step id app), so publish-gate can't tell this run built the app")]
    public void A_publish_gate_that_would_publish_a_run_that_skipped_the_app_is_reported(string from, string to, string problem)
    {
        Assert.Equal([problem], Check(Wired.Replace(from, to)));
    }

    // The waiver-adjusted app output (#2454): accepted only when the step it reads computes the app's own
    // result from the waiver-adjusted needs, so it can't be pointed at something else.
    const string AppStepProblem = "ci.yml quality-gate's output app isn't exactly ${{ needs.app.result }} (or ${{ steps.app.outputs.result }} with a step id app), so publish-gate can't tell this run built the app";

    // Line endings normalized first: a default Windows checkout has CRLF in the fixture above.
    static string WithAppStep(string needs, string run) => Wired.ReplaceLineEndings("\n").Replace("      app: ${{ needs.app.result }}\n",
        "      app: ${{ steps.app.outputs.result }}\n    steps:\n      - id: app\n        env:\n          NEEDS: " + needs + "\n        run: " + run + "\n");

    // ci.yml's app step, as YAML: pwsh, which main's Windows pool and a hosted Ubuntu runner both have.
    const string AppRun = "'\"result=$((ConvertFrom-Json $env:NEEDS -AsHashtable).app.result ?? ''null'')\" | Add-Content $env:GITHUB_OUTPUT'";

    [Fact]
    public void The_waiver_adjusted_app_output_is_accepted_when_its_step_reads_the_apps_result_from_the_waiver_needs()
    {
        Assert.Empty(Check(WithAppStep("${{ steps.waiver.outputs.needs || toJSON(needs) }}", AppRun)));
    }

    [Theory]
    [InlineData("${{ toJSON(needs) }}", AppRun)]
    [InlineData("${{ steps.waiver.outputs.needs || toJSON(needs) }}", "echo \"result=success\" >> \"$GITHUB_OUTPUT\"")]
    [InlineData("${{ steps.waiver.outputs.needs || toJSON(needs) }}", "'\"result=$((ConvertFrom-Json $env:NEEDS -AsHashtable).light.result ?? ''null'')\" | Add-Content $env:GITHUB_OUTPUT'")]
    // The jq form the gate had before: jq isn't on main's Windows pool, where quality-gate runs for a push to main.
    [InlineData("${{ steps.waiver.outputs.needs || toJSON(needs) }}", "echo \"result=$(echo \"$NEEDS\" | jq -r '.app.result')\" >> \"$GITHUB_OUTPUT\"")]
    // A comment in the run script that merely mentions the expression is not the command (YAML comments never reach the scalar).
    [InlineData("${{ steps.waiver.outputs.needs || toJSON(needs) }}", "|\n          # (ConvertFrom-Json $env:NEEDS -AsHashtable).app.result\n          \"result=success\" | Add-Content $env:GITHUB_OUTPUT")]
    public void The_waiver_adjusted_app_output_is_reported_when_its_step_does_not_compute_the_apps_result_from_the_waiver_needs(string needs, string run)
    {
        Assert.Equal([AppStepProblem], Check(WithAppStep(needs, run)));
    }

    [Fact]
    public void A_publish_gate_if_that_mixes_text_and_an_expression_is_reported_since_any_such_string_is_true()
    {
        var problems = Check(Wired.Replace("!cancelled() && github.event_name == 'push'", "${{ !cancelled() && github.event_name == 'push' }}"));

        Assert.Equal(["ci.yml publish-gate's if: doesn't require needs.quality-gate.result == 'success' (as one of its top-level && conditions, with no || and no ${{ }} inside)"], problems);
    }

    [Fact]
    public void Without_publish_gate_nothing_holds_a_release_to_the_gate()
    {
        var problems = Check(Wired[..Wired.IndexOf("  publish-gate:", StringComparison.Ordinal)]);

        Assert.Equal(["ci.yml has no publish-gate job, so nothing holds a release to quality-gate"], problems);
    }

    // Exactly publish-gate's result, not the implicit success(): a check the plan skipped (PWA,
    // Home Assistant) carries its skip down past publish-gate's !cancelled(), so an app build that
    // passed every check it needed would never publish (#938's review).
    [Theory]
    [InlineData("publish", "[publish-gate, sign]", PublishAfterSignIfLine, null)]
    [InlineData("publish", "[publish-gate, sign]", ">-\n      !cancelled()\n      && needs.publish-gate.result == 'success'\n      && needs.sign.result == 'success'", null)]
    [InlineData("publish", "[publish-gate]", PublishAfterSignIfLine, "ci.yml delivery job publish must need exactly [publish-gate, sign]")]
    [InlineData("publish", "[plan]", PublishAfterSignIfLine, "ci.yml delivery job publish must need exactly [publish-gate, sign]")]
    [InlineData("publish", "[publish-gate, sign]", "${{ !cancelled() && needs.publish-gate.result == 'success' }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "${{ !cancelled() && needs.sign.result == 'success' }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "github.ref == 'refs/heads/main'", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "''", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "${{ success() }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "${{ always() && needs.publish-gate.result == 'success' && needs.sign.result == 'success' }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "${{ !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result != 'failure' }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "${{ !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result == 'success' || always() }}", PublishIfProblem)]
    [InlineData("publish", "[publish-gate, sign]", "x ${{ !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result == 'success' }}", PublishIfProblem)]
    // sign holds the signing identity: it too runs only on a publish-gate that succeeded.
    [InlineData("sign", "[publish-gate]", PublishIfLine, null)]
    [InlineData("sign", "[plan]", PublishIfLine, "ci.yml delivery job sign must need exactly [publish-gate]")]
    [InlineData("sign", "[publish-gate]", "${{ success() }}", SignIfProblem)]
    [InlineData("sign", "[publish-gate]", "${{ always() && needs.publish-gate.result == 'success' }}", SignIfProblem)]
    [InlineData("sign", "[publish-gate]", "${{ !cancelled() && needs.publish-gate.result == 'success' || always() }}", SignIfProblem)]
    public void Publish_and_sign_run_only_after_publish_gate_succeeded(string job, string needs, string condition, string? problem)
    {
        var problems = Check(Wired + $"\n  {job}:\n    needs: {needs}\n    if: {condition}\n" + (job == "publish" ? PublishQueued + "\n" : ""));

        Assert.Equal(problem is null ? [] : [problem], problems);
    }

    [Fact]
    public void Publish_without_an_if_is_reported_since_a_skipped_check_would_stop_every_publish()
    {
        var problems = Check(Wired + "\n  publish:\n    needs: [publish-gate, sign]\n" + PublishQueued + "\n");

        Assert.Equal([PublishIfProblem], problems);
    }

    const string PublishIfLine = "${{ !cancelled() && needs.publish-gate.result == 'success' }}";
    const string PublishAfterSignIfLine = "${{ !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result == 'success' }}";
    const string PublishIfProblem = "ci.yml publish's if: isn't exactly !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result == 'success', so it could run without publish-gate succeeding and sign succeeding or never run after a skipped check";
    const string SignIfProblem = "ci.yml sign's if: isn't exactly !cancelled() && needs.publish-gate.result == 'success', so it could run without publish-gate succeeding or never run after a skipped check";

    // publish's concurrency as the repository has it, after its needs and if:.
    const string PublishQueued = """
            concurrency:
              group: publish-prerelease
              cancel-in-progress: false
              queue: max
        """;
    const string Queued = Wired + "\n  publish:\n    needs: [publish-gate, sign]\n    if: " + PublishAfterSignIfLine + "\n" + PublishQueued + "\n";
    const string QueueProblem = "ci.yml publish's concurrency isn't exactly group publish-prerelease, cancel-in-progress false and queue max, so publishes could run at once or a re-run's could replace a newer run's waiting one";
    const string HaIf = "if: needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration == 'true'";
    const string RootCancel = "cancel-in-progress: ${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}";

    // By default the next publish to arrive replaces the one waiting, so a re-run of an old run
    // could leave a newer run's app unpublished (#938's review): publish keeps every waiting one.
    // Elsewhere the newest is meant to replace the one waiting, as a pull request's run does.
    [Theory]
    [InlineData("queue: max", "queue: single", QueueProblem)]
    [InlineData("queue: max", "x-queue: max", QueueProblem)]
    [InlineData("cancel-in-progress: false", "cancel-in-progress: true", QueueProblem)]
    [InlineData("cancel-in-progress: false", "x-cancel-in-progress: false", QueueProblem)]
    [InlineData("group: publish-prerelease", "group: publish-prerelease-queued", QueueProblem)]
    [InlineData(RootCancel, RootCancel + "\n  queue: max", "ci.yml's concurrency sets queue, but only publish's may: a queue keeps every waiting run")]
    [InlineData(HaIf, HaIf + "\n    concurrency: { group: ha, queue: max }", "ci.yml job ha-integration's concurrency sets queue, but only publish's may")]
    [InlineData("group: publish-prerelease", "group: 'publish-prerelease'", null)]
    public void Only_publish_queues_and_it_keeps_every_waiting_publish(string from, string to, string? problem)
    {
        Assert.Contains(from, Queued, StringComparison.Ordinal);
        var problems = Check(Queued.Replace(from, to, StringComparison.Ordinal));

        Assert.Equal(problem is null ? [] : [problem], problems);
    }

    [Fact]
    public void A_check_job_renamed_to_a_delivery_job_is_reported_since_delivery_jobs_are_pinned_to_their_place()
    {
        var problems = Check(Wired.Replace("relay-image-sarif:\n    needs: product", "relay-image-sarif:\n    needs: plan").Replace("relay-image-sarif:\r\n    needs: product", "relay-image-sarif:\r\n    needs: plan"));

        Assert.Equal(["ci.yml delivery job relay-image-sarif must need exactly [product]"], problems);
    }

    // A release leaves its x64 product shards to R0's evidence (design 3.10 E2) only behind the switch, only for the product-x64
    // family, and product is then skipped, never given an empty matrix.
    [Fact]
    public void A_releases_R0_evidence_reaches_product_only_through_the_switch_and_skips_it()
    {
        const string Skip = "vars.AB_CI_RELEASE_SKIP == 'true' && steps.release-evidence.outputs.release-skip || '[]'";
        Assert.Equal(["ci.yml plan's output release-skip is ${{ steps.release-evidence.outputs.release-skip || '[]' }}, not ${{ " + Skip + " }}"],
            Check(Wired.Replace("release-skip: ${{ vars.AB_CI_RELEASE_SKIP == 'true' && ", "release-skip: ${{ ")));
        Assert.Equal(["ci.yml plan has no output release-skip"], Check(Wired.Replace("release-skip: ${{ " + Skip, "skipped: ${{ " + Skip)));
        Assert.Single(Check(Wired.Replace("fromJSON(" + Skip + "), 'product-x64')", "fromJSON(steps.release-evidence.outputs.release-skip), 'product-x64')")), p => p.StartsWith("ci.yml plan's output product-os isn't ", StringComparison.Ordinal));
        Assert.Single(Check(Wired.Replace("inputs.release == 'train' && '[]' || '[\"windows-11-arm\"]'", "'[]'")), p => p.StartsWith("ci.yml plan's output product-os isn't ", StringComparison.Ordinal));
        Assert.Equal(["ci.yml job product is gated on the plan, but its if: isn't exactly: (needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.product == 'true') && needs.plan.outputs.product-os != '[]'"],
            Check(Wired.Replace(" && needs.plan.outputs.product-os != '[]'", "")));
    }

    [Fact]
    public void Products_runners_are_pinned_so_only_the_schedule_and_a_run_by_hand_get_every_os()
    {
        const string Expected = "${{ steps.whole-ring.outputs.whole-ring == 'true' && (contains(fromJSON(vars.AB_CI_RELEASE_SKIP == 'true' && steps.release-evidence.outputs.release-skip || '[]'), 'product-x64') && (inputs.release == 'train' && '[]' || '[\"windows-11-arm\"]') || (github.event_name == 'pull_request' || github.event_name == 'push' || github.event_name == 'workflow_dispatch' && inputs.release == 'train') && '[\"ubuntu-latest\",\"windows-latest\"]' || '[\"ubuntu-latest\",\"windows-latest\",\"windows-11-arm\"]') || steps.select.outputs.product-os }}";
        Assert.Equal([$"ci.yml plan's output product-os isn't {Expected}"],
            Check(Wired.Replace("|| '[\"ubuntu-latest\",\"windows-latest\",\"windows-11-arm\"]')", "|| '[\"ubuntu-latest\"]')")));
        // A pull request's, a main push's and the release train's whole ring leave windows-11-arm to the schedule (#6331 R2).
        foreach (var keep in new[] { " || github.event_name == 'push'", "github.event_name == 'pull_request' || ", " || github.event_name == 'workflow_dispatch' && inputs.release == 'train'" })
            Assert.Equal([$"ci.yml plan's output product-os isn't {Expected}"], Check(Wired.Replace(keep, "")));
        // And with Linux alone, the Windows step could never run.
        Assert.Equal(["ci.yml job product's strategy.matrix.os isn't ${{ fromJSON(needs.plan.outputs.product-os) }}", StepProblem],
            Check(Wired.Replace("os: ${{ fromJSON(needs.plan.outputs.product-os) }}", "os: [ubuntu-latest]")));
    }

    [Fact]
    public void Packaging_jobs_require_their_own_plan_output_even_on_whole_ring_pushes()
    {
        var wired = Wired
            .Replace("JOBS: product ha-integration app", "JOBS: product ha-integration app app-installer", StringComparison.Ordinal)
            .Replace("app: ${{ steps.select.outputs.app }}", "app: ${{ steps.select.outputs.app }}\n      app-installer: ${{ steps.select.outputs.app-installer }}", StringComparison.Ordinal)
            .Replace("  relay-image-sarif:", "  app-installer:\n    needs: [plan, app]\n    if: \"!cancelled() && (needs.plan.outputs.app-installer == 'true')\"\n  relay-image-sarif:", StringComparison.Ordinal)
            .Replace("needs: [plan, product, ha-integration, app]", "needs: [plan, product, ha-integration, app, app-installer]", StringComparison.Ordinal);
        Assert.Empty(Check(wired));
        foreach (var id in new[] { "app", "app-installer" })
        {
            var selected = $"needs.plan.outputs.{id} == 'true'";
            var condition = id == "app-installer" ? $"!cancelled() && ({selected})" : selected;
            foreach (var bypass in new[] { "needs.plan.outputs.whole-ring == 'true'",
                         "(needs.plan.outputs.whole-ring == 'true' && github.event_name != 'pull_request')" })
                Assert.Equal([$"ci.yml job {id} is gated on the plan, but its if: isn't exactly: {condition}"],
                    Check(wired.Replace(selected, $"{bypass} || {selected}", StringComparison.Ordinal)));
        }
    }

    // Wired with tiers (#3209): app's win-arm64 leg and all of ha-integration are post-merge.
    const string AppLegs = "'{\"runtime\":\"win-x64\"}', github.event_name != 'pull_request' && ',{\"runtime\":\"win-arm64\"}' || ''";
    const string HaGated = "needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.ha-integration == 'true'";
    const string HaOff = "github.event_name != 'pull_request' && (" + HaGated + ")";
    const string GateOff = "ci.yml quality-gate needs exactly one step env PR_OFF: ${{ github.event_name == 'pull_request' && '{0}' || '' }}, " +
        "so it doesn't wait on the post-merge jobs pull requests skip";
    static readonly string TierWired = Wired
        .Replace("    if: needs.plan.outputs.app == 'true'", "    if: needs.plan.outputs.app == 'true'\n    name: app (${{ matrix.runtime }})\n" +
            "    strategy:\n      matrix:\n        include: ${{ fromJSON(format('[{0}{1}]', " + AppLegs + ")) }}", StringComparison.Ordinal)
        .Replace("if: " + HaGated, "if: " + HaOff, StringComparison.Ordinal)
        .Replace("      app: ${{ needs.app.result }}", "      app: ${{ needs.app.result }}\n    steps:\n      - name: The check\n        env:\n" +
            "          PR_OFF: ${{ github.event_name == 'pull_request' && 'ha-integration' || '' }}", StringComparison.Ordinal);

    [Theory]
    [InlineData("", "", new[] { "app (win-arm64)", "ha-integration" }, new string[0])]
    [InlineData(HaOff, HaGated, new[] { "app (win-arm64)", "ha-integration" },
        new[] { "ci.yml job ha-integration is gated on the plan, but its if: isn't exactly: " + HaOff })]
    [InlineData("", "", new[] { "app (win-arm64)" },
        new[] { "ci.yml job ha-integration is gated on the plan, but its if: isn't exactly: " + HaGated, "GATE:" })]
    [InlineData("&& 'ha-integration' ||", "&& '' ||", new[] { "app (win-arm64)", "ha-integration" }, new[] { "GATE:ha-integration" })]
    [InlineData("", "", new[] { "ha-integration" },
        new[] { "ci.yml job app leaves app (win-arm64) to main, but the catalog doesn't make it post-merge" })]
    [InlineData("", "", new[] { "app (win-arm64)", "app (win-x86)", "ha-integration" },
        new[] { "the catalog makes app (win-x86) post-merge, but ci.yml job app has no such leg" })]
    [InlineData(AppLegs, "'{\"runtime\":\"win-x64\"},{\"runtime\":\"win-arm64\"}', github.event_name != 'pull_request' && ',{\"runtime\":\"win-x86\"}' || ''",
        new[] { "app (win-arm64)", "ha-integration" },
        new[] { "ci.yml job app runs post-merge leg app (win-arm64) on pull requests",
            "ci.yml job app leaves app (win-x86) to main, but the catalog doesn't make it post-merge" })]
    // A release-train push leaves the post-merge legs to the release dispatch unless the installers run (design §3.10): still the tier shape.
    [InlineData("github.event_name != 'pull_request' && ',", "github.event_name != 'pull_request' && !(github.event_name == 'push' && vars.AB_CI_RELEASE_TRAIN == 'true' && needs.plan.outputs.app-installer != 'true') && ',",
        new[] { "app (win-arm64)", "ha-integration" }, new string[0])]
    [InlineData("github.event_name != 'pull_request' && ',", "github.event_name != 'pull_request' && !(github.event_name == 'push' && vars.AB_CI_RELEASE_TRAIN == 'true') && ',",
        new[] { "app (win-arm64)", "ha-integration" },
        new[] { "ci.yml job app has post-merge legs in the catalog, but which legs pull requests run can't be told: give its matrix include the tier shape" })]
    [InlineData("github.event_name != 'pull_request' && ',", "github.event_name == 'push' && ',", new[] { "app (win-arm64)", "ha-integration" },
        new[] { "ci.yml job app has post-merge legs in the catalog, but which legs pull requests run can't be told: give its matrix include the tier shape" })]
    public void Pull_requests_skip_exactly_the_catalog_post_merge_jobs_and_legs(string from, string to, string[] tierJobs, string[] expected)
    {
        var catalog = Fixture.Catalog();
        catalog.Suites.Add(new Suite { Id = "arm", Where = "ci.yml app, ha-integration", Tier = "post-merge", TierJobs = [.. tierJobs] });
        Assert.Contains(from, TierWired, StringComparison.Ordinal);

        var problems = CiPlan.Check(catalog, from.Length == 0 ? TierWired : TierWired.Replace(from, to, StringComparison.Ordinal)).Select(p => p.Message);

        Assert.Equal(expected.Select(e => e.StartsWith("GATE:", StringComparison.Ordinal) ? GateOff.Replace("{0}", e[5..], StringComparison.Ordinal) : e), problems);
    }

    [Fact]
    public void Main_only_scheduling_does_not_make_main_green_jobs_exempt()
    {
        var catalog = Catalog.Parse(Fixture.CatalogYaml.Replace("where: ci.yml ha-integration",
            "where: ci.yml ha-integration, app\n    schedule_after_merge: [ha-integration, app (win-arm64)]", StringComparison.Ordinal));
        Assert.Empty(catalog.PostMergeJobs());
        Assert.Empty(CiPlan.Check(catalog, TierWired));
    }

    // The gate's own steps from ci.yml (by name or id), run as GitHub runs a pwsh step: the hosted Ubuntu gate and main's Windows pool run the same script.
    static string GateStep(string name)
    {
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlDotNet.RepresentationModel.YamlMappingNode)((YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var step = ((YamlDotNet.RepresentationModel.YamlSequenceNode)((YamlDotNet.RepresentationModel.YamlMappingNode)jobs["quality-gate"])["steps"]).Children
            .Cast<YamlDotNet.RepresentationModel.YamlMappingNode>().Single(s => new[] { "name", "id" }.Any(k => s.Children.TryGetValue(k, out var n) && n.ToString() == name));
        Assert.Equal("pwsh", step["shell"].ToString());
        return step["run"].ToString();
    }

    // Jobs as "job=result;...", the plan's outputs as "key=value;...".
    static string GateNeeds(string jobs, string plan) => System.Text.Json.JsonSerializer.Serialize(
        jobs.Split(';').Select(j => j.Split('=')).ToDictionary(j => j[0], j => (object)new Dictionary<string, object>
        {
            ["result"] = j[1],
            ["outputs"] = j[0] == "plan" ? plan.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(o => o.Split('=')).ToDictionary(o => o[0], o => o[1]) : new Dictionary<string, string>(),
        }));

    static (int Exit, string Log, string Output) RunGateStep(string name, string needs, string prOff = "", string stubs = "", Dictionary<string, string>? env = null)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var script = Path.Combine(folder, "step.ps1");
            File.WriteAllText(script, "$ErrorActionPreference = 'stop'\n" + stubs + "\n" + GateStep(name) + "\nif ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) { exit $LASTEXITCODE }\n");
            var start = new System.Diagnostics.ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", script])
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.Environment["NEEDS"] = needs;
            start.Environment["PR_OFF"] = prOff;
            start.Environment["RUNNER_TEMP"] = folder;
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "output");
            start.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(folder, "summary");
            start.Environment["REPO"] = "owner/repo";
            start.Environment["RUN_ID"] = "42";
            foreach (var (key, value) in env ?? []) start.Environment[key] = value;
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var log = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var output = Path.Combine(folder, "output");
            return (process.ExitCode, log.Result + error.Result, File.Exists(output) ? File.ReadAllText(output) : "");
        }
        finally { Fixture.Delete(folder); }
    }

    const string Every = "plan=success;runner-pool=success;product=success;product-complete=success;light-node=success";
    const string Planned = "whole-ring=false;product=true;light-node=true";

    [Theory]
    [Trait("Category", "Process")]
    [InlineData(Every, Planned, "", "")]
    [InlineData("plan=success;runner-pool=success;product=success;product-complete=success;light-node=skipped", "whole-ring=false;product=true;light-node=false", "", "")]
    [InlineData("plan=success;runner-pool=success;product=failure;product-complete=success;light-node=cancelled", Planned, "", "failed or cancelled: product, light-node")]
    [InlineData("plan=failure;runner-pool=success;product=skipped;product-complete=success;light-node=skipped", "", "", "failed or cancelled: plan")]
    [InlineData(Every, "whole-ring=false;product=true", "", "the plan gave no true or false for: light-node")]
    [InlineData(Every, "whole-ring=yes;product=true;light-node=true", "", "the plan gave no true or false for: whole-ring")]
    // A release that left its x64 shards to R0's evidence and planned no product leg: product is skipped by plan. Only then:
    // not with a leg planned, not without the evidence, and never for another job.
    [InlineData("plan=success;runner-pool=success;product=skipped;product-complete=success;light-node=success", "whole-ring=true;product=false;light-node=false;product-os=[];release-skip=[\"product-x64\",\"light-node\"]", "", "")]
    [InlineData("plan=success;runner-pool=success;product=skipped;product-complete=success;light-node=skipped", "whole-ring=true;product=false;light-node=false;product-os=[];release-skip=[\"product-x64\",\"light-node\"]", "", "selected but did not succeed: light-node (skipped)")]
    [InlineData("plan=success;runner-pool=success;product=skipped;product-complete=success;light-node=success", "whole-ring=true;product=false;light-node=false;product-os=[\"windows-11-arm\"];release-skip=[\"product-x64\"]", "", "selected but did not succeed: product (skipped)")]
    [InlineData("plan=success;runner-pool=success;product=skipped;product-complete=success;light-node=success", "whole-ring=true;product=false;light-node=false;product-os=[];release-skip=[]", "", "selected but did not succeed: product (skipped)")]
    [InlineData("plan=success;runner-pool=success;product=failure;product-complete=success;light-node=success", "whole-ring=true;product=false;light-node=false;product-os=[];release-skip=[\"product-x64\"]", "", "failed or cancelled: product")]
    [InlineData("plan=success;runner-pool=success;product=success;product-complete=success;light-node=skipped", Planned, "", "selected but did not succeed: light-node (skipped)")]
    // Only runner-pool's own if skips it (static main-push admission, #7498); its failure still fails.
    [InlineData("plan=success;runner-pool=skipped;product=success;product-complete=success;light-node=success", Planned, "", "")]
    [InlineData("plan=success;runner-pool=skipped;product=success;product-complete=success;light-node=success", "whole-ring=true;product=true;light-node=true", "", "")]
    [InlineData("plan=success;runner-pool=failure;product=success;product-complete=success;light-node=success", Planned, "", "failed or cancelled: runner-pool")]
    [InlineData("plan=success;runner-pool=success;product=success;product-complete=skipped;light-node=success", Planned, "", "selected but did not succeed: product-complete (skipped)")]
    // The whole ring selects every job but unselected packaging.
    [InlineData("plan=success;runner-pool=success;product=success;product-complete=success;light-node=skipped", "whole-ring=true;product=false;light-node=false", "", "selected but did not succeed: light-node (skipped)")]
    [InlineData("plan=success;app-pack=skipped;app=skipped;app-installer=skipped", "whole-ring=true;app-pack=false;app=false;app-installer=false", "", "")]
    // A pull request skips post-merge jobs, so its gate doesn't count them as selected (#3209).
    [InlineData("plan=success;app-installer=skipped", "whole-ring=false;app-installer=true", "app-installer", "")]
    [InlineData("plan=success;app-installer=skipped", "whole-ring=false;app-installer=true", "", "selected but did not succeed: app-installer (skipped)")]
    public void The_quality_gate_passes_only_when_every_selected_job_succeeded(string jobs, string plan, string prOff, string error)
    {
        var (exit, log, _) = RunGateStep("Every job the plan selected passed, and none failed", GateNeeds(jobs, plan), prOff);

        Assert.True((exit == 0) == (error.Length == 0), log);
        if (error.Length > 0) Assert.Contains("::error title=quality-gate::" + error, log, StringComparison.Ordinal);
        Assert.Contains(jobs.Split(';')[0].Replace("=", ": ", StringComparison.Ordinal), log, StringComparison.Ordinal);
    }

    // SRE read of #8456: on a main push with static lists (POOL_ADVISORY) runner-pool only decides borrowing, so its failure
    // is a warning, not a gate failure; a cancelled pool job, or any failure elsewhere, still fails the gate.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("true", "plan=success;runner-pool=failure;product=success;product-complete=success;light-node=success", "")]
    [InlineData("true", "plan=success;runner-pool=failure;product=failure;product-complete=success;light-node=success", "failed or cancelled: product")]
    [InlineData("true", "plan=success;runner-pool=cancelled;product=success;product-complete=success;light-node=success", "failed or cancelled: runner-pool")]
    [InlineData("", "plan=success;runner-pool=failure;product=success;product-complete=success;light-node=success", "failed or cancelled: runner-pool")]
    public void A_failed_borrow_check_on_a_static_main_push_only_warns(string advisory, string jobs, string error)
    {
        var (exit, log, _) = RunGateStep("Every job the plan selected passed, and none failed", GateNeeds(jobs, Planned),
            env: new() { ["POOL_ADVISORY"] = advisory });

        Assert.True((exit == 0) == (error.Length == 0), log);
        if (error.Length > 0) Assert.Contains("::error title=quality-gate::" + error, log, StringComparison.Ordinal);
        Assert.Equal(advisory == "true" && jobs.Contains("runner-pool=failure", StringComparison.Ordinal),
            log.Contains("::warning title=quality-gate::runner-pool failed on a main push with static lists", StringComparison.Ordinal));
        Assert.Contains("runner-pool: " + (jobs.Contains("runner-pool=failure", StringComparison.Ordinal) ? "failure" : "cancelled"), log, StringComparison.Ordinal);
    }

    // The gate's POOL_ADVISORY is exactly the case in which product runs after a failed runner-pool.
    [Fact]
    public void The_gate_treats_the_pool_as_advisory_exactly_where_product_runs_after_its_failure()
    {
        const string Case = "github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_PUSH_SHARDS != ''";
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains("needs.runner-pool.result == 'failure' && " + Case + ")", ci, StringComparison.Ordinal);
        Assert.Contains("POOL_ADVISORY: ${{ " + Case + " && 'true' || '' }}", ci, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("plan=success;app=failure", "result=failure")]
    [InlineData("plan=success;app=success", "result=success")]
    [InlineData("plan=success", "result=null")]
    public void The_app_step_reads_the_apps_result(string jobs, string expected)
    {
        var (exit, log, output) = RunGateStep("app", GateNeeds(jobs, "whole-ring=true"));

        Assert.True(exit == 0, log);
        Assert.Equal(expected, output.TrimEnd());
    }

    const string WaiverStubs = """
        function Start-Sleep {}
        function gh { if ($env:STUB_GH_FAIL) { $global:LASTEXITCODE = 1; return }; $global:LASTEXITCODE = 0; '[{"total_count":0,' ; '"jobs":[]}]' }
        function dotnet { [IO.File]::WriteAllText($args[[array]::IndexOf($args, '--out') + 1], $env:STUB_WAIVED); $global:LASTEXITCODE = 0 }
        """;

    [Fact]
    [Trait("Category", "Process")]
    public void The_waiver_step_marks_only_the_waived_jobs_successful_and_keeps_every_output()
    {
        var needs = GateNeeds("plan=success;product=failure;light-node=failure", "whole-ring=false;product-os=[\"ubuntu-latest\"]");
        var (exit, log, output) = RunGateStep("waiver", needs, stubs: WaiverStubs, env: new() { ["STUB_WAIVED"] = "[\"product\"]" });

        Assert.True(exit == 0, log);
        Assert.Contains("::warning title=quality-gate win-arm64 waiver::Run 42; waived job ids: [\"product\"]. Raw failed jobs remain red.", log, StringComparison.Ordinal);
        Assert.StartsWith("needs=", output, StringComparison.Ordinal);
        using var effective = System.Text.Json.JsonDocument.Parse(output.TrimEnd()["needs=".Length..]);
        Assert.Equal(["plan", "product", "light-node"], effective.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("success", effective.RootElement.GetProperty("product").GetProperty("result").GetString());
        Assert.Equal("failure", effective.RootElement.GetProperty("light-node").GetProperty("result").GetString());
        Assert.Equal("[\"ubuntu-latest\"]", effective.RootElement.GetProperty("plan").GetProperty("outputs").GetProperty("product-os").GetString());
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("1", "[\"product\"]", "::warning title=quality-gate::the jobs API failed 3 times, so no win-arm64 failure is waived")]
    [InlineData("", "[]", "")]
    public void The_waiver_step_waives_nothing_when_the_jobs_cannot_be_read_or_none_qualify(string ghFails, string waived, string warning)
    {
        var (exit, log, output) = RunGateStep("waiver", GateNeeds("plan=success;product=failure", "whole-ring=false"),
            stubs: WaiverStubs, env: new() { ["STUB_GH_FAIL"] = ghFails, ["STUB_WAIVED"] = waived });

        Assert.True(exit == 0, log);
        Assert.Equal("", output);
        Assert.Contains(warning, log, StringComparison.Ordinal);
        Assert.DoesNotContain("waived job ids", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_step_guarded_on_an_os_its_job_never_runs_on_is_reported()
    {
        Assert.Equal([StepProblem], Check(Wired.Replace(StepIf, StepIf.Replace("'Windows'", "'macOS'"))));
    }

    [Fact]
    public void A_quality_gate_that_a_failed_check_would_skip_is_reported()
    {
        var problems = Check(Wired.Replace("if: always()", "if: success()"));

        Assert.Equal(["ci.yml quality-gate's if: isn't always(), so a failed check would skip the gate, and a skipped required check passes"], problems);
    }

    // Reads the live ci.yml and catalog: the wiring the plan depends on must hold there, not only
    // in the fixture.
    [Fact]
    public void The_repository_ci_workflow_is_wired_to_the_plan_and_the_catalog()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));

        var problems = CiPlan.Check(catalog, File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")));

        Assert.Empty(problems.Select(p => p.Message));
    }

    // The coalesce job reads the plan's list of runs, not a selection, so it is held to its own shape instead.
    [Theory]
    [InlineData("    if: github.event_name == 'push' && github.ref == 'refs/heads/main' && needs.plan.outputs.coalesce != ''", "    if: needs.plan.outputs.coalesce != ''")]
    [InlineData("    needs: plan\n    if: github.event_name == 'push'", "    needs: [plan, product]\n    if: github.event_name == 'push'")]
    [InlineData("    timeout-minutes: 3\n    continue-on-error: true\n", "    timeout-minutes: 3\n")]
    public void The_coalesce_job_that_strays_from_its_shape_is_reported(string from, string to)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var text = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(1, text.Split(from).Length - 1);

        var problems = CiPlan.Check(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), text.Replace(from, to, StringComparison.Ordinal));

        Assert.Equal(["ci.yml coalesce must need exactly [plan], run only if: github.event_name == 'push' && github.ref == 'refs/heads/main' && needs.plan.outputs.coalesce != '', and continue on error"],
            problems.Select(p => p.Message));
    }

    [Theory]
    [InlineData("app")]
    [InlineData("app-installer")]
    public void Arm64_native_jobs_prepare_foreground_immediately_after_checkout(string job)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var jobs = (YamlDotNet.RepresentationModel.YamlMappingNode)((YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var steps = (YamlDotNet.RepresentationModel.YamlSequenceNode)((YamlDotNet.RepresentationModel.YamlMappingNode)jobs[job])["steps"];
        // app holds the per-job state step (a reused ab-ci machine, CachePolicy) between checkout and the foreground step (#4104).
        var prep = (YamlDotNet.RepresentationModel.YamlMappingNode)steps.Children[job == "app" ? 2 : 1];
        Assert.Equal("./.github/actions/arm64-foreground", prep["uses"].ToString());
        Assert.Equal("matrix.runtime == 'win-arm64' && matrix.runner == 'windows-11-arm'", prep["if"].ToString());
        Assert.False(prep.Children.ContainsKey("continue-on-error"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Popup_preparation_obeys_the_popup_and_probe_failure_rule_offline(bool popup, bool success)
    {
        var desktop = new PopupDesktop(popup, success);
        using var output = new StringWriter();
        var error = Record.Exception(() => Arm64Foreground.Run(desktop, output));
        Assert.Equal(popup && !success, error is InvalidOperationException);
        Assert.Equal(popup ? 1 : 0, desktop.Dismissed);
        Assert.Equal(1, desktop.Probed);
        Assert.Contains("foreground before:", output.ToString());
        Assert.Contains("foreground after:", output.ToString());
        if (error is not null)
            Assert.Matches("foreground before:.*foreground after:", error.Message);
        if (!popup)
            Assert.Contains("No Microsoft account popup; no dismissal input sent.", output.ToString());
        if (!popup && !success)
            Assert.Contains("WARNING: Foreground probe failed without the popup; continuing under the #2027 ruling, with native checks unchanged.", output.ToString());
    }

    [Fact]
    public void A_retained_popup_fails_before_the_probe()
    {
        var desktop = new PopupDesktop(true, true, retained: true);
        using var output = new StringWriter();
        var error = Assert.Throws<InvalidOperationException>(() => Arm64Foreground.Run(desktop, output));
        Assert.Matches("popup still owns foreground.*foreground before:.*foreground after:", error.Message);
        Assert.Equal(1, desktop.Dismissed);
        Assert.Equal(0, desktop.Probed);
    }

    [Theory]
    [InlineData("WWAHost", "Windows.UI.Core.CoreWindow", "Microsoft account", true)]
    [InlineData("wwahost", "windows.ui.core.corewindow", "MICROSOFT ACCOUNT", true)]
    [InlineData("explorer", "Windows.UI.Core.CoreWindow", "Microsoft account", false)]
    [InlineData("WWAHost", "Other", "Microsoft account", false)]
    [InlineData("WWAHost", "Windows.UI.Core.CoreWindow", "Other", false)]
    public void Only_the_known_account_popup_matches(string process, string windowClass, string title, bool expected) =>
        Assert.Equal(expected, new Arm64Foreground.Window(1, windowClass, title, process).IsAccountPopup);

    [Fact]
    public void Foreground_action_uses_only_the_hosted_SDK_and_a_direct_native_command()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "actions", "arm64-foreground", "action.yml"))));
        var action = Assert.IsType<YamlDotNet.RepresentationModel.YamlMappingNode>(stream.Documents[0].RootNode);
        var runs = Assert.IsType<YamlDotNet.RepresentationModel.YamlMappingNode>(action["runs"]);
        Assert.Equal("composite", runs["using"].ToString());
        var steps = Assert.IsType<YamlDotNet.RepresentationModel.YamlSequenceNode>(runs["steps"]);
        // No nested setup action can conceal a Windows PowerShell installer.
        var step = Assert.IsType<YamlDotNet.RepresentationModel.YamlMappingNode>(Assert.Single(steps.Children));
        Assert.Equal(new[] { "run", "shell" }, step.Children.Keys.Select(key => key.ToString()).Order());
        Assert.Equal("bash", step["shell"].ToString());
        Assert.Equal("dotnet run --project \"$GITHUB_ACTION_PATH/../../../tools/AgentBridge.Quality\" -c Release -- arm64-foreground",
            step["run"].ToString());
        Assert.False(File.Exists(Path.Combine(root, ".github", "actions", "arm64-foreground", "dismiss.ps1")));
        Assert.False(File.Exists(Path.Combine(root, ".github", "actions", "arm64-foreground", "test-dismiss.ps1")));
    }

    [Fact]
    public void Foreground_command_rejects_options_before_touching_the_desktop()
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["arm64-foreground", "--invalid"], output));
        Assert.Equal("arm64-foreground takes no options and requires Windows.", error.Message);
        Assert.Equal("", output.ToString());
    }

    sealed class PopupDesktop(bool popup, bool success, bool retained = false) : Arm64Foreground.IDesktop
    {
        public int Dismissed { get; private set; }
        public int Probed { get; private set; }
        public Arm64Foreground.Window Foreground()
        {
            var cleared = Dismissed > 0 && !retained;
            return new(cleared ? 2 : 1, "Windows.UI.Core.CoreWindow", "Microsoft account",
                popup && !cleared ? "WWAHost" : "explorer");
        }
        public void ClosePopup(nint handle, TextWriter output) => Dismissed++;
        public bool Probe(TextWriter output) { Probed++; output.WriteLine($"probe={success}"); return success; }
    }

    // #2026, PR 3239: against fake desktop boundaries; the real high contrast setting is never touched.
    [Fact, Trait("Category", "Process")]
    public Task A_self_test_retry_after_a_crash_starts_on_the_first_attempts_desktop_or_refuses() =>
        PassesOffline("build", "test-app-self-test-desktop.ps1");

    static async Task PassesOffline(params string[] script)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var start = new System.Diagnostics.ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine([root, .. script]) })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var completed = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            completed = false;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
        }
        var diagnostics = $"stdout:{Environment.NewLine}{await output}{Environment.NewLine}stderr:{Environment.NewLine}{await error}";
        Assert.True(completed, $"Offline checks in {Path.Combine(script)} timed out after 120 s.{Environment.NewLine}{diagnostics}");
        Assert.True(process.ExitCode == 0, diagnostics);
    }

    [Fact]
    public void Installer_reuse_keeps_every_check_and_consumes_the_app_artifact_on_both_architectures()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var workflow = (YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode;
        var jobs = (YamlDotNet.RepresentationModel.YamlMappingNode)workflow["jobs"];
        var needs = new[] { "quality-gate", "app-gate" }
            .SelectMany(id => ((YamlDotNet.RepresentationModel.YamlSequenceNode)((YamlDotNet.RepresentationModel.YamlMappingNode)jobs[id])["needs"])
                .Children.Select(n => n.ToString())).Distinct();
        Assert.Equal(new[] { "plan", "runner-pool", "product", "product-complete", "ha-integration", "app",
            "app-pack", "app-installer", "light-node", "light-dotnet", "light-pwa" }.Order(), needs.Order());
        var installer = (YamlDotNet.RepresentationModel.YamlMappingNode)jobs["app-installer"];
        var installerNeeds = Assert.IsType<YamlDotNet.RepresentationModel.YamlSequenceNode>(installer["needs"]);
        Assert.Equal(new[] { "plan", "app-pack" },
            installerNeeds.Children.Select(n => n.ToString()));
        Assert.StartsWith("!cancelled() && github.event_name != 'pull_request' && (", installer["if"].ToString(), StringComparison.Ordinal);
        var strategy = (YamlDotNet.RepresentationModel.YamlMappingNode)installer["strategy"];
        var matrix = (YamlDotNet.RepresentationModel.YamlMappingNode)strategy["matrix"];
        var legs = (YamlDotNet.RepresentationModel.YamlSequenceNode)matrix["include"];
        Assert.Equal(new[] { "win-x64", "win-arm64" },
            legs.Children.Cast<YamlDotNet.RepresentationModel.YamlMappingNode>().Select(n => n["runtime"].ToString()));
        var steps = installer["steps"].ToString();
        Assert.DoesNotContain("pack-app.ps1", steps, StringComparison.Ordinal);
        Assert.Contains("Assert-AppInstallerInput", steps, StringComparison.Ordinal);
        Assert.Contains("Write-AppDistributionEvidence", steps, StringComparison.Ordinal);
        Assert.Contains("-TimeoutSeconds 720", steps, StringComparison.Ordinal);
        Assert.Contains("${{ matrix.artifact }}-${{ env.APP_VERSION }}", steps, StringComparison.Ordinal);
    }
}
