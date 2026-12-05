using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class CiSpeedCommandTests
{
    const string Runs = """
        {"workflow_runs":[
          {"id":1,"status":"completed","conclusion":"failure","run_attempt":2,
           "created_at":"2026-11-24T07:59:00Z","run_started_at":"2026-11-24T08:01:00Z","updated_at":"2026-11-24T08:29:00Z"},
          {"id":2,"status":"queued","conclusion":null,"created_at":"2026-11-24T08:30:00Z","run_started_at":null,"updated_at":null}
        ]}
        """;
    const string Jobs = """
        {"1":[
          {"name":"product (ubuntu-latest)","created_at":"2026-11-24T08:01:00Z","started_at":"2026-11-24T08:04:00Z","completed_at":"2026-11-24T08:19:00Z"},
          {"name":"quality-gate","created_at":"2026-11-24T08:19:00Z","started_at":"2026-11-24T08:19:00Z","completed_at":"2026-11-24T08:20:00Z"}
        ]}
        """;

    [Fact]
    public void Offline_command_reuses_both_clocks_queue_attempt_and_Pacific_day()
    {
        var result = Report();
        Assert.Equal(2, result["sampledRuns"]!.GetValue<int>());
        Assert.Equal(1, result["running"]!.GetValue<int>());
        Assert.Equal(1, result["red"]!.GetValue<int>());
        Assert.Equal(1, result["reruns"]!.GetValue<int>());
        var row = Assert.Single(result["rows"]!.AsArray())!;
        Assert.Equal(21, row["gateFromCreated"]!.GetValue<double>());
        Assert.Equal(19, row["gateFromStarted"]!.GetValue<double>());
        Assert.Equal(28, row["full"]!.GetValue<double>());
        Assert.Equal(3, row["queue"]!.GetValue<double>());
        Assert.Equal("2026-11-23", row["day"]!.GetValue<string>());
        Assert.Equal(2, row["attempt"]!.GetValue<int>());
        Assert.Equal(100, result["redPercent"]!.GetValue<double>());
    }

    [Fact]
    public void Window_and_custom_gate_are_forwarded_to_the_evaluator()
    {
        var window = Report(extra: ["--runs", "1"]);
        Assert.Equal(1, window["sampledRuns"]!.GetValue<int>());
        Assert.Empty(window["rows"]!.AsArray());
        var product = Report(extra: ["--gate-pattern", "^product"]);
        Assert.Equal(20, product["gateFromCreated"]!["median"]!.GetValue<double>());
        Assert.Equal(18, product["gateFromStarted"]!["p90"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"1":null}""")]
    public void Missing_or_null_jobs_remain_unread_not_known_empty(string jobs)
    {
        var result = Report(jobs: jobs);
        Assert.Equal(1, result["unread"]!.GetValue<int>());
        Assert.Empty(result["rows"]!.AsArray());
        Assert.Null(result["gateFromCreated"]);
    }

    [Fact]
    public void Known_empty_and_unfinished_jobs_keep_null_measurements()
    {
        Assert.Equal(0, Report(jobs: """{"1":[]}""")["unread"]!.GetValue<int>());
        var jobs = JsonNode.Parse(Jobs)!;
        jobs["1"]![0]!["completed_at"] = null;
        var row = Assert.Single(Report(jobs: jobs.ToJsonString())["rows"]!.AsArray())!;
        Assert.Null(row["gateFromCreated"]);
        Assert.Null(row["gateFromStarted"]);
    }

    [Theory]
    [InlineData("{", "{}")]
    [InlineData("[]", "{}")]
    [InlineData("""{"workflow_runs":null}""", "{}")]
    [InlineData("""{"workflow_runs":[null]}""", "{}")]
    [InlineData(Runs, "[]")]
    [InlineData(Runs, """{"1":{}}""")]
    [InlineData(Runs, """{"1":[null]}""")]
    [InlineData(Runs, """{"1":[{"name":42}]}""")]
    [InlineData(Runs, """{"1":[{"name":"product","completed_at":"bad"}]}""")]
    public void Malformed_evidence_is_refused_without_partial_report(string runs, string jobs)
        => WithFiles(runs, jobs, (r, j) =>
        {
            using var output = new StringWriter();
            Assert.Throws<FormatException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j], output));
            Assert.Equal("", output.ToString());
        });

    [Theory]
    [InlineData("id", "0")]
    [InlineData("id", "\"1\"")]
    [InlineData("status", "null")]
    [InlineData("conclusion", "42")]
    [InlineData("created_at", "\"bad\"")]
    [InlineData("run_started_at", "null")]
    [InlineData("updated_at", "\"2026-11-24T08:29:00\"")]
    [InlineData("run_attempt", "\"2\"")]
    public void Invalid_measured_run_fields_are_not_defaulted(string field, string json)
    {
        var runs = JsonNode.Parse(Runs)!;
        runs["workflow_runs"]![0]![field] = JsonNode.Parse(json);
        Assert.Throws<FormatException>(() => Report(runs: runs.ToJsonString()));
    }

    [Theory]
    [InlineData()]
    [InlineData("--runs-file")]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "bad")]
    [InlineData("--unknown", "value")]
    public void Required_and_valid_options_are_enforced(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => Program.Run(["ci-speed", .. args], output));
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "2147483648")]
    [InlineData("--runs-file", "duplicate")]
    [InlineData("--unknown", "value")]
    [InlineData("--gate-pattern", "[")]
    public void Invalid_or_duplicate_options_fail_even_with_valid_files(params string[] extra)
        => Assert.ThrowsAny<ArgumentException>(() => Report(extra: extra));

    [Theory]
    [InlineData("--gate-pattern")]
    [InlineData("--gate-pattern", "--unknown")]
    [InlineData("--gate-pattern", " ")]
    public void Missing_blank_or_flag_option_values_are_refused(params string[] extra)
        => Assert.Equal("Expected unique ci-speed options with values.",
            Assert.Throws<ArgumentException>(() => Report(extra: extra)).Message);

    [Fact]
    public void Gate_pattern_timeout_is_refused_without_partial_report()
    {
        var jobs = JsonNode.Parse(Jobs)!;
        jobs["1"]![0]!["name"] = new string('a', 100) + "!";
        WithFiles(Runs, jobs.ToJsonString(), (r, j) =>
        {
            using var output = new StringWriter();
            var error = Assert.Throws<ArgumentException>(() => Program.Run(
                ["ci-speed", "--runs-file", r, "--jobs-file", j, "--gate-pattern", "^(a+)+$"], output));
            Assert.Equal("--gate-pattern exceeded its match timeout.", error.Message);
            Assert.Equal("", output.ToString());
        });
    }

    static JsonObject Report(string runs = Runs, string jobs = Jobs, string[]? extra = null)
    {
        JsonObject? result = null;
        WithFiles(runs, jobs, (r, j) =>
        {
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j, .. extra ?? []], output));
            result = JsonNode.Parse(output.ToString())!.AsObject();
        });
        return result!;
    }

    static void WithFiles(string runs, string jobs, Action<string, string> action)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var r = Path.Combine(folder, "runs.json");
            var j = Path.Combine(folder, "jobs.json");
            File.WriteAllText(r, runs);
            File.WriteAllText(j, jobs);
            action(r, j);
        }
        finally { Fixture.Delete(folder); }
    }
}
