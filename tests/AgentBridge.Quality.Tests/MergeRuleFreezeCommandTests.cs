using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class MergeRuleFreezeCommandTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T23:00:00Z", CultureInfo.InvariantCulture);
    const string Runs = "repos/o/r/actions/workflows/merge-rule.yml/runs?";
    const string Success = Runs + "status=success&per_page=100&created=>=2026-12-18T15:30:00Z"; // now - (90 + 360) min
    static string Ago(double minutes) => Now.AddMinutes(-minutes).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    sealed class Fake
    {
        public readonly Dictionary<string, JsonArray> Lists = new()
        {
            [Success] = [WorkflowRun(1, "completed")],
            [Runs + "status=startup_failure&per_page=10"] = [],
            [Runs + "status=requested&per_page=100"] = [],
            [Runs + "status=queued&per_page=100"] = [],
            [Runs + "status=pending&per_page=100"] = [],
            [Runs + "status=waiting&per_page=100"] = [],
            [Runs + "status=in_progress&per_page=100"] = [],
        };
        public readonly Dictionary<long, JsonArray> Jobs = new() { [1] = [Job("merge-rule-sweep-v1", "completed", 12, "success", 10)] };
        public readonly Dictionary<string, int> Failing = [];
        public readonly Dictionary<string, int> Garbled = [];
        public readonly Dictionary<string, Queue<Exception>> Thrown = [];
        public readonly List<string> Called = [];

        public (int, string, string) Gh(IReadOnlyList<string> args, string? token)
        {
            var path = args[1];
            Called.Add(path);
            if (Thrown.TryGetValue(path, out var errors) && errors.Count > 0) throw errors.Dequeue();
            if (Failing.TryGetValue(path, out var left) && left > 0) { Failing[path] = left - 1; return (1, "", "HTTP 503"); }
            if (Garbled.TryGetValue(path, out var cut) && cut > 0) { Garbled[path] = cut - 1; return (0, "{\"workflow_runs\": [", ""); }
            if (Lists.TryGetValue(path, out var runs)) return (0, new JsonObject { ["workflow_runs"] = runs.DeepClone() }.ToJsonString(), "");
            var id = long.Parse(path.Split('/')[5], CultureInfo.InvariantCulture);
            return (0, new JsonObject { ["jobs"] = (Jobs.GetValueOrDefault(id) ?? []).DeepClone() }.ToJsonString(), "");
        }

        public (int Code, string Text) Run(string? summary = null, string? now = null)
        {
            var output = new StringWriter();
            var code = now is null
                ? MergeRuleFreezeCommand.Run(["--repository", "o/r"], output, Gh, Now, summary)
                : MergeRuleFreezeCommand.Run(["--repository", "o/r", "--now", now], output, Gh, null, summary);
            return (code, output.ToString());
        }
    }

    static JsonObject WorkflowRun(long id, string status, double created = 40, double? started = null, double? updated = null) => new() { ["id"] = id, ["status"] = status,
        ["event"] = "status", ["created_at"] = Ago(created), ["run_started_at"] = started is { } s ? Ago(s) : null, ["updated_at"] = updated is { } u ? Ago(u) : null };

    static JsonObject Job(string name, string status, double created, string? conclusion = null, double completed = 0) => new()
    {
        ["name"] = name, ["status"] = status, ["conclusion"] = conclusion, ["created_at"] = Ago(created),
        ["completed_at"] = conclusion is null ? null : Ago(completed), ["labels"] = new JsonArray("ubuntu-latest"),
    };

    [Fact]
    public void A_flowing_merge_rule_is_green()
    {
        var f = new Fake();
        f.Lists[Runs + "status=in_progress&per_page=100"] = [WorkflowRun(5, "in_progress", created: 45)];
        f.Jobs[5] = [Job("merge-rule-sweep-v1", "in_progress", 44), Job("merge-step-v1", "waiting", 44)];
        f.Lists[Runs + "status=queued&per_page=100"] = [WorkflowRun(6, "queued", created: 16000)];
        var (code, text) = f.Run();
        Assert.Equal(0, code);
        Assert.Contains("::notice title=merge-rule freeze alarm::merge-rule is flowing", text);
        Assert.DoesNotContain(f.Called, p => p.Contains("/runs/6/"));
    }

    [Theory]
    [InlineData(91, 1)]
    [InlineData(89, 0)]
    public void The_heartbeat_is_the_newest_successful_judge_not_a_green_run(double quiet, int expected)
    {
        var f = new Fake();
        f.Lists[Success] = [WorkflowRun(3, "completed"), WorkflowRun(2, "completed"), WorkflowRun(1, "completed")];
        f.Jobs[3] = [Job("merge-rule-sweep-v1", "completed", 200, "success", 150)];
        f.Jobs[2] = [Job("backstop", "completed", 5, "success", 4), Job("merge-rule-sweep-v1", "completed", 5, "skipped", 4)];
        f.Jobs[1] = [Job("merge-rule-scoped-v1", "completed", 95, "success", quiet)];
        var (code, text) = f.Run();
        Assert.Equal(expected, code);
        if (expected == 1) Assert.Contains("no merge-rule judge has succeeded for 91 min; the limit is 90 min", text);
    }

    [Fact]
    public void A_judge_behind_more_than_ten_backstop_only_green_runs_still_counts()
    {
        var f = new Fake();
        f.Lists[Success] = [.. Enumerable.Range(100, 12).Select(id => (JsonNode)WorkflowRun(id, "completed", created: id - 95, updated: id - 96)), WorkflowRun(1, "completed", created: 500, updated: 200)];
        foreach (var id in Enumerable.Range(100, 11)) f.Jobs[id] = [Job("backstop", "completed", 5, "success", 4), Job("merge-rule-sweep-v1", "completed", 5, "skipped", 4)];
        f.Jobs[111] = [Job("merge-rule-scoped-v1", "completed", 20, "success", 16)];
        var (code, text) = f.Run();
        Assert.Equal(0, code);
        Assert.Contains("merge-rule is flowing", text);
        Assert.DoesNotContain(f.Called, p => p.Contains("/runs/1/"));
    }

    [Fact]
    public void A_full_page_of_green_runs_without_a_judge_is_unknown_not_frozen()
    {
        var f = new Fake();
        f.Lists[Success] = [.. Enumerable.Range(100, 100).Select(id => (JsonNode)WorkflowRun(id, "completed", created: 2, updated: 1))];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("successful merge-rule runs were read", text);
        Assert.DoesNotContain("no merge-rule judge", text);
    }

    [Fact]
    public void A_recent_startup_failure_is_red_but_an_old_one_is_not()
    {
        var f = new Fake();
        f.Lists[Runs + "status=startup_failure&per_page=10"] = [WorkflowRun(8, "completed", created: 20), WorkflowRun(9, "completed", created: 200),
            WorkflowRun(7, "completed", created: 2000, started: 20)];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("run 8 did not start (startup_failure, zero jobs)", text);
        Assert.Contains("run 7 did not start (startup_failure, zero jobs)", text);
        Assert.DoesNotContain("run 9", text);
    }

    [Fact]
    public void Zero_job_admission_and_a_waiting_holder_are_red_but_six_hour_ghosts_are_not()
    {
        var f = new Fake();
        f.Lists[Runs + "status=pending&per_page=100"] = [WorkflowRun(10, "pending", created: 31), WorkflowRun(11, "pending", created: 29)];
        f.Lists[Runs + "status=waiting&per_page=100"] = [WorkflowRun(12, "waiting", created: 300), WorkflowRun(13, "waiting", created: 1868)];
        f.Lists[Runs + "status=requested&per_page=100"] = [WorkflowRun(14, "requested", created: 45)];
        f.Jobs[12] = [Job("merge-rule-sweep-v1", "waiting", 299)];
        f.Jobs[1] = [Job("merge-rule-sweep-v1", "completed", 12, "skipped", 10)];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("no merge-rule judge (merge-rule-sweep-v1 or merge-rule-scoped-v1) succeeded within 90 min", text);
        Assert.Contains("run 10 (status) has been pending for 31 min with zero jobs: admission is held", text);
        Assert.Contains("job merge-rule-sweep-v1 of run 12 has been waiting for 299 min behind a concurrency lock or environment", text);
        Assert.Contains("run 14 (status) has been requested for 45 min with zero jobs: admission is held", text);
        Assert.DoesNotContain("run 11", text);
        Assert.DoesNotContain(f.Called, p => p.Contains("/runs/13/"));
    }

    [Fact]
    public void A_judge_queued_for_a_runner_past_the_limit_is_red_even_in_a_rerun_of_an_old_run()
    {
        var f = new Fake();
        f.Lists[Runs + "status=queued&per_page=100"] = [WorkflowRun(20, "queued", created: 2000, started: 34)];
        f.Jobs[20] = [Job("backstop", "completed", 34, "success", 33), Job("merge-rule-sweep-v1", "queued", 33)];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("job merge-rule-sweep-v1 of run 20 has been queued for 33 min with no runner (labels ubuntu-latest); the limit is 30 min", text);
    }

    [Fact]
    public void One_blip_is_retried_and_a_lasting_failure_fails_closed_keeping_confirmed_findings()
    {
        var f = new Fake();
        f.Failing[Success] = 1;
        Assert.Equal(0, f.Run().Code);
        f.Lists[Runs + "status=startup_failure&per_page=10"] = [WorkflowRun(8, "completed", created: 20)];
        f.Failing[Runs + "status=waiting&per_page=100"] = 2;
        var summary = Path.Combine(Path.GetTempPath(), "freeze-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            var (code, text) = f.Run(summary);
            Assert.Equal(1, code);
            Assert.Contains("run 8 did not start", text);
            Assert.Contains("could not be read", text);
            Assert.Contains("merge-rule freeze alarm: **FROZEN**, run 8 did not start", File.ReadAllText(summary));
        }
        finally { File.Delete(summary); }
    }

    [Fact]
    public void A_truncated_reply_is_retried_once_and_a_second_fails_closed()
    {
        var f = new Fake();
        f.Garbled[Success] = 1;
        Assert.Equal(0, f.Run().Code);
        f.Garbled[Success] = 2;
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("could not be read", text);
    }

    [Fact]
    public void A_process_or_pipe_failure_is_retried_once_and_a_second_fails_closed()
    {
        var f = new Fake();
        f.Thrown[Success] = new([new IOException("pipe broke")]);
        Assert.Equal(0, f.Run().Code);
        f.Thrown[Success] = new([new System.ComponentModel.Win32Exception(2)]);
        Assert.Equal(0, f.Run().Code);
        f.Thrown[Success] = new([new IOException("pipe broke"), new System.ComponentModel.Win32Exception(2)]);
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("could not be read", text);
    }

    [Fact]
    public void An_offset_now_queries_the_same_utc_window()
    {
        var f = new Fake();
        Assert.Equal(0, f.Run(now: "2026-12-19T01:00:00+02:00").Code);
        Assert.Contains(Success, f.Called);
    }

    [Theory]
    [InlineData("--repository")]
    [InlineData("--repository", "o/r", "--queued-minutes", "0")]
    [InlineData("--repository", "o/r", "--queued-minutes", "360")]
    [InlineData("--repository", "o/r", "--success-minutes", "x")]
    [InlineData("--repository", "o/r", "--bogus", "1")]
    public void Bad_arguments_exit_2_without_reading(params string[] args)
    {
        var f = new Fake();
        Assert.Equal(2, MergeRuleFreezeCommand.Run(args, new StringWriter(), f.Gh, Now));
        Assert.Empty(f.Called);
    }

    [Fact]
    public void The_workflow_runs_the_command_read_only_on_a_schedule()
    {
        var yaml = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule-freeze.yml"));
        Assert.Contains("schedule:", yaml);
        Assert.Contains("merge-rule-freeze --repository \"$GITHUB_REPOSITORY\"", yaml);
        Assert.DoesNotContain("secrets.", yaml);
        Assert.DoesNotContain(": write", yaml);
    }
}