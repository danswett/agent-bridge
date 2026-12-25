using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class CiMainPathTests
{
    static string Workflow => File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));

    static YamlMappingNode Jobs(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
    }

    // #6331 R6: light is three parallel jobs, each setting up only what its checks need, and together they still run every suite light ran.
    [Theory]
    [InlineData("light-node", "actions/setup-node@", "a11y-contrast ci-gate connector-conformance design-gen mcp-server playwright-apt")]
    [InlineData("light-dotnet", "actions/setup-dotnet@", "app-installer-input full-red-script halts-upload-test lab-nightly lab-release-verify lab-scripts merge-rule-sweep post-receipt product-crash-diagnostics product-test-retry pwa-site-csp red-minutes")]
    [InlineData("light-pwa", "actions/setup-node@", "docs-links epic-dashboard-unit pwa-site-csp pwa-unit")]
    public void Light_is_split_by_setup_and_still_runs_every_light_suite(string id, string setup, string suites)
    {
        var jobs = Jobs(Workflow);
        Assert.False(jobs.Children.ContainsKey("light"));
        var job = (YamlMappingNode)jobs[id];
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();
        // Hosted unless a main push takes ab-ci-linux (CiRunnerRoutingTests pins the route).
        Assert.EndsWith("|| 'ubuntu-latest' }}", job["runs-on"].ToString(), StringComparison.Ordinal);
        Assert.Equal($"needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.{id} == 'true'", job["if"].ToString());
        var uses = steps.Where(s => s.Children.ContainsKey("uses")).Select(s => s["uses"].ToString()).ToList();
        Assert.Contains(uses, u => u.StartsWith(setup, StringComparison.Ordinal));
        // light-dotnet may bring node on a self-hosted runner only: ab-ci-linux's own is too old for the lab's PWA driver checks.
        var other = setup == "actions/setup-node@" ? "actions/setup-dotnet@" : "actions/setup-node@";
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("uses", out var u) && u.ToString().StartsWith(other, StringComparison.Ordinal)
            && !(id == "light-dotnet" && s.Children.TryGetValue("if", out var only) && only.ToString() == "runner.environment == 'self-hosted'"));
        var tested = steps.Where(s => s.Children.ContainsKey("if"))
            .SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s["if"].ToString(), @"env\.SUITES\), '([^']+)'").Select(m => m.Groups[1].Value));
        Assert.Equal(suites, string.Join(' ', tested.Distinct().Order(StringComparer.Ordinal)));
    }

    static string[] Needs(YamlMappingNode job) => job["needs"] is YamlSequenceNode list
        ? list.Children.Select(n => n.ToString()).Order(StringComparer.Ordinal).ToArray()
        : [job["needs"].ToString()];

    [Fact]
    public void Published_and_installed_checks_share_one_pack_without_waiting_for_each_other()
    {
        var jobs = Jobs(Workflow);
        var pack = (YamlMappingNode)jobs["app-pack"];
        var app = (YamlMappingNode)jobs["app"];
        var installer = (YamlMappingNode)jobs["app-installer"];
        Assert.Equal(["plan"], Needs(pack));
        Assert.Equal(["app-pack", "plan"], Needs(app));
        Assert.Equal(["app-pack", "plan"], Needs(installer));
        Assert.Equal("!cancelled() && (needs.plan.outputs.app == 'true')", app["if"].ToString());
        var packSteps = ((YamlSequenceNode)pack["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var testSteps = ((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.DoesNotContain(packSteps, step => step.Children.TryGetValue("id", out var id) && id.ToString() == "selftest");
        var upload = Assert.Single(packSteps, step => step.Children.TryGetValue("with", out var options) && options is YamlMappingNode with &&
            with.Children.TryGetValue("name", out var name) && name.ToString() == "${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}");
        Assert.False(upload.Children.ContainsKey("if"));
        foreach (var job in new[] { pack, app, installer })
            Assert.All(((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>()
                .Where(step => step.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal)),
                step => Assert.Equal("true", step["with"]["overwrite"].ToString()));
        var download = Assert.Single(testSteps, step =>
            step.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal));
        var input = (YamlMappingNode)download["with"];
        Assert.Equal("${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}", input["name"].ToString());
        Assert.Equal("${{ matrix.out }}/publish", input["path"].ToString());
        Assert.False(input.Children.ContainsKey("run-id"));
        Assert.DoesNotContain(testSteps, step => step.Children.TryGetValue("run", out var run) &&
            (run.ToString().Contains("pack-app.ps1", StringComparison.Ordinal) || run.ToString().Contains("dotnet publish", StringComparison.Ordinal)));
    }

    [Fact]
    public void Published_checks_use_isolated_shadow_shards_and_compare_same_run_sanitized_evidence()
    {
        var jobs = Jobs(Workflow);
        var shards = (YamlMappingNode)jobs["app-shards"];
        Assert.Equal(["app-pack", "plan"], Needs(shards));
        Assert.Equal("!cancelled() && needs.app-pack.result == 'success' && needs.plan.outputs.app == 'true' && vars.AB_CI_APP_SHARDS_SHADOW == 'true' && github.event_name != 'workflow_dispatch'", shards["if"].ToString());
        Assert.Equal("true", shards["continue-on-error"].ToString());
        var matrix = (YamlMappingNode)shards["strategy"]["matrix"];
        Assert.Equal(["1", "2", "3"], ((YamlSequenceNode)matrix["shard"]).Children.Select(s => s.ToString()));
        Assert.Equal(["win-x64"], ((YamlSequenceNode)matrix["runtime"]).Children.Select(s => s.ToString()));
        var leg = Assert.IsType<YamlMappingNode>(Assert.Single(((YamlSequenceNode)matrix["include"]).Children));
        Assert.Equal("windows-latest", leg["runner"].ToString());
        Assert.Equal(["win-x64"], ((YamlSequenceNode)jobs["app-shards-join"]["strategy"]["matrix"]["runtime"]).Children.Select(s => s.ToString()));
        Assert.DoesNotContain(shards.AllNodes.OfType<YamlScalarNode>(), n => n.Value!.Contains("arm64", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("${{ matrix.runner }}", shards["runs-on"].ToString());
        var steps = ((YamlSequenceNode)shards["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.All(steps, s => Assert.Equal("true", s["continue-on-error"].ToString()));
        Assert.All(steps.Take(4), s => Assert.True(s.Children.ContainsKey("id")));
        var source = Assert.Single(steps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal));
        Assert.Equal("${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}", source["with"]["name"].ToString());
        Assert.False(((YamlMappingNode)source["with"]).Children.ContainsKey("run-id"));
        var test = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest");
        Assert.Equal("steps.prepared.outputs.ready == 'true'", test["if"].ToString());
        Assert.Contains("-Shard '${{ matrix.shard }}/3'", test["run"].ToString());
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest-retry");
        var stage = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "stage-shard");
        Assert.Equal("!cancelled() && steps.selftest.outcome == 'success'", stage["if"].ToString());
        Assert.Contains("--stage-out", stage["run"].ToString());
        var upload = Assert.Single(steps, s => s.Children.TryGetValue("with", out var value) &&
            value is YamlMappingNode options && options.Children.TryGetValue("name", out var name) &&
            name.ToString() == "app-shard-${{ github.run_attempt }}-${{ matrix.runtime }}-${{ matrix.shard }}");
        Assert.Equal("steps.stage-shard.outcome == 'success'", upload["if"].ToString());
        Assert.Equal("${{ runner.temp }}/shard-${{ matrix.shard }}.json", upload["with"]["path"].ToString());
        var app = (YamlMappingNode)jobs["app"];
        Assert.Equal(["app-pack", "plan"], Needs(app));
        Assert.Contains(((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>(), s =>
            s.Children.TryGetValue("run", out var run) && run.ToString().StartsWith("./build/app-ci-self-test.ps1 ", StringComparison.Ordinal));
        var comparison = (YamlMappingNode)jobs["app-shards-join"];
        Assert.Equal(["app", "app-shards"], Needs(comparison));
        Assert.Equal("true", comparison["continue-on-error"].ToString());
        var joinSteps = ((YamlSequenceNode)comparison["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.All(joinSteps, s => Assert.Equal("true", s["continue-on-error"].ToString()));
        Assert.All(joinSteps.Take(5), s => Assert.True(s.Children.ContainsKey("id")));
        var download = Assert.Single(joinSteps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal) &&
            ((YamlMappingNode)s["with"]).Children.ContainsKey("pattern"));
        Assert.Equal("app-shard-${{ github.run_attempt }}-${{ matrix.runtime }}-*", download["with"]["pattern"].ToString());
        Assert.False(((YamlMappingNode)download["with"]).Children.ContainsKey("run-id"));
        var join = Assert.Single(joinSteps, s => s.Children.TryGetValue("run", out var run) &&
            run.ToString().Contains("app-self-test-join", StringComparison.Ordinal));
        Assert.Equal("!cancelled() && !contains(steps.*.outcome, 'failure')", join["if"].ToString());
        Assert.Contains("--count 3", join["run"].ToString());
        Assert.Contains("--count 1", join["run"].ToString());
        Assert.Contains("if ($LASTEXITCODE) { exit $LASTEXITCODE }", join["run"].ToString());
        foreach (var index in Enumerable.Range(1, 3)) Assert.Contains($"shard-{index}.json", join["run"].ToString());
        Assert.Equal("compare", join["id"].ToString());
        var incomplete = Assert.Single(joinSteps, s => s.Children.TryGetValue("name", out var name) && name.ToString() == "Record an incomplete shadow comparison");
        Assert.Equal("!cancelled() && steps.compare.outcome != 'success'", incomplete["if"].ToString());
        Assert.Contains("does not count toward promotion", incomplete["run"].ToString());
        Assert.Contains("Add-Content $env:GITHUB_STEP_SUMMARY", incomplete["run"].ToString());
    }

    [Fact]
    public void Main_quality_finishes_without_packaging_but_PRs_and_releases_keep_both_gates()
    {
        var jobs = Jobs(Workflow);
        var quality = (YamlMappingNode)jobs["quality-gate"];
        Assert.Equal(["ha-integration", "light-dotnet", "light-node", "light-pwa", "plan", "product", "product-complete", "runner-pool"], Needs(quality));
        var app = (YamlMappingNode)jobs["app-gate"];
        Assert.Equal(["app", "app-installer", "app-pack", "plan"], Needs(app));
        Assert.Equal("always()", quality["if"].ToString());
        Assert.Equal("always()", app["if"].ToString());
        Assert.Equal(FastRingGateName, quality["name"].ToString());
        Assert.Equal(quality["steps"], app["steps"]);
        var publish = (YamlMappingNode)jobs["publish-gate"];
        Assert.Equal(["app-gate", "quality-gate"], Needs(publish));
        Assert.Contains("&& needs.app-gate.result == 'success' && needs.app-gate.outputs.app == 'success'", publish["if"].ToString());
    }

    internal const string FastRingGateName = "${{ (github.event.pull_request.draft || needs.plan.outputs.fast-ring == 'true') && 'quality-gate (fast ring)' || 'quality-gate' }}";

    static YamlMappingNode Step(YamlMappingNode job, string name) =>
        ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == name);

    // Test-after-review: a ready PR runs the fast ring until both review receipts are on its head, behind a switch, failing open.
    [Fact]
    public void A_ready_PR_runs_the_fast_ring_until_both_receipts_only_when_switched_on_and_fails_open()
    {
        var jobs = Jobs(Workflow);
        var plan = (YamlMappingNode)jobs["plan"];
        Assert.Equal("${{ (github.event.pull_request.draft || steps.receipts.outputs.awaiting == 'true') && 'true' || 'false' }}",
            ((YamlMappingNode)plan["outputs"])["fast-ring"].ToString());
        var receipts = Step(plan, "Review receipts on the head");
        Assert.Equal("receipts", receipts["id"].ToString());
        Assert.Equal("vars.AB_CI_TEST_AFTER_REVIEW == 'true' && github.event_name == 'pull_request' && !github.event.pull_request.draft && github.event.pull_request.head.repo.full_name == github.repository && env.LANDING_CANDIDATE != 'true'",
            receipts["if"].ToString());
        Assert.Equal("true", receipts["continue-on-error"].ToString());
        var script = receipts["run"].ToString();
        Assert.Contains("independent-review", script);
        Assert.Contains("independent-review-2", script);
        // Unreadable statuses run the full ring; only a read that finds fewer than both waits.
        Assert.Matches(@"(?s)if ! n=\$\(gh api.*awaiting=false.*\[ ""\$n"" = ""2"" \].*awaiting=false.*else.*awaiting=true", script);
        foreach (var id in new[] { "whole-ring", "select" })
            Assert.Contains(((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>(),
                s => s.Children.TryGetValue("id", out var i) && i.ToString() == id
                    && ((YamlMappingNode)s["env"])["DRAFT"].ToString() == "${{ github.event.pull_request.draft || steps.receipts.outputs.awaiting == 'true' }}");
        var product = (YamlMappingNode)jobs["product"];
        Assert.Contains("needs.plan.outputs.fast-ring == 'true'", ((YamlMappingNode)product["env"])["TEST_FILTER"].ToString());
        var partial = Step((YamlMappingNode)jobs["quality-gate"], "A draft's result is partial");
        Assert.Equal("${{ needs.plan.outputs.fast-ring }}", ((YamlMappingNode)partial["env"])["FAST_RING"].ToString());
        Assert.Contains("awaiting both review receipts; CI re-runs in full when the second lands", partial["run"].ToString());
    }

    // Landing train, slice T4 (docs/design/landing-train.md): the train's batch is tested as a pull request from landing/NAME.
    // That pull request is known by its author and head branch together, both from the event, behind a variable that is unset
    // until the train exists. It skips the receipt wait and the size cap and nothing else, and no script reads the event.
    [Fact]
    public void A_landing_trains_candidate_is_known_by_author_and_branch_and_skips_only_the_receipt_wait_and_the_size_cap()
    {
        var plan = (YamlMappingNode)Jobs(Workflow)["plan"];
        var steps = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var env = (YamlMappingNode)plan["env"];
        Assert.Equal(["LANDING_CANDIDATE"], env.Children.Keys.Select(k => k.ToString()));
        Assert.Equal("${{ github.event_name == 'pull_request' && vars.AB_LANDING_TRAIN_LOGIN != '' && github.event.pull_request.user.login == vars.AB_LANDING_TRAIN_LOGIN && github.event.pull_request.user.type == 'Bot'"
            + " && github.event.pull_request.head.repo.full_name == github.repository && startsWith(github.event.pull_request.head.ref, 'landing/') }}", env["LANDING_CANDIDATE"].ToString());

        var readers = steps.Where(s => s.Children.TryGetValue("if", out var i) && i.ToString().Contains("LANDING_CANDIDATE", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Review receipts on the head", "Merge rule's static rules (size cap, paired test)"], readers.Select(s => s["name"].ToString()));
        Assert.All(readers, s => Assert.EndsWith(" && env.LANDING_CANDIDATE != 'true'", s["if"].ToString(), StringComparison.Ordinal));
        // Nothing else in the workflow reads it or the variable: no script, job, gate or runner choice changes for a candidate.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(Workflow, "LANDING_CANDIDATE").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(Workflow, @"vars\.AB_LANDING_TRAIN_LOGIN").Count);
        Assert.DoesNotContain("needs.plan.outputs.landing", Workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void CI_after_review_reruns_only_on_both_receipts_with_minimal_permissions()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci-after-review.yml"))));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var on = (YamlMappingNode)root["on"];
        Assert.Equal(["status", "workflow_run"], on.Children.Keys.Select(k => k.ToString()));
        // The CI run's own finish is the durable wakeup: a plan or cancel outlasting the status wakeup's wait is promoted then.
        var finished = (YamlMappingNode)on["workflow_run"];
        Assert.Equal(["CI"], ((YamlSequenceNode)finished["workflows"]).Children.Select(n => n.ToString()));
        Assert.Equal(["completed"], ((YamlSequenceNode)finished["types"]).Children.Select(n => n.ToString()));
        Assert.Empty((YamlMappingNode)root["permissions"]);
        var job = (YamlMappingNode)((YamlMappingNode)root["jobs"])["rerun"];
        Assert.Equal(["actions=write", "contents=read", "pull-requests=read", "statuses=read"],
            ((YamlMappingNode)job["permissions"]).Children.Select(p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal));
        var condition = job["if"].ToString();
        foreach (var part in new[] { "vars.AB_CI_TEST_AFTER_REVIEW == 'true'", "github.event.state == 'success'",
                     "github.event.context == 'independent-review'", "github.event.context == 'independent-review-2'",
                     "github.event_name == 'workflow_run' && github.event.workflow_run.event == 'pull_request'" })
            Assert.Contains(part, condition);
        Assert.Equal("false", ((YamlMappingNode)job["concurrency"])["cancel-in-progress"].ToString());
        var script = string.Join('\n', ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>()
            .Where(s => s.Children.ContainsKey("run")).Select(s => s["run"].ToString()));
        Assert.DoesNotContain("${{", script);
        var both = script.IndexOf("if [ \"$n\" != \"2\" ]", StringComparison.Ordinal);
        var rerun = script.IndexOf("gh run rerun", StringComparison.Ordinal);
        Assert.True(both >= 0 && both < rerun);
        // A push while it waits (A to B) must not let A's cancel or re-run take CI's per-pull-request group from B:
        // the pull request's head and the run's attempt are checked again just before each.
        var cancel = script.IndexOf("gh run cancel", StringComparison.Ordinal);
        var recheck = script.IndexOf("current ||", StringComparison.Ordinal);
        Assert.True(recheck >= 0 && recheck < cancel);
        var again = script.IndexOf("current ||", cancel, StringComparison.Ordinal);
        Assert.True(again > cancel && again < rerun);
        // A plan or cancel still going when the wait runs out ends the job cleanly: the run's finish decides.
        Assert.Contains("the run's own finish will promote it", script);
        Assert.Contains("/attempts/$attempt/jobs", script);
    }

    [Theory]
    [InlineData("app-shards", "    ", "remain a nonblocking shadow")]
    [InlineData("app-shards-join", "    ", "remain a nonblocking shadow")]
    [InlineData("app-shards", "        ", "handle failures at step level")]
    [InlineData("app-shards-join", "        ", "handle failures at step level")]
    public void Shadow_jobs_cannot_be_promoted_without_updating_the_parity_contract(string id, string indent, string message)
    {
        var yaml = Workflow.ReplaceLineEndings("\n");
        var declaration = indent + "continue-on-error: true";
        var at = yaml.IndexOf(declaration, yaml.IndexOf($"\n  {id}:\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(at >= 0);
        yaml = yaml.Remove(at, declaration.Length).Insert(at, indent + "continue-on-error: false");
        var catalog = Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml"));
        Assert.Contains(CiPlan.Check(catalog, yaml), p => p.Message.Contains($"{id} must {message}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("needs.app-pack.result == 'success' && needs.plan.outputs.app == 'true'", "needs.app-pack.result == 'success'")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app, app-installer]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app-installer]")]
    [InlineData("needs: [quality-gate, app-gate]", "needs: [quality-gate]")]
    [InlineData("needs.app-gate.result == 'success'", "needs.app-gate.result != 'failure'")]
    [InlineData("needs.app-gate.outputs.app == 'success'", "needs.app-gate.outputs.app != 'failure'")]
    [InlineData("app: ${{ steps.app.outputs.result }}", "app: success")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app, app-installer]\n    continue-on-error: true")]
    [InlineData("steps: *check-gate-steps", "steps: [{run: 'echo success'}]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]\n    if: always()", "needs: [plan, app-pack, app, app-installer]\n    if: success()")]
    public void A_split_gate_cannot_drop_installer_evidence_or_release_prerequisites(string from, string to)
    {
        var yaml = Workflow.ReplaceLineEndings("\n");
        Assert.Contains(from, yaml);
        var catalog = Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml"));
        Assert.NotEmpty(CiPlan.Check(catalog, yaml.Replace(from, to, StringComparison.Ordinal)));
    }
}
