using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public class MergeRuleBackstopCommandTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-11T20:00:00Z", CultureInfo.InvariantCulture);
    const string Root = "repos/example/repo/actions";
    const string History = Root + "/workflows/merge-rule.yml/runs?event=schedule&status=completed&per_page=10";
    static string Queue(string status) => $"{Root}/workflows/merge-rule.yml/runs?status={status}&per_page=100";
    static string Jobs(long id) => $"{Root}/runs/{id}/jobs?filter=latest&per_page=100";

    [Theory]
    [InlineData("fresh", false, false)]
    [InlineData("pending", false, false)]
    [InlineData("waiting", false, false)]
    [InlineData("empty", true, false)]
    [InlineData("self", true, false)]
    [InlineData("cron-dispatch", true, false)]
    [InlineData("completed-cancelled", true, false)]
    [InlineData("skipped-job", true, false)]
    [InlineData("sweep", true, false)]
    [InlineData("merge-job", true, false)]
    [InlineData("carry-job", true, false)]
    [InlineData("running-writer", true, false)]
    [InlineData("legacy", true, true)]
    [InlineData("uncertain-second", true, true)]
    [InlineData("no-jobs", true, false)]
    [InlineData("tick-10", false, false)]
    [InlineData("tick-30", true, true)]
    [InlineData("failed-writer", false, false)]
    [InlineData("skipped-writer", true, true)]
    [InlineData("cancelled-writer", true, true)]
    [InlineData("no-writer", true, true)]
    [InlineData("history-failure", true, true)]
    [InlineData("oldest-31", true, true)]
    [InlineData("boundary-30", true, true)]
    [InlineData("queue-failure", true, true)]
    [InlineData("jobs-failure", true, true)]
    [InlineData("writer-self", true, true)]
    [InlineData("writer-name", true, true)]
    [InlineData("writer-running", true, true)]
    [InlineData("writer-boundary", true, true)]
    public void Offline_cases_keep_the_cron_decision(string scenario, bool proceed, bool warn)
    {
        var f = new Fixture();
        var at = Now;
        switch (scenario)
        {
            case "pending": f.Runs[0]["status"] = "pending"; f.Work[1][0]!["status"] = "pending"; break;
            case "waiting": f.Runs[0]["event"] = "workflow_run"; f.Runs[0]["status"] = "waiting"; f.Work[1][0]!["status"] = "waiting"; break;
            case "empty": f.Runs.Clear(); break;
            case "self": f.Runs[0]["id"] = 99; break;
            case "cron-dispatch": f.Runs[0]["event"] = "schedule"; f.Runs.Add(Run(2, "workflow_dispatch")); break;
            case "completed-cancelled": f.Runs[0]["status"] = "completed"; f.Runs.Add(Run(2, status: "cancelled"));
                f.Replies[Queue("queued")] = new JsonArray(Page("workflow_runs", f.Runs)).ToJsonString(); break;
            case "skipped-job": f.Work[1][0]!["status"] = "completed"; break;
            case "sweep": f.Runs[0]["event"] = "workflow_run"; f.Work[1][0]!["name"] = "merge-rule-sweep-v1"; break;
            case "merge-job": f.Work[1][0]!["name"] = "merge-step-v1"; break;
            case "carry-job": f.Work[1][0]!["name"] = "merge-carry-v1"; break;
            case "running-writer": f.Work[1][0]!["status"] = "in_progress"; break;
            case "legacy": f.Work[1][0]!["name"] = "evaluate"; break;
            case "uncertain-second": f.Runs.Add(Run(2)); f.Work[2] = [Job("evaluate")]; break;
            case "no-jobs": f.Runs[0]["event"] = "pull_request_target"; f.Work[1] = []; break;
            case "tick-10": at = Now.AddMinutes(10); f.Runs[0]["created_at"] = Stamp(9); break;
            case "tick-30": at = Now.AddMinutes(30); f.Runs[0]["created_at"] = Stamp(29); break;
            case "failed-writer": f.Work[80][0]!["conclusion"] = "failure"; break;
            case "skipped-writer": f.Work[80][0]!["conclusion"] = "skipped"; break;
            case "cancelled-writer": f.Work[80][0]!["conclusion"] = "cancelled"; break;
            case "no-writer": f.Writers.Clear(); break;
            case "history-failure": f.Failure = History; break;
            case "oldest-31": f.Runs[0]["created_at"] = Stamp(-31); f.Runs.Add(Run(2)); f.Work[2] = [Job()]; break;
            case "boundary-30": f.Runs[0]["created_at"] = Stamp(-30); break;
            case "queue-failure": f.Failure = Queue("queued"); break;
            case "jobs-failure": f.Failure = Jobs(1); break;
            case "writer-self": f.Writers[0]["id"] = 99; f.Work[99] = f.Work[80]; break;
            case "writer-name": f.Work[80][0]!["name"] = "merge-rule-scoped-v1"; break;
            case "writer-running": f.Work[80][0]!["status"] = "in_progress"; break;
            case "writer-boundary": f.Work[80][0]!["completed_at"] = Stamp(-30); break;
        }
        f.Check(proceed, warn, at);
    }

    [Fact]
    public void Later_pages_are_read_but_truncation_cannot_suppress_cron()
    {
        var f = new Fixture();
        f.Replies[Queue("queued")] = new JsonArray(Page("workflow_runs", [], 1), Page("workflow_runs", [Run(1)], 1)).ToJsonString();
        f.Runs.Clear();
        f.Replies[Jobs(1)] = new JsonArray(Page("jobs", [Job("merge-rule-sweep-v1")], 2), Page("jobs", [Job()], 2)).ToJsonString();
        f.Check(false);
        f.Replies[Jobs(1)] = new JsonArray(Page("jobs", [Job()], 2)).ToJsonString();
        f.Check(true, true);
    }

    [Fact]
    public void Old_history_stops_after_ten_runs_even_when_eight_hundred_exist()
    {
        var f = new Fixture { HistoryTotal = 800 };
        f.Writers.Clear();
        for (var id = 80; id < 90; id++)
        {
            f.Writers.Add(Run(id, "schedule", "completed"));
            f.Work[id] = [Job("merge-rule-sweep-v1", "completed", -31)];
        }
        f.Check(true, true);
        Assert.Equal(16, f.Calls.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("[{\"workflow_runs\":[],\"total_count\":1}]")]
    public void Empty_failed_or_incomplete_queue_reads_visibly_proceed(string body)
    {
        var f = new Fixture();
        f.Replies[Queue("queued")] = body;
        f.Check(true, true);
    }

    [Theory]
    [InlineData("event", "push")]
    [InlineData("status", null)]
    [InlineData("id", null)]
    [InlineData("created_at", null)]
    [InlineData("created_at", "invalid")]
    [InlineData("created_at", "2099-01-01T00:00:00Z")]
    public void Uncertain_run_metadata_never_defers_the_backstop(string key, string? value)
    {
        var f = new Fixture();
        f.Runs[0][key] = value;
        if (key == "status") f.Replies[Queue("queued")] = new JsonArray(Page("workflow_runs", f.Runs)).ToJsonString();
        f.Check(true, true);
    }

    [Theory]
    [InlineData("status", null)]
    [InlineData("created_at", "2099-01-01T00:00:00Z")]
    public void Uncertain_queued_job_metadata_visibly_proceeds(string key, string? value)
    {
        var f = new Fixture();
        f.Work[1][0]![key] = value;
        f.Check(true, true);
    }

    [Theory]
    [InlineData("event", "status")]
    [InlineData("completed_at", null)]
    [InlineData("completed_at", "2099-01-01T00:00:00Z")]
    public void Uncertain_writer_metadata_visibly_proceeds(string key, string? value)
    {
        var f = new Fixture();
        (key == "event" ? f.Writers[0] : f.Work[80][0]!)[key] = value;
        f.Check(true, true);
    }

    [Fact]
    public void Warning_annotations_escape_percent_and_both_newline_characters()
    {
        using var output = new StringWriter();
        Assert.Equal(0, MergeRuleBackstopCommand.Run(["--repository", "example/repo", "--run-id", "99"], output,
            (_, _) => throw new InvalidOperationException("bad%0A\r\n::error::not-an-annotation"), Now));
        Assert.Contains("bad%250A%0D%0A::error::not-an-annotation", output.ToString());
        Assert.DoesNotContain("\n::error::", output.ToString());
    }

    [Fact]
    public void Job_creation_time_wins_over_the_run_and_duplicate_runs_are_read_once()
    {
        var f = new Fixture();
        f.Runs[0]["created_at"] = Stamp(-31);
        f.Work[1][0]!["created_at"] = Stamp(-1);
        f.Replies[Queue("queued")] = new JsonArray(Page("workflow_runs", f.Runs)).ToJsonString();
        f.Check(false);
        Assert.Single(f.Calls, p => p == Jobs(1));
    }

    [Fact]
    public void Explicit_clock_and_invalid_options_are_checked_without_live_reads()
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => MergeRuleBackstopCommand.Run([], output));
        Assert.Throws<ArgumentException>(() => MergeRuleBackstopCommand.Run(["--repository", "../repo", "--run-id", "1"], output));
        Assert.Throws<ArgumentException>(() => MergeRuleBackstopCommand.Run(["--repository", "example/repo", "--run-id", "0"], output));
        var f = new Fixture();
        Assert.Equal(0, MergeRuleBackstopCommand.Run(["--repository", "example/repo", "--run-id", "99", "--now", Stamp(30)], output, f.Call));
        Assert.Contains("proceed=true", output.ToString());
    }

    static string Stamp(int minutes) => Now.AddMinutes(minutes).ToString("o", CultureInfo.InvariantCulture);
    static JsonObject Run(long id, string kind = "status", string status = "in_progress") =>
        new() { ["id"] = id, ["event"] = kind, ["status"] = status, ["created_at"] = Stamp(-1) };
    static JsonObject Job(string name = "merge-rule-scoped-v1", string status = "queued", int minutes = -1) =>
        new() { ["name"] = name, ["status"] = status, ["conclusion"] = "success", ["completed_at"] = Stamp(minutes) };
    static JsonObject Page(string key, IEnumerable<JsonObject> items, int? total = null)
    {
        var values = items.Select(item => item.DeepClone()).ToArray();
        return new() { [key] = new JsonArray(values), ["total_count"] = total ?? values.Length };
    }

    sealed class Fixture
    {
        public List<JsonObject> Runs = [Run(1)], Writers = [Run(80, "schedule", "completed")];
        public Dictionary<long, JsonObject[]> Work = new() { [1] = [Job()], [80] = [Job("merge-rule-sweep-v1", "completed")] };
        public Dictionary<string, string> Replies = [];
        public List<string> Calls = [];
        public string? Failure;
        public int? HistoryTotal;

        public void Check(bool proceed, bool warn = false, DateTimeOffset? at = null)
        {
            Calls.Clear();
            using var output = new StringWriter();
            Assert.Equal(0, MergeRuleBackstopCommand.Run(["--repository", "example/repo", "--run-id", "99"], output, Call, at ?? Now));
            Assert.Contains($"proceed={proceed.ToString().ToLowerInvariant()}", output.ToString());
            Assert.Equal(warn, output.ToString().Contains("::warning::", StringComparison.Ordinal));
        }

        public (int, string, string) Call(IReadOnlyList<string> args, string? token)
        {
            Assert.Null(token);
            var path = args[^1];
            Calls.Add(path);
            Assert.Equal(path == History ? ["api", path] : new[] { "api", "--paginate", "--slurp", path }, args);
            if (path == Failure) return (1, "[{\"total_count\":0,\"workflow_runs\":[],\"jobs\":[]}]", "");
            if (Replies.TryGetValue(path, out var reply)) return (0, reply, "");
            if (path == History) return (0, Page("workflow_runs", Writers, HistoryTotal).ToJsonString(), "");
            var status = new[] { "queued", "pending", "waiting", "in_progress" }.FirstOrDefault(s => path == Queue(s));
            var page = status is not null ? Page("workflow_runs", Runs.Where(r => (string?)r["status"] == status))
                : Page("jobs", Work[long.Parse(path.Split('/')[5], CultureInfo.InvariantCulture)]);
            return (0, new JsonArray(page).ToJsonString(), "");
        }
    }
}
