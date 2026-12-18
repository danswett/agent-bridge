using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class MergeRuleFreezeCommandTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T23:00:00Z", CultureInfo.InvariantCulture);
    const string Runs = "repos/o/r/actions/workflows/merge-rule.yml/runs?";
    static string Ago(double minutes) => Now.AddMinutes(-minutes).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    sealed class Fake
    {
        public readonly Dictionary<string, JsonArray> Lists = new()
        {
            [Runs + "status=success&per_page=1"] = [WorkflowRun(1, "completed", updated: 10)],
            [Runs + "status=startup_failure&per_page=10"] = [],
            [Runs + "status=queued&per_page=100"] = [],
            [Runs + "status=pending&per_page=100"] = [],
            [Runs + "status=waiting&per_page=100"] = [],
            [Runs + "status=in_progress&per_page=100"] = [],
        };
        public readonly Dictionary<long, JsonArray> Jobs = [];
        public readonly HashSet<string> Failing = [];
        public readonly List<string> Called = [];

        public (int, string, string) Gh(IReadOnlyList<string> args, string? token)
        {
            var path = args[1];
            Called.Add(path);
            if (Failing.Contains(path)) return (1, "", "HTTP 503");
            if (Lists.TryGetValue(path, out var runs)) return (0, new JsonObject { ["workflow_runs"] = runs.DeepClone() }.ToJsonString(), "");
            var id = long.Parse(path.Split('/')[5], CultureInfo.InvariantCulture);
            return (0, new JsonObject { ["jobs"] = (Jobs.GetValueOrDefault(id) ?? []).DeepClone() }.ToJsonString(), "");
        }

        public (int Code, string Text) Run(params string[] extra)
        {
            var output = new StringWriter();
            var code = MergeRuleFreezeCommand.Run(["--repository", "o/r", .. extra], output, Gh, Now);
            return (code, output.ToString());
        }
    }

    static JsonObject WorkflowRun(long id, string status, double created = 40, double updated = 40, string kind = "status") =>
        new() { ["id"] = id, ["status"] = status, ["event"] = kind, ["created_at"] = Ago(created), ["updated_at"] = Ago(updated) };

    static JsonObject Job(string name, string status, double created) =>
        new() { ["name"] = name, ["status"] = status, ["created_at"] = Ago(created), ["labels"] = new JsonArray("ubuntu-latest") };

    [Fact]
    public void A_flowing_merge_rule_is_green()
    {
        var f = new Fake();
        f.Lists[Runs + "status=in_progress&per_page=100"] = [WorkflowRun(5, "in_progress", created: 45)];
        f.Jobs[5] = [Job("merge-rule-sweep-v1", "in_progress", 44)];
        var (code, text) = f.Run();
        Assert.Equal(0, code);
        Assert.Contains("::notice title=merge-rule freeze alarm::merge-rule is flowing", text);
    }

    [Theory]
    [InlineData(91, 1)]
    [InlineData(89, 0)]
    public void No_success_within_the_window_is_red(double quiet, int expected)
    {
        var f = new Fake();
        f.Lists[Runs + "status=success&per_page=1"] = [WorkflowRun(7, "completed", updated: quiet)];
        var (code, text) = f.Run();
        Assert.Equal(expected, code);
        if (expected == 1) Assert.Contains("no merge-rule run has succeeded for 91 min (last: run 7); the limit is 90 min", text);
    }

    [Fact]
    public void A_recent_startup_failure_is_red_but_an_old_one_is_not()
    {
        var f = new Fake();
        f.Lists[Runs + "status=startup_failure&per_page=10"] = [WorkflowRun(8, "completed", created: 20), WorkflowRun(9, "completed", created: 200)];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("run 8 did not start (startup_failure, zero jobs)", text);
        Assert.DoesNotContain("run 9", text);
    }

    [Fact]
    public void A_run_held_at_admission_with_zero_jobs_is_red_and_old_ghosts_are_ignored()
    {
        var f = new Fake();
        f.Lists[Runs + "status=pending&per_page=100"] = [WorkflowRun(10, "pending", created: 31), WorkflowRun(11, "pending", created: 29)];
        f.Lists[Runs + "status=queued&per_page=100"] = [WorkflowRun(12, "queued", created: 16000)];
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("run 10 (status) has been pending for 31 min with zero jobs: admission is held", text);
        Assert.DoesNotContain("run 11", text);
        Assert.DoesNotContain("run 12", text);
        Assert.DoesNotContain(f.Called, p => p.Contains("/runs/11/") || p.Contains("/runs/12/"));
    }

    [Fact]
    public void A_judge_waiting_for_a_runner_past_the_limit_is_red()
    {
        var f = new Fake();
        f.Lists[Runs + "status=queued&per_page=100"] = [WorkflowRun(20, "queued", created: 34)];
        f.Jobs[20] = [Job("backstop", "completed", 34), Job("merge-rule-sweep-v1", "queued", 33)];
        f.Lists[Runs + "status=waiting&per_page=100"] = [WorkflowRun(21, "waiting", created: 40)];
        f.Jobs[21] = [Job("merge-rule-scoped-v1", "waiting", 25)];
        var (code, text) = f.Run("--queued-minutes", "30");
        Assert.Equal(1, code);
        Assert.Contains("job merge-rule-sweep-v1 of run 20 has been queued for 33 min with no runner (labels ubuntu-latest)", text);
        Assert.DoesNotContain("backstop", text);
        Assert.DoesNotContain("run 21", text);
    }

    [Fact]
    public void Unreadable_evidence_fails_closed()
    {
        var f = new Fake();
        f.Failing.Add(Runs + "status=waiting&per_page=100");
        var (code, text) = f.Run();
        Assert.Equal(1, code);
        Assert.Contains("could not be read", text);
        Assert.Contains("failing closed", text);
    }

    [Theory]
    [InlineData("--repository")]
    [InlineData("--queued-minutes", "0")]
    [InlineData("--success-minutes", "x")]
    [InlineData("--bogus", "1")]
    public void Bad_arguments_exit_2_without_reading(params string[] args)
    {
        var f = new Fake();
        var output = new StringWriter();
        Assert.Equal(2, MergeRuleFreezeCommand.Run(args.Length == 1 ? args : ["--repository", "o/r", .. args], output, f.Gh, Now));
        Assert.Empty(f.Called);
    }

    [Fact]
    public void The_summary_records_the_verdict()
    {
        var path = Path.Combine(Path.GetTempPath(), "freeze-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            var f = new Fake();
            f.Lists[Runs + "status=success&per_page=1"] = [];
            Assert.Equal(1, MergeRuleFreezeCommand.Run(["--repository", "o/r"], new StringWriter(), f.Gh, Now, path));
            Assert.Contains("merge-rule freeze alarm: **FROZEN**, no merge-rule run has ever succeeded", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_workflow_runs_the_command_read_only_on_a_schedule()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule-freeze.yml"));
        Assert.Contains("schedule:", yaml);
        Assert.Contains("merge-rule-freeze --repository \"$GITHUB_REPOSITORY\"", yaml);
        Assert.DoesNotContain("secrets.", yaml);
        Assert.DoesNotContain(": write", yaml);
    }
}
