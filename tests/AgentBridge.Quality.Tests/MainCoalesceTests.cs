using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class MainCoalesceTests
{
    // Main's commits a (the base) .. e (this run's head), each the next one's first parent.
    static string C(char c) => new(c, 40);
    static readonly string RevList = string.Join('\n', "bcde".Select(c => $"{C(c)} {C((char)(c - 1))}")) + '\n';
    const long Own = 900;

    static string Runs(params (long Id, char Commit, string Status, long Attempt)[] runs) => JsonSerializer.Serialize(new
    {
        workflow_runs = runs.Select(r => new { id = r.Id, head_sha = C(r.Commit), status = r.Status, run_attempt = r.Attempt, @event = "push", head_branch = "main" }),
    });

    static string Jobs(long id, string plan, params string[] shards) => JsonSerializer.Serialize(new
    {
        jobs = new[] { new { id = id * 10, name = "plan", status = plan } }
            .Concat(shards.Select((s, i) => new { id = id * 10 + i + 1, name = $"product (windows-latest, {i + 1}/9)", status = s })),
    });

    static string Note(string parent) => JsonSerializer.Serialize(new[] { new { title = "plan-base", message = $"base={C('a')} relied-parent={parent}" } });

    static (int Code, string[] Output, string Log, List<string> Asked) Coalesce(string runs, Dictionary<string, string> reads, string? revList = null)
    {
        var outputFile = Path.GetTempFileName();
        File.Delete(outputFile);
        try
        {
            var asked = new List<string>();
            string Gh(IReadOnlyList<string> a)
            {
                asked.Add(a[1]);
                if (a[1].Contains("/workflows/", StringComparison.Ordinal)) return runs;
                return reads.TryGetValue(a[1], out var json) ? json : throw new InvalidOperationException($"gh api {a[1]} failed (1).");
            }
            var env = new Dictionary<string, string?>
            {
                ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["GITHUB_RUN_ID"] = Own.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["GITHUB_SHA"] = C('e'), ["PLAN_BASE"] = C('a'), ["GITHUB_OUTPUT"] = outputFile,
            };
            var log = new StringWriter();
            var code = MainCoalesce.Run([], log, Gh, a =>
            {
                Assert.Equal(["rev-list", "--parents", $"{C('a')}..{C('e')}"], a);
                return revList ?? RevList;
            }, k => env.GetValueOrDefault(k));
            return (code, File.Exists(outputFile) ? File.ReadAllLines(outputFile) : [], log.ToString(), asked);
        }
        finally { File.Delete(outputFile); }
    }

    static string JobsPath(long id) => $"repos/danswett/agent-bridge/actions/runs/{id}/jobs?filter=latest&per_page=100";
    static string NotesPath(long id) => $"repos/danswett/agent-bridge/check-runs/{id * 10}/annotations?per_page=100";

    [Fact]
    public void Lists_earlier_first_attempt_runs_after_the_base_whose_shards_have_not_started()
    {
        var runs = Runs((Own + 1, 'e', "queued", 1), (Own, 'e', "in_progress", 1), (400, 'd', "in_progress", 1), (300, 'c', "queued", 1),
            (250, 'd', "queued", 2), (200, 'b', "in_progress", 1), (150, 'b', "completed", 1), (100, 'a', "in_progress", 1));
        var (code, output, _, asked) = Coalesce(runs, new()
        {
            [JobsPath(400)] = Jobs(400, "completed", "queued", "in_progress"), // a shard has started: it runs on
            [JobsPath(300)] = Jobs(300, "completed", "queued"),
            [NotesPath(300)] = Note("none"),
            [JobsPath(200)] = Jobs(200, "completed", "queued", "waiting"),
            [NotesPath(400)] = Note("none"),
            [JobsPath(250)] = Jobs(250, "completed"),
            [NotesPath(250)] = Note("none"),
        });

        Assert.Equal(0, code);
        // Not the newer run, a re-run, a finished run or one at the base; the runs on d and c relied on nothing.
        Assert.Equal(["coalesce=200 300"], output);
        Assert.DoesNotContain(JobsPath(100), asked);
        Assert.DoesNotContain(JobsPath(150), asked);
    }

    [Fact]
    public void A_listed_run_that_relies_on_its_parent_keeps_that_parent_since_it_may_start_before_it_is_cancelled()
    {
        var runs = Runs((Own, 'e', "in_progress", 1), (400, 'd', "completed", 1), (300, 'c', "queued", 1), (200, 'b', "queued", 1));
        var (code, output, _, _) = Coalesce(runs, new()
        {
            [JobsPath(400)] = Jobs(400, "completed", "completed"),
            [NotesPath(400)] = Note("none"),
            [JobsPath(300)] = Jobs(300, "completed", "queued"),
            [NotesPath(300)] = Note(C('b')),
            [JobsPath(200)] = Jobs(200, "completed", "queued"),
        });

        Assert.Equal(0, code);
        Assert.Equal(["coalesce=300"], output);
    }

    [Theory]
    [InlineData("record relies on c")]
    [InlineData("no record")]
    [InlineData("malformed record")]
    [InlineData("plan unfinished")]
    public void A_run_left_running_on_a_child_commit_keeps_the_parent_it_may_rely_on_and_the_chain_under_it(string record)
    {
        var runs = Runs((Own, 'e', "in_progress", 1), (400, 'd', "completed", 1), (300, 'c', "in_progress", 1), (200, 'b', "queued", 1));
        var reads = new Dictionary<string, string>
        {
            [JobsPath(400)] = Jobs(400, record == "plan unfinished" ? "in_progress" : "completed", "completed"),
            [JobsPath(300)] = Jobs(300, "in_progress"),
            [JobsPath(200)] = Jobs(200, "completed", "queued"),
        };
        if (record == "record relies on c") reads[NotesPath(400)] = Note(C('c'));
        if (record == "no record") reads[NotesPath(400)] = "[]";
        if (record == "malformed record") reads[NotesPath(400)] = JsonSerializer.Serialize(new[] { new { title = "plan-base", message = "relied-parent=none" } });

        var (code, output, _, _) = Coalesce(runs, reads);

        // A finished run that relied on c turns red if c is cancelled; c then keeps running, and so does b, which c's unfinished plan may rely on.
        Assert.Equal(0, code);
        Assert.Equal(["coalesce="], output);
    }

    [Fact]
    public void A_merged_branch_commit_is_listed_by_the_first_parent_its_merge_does_not_rely_on()
    {
        // e merges x into d: x's run is covered by this run's diff, and a run relies only on its first parent's.
        var revList = $"{C('e')} {C('d')} {C('f')}\n{C('f')} {C('a')}\n{C('d')} {C('a')}\n";
        var runs = Runs((Own, 'e', "in_progress", 1), (400, 'd', "in_progress", 1), (300, 'f', "queued", 1));
        var (code, output, _, _) = Coalesce(runs, new()
        {
            [JobsPath(400)] = Jobs(400, "completed", "in_progress"),
            [JobsPath(300)] = Jobs(300, "completed", "queued"),
        }, revList);

        Assert.Equal(0, code);
        Assert.Equal(["coalesce=300"], output);
    }

    [Fact]
    public void A_child_commit_with_no_run_on_the_page_keeps_its_parent()
    {
        var runs = Runs((Own, 'e', "in_progress", 1), (300, 'c', "queued", 1), (200, 'b', "queued", 1));
        var (code, output, _, _) = Coalesce(runs, new() { [JobsPath(300)] = Jobs(300, "in_progress"), [JobsPath(200)] = Jobs(200, "in_progress") });

        // d has no run to read, so c stays; then c's unfinished plan may yet rely on b, so b stays too.
        Assert.Equal(0, code);
        Assert.Equal(["coalesce="], output);
    }

    [Theory]
    [InlineData("runs")]
    [InlineData("jobs")]
    [InlineData("history")]
    public void Any_failed_read_lists_nothing(string failing)
    {
        var runs = failing == "runs" ? "{\"message\":\"Bad credentials\"}" : Runs((Own, 'e', "in_progress", 1), (300, 'c', "queued", 1));
        var (code, output, log, _) = Coalesce(runs, failing == "jobs" ? [] : new() { [JobsPath(300)] = Jobs(300, "in_progress") },
            failing == "history" ? "not a commit\n" : null);

        Assert.Equal(1, code);
        Assert.Empty(output);
        Assert.Contains("Nothing is cancelled.", log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_workflow_lists_from_plan_and_cancels_from_its_own_job_that_reads_each_run_again()
    {
        var text = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var plan = (YamlMappingNode)jobs["plan"];
        var steps = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var list = steps.Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "main-coalesce");
        var coalesce = (YamlMappingNode)jobs["coalesce"];
        var permissions = (YamlMappingNode)coalesce["permissions"];
        var script = ((YamlMappingNode)((YamlSequenceNode)coalesce["steps"]).Children.Single())["run"].ToString();
        var wholeRing = steps.Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "whole-ring")["run"].ToString();

        Assert.Equal("${{ steps.main-coalesce.outputs.coalesce }}", ((YamlMappingNode)plan["outputs"])["coalesce"].ToString());
        Assert.Contains("vars.AB_CI_COALESCE == 'true' && steps.whole-ring.outputs.base-known == 'true'", list["if"].ToString(), StringComparison.Ordinal);
        Assert.Equal("${{ steps.whole-ring.outputs.base }}", ((YamlMappingNode)list["env"])["PLAN_BASE"].ToString());
        Assert.Equal("write", Assert.Single(permissions.Children).Value.ToString());
        Assert.Equal("actions", permissions.Children.Single().Key.ToString());
        // The same started test as MainCoalesce.ReadJobs and the whole-ring step's, read just before each cancel.
        const string Started = """[.jobs[] | select((.name | startswith("product (")) and .status != "queued" and .status != "waiting" and .status != "pending" and .status != "requested")] | length""";
        Assert.Contains(Started, script, StringComparison.Ordinal);
        Assert.Contains(Started, wholeRing, StringComparison.Ordinal);
        Assert.Contains("""select(.status != "completed" and .event == "push" and .head_branch == "main" and .run_attempt == 1 and .path == ".github/workflows/ci.yml")""", script, StringComparison.Ordinal);
        Assert.True(script.IndexOf(Started, StringComparison.Ordinal) < script.IndexOf("/cancel", StringComparison.Ordinal));
        Assert.Contains("if ($env:COALESCE -ne 'true') { $relied = $parent; continue }", wholeRing, StringComparison.Ordinal);
    }
}
