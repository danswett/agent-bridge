using System.Text.Json;
using Xunit;

namespace AgentBridge.Quality.Tests;

// The capacity check before AB_CI_SELF_HOSTED is set to true (quality/README.md, "CI: speed, runners and what gates
// main", capacity first): the ab-ci pool has runners online and its jobs start within about a minute.
public sealed class AbCiCapacityTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-23T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static string Runner(string name, bool online = true, bool busy = false, string labels = "\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"")
        => $$"""{"name":"{{name}}","status":"{{(online ? "online" : "offline")}}","busy":{{(busy ? "true" : "false")}},"labels":[{{string.Join(",", labels.Split(',').Select(l => $"{{\"name\":{l}}}"))}}]}""";

    static string Runners(params string[] runners) => $$"""{"total_count":{{runners.Length}},"runners":[{{string.Join(",", runners)}}]}""";

    static string Job(int secondsQueued, string status = "queued", string labels = "\"self-hosted\",\"windows\",\"x64\",\"ab-ci\"")
        => $$"""{"id":1,"name":"product (windows-latest)","status":"{{status}}","created_at":"{{Now.AddSeconds(-secondsQueued).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}}","labels":[{{labels}}]}""";

    static string Jobs(params string[] jobs) => $$"""{"jobs":[{{string.Join(",", jobs)}}]}""";

    static AbCiCapacity.Result Check(string runners, string jobs, int maxQueued = 0, int maxWaitSeconds = 60, int minOnline = 1)
        => AbCiCapacity.Evaluate(runners, [jobs], Now, maxQueued, TimeSpan.FromSeconds(maxWaitSeconds), minOnline);

    [Fact]
    public void An_idle_online_pool_with_nothing_queued_passes()
    {
        var result = Check(Runners(Runner("a"), Runner("b", busy: true)), Jobs());

        Assert.True(result.Ok);
        Assert.Equal((2, 1, 1, 0), (result.Online, result.Busy, result.Idle, result.Queued));
        Assert.Equal(new[]
        {
            "ab-ci pool: 2 online (1 busy, 1 idle), 0 offline; 0 ab-ci job(s) queued, oldest 0 s",
            "OK: the pool keeps up"
        }, result.Lines);
    }

    [Fact]
    public void No_online_ab_ci_runner_fails_even_with_nothing_queued()
    {
        // Offline, and online but without the ab-ci label, don't count.
        var result = Check(Runners(Runner("a", online: false), Runner("b", labels: "\"self-hosted\",\"windows\"")), Jobs());

        Assert.False(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("online", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 0, 60, false)]   // one queued, none allowed
    [InlineData(1, 1, 60, true)]    // one allowed, starting soon
    [InlineData(2, 1, 60, false)]
    public void More_queued_ab_ci_jobs_than_allowed_fails(int queued, int maxQueued, int maxWait, bool ok)
    {
        var jobs = Jobs([.. Enumerable.Range(0, queued).Select(_ => Job(10))]);

        Assert.Equal(ok, Check(Runners(Runner("a", busy: true)), jobs, maxQueued, maxWait).Ok);
    }

    [Fact]
    public void A_job_waiting_longer_than_the_limit_fails_even_within_the_count()
    {
        var result = Check(Runners(Runner("a", busy: true)), Jobs(Job(95)), maxQueued: 5);

        Assert.False(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("95 s", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_capacity_failure_line_is_preserved()
    {
        var result = Check(Runners(Runner("a", online: false)), Jobs(Job(95)));
        Assert.Equal(new[]
        {
            "ab-ci pool: 0 online (0 busy, 0 idle), 1 offline; 1 ab-ci job(s) queued, oldest 95 s",
            "FAIL: 0 ab-ci runner(s) online, fewer than 1",
            "FAIL: 1 ab-ci job(s) queued, more than 0: add runners or set AB_CI_SELF_HOSTED back",
            "FAIL: an ab-ci job has waited 95 s, longer than 60 s",
            "Not OK: leave AB_CI_SELF_HOSTED unset, or set it back"
        }, result.Lines);
    }

    [Fact]
    public void Only_queued_jobs_for_the_pool_count()
    {
        // In progress, or queued for a hosted runner: not the pool's queue.
        var jobs = Jobs(Job(300, status: "in_progress"), Job(300, labels: "\"windows-latest\""));

        var result = Check(Runners(Runner("a")), jobs);

        Assert.True(result.Ok);
        Assert.Equal(0, result.Queued);
    }

    [Fact]
    public void Jobs_from_several_runs_are_added_up()
    {
        var result = AbCiCapacity.Evaluate(Runners(Runner("a", busy: true)), [Jobs(Job(5)), Jobs(Job(6))], Now, 1, TimeSpan.FromSeconds(60), 1);

        Assert.Equal(2, result.Queued);
        Assert.False(result.Ok);
    }

    [Fact]
    public void The_command_reads_its_files_and_exits_1_when_the_pool_falls_behind()
    {
        var dir = Directory.CreateTempSubdirectory("ab-ci-capacity-test").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "runners.json"), Runners(Runner("a", busy: true)));
            Directory.CreateDirectory(Path.Combine(dir, "jobs"));
            File.WriteAllText(Path.Combine(dir, "jobs", "1.json"), Jobs(Job(5)));
            string[] args = ["ab-ci-capacity", "--runners", Path.Combine(dir, "runners.json"), "--jobs", Path.Combine(dir, "jobs"), "--now", "2026-11-23T12:00:00Z"];
            var output = new StringWriter();

            Assert.Equal(1, Program.Run(args, output));
            Assert.Equal(0, Program.Run([.. args, "--max-queued", "0", "--max-queued", "1"], new StringWriter()));
            Assert.Contains("1 ab-ci job(s) queued", output.ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"runners\": 3}")]
    [InlineData("{}")]
    public void Input_this_check_cannot_read_throws_rather_than_passing(string runners)
        => Assert.ThrowsAny<Exception>(() => Check(runners, Jobs()));

    static Dictionary<string, string> LiveOptions() => new() { ["live"] = "true", ["now"] = Now.ToString("O") };

    sealed class Api
    {
        public Dictionary<string, string> Answers { get; } = new()
        {
            ["actions/runners?per_page=100"] = Runners(Runner("a")),
            ["actions/runs?status=queued&per_page=30"] = """{"workflow_runs":[{"id":7}]}""",
            ["actions/runs?status=in_progress&per_page=30"] = """{"workflow_runs":[{"id":8}]}""",
            ["actions/runs/7/jobs?filter=latest&per_page=100"] = """{"total_count":0,"jobs":[]}""",
            ["actions/runs/8/jobs?filter=latest&per_page=100"] = """{"total_count":0,"jobs":[]}"""
        };
        public List<string> Calls { get; } = [];
        public JsonDocument Read(string path)
        {
            Calls.Add(path);
            return JsonDocument.Parse(Answers[path[(path.IndexOf("/actions/", StringComparison.Ordinal) + 1)..]]);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(61, 1)]
    public void Live_collection_keeps_the_evaluators_exact_output(int wait, int expected)
    {
        var api = new Api();
        var jobs = wait == 0 ? Jobs() : Jobs(Job(wait));
        api.Answers["actions/runs/8/jobs?filter=latest&per_page=100"] = jobs.Replace("{\"jobs\":", "{\"total_count\":1,\"jobs\":", StringComparison.Ordinal);
        var options = LiveOptions();
        var output = new StringWriter();

        Assert.Equal(expected, AbCiCapacity.Run(options, output, api.Read));
        var result = Check(Runners(Runner("a")), jobs);
        Assert.Equal(string.Join(Environment.NewLine, result.Lines) + Environment.NewLine, output.ToString());
        Assert.Equal(new[]
        {
            "repos/danswett/agent-bridge/actions/runners?per_page=100",
            "repos/danswett/agent-bridge/actions/runs?status=queued&per_page=30",
            "repos/danswett/agent-bridge/actions/runs/7/jobs?filter=latest&per_page=100",
            "repos/danswett/agent-bridge/actions/runs?status=in_progress&per_page=30",
            "repos/danswett/agent-bridge/actions/runs/8/jobs?filter=latest&per_page=100"
        }, api.Calls);
    }

    [Fact]
    public void Custom_repository_run_and_capacity_limits_are_forwarded_and_duplicate_runs_count_once()
    {
        var api = new Api();
        api.Answers["actions/runs?status=queued&per_page=2"] = """{"workflow_runs":[{"id":7}]}""";
        api.Answers["actions/runs?status=in_progress&per_page=2"] = """{"workflow_runs":[{"id":7}]}""";
        api.Answers["actions/runs/7/jobs?filter=latest&per_page=100"] = """{"total_count":1,"jobs":[]}"""
            .Replace("[]", $"[{Job(95)}]", StringComparison.Ordinal);
        var options = LiveOptions();
        options["repository"] = "other/.github"; options["runs"] = "2";
        options["max-queued"] = "1"; options["max-wait"] = "100"; options["min-online"] = "1";
        var output = new StringWriter();

        Assert.Equal(0, AbCiCapacity.Run(options, output, api.Read));
        Assert.All(api.Calls, p => Assert.StartsWith("repos/other/.github/", p, StringComparison.Ordinal));
        Assert.Contains("1 ab-ci job(s) queued, oldest 95 s", output.ToString(), StringComparison.Ordinal);
        options["min-online"] = "2";
        Assert.Equal(1, AbCiCapacity.Run(options, new StringWriter(), api.Read));
    }

    [Theory]
    [InlineData("actions/runners?per_page=100", "couldn't list the runners: the token needs administration read")]
    [InlineData("actions/runs?status=queued&per_page=30", "couldn't list queued runs")]
    [InlineData("actions/runs?status=in_progress&per_page=30", "couldn't list in_progress runs")]
    [InlineData("actions/runs/7/jobs?filter=latest&per_page=100", "couldn't read run 7's jobs")]
    public void Failed_reads_exit_2_with_the_failed_operation_and_never_report_capacity(string path, string diagnostic)
    {
        var api = new Api();
        var output = new StringWriter();
        JsonDocument Read(string p) => p.EndsWith(path, StringComparison.Ordinal)
            ? throw new InvalidOperationException("gh failed (403)") : api.Read(p);

        Assert.Equal(2, AbCiCapacity.Run(LiveOptions(), output, Read));
        Assert.Contains(diagnostic, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pool:", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("actions/runners?per_page=100", "{\"total_count\":101,\"runners\":[]}", "couldn't list the runners: the token needs administration read (more than 100 runners")]
    [InlineData("actions/runs/7/jobs?filter=latest&per_page=100", "{\"total_count\":101,\"jobs\":[]}", "couldn't read run 7's jobs (more than 100 jobs in run 7")]
    [InlineData("actions/runners?per_page=100", "not json", "couldn't list the runners")]
    [InlineData("actions/runners?per_page=100", "{}", "couldn't list the runners")]
    [InlineData("actions/runners?per_page=100", "{\"total_count\":1,\"runners\":[{\"labels\":[{\"name\":\"ab-ci\"}],\"status\":\"online\",\"busy\":\"bad\"}]}", "couldn't list the runners")]
    [InlineData("actions/runners?per_page=100", "{\"total_count\":0}", "couldn't list the runners")]
    [InlineData("actions/runs?status=queued&per_page=30", "{}", "couldn't list queued runs")]
    [InlineData("actions/runs?status=in_progress&per_page=30", "{}", "couldn't list in_progress runs")]
    [InlineData("actions/runs?status=queued&per_page=30", "{\"workflow_runs\":[{}]}", "couldn't list queued runs")]
    [InlineData("actions/runs?status=in_progress&per_page=30", "{\"workflow_runs\":[{\"id\":\"bad\"}]}", "couldn't list in_progress runs")]
    [InlineData("actions/runs?status=queued&per_page=30", "{\"workflow_runs\":[{\"id\":9223372036854775808}]}", "couldn't list queued runs")]
    [InlineData("actions/runs/7/jobs?filter=latest&per_page=100", "{}", "couldn't read run 7's jobs")]
    [InlineData("actions/runs/7/jobs?filter=latest&per_page=100", "{\"total_count\":0}", "couldn't read run 7's jobs")]
    [InlineData("actions/runs/7/jobs?filter=latest&per_page=100", "{\"total_count\":1,\"jobs\":[{\"status\":\"queued\",\"labels\":[\"ab-ci\"],\"created_at\":\"bad\"}]}", "couldn't read run 7's jobs")]
    [InlineData("actions/runs/8/jobs?filter=latest&per_page=100", "{\"total_count\":1,\"jobs\":[{}]}", "couldn't read run 8's jobs")]
    public void Incomplete_or_malformed_reads_are_never_a_pass(string path, string response, string diagnostic)
    {
        var api = new Api(); api.Answers[path] = response;
        var output = new StringWriter();
        Assert.Equal(2, AbCiCapacity.Run(LiveOptions(), output, api.Read));
        Assert.Contains(diagnostic, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("OK: the pool keeps up", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "101")]
    [InlineData("--repository", "../other/repo")]
    [InlineData("--runners", "file")]
    [InlineData("--jobs", "dir")]
    [InlineData("--max-queued", "bad")]
    [InlineData("--max-wait", "bad")]
    [InlineData("--min-online", "bad")]
    [InlineData("--now", "bad")]
    public void Invalid_live_options_fail_before_any_api_read(string name, string value)
    {
        var options = LiveOptions(); options[name[2..]] = value;
        Assert.Equal(2, AbCiCapacity.Run(options, new StringWriter(), _ => throw new Xunit.Sdk.XunitException("Unexpected API read")));
        Assert.Equal(2, Program.Run(["ab-ci-capacity", "--live", name, value], new StringWriter()));
    }
}
