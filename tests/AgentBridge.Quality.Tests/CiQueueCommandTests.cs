using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public class CiQueueCommandTests
{
    static string At(double minutes) => DateTimeOffset.Parse("2026-12-05T08:00:00Z")
        .AddMinutes(minutes).ToString("O");
    static JsonObject Job(double wait, string label = "windows-latest") => new()
    {
        ["name"] = "product", ["labels"] = new JsonArray(label),
        ["created_at"] = At(5), ["started_at"] = At(5 + wait)
    };
    static JsonObject Run(int id, string kind, params JsonObject[] jobs) => new()
    {
        ["id"] = id, ["event"] = kind, ["head_branch"] = "main",
        ["path"] = ".github/workflows/ci.yml", ["created_at"] = At(0),
        ["jobs_total_count"] = jobs.Length, ["jobs"] = new JsonArray(jobs.Select(j => (JsonNode)j).ToArray())
    };
    static JsonObject Capacity(double from = 5, double until = 30, bool? idle = true) => new()
    {
        ["from"] = At(from), ["until"] = At(until), ["idle"] = idle
    };
    static JsonObject Snapshot(params JsonObject[] runs) => new()
    {
        ["from"] = At(0), ["until"] = At(60), ["total_count"] = runs.Length,
        ["workflow_runs"] = new JsonArray(runs.Select(r => r.DeepClone()).ToArray()),
        ["hosted_capacity"] = new JsonArray(Capacity())
    };

    [Fact]
    public void Main_p95_uses_unrounded_nearest_rank_of_each_runs_longest_Windows_queue()
    {
        var runs = Enumerable.Range(1, 20).Select(i => Run(i, "push",
            Job(i == 20 ? 100 : 1.999), Job(0), Job(200, "ubuntu-latest"))).ToArray();
        var (code, result) = Report(Snapshot(runs));
        Assert.Equal(0, code);
        Assert.Equal(1.999, result["mainQueueP95Minutes"]!.GetValue<double>(), 8);
        Assert.False(result["mainQueueBreach"]!.GetValue<bool>());
        runs[0]["jobs"]![0]!["started_at"] = At(7);
        (code, result) = Report(Snapshot(runs));
        Assert.Equal(1, code);
        Assert.Equal(2, result["mainQueueP95Minutes"]!.GetValue<double>());
        Assert.True(result["mainQueueBreach"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(10, true, 0, false)]
    [InlineData(10.001, true, 1, true)]
    [InlineData(11, false, 0, false)]
    public void PR_wait_threshold_is_strict_and_requires_idle_capacity_during_that_wait(
        double wait, bool idle, int expectedCode, bool breach)
    {
        var snapshot = Snapshot(Run(1, "push", Job(0)), Run(2, "pull_request", Job(wait), Job(99, "ubuntu-latest")));
        snapshot["hosted_capacity"]![0]!["idle"] = idle;
        var (code, result) = Report(snapshot);
        Assert.Equal(expectedCode, code);
        Assert.Equal(wait, result["longestPrWindowsWaitMinutes"]!.GetValue<double>(), 8);
        Assert.Equal(breach, result["prIdleCapacityBreach"]!.GetValue<bool>());
    }

    [Fact]
    public void Every_long_wait_is_checked_not_only_the_longest_and_endpoints_do_not_overlap()
    {
        var snapshot = Snapshot(Run(1, "push", Job(0)), Run(2, "pull_request", Job(11)), Run(3, "pull_request", Job(20)));
        snapshot["workflow_runs"]![2]!["jobs"]![0]!["created_at"] = At(30);
        snapshot["workflow_runs"]![2]!["jobs"]![0]!["started_at"] = At(50);
        snapshot["hosted_capacity"] = new JsonArray(Capacity(0, 5, false), Capacity(5, 16), Capacity(16, 60, false));
        var (code, result) = Report(snapshot);
        Assert.Equal(1, code);
        Assert.True(result["prIdleCapacityBreach"]!.GetValue<bool>());
        snapshot["hosted_capacity"] = new JsonArray(Capacity(0, 5), Capacity(5, 16, false), Capacity(16, 60));
        snapshot["workflow_runs"]!.AsArray().RemoveAt(2);
        snapshot["total_count"] = 2;
        (code, result) = Report(snapshot);
        Assert.Equal(0, code);
        Assert.False(result["prIdleCapacityBreach"]!.GetValue<bool>());
    }

    [Fact]
    public void Self_hosted_Windows_counts_but_skipped_unstarted_legs_do_not()
    {
        var windows = Job(1);
        windows["labels"] = new JsonArray("self-hosted", "Windows", "x64", "ab-ci-main");
        var skipped = Job(99);
        skipped["started_at"] = null;
        skipped["conclusion"] = "skipped";
        var (code, result) = Report(Snapshot(Run(1, "push", windows, skipped)));
        Assert.Equal(0, code);
        Assert.Equal(1, result["mainQueueP95Minutes"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"from":"2026-12-05T08:05:00Z","until":"2026-12-05T08:10:00Z","idle":false}]""")]
    [InlineData("""[{"from":"2026-12-05T08:05:00Z","until":"2026-12-05T08:30:00Z","idle":null}]""")]
    public void Missing_gapped_or_unknown_capacity_never_reports_a_pass(string capacity)
    {
        var snapshot = Snapshot(Run(1, "push", Job(0)), Run(2, "pull_request", Job(11)));
        snapshot["hosted_capacity"] = JsonNode.Parse(capacity);
        var (code, result) = Report(snapshot);
        Assert.Equal(2, code);
        Assert.Null(result["prIdleCapacityBreach"]);
    }

    [Fact]
    public void Window_branch_workflow_and_event_filters_ignore_unrelated_runs()
    {
        var snapshot = Snapshot(Run(1, "push", Job(1)), Run(2, "push", Job(99)),
            Run(3, "push", Job(99)), Run(4, "workflow_dispatch", Job(99)), Run(5, "push", Job(99)));
        snapshot["workflow_runs"]![1]!["created_at"] = At(60);
        snapshot["workflow_runs"]![2]!["head_branch"] = "other";
        snapshot["workflow_runs"]![4]!["path"] = ".github/workflows/other.yml";
        Assert.Equal(1, Report(snapshot).Result["mainQueueP95Minutes"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("jobs")]
    [InlineData("labels")]
    [InlineData("started_at")]
    public void Unread_or_unstarted_jobs_are_incomplete_not_zero(string missing)
    {
        var snapshot = Snapshot(Run(1, "push", Job(1)));
        if (missing == "jobs") snapshot["workflow_runs"]![0]!.AsObject().Remove(missing);
        else snapshot["workflow_runs"]![0]!["jobs"]![0]!.AsObject().Remove(missing);
        var (code, result) = Report(snapshot);
        Assert.Equal(2, code);
        Assert.Null(result["mainQueueBreach"]);
        Assert.NotEmpty(result["unknown"]!.AsArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Partial_run_or_job_pages_never_prove_the_targets(bool runPage)
    {
        var snapshot = Snapshot(Run(1, "push", Job(1)));
        if (runPage) snapshot["total_count"] = 2;
        else snapshot["workflow_runs"]![0]!["jobs_total_count"] = 2;
        var (code, result) = Report(snapshot);
        Assert.Equal(2, code);
        Assert.Null(result["mainQueueBreach"]);
    }

    [Theory]
    [InlineData("reversed")]
    [InlineData("duplicate")]
    [InlineData("offset")]
    [InlineData("overlap")]
    public void Malformed_evidence_is_refused_before_any_output(string defect)
    {
        var snapshot = Snapshot(Run(1, "push", Job(1)));
        if (defect == "reversed") snapshot["workflow_runs"]![0]!["jobs"]![0]!["started_at"] = At(4);
        if (defect == "duplicate") snapshot["workflow_runs"]!.AsArray().Add(snapshot["workflow_runs"]![0]!.DeepClone());
        if (defect == "offset") snapshot["from"] = "2026-12-05T08:00:00";
        if (defect == "overlap") snapshot["hosted_capacity"]!.AsArray().Add(Capacity());
        Assert.Throws<FormatException>(() => Report(snapshot));
    }

    static (int Code, JsonObject Result) Report(JsonObject snapshot)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var file = Path.Combine(folder, "queue.json");
            File.WriteAllText(file, snapshot.ToJsonString());
            using var output = new StringWriter();
            var code = Program.Run(["ci-queue", "--snapshot", file], output);
            return (code, JsonNode.Parse(output.ToString())!.AsObject());
        }
        finally { Fixture.Delete(folder); }
    }
}
