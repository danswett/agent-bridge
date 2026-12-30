using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class MainLaneYieldTests
{
    static string C(char c) => new(c, 40);
    static readonly DateTimeOffset Now = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);
    const string Repo = "repos/danswett/agent-bridge";

    // Run numbers 104 and 105 share lane main-b (AB_CI_MAIN_LANES 3); 101 is in main-a.
    static string Runs(params (long Id, long Number, char Commit, string Status, long Attempt)[] runs) => JsonSerializer.Serialize(new
    {
        workflow_runs = runs.Select(r => new { id = r.Id, run_number = r.Number, head_sha = C(r.Commit), status = r.Status, run_attempt = r.Attempt, @event = "push", head_branch = "main" }),
    });

    static string Jobs(long id, string plan, params (string Name, string Status, string Label, int Minutes)[] jobs) => JsonSerializer.Serialize(new
    {
        jobs = new[] { new { id = id * 10, name = "plan", status = plan, labels = new[] { "self-hosted", "ab-ci-main" }, created_at = Now.AddMinutes(-40).ToString("O", CultureInfo.InvariantCulture) } }
            .Concat(jobs.Select((j, i) => new { id = id * 10 + i + 1, name = j.Name, status = j.Status, labels = new[] { j.Label },
                created_at = Now.AddMinutes(-j.Minutes).ToString("O", CultureInfo.InvariantCulture) })),
    });

    static string Note(string parent) => JsonSerializer.Serialize(new[] { new { title = "plan-base", message = $"base={C('a')} relied-parent={parent}" } });
    // The commits from the held run's commit to the waiting run's, each with its first parent.
    static string Compare(string status, params (char Commit, char Parent)[] commits) => JsonSerializer.Serialize(new
    {
        status, total_commits = commits.Length,
        commits = commits.Select(c => new { sha = C(c.Commit), parents = new[] { new { sha = C(c.Parent) } } }),
    });
    static string Run(string status, long attempt = 1, char commit = 'b') => JsonSerializer.Serialize(new { status, run_attempt = attempt, head_sha = C(commit) });
    static string JobsPath(long id) => $"{Repo}/actions/runs/{id}/jobs?filter=latest&per_page=100";
    static string NotesPath(long id) => $"{Repo}/check-runs/{id * 10}/annotations?per_page=100";
    static string ComparePath(char from, char to) => $"{Repo}/compare/{C(from)}...{C(to)}";

    static (int Code, string Log, List<string> Cancelled) Yield(string runs, Dictionary<string, string> reads, string? lanes = "3", string? runsLater = null,
        Dictionary<string, string>? readsLater = null, params string[] args)
    {
        var cancelled = new List<string>();
        var listed = 0;
        var seen = new HashSet<string>();
        string Gh(IReadOnlyList<string> a)
        {
            if (a is ["api", "-X", "POST", var path]) { cancelled.Add(path); return ""; }
            if (a[1].Contains("/workflows/", StringComparison.Ordinal)) return listed++ == 0 ? runs : runsLater ?? runs;
            // A path read again later in the tick returns readsLater's answer, if it has one.
            if (!seen.Add(a[1]) && readsLater?.TryGetValue(a[1], out var later) == true) return later;
            return reads.TryGetValue(a[1], out var json) ? json : throw new InvalidOperationException($"gh api {a[1]} failed (1).");
        }
        var env = new Dictionary<string, string?> { ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["AB_CI_MAIN_LANES"] = lanes };
        var log = new StringWriter();
        var code = MainLaneYield.Run(args, log, Gh, k => env.GetValueOrDefault(k), () => Now);
        return (code, log.ToString(), cancelled);
    }

    static Dictionary<string, string> Stuck() => new()
    {
        // x is b's child, so x's run (250) may rely on b's (200); c, x's child, is the waiting run's commit.
        [ComparePath('b', 'c')] = Compare("ahead", ('x', 'b'), ('c', 'x')),
        [JobsPath(200)] = Jobs(200, "completed", ("product (ubuntu-latest, 2/4)", "queued", "ubuntu-latest", 31), ("product (windows-latest, 3/9)", "in_progress", "self-hosted", 35)),
        [$"{Repo}/actions/runs/200"] = Run("in_progress"),
        [$"{Repo}/actions/runs/300"] = Run("pending", commit: 'c'),
        [JobsPath(250)] = Jobs(250, "completed"),
        [NotesPath(250)] = Note("none"),
    };

    static readonly string Jammed = Runs((300, 105, 'c', "pending", 1), (250, 101, 'x', "completed", 1), (200, 104, 'b', "in_progress", 1));

    [Fact]
    public void Cancels_the_run_holding_a_lane_on_a_hosted_pickup_when_a_later_commit_waits_behind_it()
    {
        var (code, log, cancelled) = Yield(Jammed, Stuck());
        Assert.Equal(0, code);
        Assert.Equal([$"{Repo}/actions/runs/200/cancel"], cancelled);
        Assert.Contains("ubuntu-latest", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_that_relied_on_it_keeps_it()
    {
        var runs = Runs((300, 105, 'c', "pending", 1), (250, 101, 'x', "completed", 1), (200, 104, 'b', "in_progress", 1));
        var reads = Stuck();
        reads[JobsPath(250)] = Jobs(250, "completed");
        reads[NotesPath(250)] = Note(C('b'));
        Assert.Empty(Yield(runs, reads).Cancelled);
        reads[NotesPath(250)] = Note("none");
        Assert.Single(Yield(runs, reads).Cancelled);
        reads[JobsPath(250)] = Jobs(250, "in_progress"); // its plan hasn't recorded what it relies on yet
        Assert.Empty(Yield(runs, reads).Cancelled);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(-1)]
    public void A_short_hosted_wait_or_none_keeps_it(int minutes)
    {
        var reads = Stuck();
        reads[JobsPath(200)] = minutes < 0
            ? Jobs(200, "completed", ("product (windows-latest, 3/9)", "queued", "self-hosted", 40))
            : Jobs(200, "completed", ("product (ubuntu-latest, 2/4)", "queued", "ubuntu-latest", minutes));
        var (code, _, cancelled) = Yield(Jammed, reads);
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
    }

    [Theory]
    [InlineData("behind")]
    [InlineData("diverged")]
    [InlineData("identical")]
    public void A_waiting_run_that_does_not_cover_its_commit_keeps_it(string status)
    {
        var reads = Stuck();
        reads[ComparePath('b', 'c')] = Compare(status);
        Assert.Empty(Yield(Jammed, reads).Cancelled);
    }

    [Fact]
    public void Nothing_waits_in_its_lane_or_main_has_no_lanes()
    {
        // 300 is run 101, lane main-a: nothing waits behind 200 in main-b.
        Assert.Empty(Yield(Runs((300, 101, 'c', "pending", 1), (200, 104, 'b', "in_progress", 1)), Stuck()).Cancelled);
        // A re-run has a group of its own.
        Assert.Empty(Yield(Runs((300, 105, 'c', "pending", 1), (200, 104, 'b', "in_progress", 2)), Stuck()).Cancelled);
        var (code, log, cancelled) = Yield(Jammed, Stuck(), lanes: null);
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
        Assert.Contains("no lanes", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dry_run_or_a_run_that_finished_meanwhile_cancels_nothing()
    {
        var (code, log, cancelled) = Yield(Jammed, Stuck(), "3", null, null, "--dry-run");
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
        Assert.Contains("Would cancel run 200", log, StringComparison.Ordinal);
        var reads = Stuck();
        reads[$"{Repo}/actions/runs/200"] = Run("completed");
        Assert.Empty(Yield(Jammed, reads).Cancelled);
    }

    // ir-2: a hosted job that gates nothing (relay-image-sarif) can still wait while the run's release path runs or has run.
    [Theory]
    [InlineData("publish-gate", "in_progress", null, false)]
    [InlineData("publish-gate", "completed", "success", false)]
    [InlineData("sign", "waiting", null, false)]
    [InlineData("publish", "in_progress", null, false)]
    [InlineData("attest", "completed", "success", false)]
    [InlineData("publish-gate", "completed", "skipped", true)]
    public void A_run_whose_release_path_started_keeps_its_lane(string job, string status, string? conclusion, bool cancels)
    {
        var reads = Stuck();
        var jobs = System.Text.Json.Nodes.JsonNode.Parse(Jobs(200, "completed", ("relay-image-sarif", "queued", "ubuntu-latest", 31)))!;
        jobs["jobs"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = 2099, ["name"] = job, ["status"] = status, ["conclusion"] = conclusion,
            ["labels"] = new System.Text.Json.Nodes.JsonArray("ubuntu-latest"), ["created_at"] = Now.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture),
        });
        reads[JobsPath(200)] = jobs.ToJsonString();
        Assert.Equal(cancels ? 1 : 0, Yield(Jammed, reads).Cancelled.Count);
    }

    // Q8 ir: the first jobs read saw no release job, but one started (or the hosted job got its runner) before the cancel.
    [Theory]
    [InlineData("sign", "in_progress", "self-hosted", 0)]
    [InlineData("attest", "queued", "ubuntu-latest", 0)]
    [InlineData("product (ubuntu-latest, 2/4)", "in_progress", "ubuntu-latest", 0)]
    [InlineData("product (ubuntu-latest, 1/4)", "queued", "ubuntu-latest", 1)]
    public void A_release_job_or_pickup_after_the_first_read_cancels_nothing(string job, string status, string label, int cancels)
    {
        var later = new Dictionary<string, string>
        {
            [JobsPath(200)] = Jobs(200, "completed", (job, status, label, 31), ("product (windows-latest, 3/9)", "in_progress", "self-hosted", 35)),
        };
        var (code, log, cancelled) = Yield(Jammed, Stuck(), readsLater: later);
        Assert.Equal(0, code);
        Assert.Equal(cancels, cancelled.Count);
        if (cancels == 0) Assert.Contains("left alone", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_with_more_jobs_than_one_page_cancels_nothing()
    {
        var reads = Stuck();
        var jobs = System.Text.Json.Nodes.JsonNode.Parse(reads[JobsPath(200)])!;
        jobs["total_count"] = 101;
        reads[JobsPath(200)] = jobs.ToJsonString();
        var (code, log, cancelled) = Yield(Jammed, reads);
        Assert.Equal(1, code);
        Assert.Empty(cancelled);
        Assert.Contains("more than one page", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_push_that_arrives_while_it_reads_cancels_nothing_this_tick()
    {
        var later = Runs((310, 106, 'd', "queued", 1), (300, 105, 'c', "pending", 1), (250, 101, 'x', "completed", 1), (200, 104, 'b', "in_progress", 1));
        var (code, log, cancelled) = Yield(Jammed, Stuck(), "3", later);
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
        Assert.Contains("changed while this tick read", log, StringComparison.Ordinal);
    }

    // r4986064828, r4986100683: the waiting run that covers the held run's change was cancelled, re-run or started while the tick read.
    [Theory]
    [InlineData("completed", 1, 'c', 0)]
    [InlineData("pending", 2, 'c', 0)]
    [InlineData("in_progress", 1, 'c', 0)]
    [InlineData("pending", 1, 'd', 0)]
    [InlineData("queued", 1, 'c', 1)]
    public void A_waiting_run_gone_or_changed_before_the_cancel_keeps_it(string status, long attempt, char commit, int cancels)
    {
        var reads = Stuck();
        reads[$"{Repo}/actions/runs/300"] = Run(status, attempt, commit);
        var (code, log, cancelled) = Yield(Jammed, reads);
        Assert.Equal(0, code);
        Assert.Equal(cancels, cancelled.Count);
        if (cancels == 0) Assert.Contains("left alone", log, StringComparison.Ordinal);
    }

    // r4986064845: run ids follow arrival, not commit order, so b's child x can have a run older than b's and still rely on it.
    [Fact]
    public void A_dependent_with_an_older_run_id_keeps_it()
    {
        var runs = Runs((300, 105, 'c', "pending", 1), (190, 101, 'x', "completed", 1), (200, 104, 'b', "in_progress", 1));
        var reads = Stuck();
        reads[JobsPath(190)] = Jobs(190, "completed");
        reads[NotesPath(190)] = Note(C('b'));
        Assert.Empty(Yield(runs, reads).Cancelled);
        reads[NotesPath(190)] = Note("none");
        Assert.Single(Yield(runs, reads).Cancelled);
    }

    // r5093095574: the listing is the newest 100 runs, so b's child x may have a run older than the page; unlisted, it counts as relying.
    [Fact]
    public void A_child_commit_with_no_listed_run_keeps_it()
    {
        var filler = Enumerable.Range(1, 97).Select(i => (400L + i, 200L + i * 10, 'z', "completed", 1L));
        var full = Runs([(300, 105, 'c', "pending", 1), (250, 101, 'x', "completed", 1), (200, 104, 'b', "in_progress", 1), .. filler]);
        Assert.Single(Yield(full, Stuck()).Cancelled);
        var offPage = Runs([(300, 105, 'c', "pending", 1), (200, 104, 'b', "in_progress", 1), .. filler, (299, 990, 'z', "completed", 1)]);
        var (code, _, cancelled) = Yield(offPage, Stuck());
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
    }

    [Fact]
    public void A_compare_listing_fewer_commits_than_it_counts_cancels_nothing()
    {
        var reads = Stuck();
        var compare = System.Text.Json.Nodes.JsonNode.Parse(reads[ComparePath('b', 'c')])!;
        compare["total_commits"] = 251;
        reads[ComparePath('b', 'c')] = compare.ToJsonString();
        var (code, _, cancelled) = Yield(Jammed, reads);
        Assert.Equal(1, code);
        Assert.Empty(cancelled);
    }

    // r5027045774: a dependent re-run after its plan was read keeps its id; its new attempt may plan on the held run.
    [Fact]
    public void A_dependent_re_run_while_it_reads_cancels_nothing_this_tick()
    {
        var later = Runs((300, 105, 'c', "pending", 1), (250, 101, 'x', "queued", 2), (200, 104, 'b', "in_progress", 1));
        var (code, log, cancelled) = Yield(Jammed, Stuck(), "3", later);
        Assert.Equal(0, code);
        Assert.Empty(cancelled);
        Assert.Contains("changed while this tick read", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_read_cancels_nothing()
    {
        var reads = Stuck();
        reads.Remove(ComparePath('b', 'c'));
        var (code, log, cancelled) = Yield(Jammed, reads);
        Assert.Equal(1, code);
        Assert.Empty(cancelled);
        Assert.Contains("Nothing is cancelled", log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100, "3", "main-a")]
    [InlineData(103, "3", "main-a")]
    [InlineData(104, "3", "main-b")]
    [InlineData(106, "3", "main-b")]
    [InlineData(107, "3", "main-c")]
    [InlineData(109, "3", "main-c")]
    [InlineData(100, "2", "main-a")]
    [InlineData(101, "2", "main-b")]
    public void Lanes_match_ci_yml_s_concurrency_group(long number, string lanes, string lane) =>
        Assert.Equal(lane, MainLaneYield.Lane(number, lanes));
}
