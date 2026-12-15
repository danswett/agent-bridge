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
            Assert.Equal(0, MainSpill.Run([], output, a => { asked.Add(a); return Page(runs); }, Env(ahead, outputFile)));
            Assert.Equal($"main-spill={expected}", Assert.Single(File.ReadAllLines(outputFile)));
            var ask = Assert.Single(asked);
            Assert.Equal(["api", "repos/danswett/agent-bridge/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"], ask);
        }
        finally { File.Delete(outputFile); }
    }

    [Theory]
    [InlineData("", "valid")]
    [InlineData("0", "valid")]
    [InlineData("101", "valid")]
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

    // A spilled run's Windows list and product-complete leave ab-ci-main; the routing pin (ProductHybrid) holds product's half.
    [Fact]
    public void The_plan_feeds_main_spill_to_product_complete_only_from_a_gated_fail_open_step()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var plan = (YamlMappingNode)jobs["plan"];
        Assert.Equal("${{ steps.main-spill.outputs.main-spill }}", ((YamlMappingNode)plan["outputs"])["main-spill"].ToString());
        var step = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "main-spill");
        Assert.Equal("github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_SPILL_AHEAD != ''", step["if"].ToString());
        Assert.Equal("true", step["continue-on-error"].ToString());
        Assert.Contains("needs.plan.outputs.main-spill != 'true'", RunnerRouting.MainPushShards, StringComparison.Ordinal);
        var complete = ((YamlMappingNode)jobs["product-complete"])["runs-on"].ToString();
        Assert.Contains("github.ref == 'refs/heads/main' && needs.plan.outputs.main-spill != 'true' && fromJSON(", complete, StringComparison.Ordinal);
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
