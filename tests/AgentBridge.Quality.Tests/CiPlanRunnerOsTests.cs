namespace AgentBridge.Quality.Tests;

public sealed class CiPlanRunnerOsTests
{
    const string StepProblem = "ci.yml job product step \"OS probe\" must run in the whole ring whatever the plan selected: " +
        "its if: must be [runner.os == 'Windows|Linux|macOS' && ][!cancelled() && ](env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), '...') || ...)";

    static string Workflow(string runner, string os) => $$$"""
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
              app: ${{ steps.select.outputs.app }}
            steps:
              - id: whole-ring
              - id: select
                env:
                  JOBS: product app
          product:
            needs: plan
            if: (needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.product == 'true') && needs.plan.outputs.product-os != '[]'
            strategy:
              matrix:
                os: ${{ fromJSON(needs.plan.outputs.product-os) }}
            runs-on: {{{runner}}}
            env:
              SUITES: ${{ needs.plan.outputs.suites }}
              WHOLE_RING: ${{ needs.plan.outputs.whole-ring }}
            steps:
              - name: OS probe
                if: runner.os == '{{{os}}}' && (env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), 'transport'))
          app:
            needs: plan
            if: needs.plan.outputs.app == 'true'
          quality-gate:
            needs: [plan, product, app]
            if: always()
            outputs:
              app: ${{ needs.app.result }}
          publish-gate:
            needs: quality-gate
            if: "!cancelled() && needs.quality-gate.result == 'success' && needs.quality-gate.outputs.app == 'success'"
        """;

    [Theory]
    [InlineData("${{ matrix.os }}", "Windows", true)]
    [InlineData("${{ matrix.os }}", "Linux", true)]
    [InlineData("${{ matrix.os }}", "macOS", false)]
    [InlineData(RunnerRouting.ProductHybrid, "Windows", true)]
    [InlineData(RunnerRouting.ProductHybrid, "Linux", true)]
    [InlineData(RunnerRouting.ProductHybrid, "macOS", false)]
    public void Hosted_and_pinned_hybrid_product_routes_reject_only_impossible_os_guards(string runner, string os, bool accepted)
    {
        var problems = CiPlan.Check(Fixture.Catalog(), Workflow(runner, os)).Select(p => p.Message);

        Assert.Equal(accepted ? [] : new[] { StepProblem }, problems);
    }

    [Fact]
    public void An_unknown_route_is_not_assumed_to_have_the_pinned_hybrid_os_set()
    {
        var runner = "${{ vars.OTHER_POOL == 'true' && 'macos-latest' || matrix.os }}";

        Assert.Empty(CiPlan.Check(Fixture.Catalog(), Workflow(runner, "macOS")));
    }
}
