using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class CiSpeedCollectionTests
{
    const string Prefix = "repos/example/project/actions";
    const string RunPath = Prefix + "/workflows/ci.yml/runs?branch=main&event=push&per_page=100&page=1";
    const string JobPath = Prefix + "/runs/1/attempts/2/jobs?per_page=100&page=1";
    const string Run = """
        {"id":1,"status":"completed","conclusion":"failure","run_attempt":2,
         "created_at":"2026-11-24T07:59:00Z","run_started_at":"2026-11-24T08:01:00Z","updated_at":"2026-11-24T08:29:00Z"}
        """;
    const string Job = """
        {"name":"quality-gate","created_at":"2026-11-24T08:01:00Z",
         "started_at":"2026-11-24T08:04:00Z","completed_at":"2026-11-24T08:20:00Z"}
        """;
    static string Page(string field, params string[] entries)
        => $$"""{"total_count":{{entries.Length}},"{{field}}":[{{string.Join(',', entries)}}]}""";
    static string Response(string body, int remaining = 4000, string resource = "core", int status = 200)
        => $"HTTP/2.0 {status} OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: {remaining}\r\nX-RateLimit-Resource: {resource}\r\n\r\n{body}";

    sealed class Api
    {
        internal Dictionary<string, string> Responses { get; } = new()
        {
            ["rate_limit"] = Response("{}"),
            [RunPath] = Response(Page("workflow_runs", Run)),
            [JobPath] = Response(Page("jobs", Job))
        };
        internal List<string> Calls { get; } = [];
        internal string Read(string path)
        {
            Calls.Add(path);
            return Responses.TryGetValue(path, out var response) ? response
                : throw new InvalidOperationException("Unexpected API read: " + path);
        }
    }

    [Theory]
    [InlineData("json")]
    [InlineData("summary")]
    public void Native_latest_attempt_report_and_CSV_match_offline_snapshots(string format)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var r = Path.Combine(folder, "runs.json");
            var j = Path.Combine(folder, "jobs.json");
            File.WriteAllText(r, Page("workflow_runs", Run));
            File.WriteAllText(j, $$"""{"1":[{{Job}}]}""");
            using var offline = new StringWriter();
            using var online = new StringWriter();
            string[] Outputs(string stem) => ["--format", format, "--csv", Path.Combine(folder, stem + ".csv"),
                "--days-csv", Path.Combine(folder, stem + "-days.csv")];
            Assert.Equal(0, Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j, .. Outputs("offline")], offline));
            var api = new Api();
            Assert.Equal(0, CiSpeedCommand.Run(["--repo", "example/project", .. Outputs("online")], online, api.Read));
            Assert.Equal(offline.ToString(), online.ToString());
            foreach (var suffix in new[] { ".csv", "-days.csv" })
                Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "offline" + suffix)),
                    File.ReadAllBytes(Path.Combine(folder, "online" + suffix)));
            Assert.Equal(new[] { "rate_limit", RunPath, JobPath }, api.Calls);
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Read_timeouts_follow_the_command_error_contract_without_a_report()
    {
        using var output = new StringWriter();
        var error = Assert.Throws<InvalidOperationException>(() => CiSpeedCommand.Run(["--repo", "example/project"],
            output, _ => throw new TimeoutException("fake deadline")));
        Assert.Equal("CI-speed GitHub read timed out.", error.Message);
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void Gh_transport_uses_only_read_API_arguments_and_no_token_override()
    {
        var api = new Api();
        var gh = new GhCli((args, token) =>
        {
            Assert.Null(token);
            Assert.Equal(new[] { "api", "-i", args[2] }, args);
            return (0, api.Read(args[2]), "");
        });
        using var output = new StringWriter();
        Assert.Equal(0, CiSpeedCommand.Run(["--repo", "example/project"], output, path => gh.RestHeaders(path, null)));
        Assert.Equal(new[] { "rate_limit", RunPath, JobPath }, api.Calls);
    }

    [Fact]
    public void Collection_pages_runs_and_jobs_but_reads_no_jobs_for_excluded_or_unselected_runs()
    {
        var api = new Api();
        var queued = Enumerable.Range(2, 100).Select(id =>
            $$"""{"id":{{id}},"status":"queued","created_at":"2026-11-24T08:30:00Z"}""").ToArray();
        api.Responses[RunPath] = Response(Page("workflow_runs", [Run, .. queued.Take(99)]).Replace("\"total_count\":100", "\"total_count\":102"));
        api.Responses[RunPath.Replace("&page=1", "&page=2")] = Response(Page("workflow_runs",
            queued[99], """{"id":102,"status":"completed","conclusion":"cancelled","created_at":"2026-11-24T06:30:00Z"}""")
            .Replace("\"total_count\":2", "\"total_count\":102"));
        api.Responses[JobPath] = Response(Page("jobs", Enumerable.Repeat(Job, 100).ToArray()).Replace("\"total_count\":100", "\"total_count\":101"));
        api.Responses[JobPath.Replace("&page=1", "&page=2")] = Response(Page("jobs", Job).Replace("\"total_count\":1", "\"total_count\":101"));
        using var output = new StringWriter();
        Assert.Equal(0, CiSpeedCommand.Run(["--repo", "example/project", "--runs", "101"], output, api.Read));
        var report = JsonNode.Parse(output.ToString())!;
        Assert.Equal(101, report["sampledRuns"]!.GetValue<int>());
        Assert.Equal(100, report["running"]!.GetValue<int>());
        Assert.Equal(101, report["rows"]![0]!["gateJobs"]!.GetValue<int>());
        Assert.Equal(5, api.Calls.Count);
    }

    [Fact]
    public void Over_limit_jobs_stop_after_ten_pages_without_a_partial_report()
    {
        var api = new Api();
        var page = Response(Page("jobs", Enumerable.Repeat(Job, 100).ToArray()).Replace("\"total_count\":100", "\"total_count\":1001"));
        foreach (var number in Enumerable.Range(1, 10))
            api.Responses[JobPath.Replace("&page=1", $"&page={number}")] = page;
        using var output = new StringWriter();
        Assert.Throws<FormatException>(() => CiSpeedCommand.Run(["--repo", "example/project"], output, api.Read));
        Assert.Equal(12, api.Calls.Count);
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("jobs")]
    [InlineData("workflow_runs")]
    public void Changed_page_totals_are_refused_without_a_partial_report(string field)
    {
        var api = new Api();
        var path = field == "jobs" ? JobPath : RunPath;
        var queued = Run.Replace("\"status\":\"completed\"", "\"status\":\"queued\"");
        var entries = field == "jobs" ? Enumerable.Repeat(Job, 100).ToArray()
            : Enumerable.Range(1, 100).Select(id => queued.Replace("\"id\":1,", $"\"id\":{id},")).ToArray();
        api.Responses[path] = Response(Page(field, entries).Replace("\"total_count\":100", "\"total_count\":101"));
        api.Responses[path.Replace("&page=1", "&page=2")] = Response(Page(field).Replace("\"total_count\":0", "\"total_count\":100"));
        using var output = new StringWriter();
        Assert.Throws<FormatException>(() => CiSpeedCommand.Run(["--repo", "example/project", "--runs", "200"], output, api.Read));
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("owner/.github")]
    [InlineData("owner/_repo")]
    [InlineData("owner/-repo")]
    public void Repository_names_with_leading_punctuation_can_be_collected(string repo)
    {
        var api = new Api();
        using var output = new StringWriter();
        Assert.Equal(0, CiSpeedCommand.Run(["--repo", repo], output,
            path => api.Read(path.Replace(repo, "example/project", StringComparison.Ordinal))));
        Assert.Equal(1, JsonNode.Parse(output.ToString())!["sampledRuns"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("budget-drop")]
    [InlineData("headers")]
    [InlineData("resource")]
    [InlineData("http")]
    [InlineData("json")]
    [InlineData("partial")]
    [InlineData("runs-partial")]
    [InlineData("attempt")]
    [InlineData("duplicate")]
    [InlineData("job")]
    public void Failed_or_incomplete_reads_never_print_a_report(string failure)
    {
        var api = new Api();
        switch (failure)
        {
            case "budget": api.Responses["rate_limit"] = Response("{}", remaining: 500); break;
            case "budget-drop": api.Responses[RunPath] = Response(Page("workflow_runs", Run), remaining: 500); break;
            case "headers": api.Responses[RunPath] = "HTTP/2.0 200 OK\r\n\r\n{}"; break;
            case "resource": api.Responses[RunPath] = Response(Page("workflow_runs", Run), resource: "graphql"); break;
            case "http": api.Responses[JobPath] = Response(Page("jobs", Job), status: 403); break;
            case "json": api.Responses[RunPath] = Response("{"); break;
            case "partial": api.Responses[JobPath] = Response(Page("jobs", Job).Replace("\"total_count\":1", "\"total_count\":2")); break;
            case "runs-partial":
                api.Responses[RunPath] = Response(Page("workflow_runs", Enumerable.Range(1, 50)
                    .Select(id => Run.Replace("\"id\":1,", $"\"id\":{id},")
                        .Replace("\"status\":\"completed\"", "\"status\":\"queued\"")).ToArray())
                    .Replace("\"total_count\":50", "\"total_count\":200"));
                break;
            case "attempt":
                api.Responses[RunPath] = Response(Page("workflow_runs", Run.Replace("\"run_attempt\":2,", "")));
                api.Responses[JobPath.Replace("/attempts/2/", "/attempts/1/")] = Response(Page("jobs", Job));
                break;
            case "duplicate": api.Responses[RunPath] = Response(Page("workflow_runs", Run, Run)); break;
            case "job": api.Responses[JobPath] = Response(Page("jobs", """{"name":42}""")); break;
        }
        using var output = new StringWriter();
        var error = Record.Exception(() => CiSpeedCommand.Run(["--repo", "example/project", "--runs", "10"], output, api.Read));
        Assert.True(error is FormatException or InvalidOperationException, error?.ToString() ?? "No error");
        Assert.Equal("", output.ToString());
        if (failure == "budget") Assert.Equal(new[] { "rate_limit" }, api.Calls);
        if (failure == "budget-drop") Assert.Equal(new[] { "rate_limit", RunPath }, api.Calls);
        if (failure is "partial" or "http" or "job") Assert.Equal(3, api.Calls.Count);
        if (failure == "runs-partial") Assert.Equal(new[] { "rate_limit", RunPath }, api.Calls);
    }

    [Theory]
    [InlineData("--repo", "../project")]
    [InlineData("--repo", "owner/.")]
    [InlineData("--repo", "owner/..")]
    [InlineData("--repo", "owner/repo?x=y")]
    [InlineData("--repo", "example/project", "--runs-file", "runs.json", "--jobs-file", "jobs.json")]
    [InlineData("--repo", "example/project", "--runs", "1001")]
    [InlineData("--repo", "example/project", "--gate-pattern", "[")]
    public void Invalid_online_options_are_refused_before_any_API_read(params string[] args)
    {
        using var output = new StringWriter();
        Assert.ThrowsAny<ArgumentException>(() => CiSpeedCommand.Run(args, output, _ => throw new Exception("Unexpected API read")));
        Assert.Equal("", output.ToString());
    }
}
