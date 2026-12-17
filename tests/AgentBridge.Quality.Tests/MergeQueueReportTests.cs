namespace AgentBridge.Quality.Tests;

public sealed class MergeQueueReportTests
{
    const string Pulls = """
        [
          {"number": 1, "mergedAt": "2026-12-17T10:00:00Z", "mergeCommit": {"oid": "a"}, "receiptAt": "2026-12-17T09:50:00Z", "greenAt": "2026-12-17T09:53:00Z", "enqueuedAt": "2026-12-17T09:55:00Z"},
          {"number": 2, "mergedAt": "2026-12-17T10:01:00Z", "mergeCommit": "b", "receiptAt": "2026-12-17T09:58:00Z", "greenAt": "2026-12-17T09:59:00Z", "enqueuedAt": "2026-12-17T09:58:00Z"},
          {"number": 3, "mergedAt": "2026-12-17T10:02:00Z", "mergeCommit": "c", "receiptAt": null, "enqueuedAt": "2026-12-17T10:00:00Z"},
          {"number": 9, "mergedAt": "2026-12-16T10:00:00Z", "mergeCommit": "old", "enqueuedAt": "2026-12-16T09:00:00Z"}
        ]
        """;

    static string Run(string evt, string branch, string sha, string path, int jobs, string updated = "2026-12-17T10:30:00Z", string created = "2026-12-17T10:00:00Z") =>
        $$"""{"event": "{{evt}}", "head_branch": "{{branch}}", "head_sha": "{{sha}}", "path": ".github/workflows/{{path}}", "conclusion": "success", "created_at": "{{created}}", "updated_at": "{{updated}}", "jobs": {{jobs}}}""";

    // Two pushes: #1 alone, then #2 and #3 as one group whose push head is #3's squash commit. Only main's CI
    // (push and merge_group) spends the slots; PR runs, R1 and runs before the window do not.
    static readonly string Runs = "{\"workflow_runs\": [" + string.Join(",",
        Run("push", "main", "a", "ci.yml", 10),
        Run("push", "main", "c", "ci.yml", 10, updated: "2026-12-17T10:41:00Z"),
        Run("merge_group", "gh-readonly-queue/main/pr-3-a", "g", "ci.yml", 4),
        Run("pull_request", "lane", "x", "ci.yml", 50),
        Run("push", "main", "c", "full.yml", 30),
        Run("push", "main", "old", "ci.yml", 10, created: "2026-12-16T10:00:00Z")) + "]}";

    [Fact]
    public void One_line_measures_slots_waits_and_batches_from_main_s_pushes_since_the_window()
    {
        var (code, text) = Report(Pulls, Runs, "2026-12-17T00:00:00Z");

        Assert.Equal(0, code);
        Assert.Equal("MQ 2026-12-17T00:00Z: slots/PR h=8; receipts->green p50 1m; enqueue->merged p50 3m p90 5m; " +
            "merge->validated p50 30m; batches 2 (avg 1.5); prs 3\n", text);
    }

    [Fact]
    public void An_empty_window_prints_n_a_and_unreadable_input_or_usage_exits_2()
    {
        Assert.Equal((0, "MQ 2026-12-18T00:00Z: slots/PR h=n/a; receipts->green p50 n/a; enqueue->merged p50 n/a p90 n/a; " +
            "merge->validated p50 n/a; batches 0 (avg n/a); prs 0\n"), Report(Pulls, Runs, "2026-12-18T00:00:00Z"));
        Assert.Equal(2, Report("[{\"number\": 1}]", Runs, "2026-12-17T00:00:00Z").Code);
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(2, Program.Run(["merge-queue-report", "--pulls", "p.json"], output));
    }

    static (int Code, string Text) Report(string pulls, string runs, string since)
    {
        var dir = Directory.CreateTempSubdirectory("mq-report-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "p.json"), pulls);
            File.WriteAllText(Path.Combine(dir.FullName, "r.json"), runs);
            using var output = new StringWriter { NewLine = "\n" };
            var code = Program.Run(["merge-queue-report", "--pulls", Path.Combine(dir.FullName, "p.json"),
                "--runs", Path.Combine(dir.FullName, "r.json"), "--since", since], output);
            return (code, output.ToString());
        }
        finally { dir.Delete(true); }
    }
}
