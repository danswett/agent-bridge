using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public class CiWasteTests
{
    private static JsonObject Snapshot() => JsonNode.Parse(File.ReadAllText(Path.Combine(
        ChangedFiles.RepoRoot(AppContext.BaseDirectory), "tests", "fixtures", "ci-waste", "runs.json")))!.AsObject();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_runs_report_observed_waste_without_inventing_missing_evidence(bool enrich)
    {
        var snapshot = Snapshot();
        if (!enrich)
        {
            snapshot["workflow_runs"]![0]!["jobs"] = null;
            snapshot["workflow_runs"]![0]!["plan"] = null;
        }
        if (enrich)
        {
            foreach (var entry in snapshot["workflow_runs"]!.AsArray())
            {
                var run = entry!.AsObject();
                run["pull_requests"] = new JsonArray(run["pull_requests"]!.AsArray().Select(
                    p => (JsonNode)new JsonObject { ["number"] = p!.DeepClone() }).ToArray());
                run["jobs"] = new JsonArray();
                run["plan"] = JsonNode.Parse("""{"changed_files":["docs/example.md"],"long_jobs":[]}""");
                if (run["id"]!.GetValue<long>() == 43586721146)
                {
                    run["plan"] = JsonNode.Parse("""{"changed_files":["app/example.cs"],"long_jobs":["app"]}""");
                    run["jobs"] = new JsonArray(Job(run, "app"));
                }
                if (run["id"]!.GetValue<long>() == 43553451372)
                    run["jobs"] = new JsonArray(
                        Job(run, "pwa-ui (chromium 1/3)"), Job(run, "pwa-ui (chromium 2/3)"),
                        Job(run, "pwa-ui (chromium 3/3)"), Job(run, "pwa-ui (firefox)"),
                        Job(run, "pwa-ui (webkit 1/3)"),
                        new JsonObject { ["name"] = "app", ["status"] = "completed", ["conclusion"] = "success", ["started_at"] = null },
                        Job(run, "pwa-ui (chromium 1/3)", "completed", "skipped"),
                        Job(run, "pwa-ui (chromium 2/3)", "queued"),
                        Job(run, "app (win-x64)", "completed", "skipped"), Job(run, "app-installer (win-x64)", "queued"));
                if (run["id"]!.GetValue<long>() == 43547869768)
                    run["jobs"] = new JsonArray(Job(run, "app (win-arm64)"), Job(run, "app-installer (win-x64)"));
            }
        }
        var result = await Report(snapshot);
        var waste = result["waste"]!;
        Assert.Equal(60, result["sampledRuns"]!.GetValue<int>());
        Assert.Equal(2, waste["cancelled"]!.GetValue<int>());
        Assert.Equal(1, waste["supersededObserved"]!.GetValue<int>());
        Assert.Equal(3, waste["failedThenReplacedObserved"]!.GetValue<int>());
        Assert.Equal(2, waste["observedWastedRuns"]!.GetValue<int>());
        Assert.Equal(42, waste["unknownPrRuns"]!.GetValue<int>());
        Assert.Equal("PARTIAL", waste["status"]!.GetValue<string>());
        Assert.Equal(enrich ? "KNOWN" : "UNKNOWN", result["longJobs"]!["status"]!.GetValue<string>());
        Assert.Equal(enrich ? 0 : 60, result["longJobs"]!["unknownRuns"]!.GetValue<int>());
        Assert.Equal(enrich ? new[] { "app (win-arm64)", "app-installer (win-x64)",
                "pwa-ui (chromium 1/3)", "pwa-ui (chromium 2/3)", "pwa-ui (chromium 3/3)" } : Array.Empty<string>(),
            result["longJobs"]!["burnedInObservedWaste"]!.AsArray().Select(j => j!["name"]!.GetValue<string>())
                .OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(enrich ? "KNOWN" : "UNKNOWN", result["noLongJobPushes"]!["status"]!.GetValue<string>());
        Assert.Equal(enrich ? 0 : 60, result["noLongJobPushes"]!["unknownRuns"]!.GetValue<int>());
        Assert.Equal(enrich ? 58 : 0, result["noLongJobPushes"]!["observed"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Reruns_and_finish_timing_distinguish_supersession_from_replacement(bool sameHead, bool beforeFinish)
    {
        var runs = Snapshot()["workflow_runs"]!.AsArray();
        var older = runs.Single(r => r!["id"]!.GetValue<long>() == 43547869768)!.DeepClone();
        var newer = runs.Single(r => r!["id"]!.GetValue<long>() == 43549544866)!.DeepClone();
        older["conclusion"] = "failure";
        if (sameHead)
            newer["head_sha"] = older["head_sha"]!.DeepClone();
        else if (!beforeFinish)
            older["updated_at"] = newer["created_at"]!.DeepClone();
        var result = await Report(new JsonObject { ["workflow_runs"] = new JsonArray(older, newer) });
        Assert.Equal(beforeFinish ? 1 : 0, result["waste"]!["supersededObserved"]!.GetValue<int>());
        Assert.Equal(sameHead || beforeFinish ? 0 : 1, result["waste"]!["failedThenReplacedObserved"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Different_prs_or_equal_creation_times_do_not_supersede(bool differentPr)
    {
        var older = Snapshot()["workflow_runs"]!.AsArray().Single(r => r!["id"]!.GetValue<long>() == 43547869768)!.DeepClone();
        older["conclusion"] = "failure";
        var newer = older.DeepClone();
        newer["head_sha"] = "different";
        if (differentPr) newer["pull_requests"] = new JsonArray(99999);
        else newer["created_at"] = older["created_at"]!.DeepClone();
        if (differentPr) newer["created_at"] = older["updated_at"]!.DeepClone();
        var result = await Report(new JsonObject { ["workflow_runs"] = new JsonArray(older, newer) });
        Assert.Equal(0, result["waste"]!["supersededObserved"]!.GetValue<int>());
        Assert.Equal(0, result["waste"]!["failedThenReplacedObserved"]!.GetValue<int>());
    }

    [Fact]
    public async Task Successful_runs_replaced_at_finish_are_not_failed_runs()
    {
        var runs = Snapshot()["workflow_runs"]!.AsArray();
        var older = runs.Single(r => r!["id"]!.GetValue<long>() == 43547869768)!.DeepClone();
        var newer = runs.Single(r => r!["id"]!.GetValue<long>() == 43549544866)!.DeepClone();
        older["conclusion"] = "success";
        older["updated_at"] = newer["created_at"]!.DeepClone();
        var result = await Report(new JsonObject { ["workflow_runs"] = new JsonArray(older, newer) });
        Assert.Equal(0, result["waste"]!["failedThenReplacedObserved"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_window_uses_the_latest_sixty_pr_runs_not_input_order_or_other_events()
    {
        var snapshot = Snapshot();
        var runs = snapshot["workflow_runs"]!.AsArray();
        var older = runs[0]!.DeepClone();
        older["id"] = 1;
        older["created_at"] = "2026-11-13T00:00:00Z";
        older["conclusion"] = "cancelled";
        runs.Insert(0, older);
        var push = older.DeepClone();
        push["id"] = 2;
        push["event"] = "push";
        push["created_at"] = "2026-11-14T11:00:00Z";
        runs.Add(push);
        var result = await Report(snapshot);
        Assert.Equal(60, result["sampledRuns"]!.GetValue<int>());
        Assert.Equal(2, result["waste"]!["cancelled"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"workflow_runs":null}""")]
    [InlineData("""{"workflow_runs":[null]}""")]
    [InlineData("""{"workflow_runs":[{"event":"pull_request","created_at":"invalid"}]}""")]
    public void Malformed_snapshots_are_refused(string json) =>
        Assert.Throws<FormatException>(() => CiWasteCommand.Report(JsonNode.Parse(json), 60));

    [Theory]
    [InlineData("id", "null")]
    [InlineData("run_attempt", "\"\"")]
    [InlineData("head_sha", "\" \"")]
    [InlineData("status", "null")]
    [InlineData("updated_at", "\"invalid\"")]
    [InlineData("pull_requests", "{}")]
    [InlineData("pull_requests", "[0]")]
    [InlineData("jobs", "{}")]
    [InlineData("jobs", "[null]")]
    [InlineData("jobs", "[{}]")]
    [InlineData("jobs", """[{"name":"unrelated","status":"queued","conclusion":null}]""")]
    [InlineData("jobs", """[{"name":"unrelated","status":"queued","started_at":null}]""")]
    [InlineData("jobs", """[{"name":"unrelated","conclusion":null,"started_at":null}]""")]
    [InlineData("jobs", """[{"status":"queued","conclusion":null,"started_at":null}]""")]
    [InlineData("jobs", """[{"name":"app","status":"completed","conclusion":"success","started_at":"invalid"}]""")]
    [InlineData("plan", """{"changed_files":[],"long_jobs":"app"}""")]
    [InlineData("plan", "[]")]
    public async Task Malformed_run_or_incomplete_job_evidence_is_refused(string field, string json)
    {
        var run = Snapshot()["workflow_runs"]![0]!.DeepClone();
        run[field] = JsonNode.Parse(json);
        await Assert.ThrowsAsync<FormatException>(() => Report(new JsonObject { ["workflow_runs"] = new JsonArray(run) }));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    [InlineData("x")]
    public void Out_of_range_limits_are_refused(string limit)
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => Program.Run(["ci-waste", "--runs-file", "unused", "--limit", limit], output));
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("--runs-file")]
    [InlineData("--limit")]
    public void Missing_or_unknown_options_are_refused(string option)
    {
        using var output = new StringWriter();
        Assert.Contains("--runs-file is required.", Assert.Throws<ArgumentException>(() => Program.Run(["ci-waste"], output)).Message);
        Assert.Throws<ArgumentException>(() => Program.Run(["ci-waste", option], output));
        Assert.Throws<ArgumentException>(() => Program.Run(["ci-waste", option, "unused", "--unknown", "value"], output));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task Malformed_json_is_refused_without_partial_output()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"ci-waste-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(fixture, "{");
            using var output = new StringWriter();
            Assert.Throws<FormatException>(() => Program.Run(["ci-waste", "--runs-file", fixture], output));
            Assert.Equal("", output.ToString());
        }
        finally { File.Delete(fixture); }
    }

    [Fact]
    public void Limits_ordering_empty_evidence_and_push_deduplication_are_preserved()
    {
        var older = Snapshot()["workflow_runs"]![0]!.DeepClone();
        older["pull_requests"] = new JsonArray(20, 3);
        older["jobs"] = new JsonArray();
        older["plan"] = JsonNode.Parse("""{"changed_files":["docs/example.md"],"long_jobs":[]}""");
        var newer = older.DeepClone();
        newer["id"] = 1;
        newer["created_at"] = "2026-12-01T00:00:00Z";
        newer["status"] = "in_progress";
        var snapshot = new JsonObject { ["workflow_runs"] = new JsonArray(older, newer) };
        var result = CiWasteCommand.Report(snapshot, 60);
        Assert.Equal(1, result["runs"]![0]!["id"]!.GetValue<int>());
        Assert.Equal("3,20/" + newer["head_sha"], result["runs"]![0]!["pushKey"]!.GetValue<string>());
        Assert.Single(result["noLongJobPushes"]!["observed"]!.AsArray());
        Assert.Equal("KNOWN", result["longJobs"]!["status"]!.GetValue<string>());
        Assert.Equal(1, CiWasteCommand.Report(snapshot, 1)["sampledRuns"]!.GetValue<int>());
        Assert.Empty(CiWasteCommand.Report(JsonNode.Parse("""{"workflow_runs":[]}"""), 60)["runs"]!.AsArray());
        newer["plan"] = JsonNode.Parse("""{"changed_files":[]}""");
        Assert.False(CiWasteCommand.Report(snapshot, 1)["runs"]![0]!["planKnown"]!.GetValue<bool>());
    }

    private static JsonObject Job(JsonNode run, string name, string status = "completed", string conclusion = "success") =>
        new() { ["name"] = name, ["status"] = status, ["conclusion"] = conclusion,
            ["started_at"] = run["run_started_at"]!.DeepClone() };

    private static async Task<JsonObject> Report(JsonObject snapshot)
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"ci-waste-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(fixture, snapshot.ToJsonString());
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["ci-waste", "--runs-file", fixture], output));
            return JsonNode.Parse(output.ToString())!.AsObject();
        }
        finally { File.Delete(fixture); }
    }
}
