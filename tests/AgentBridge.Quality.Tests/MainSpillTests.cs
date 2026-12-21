using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class MainSpillTests
{
    static string Page(params (long Id, string Status, string Event, string Branch)[] runs) => JsonSerializer.Serialize(new
    {
        total_count = runs.Length,
        workflow_runs = runs.Select(r => new { id = r.Id, status = r.Status, @event = r.Event, head_branch = r.Branch }),
    });

    [Fact]
    public void Counts_only_earlier_unfinished_main_push_runs()
    {
        var page = Page(
            (900, "queued", "push", "main"), // newer than this run
            (500, "in_progress", "push", "main"),
            (400, "queued", "push", "main"),
            (300, "completed", "push", "main"),
            (200, "waiting", "push", "main"),
            (150, "queued", "workflow_dispatch", "main"),
            (100, "queued", "push", "lane/x"));
        Assert.Equal(3, MainSpill.Earlier(page, 600));
    }

    static string Jobs(params (string Name, string Status, string Label)[] jobs) => Jobs(false, jobs);

    static string Jobs(bool spilled, params (string Name, string Status, string Label)[] jobs) => Jobs(spilled, false, jobs);

    static string Jobs(bool spilled, bool releasePool, params (string Name, string Status, string Label)[] jobs) => JsonSerializer.Serialize(new
    {
        total_count = jobs.Length,
        jobs = jobs.Select(j => new
        {
            name = j.Name, status = j.Status, labels = new[] { j.Label },
            steps = j.Name == "plan"
                ? new[]
                {
                    new { name = MainSpill.Marker, conclusion = spilled ? "success" : "skipped" },
                    new { name = MainSpill.ReleaseMarker, conclusion = releasePool ? "success" : "skipped" },
                }
                : [],
        }),
    });

    const string Main = "ab-ci-main";
    const string Hosted = "ubuntu-latest";
    const string Shard7 = "product (windows-latest, 7/9)";
    const string Shard2 = "product (windows-latest, 2/9)";

    [Fact]
    public void A_run_holds_the_pool_until_plan_finishes_and_while_a_pool_job_is_unfinished()
    {
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "queued", Main))));
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "in_progress", Main), ("quality-gate", "queued", Hosted))));
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard7, "queued", Main))));
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), ("product-complete", "in_progress", Main))));
        Assert.True(MainSpill.HoldsPool(Jobs(true, ("plan", "completed", Main), ("product-complete", "queued", Main))));
        Assert.True(MainSpill.HoldsPool("""{"jobs":[]}"""));
    }

    [Fact]
    public void A_run_that_did_not_spill_holds_the_pool_until_its_product_complete_is_listed()
    {
        // product-complete isn't listed until every shard finishes; it runs on the pool even with no shard admitted there.
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard7, "completed", Main), (Shard2, "in_progress", "windows-latest"))));
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard2, "in_progress", "windows-latest"),
            ("product (ubuntu-latest, 2/4)", "in_progress", "ubuntu-latest"))));
        // ... but not while a hosted shard still waits for a runner: that product-complete is far off.
        Assert.False(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard2, "queued", "windows-latest"))));
        Assert.False(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard7, "completed", Main), (Shard2, "in_progress", "windows-latest"),
            ("product (ubuntu-latest, 2/4)", "queued", "ubuntu-latest"))));
        Assert.False(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard2, "waiting", "windows-latest"))));
        // A shard on the pool still holds it, started or not.
        Assert.True(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard7, "queued", Main), (Shard2, "queued", "windows-latest"))));
        // Every shard done (a cancelled run's too) and product-complete done: only hosted always() jobs remain.
        Assert.False(MainSpill.HoldsPool(Jobs(("plan", "completed", Main), (Shard7, "completed", Main), (Shard2, "completed", "windows-latest"),
            ("product-complete", "completed", Main), ("quality-gate", "queued", Hosted))));
    }

    [Fact]
    public void A_spilled_or_hosted_run_frees_the_pool_once_plan_finishes()
    {
        Assert.False(MainSpill.HoldsPool(Jobs(true, ("plan", "completed", Main), (Shard7, "in_progress", "windows-latest"),
            ("quality-gate", "queued", Hosted))));
        Assert.False(MainSpill.HoldsPool(Jobs(("plan", "in_progress", Hosted), (Shard7, "in_progress", "windows-latest"))));
    }

    [Fact]
    public void A_run_whose_product_complete_takes_the_release_pool_holds_it_only_through_pool_jobs()
    {
        Assert.False(MainSpill.HoldsPool(Jobs(false, true, ("plan", "completed", Main), (Shard7, "completed", Main),
            (Shard2, "in_progress", "windows-latest"))));
        Assert.True(MainSpill.HoldsPool(Jobs(false, true, ("plan", "completed", Main), (Shard7, "in_progress", Main),
            (Shard2, "in_progress", "windows-latest"))));
        Assert.True(MainSpill.HoldsPool(Jobs(false, true, ("plan", "in_progress", Main))));
    }

    [Fact]
    public void Runs_that_no_longer_hold_the_pool_do_not_spill_and_unreadable_ones_count()
    {
        var outputFile = Path.GetTempFileName();
        File.Delete(outputFile);
        try
        {
            var runs = Page((500, "queued", "push", "main"), (400, "queued", "push", "main"), (300, "in_progress", "push", "main"));
            var drained = Jobs(("plan", "completed", Main), ("product-complete", "completed", Main), ("quality-gate", "queued", Hosted));
            var asked = new List<string>();
            string Gh(IReadOnlyList<string> a)
            {
                asked.Add(a[1]);
                return a[1] switch
                {
                    var p when p.Contains("/workflows/", StringComparison.Ordinal) => runs,
                    var p when p.Contains("/runs/300/", StringComparison.Ordinal) => throw new InvalidOperationException("gh api failed (1)."),
                    _ => drained,
                };
            }
            var output = new StringWriter();
            Assert.Equal(0, MainSpill.Run([], output, Gh, Env("2", outputFile)));
            Assert.Equal("main-spill=false", Assert.Single(File.ReadAllLines(outputFile)));
            Assert.Equal(["repos/danswett/agent-bridge/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100",
                "repos/danswett/agent-bridge/actions/runs/500/jobs?filter=latest&per_page=100",
                "repos/danswett/agent-bridge/actions/runs/400/jobs?filter=latest&per_page=100",
                "repos/danswett/agent-bridge/actions/runs/300/jobs?filter=latest&per_page=100"], asked);
            Assert.Contains("3 earlier main-push run(s) unfinished, 1 counted holding ab-ci-main", output.ToString());
            Assert.Contains("run 300's jobs unreadable", output.ToString());
        }
        finally { File.Delete(outputFile); }
    }

    [Theory]
    [InlineData(MainSpill.MaxReads, "false")]
    [InlineData(MainSpill.MaxReads + 1, "true")]
    public void A_burst_of_drained_runs_is_read_up_to_the_cap(int drainedRuns, string expected)
    {
        var outputFile = Path.GetTempFileName();
        File.Delete(outputFile);
        try
        {
            var runs = Page([.. Enumerable.Range(1, drainedRuns).Select(i => ((long)i, "queued", "push", "main"))]);
            var drained = Jobs(("plan", "completed", Main), ("product-complete", "completed", Main), ("quality-gate", "queued", Hosted));
            var reads = 0;
            var output = new StringWriter();
            Assert.Equal(0, MainSpill.Run([], output, a => reads++ == 0 ? runs : drained, Env("1", outputFile)));
            Assert.Equal($"main-spill={expected}", Assert.Single(File.ReadAllLines(outputFile)));
            Assert.Equal(1 + MainSpill.MaxReads, reads);
        }
        finally { File.Delete(outputFile); }
    }

    [Theory]
    [InlineData("2", 2, "true")]
    [InlineData("2", 1, "false")]
    [InlineData("1", 1, "true")]
    [InlineData("3", 2, "false")]
    public void Spills_at_the_threshold(string ahead, int unfinished, string expected)
    {
        var outputFile = Path.GetTempFileName();
        File.Delete(outputFile);
        try
        {
            var runs = Enumerable.Range(1, unfinished).Select(i => ((long)i, "queued", "push", "main")).ToArray();
            var asked = new List<IReadOnlyList<string>>();
            var output = new StringWriter();
            var holding = Jobs(("plan", "completed", Main), ("product (windows-latest, 7/9)", "queued", Main));
            Assert.Equal(0, MainSpill.Run([], output, a => { asked.Add(a); return asked.Count == 1 ? Page(runs) : holding; }, Env(ahead, outputFile)));
            Assert.Equal($"main-spill={expected}", Assert.Single(File.ReadAllLines(outputFile)));
            Assert.Equal(["api", "repos/danswett/agent-bridge/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"], asked[0]);
            // Reading stops once the threshold is reached.
            Assert.Equal(1 + Math.Min(unfinished, int.Parse(ahead)), asked.Count);
        }
        finally { File.Delete(outputFile); }
    }

    [Theory]
    [InlineData("", "valid")]
    [InlineData("0", "valid")]
    [InlineData("21", "valid")]
    [InlineData("two", "valid")]
    [InlineData("2", "gh-fails")]
    [InlineData("2", "malformed")]
    public void Any_failure_writes_nothing_so_the_run_keeps_the_pool(string ahead, string scenario)
    {
        var outputFile = Path.GetTempFileName();
        File.Delete(outputFile);
        try
        {
            string Gh(IReadOnlyList<string> _) => scenario switch
            {
                "gh-fails" => throw new InvalidOperationException("gh api failed (1)."),
                "malformed" => """{"workflow_runs":[{"id":"x"}]}""",
                _ => Page((1, "queued", "push", "main"), (2, "queued", "push", "main")),
            };
            var output = new StringWriter();
            Assert.Equal(1, MainSpill.Run([], output, Gh, Env(ahead, outputFile)));
            Assert.False(File.Exists(outputFile));
            Assert.Contains("This run keeps ab-ci-main.", output.ToString());
        }
        finally { File.Delete(outputFile); }
    }

    // The routing itself is evaluated in CiRunnerRoutingTests; the routing pin (ProductHybrid) holds product's expression.
    [Fact]
    public void The_plan_computes_main_spill_only_in_a_gated_fail_open_step()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var plan = (YamlMappingNode)jobs["plan"];
        Assert.Equal("${{ steps.main-spill.outputs.main-spill }}", ((YamlMappingNode)plan["outputs"])["main-spill"].ToString());
        var step = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "main-spill");
        Assert.Equal("github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_SPILL_AHEAD != '' && vars.AB_CI_MAIN_LANES != '2' && vars.AB_CI_MAIN_LANES != '3'", step["if"].ToString());
        Assert.Equal("true", step["continue-on-error"].ToString());
        // A later run's main-spill reads the decision from this step's conclusion.
        var marker = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var name) && name.ToString() == MainSpill.Marker);
        Assert.Equal("steps.main-spill.outputs.main-spill == 'true'", marker["if"].ToString());
        var releaseMarker = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var name) && name.ToString() == MainSpill.ReleaseMarker);
        // Exactly when product-complete's runs-on picks ab-ci-release on a push (RunnerRouting.CompletePools).
        Assert.Equal("github.event_name == 'push' && steps.release-in-flight.outputs.release == 'false'", releaseMarker["if"].ToString());
        Assert.StartsWith("(needs.runner-pool.result == 'success' && contains(fromJSON(needs.runner-pool.outputs.borrow || '[]'), matrix.shard) || needs.plan.outputs.main-spill != 'true' && (", RunnerRouting.ProductCapacity, StringComparison.Ordinal);
    }

    static Func<string, string?> Env(string ahead, string outputFile) => name => name switch
    {
        "GITHUB_OUTPUT" => outputFile,
        "GITHUB_REPOSITORY" => "danswett/agent-bridge",
        "GITHUB_RUN_ID" => "1000",
        MainSpill.Variable => ahead,
        _ => null,
    };
}
