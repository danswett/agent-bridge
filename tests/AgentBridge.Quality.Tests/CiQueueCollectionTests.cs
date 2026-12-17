using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public class CiQueueCollectionTests
{
    const string From = "2026-12-05T08:00:00Z";
    const string Until = "2026-12-05T09:00:00Z";
    static readonly string[] Args = ["--repository", "owner/repo", "--from", From, "--until", Until];

    [Fact]
    public void Window_collection_reports_all_attempts_and_explicit_idle_capacity_without_writes()
    {
        var fake = new Evidence();
        var folder = Fixture.ScratchFolder();
        try
        {
            var file = Path.Combine(folder, "capacity.json");
            File.WriteAllText(file, $$"""[{"from":"{{From}}","until":"{{Until}}","idle":true}]""");
            using var output = new StringWriter();
            Assert.Equal(1, CiQueueCommand.Run([.. Args, "--capacity", file], output, fake.Read));
            var report = JsonNode.Parse(output.ToString())!;
            Assert.Equal(3, report["mainQueueP95Minutes"]!.GetValue<double>());
            Assert.Equal(11, report["longestPrWindowsWaitMinutes"]!.GetValue<double>());
            Assert.True(report["mainQueueBreach"]!.GetValue<bool>());
            Assert.True(report["prIdleCapacityBreach"]!.GetValue<bool>());
            Assert.Equal(new[] { 1, 2 }, report["prWindowsWaits"]!.AsArray()
                .Select(w => w!["runAttempt"]!.GetValue<int>()));
            Assert.Equal(5, fake.Paths.Count);
            Assert.Contains("/runs/1/attempts/1/jobs?", fake.Paths[1], StringComparison.Ordinal);
            Assert.Contains("/runs/1/attempts/2/jobs?", fake.Paths[2], StringComparison.Ordinal);
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Missing_capacity_is_unknown_and_never_inferred_from_runner_inventory()
    {
        using var output = new StringWriter();
        var fake = new Evidence();
        Assert.Equal(2, CiQueueCommand.Run(Args, output, fake.Read));
        Assert.Null(JsonNode.Parse(output.ToString())!["prIdleCapacityBreach"]);
        Assert.DoesNotContain(fake.Paths, p => p.Contains("runners", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("partial-runs")]
    [InlineData("partial-jobs")]
    [InlineData("changing-total")]
    [InlineData("duplicate-job")]
    [InlineData("wrong-run")]
    [InlineData("wrong-attempt")]
    [InlineData("missing-attempt")]
    [InlineData("duplicate-run")]
    [InlineData("duplicate-attempt-job")]
    [InlineData("invalid-run-id")]
    [InlineData("invalid-job-id")]
    [InlineData("excessive-attempts")]
    [InlineData("incomplete-run")]
    [InlineData("incomplete-job")]
    [InlineData("missing-run-status")]
    [InlineData("missing-job-status")]
    public void Incomplete_or_misattributed_pages_are_refused_without_a_partial_report(string fault)
    {
        using var output = new StringWriter();
        var fake = new Evidence(fault);
        Assert.Throws<FormatException>(() => CiQueueCommand.Run(Args, output, fake.Read));
        if (fault is "duplicate-run" or "invalid-run-id" or "excessive-attempts") Assert.Single(fake.Paths);
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("--repository", "../repo")]
    [InlineData("--from", "2026-12-04T08:00:00")]
    [InlineData("--until", From)]
    public void Invalid_window_or_repository_is_refused_before_any_read(string option, string value)
    {
        var args = Args.ToArray();
        args[Array.IndexOf(args, option) + 1] = value;
        using var output = new StringWriter();
        var fake = new Evidence();
        Assert.Throws<ArgumentException>(() => CiQueueCommand.Run(args, output, fake.Read));
        Assert.Empty(fake.Paths);
    }

    [Fact]
    public void A_read_failure_stops_once_without_retry_or_success_output()
    {
        var calls = 0;
        using var output = new StringWriter();
        Assert.Throws<IOException>(() => CiQueueCommand.Run(Args, output, _ =>
        {
            calls++;
            throw new IOException("unavailable");
        }));
        Assert.Equal(1, calls);
        Assert.Equal("", output.ToString());
    }

    sealed class Evidence(string? fault = null)
    {
        internal List<string> Paths { get; } = [];
        internal string Read(IReadOnlyList<string> args)
        {
            Assert.Equal(new[] { "api", "--method", "GET", "--paginate", "--slurp" }, args.Take(5));
            var path = args[5];
            Paths.Add(path);
            if (path.Contains("/workflows/", StringComparison.Ordinal))
            {
                Assert.Contains("created=", path, StringComparison.Ordinal);
                var runs = new[] { Run(1, "push"), Run(2, "pull_request"), Run(3, "push"), Run(4, "push"),
                    Run(5, "push"), Run(6, "workflow_dispatch"), Run(7, "push") };
                runs[2]["created_at"] = Until;
                runs[3]["head_branch"] = "other";
                runs[4]["created_at"] = "2026-12-05T07:59:59Z";
                runs[6]["path"] = ".github/workflows/other.yml";
                if (fault == "missing-attempt") runs[0].Remove("run_attempt");
                if (fault == "duplicate-run") runs[1]["id"] = 1;
                if (fault == "invalid-run-id") runs[0]["id"] = 0;
                if (fault == "excessive-attempts") runs[0]["run_attempt"] = 101;
                if (fault == "incomplete-run") runs[0]["status"] = "in_progress";
                if (fault == "missing-run-status") runs[0].Remove("status");
                return Pages("workflow_runs", runs, fault == "partial-runs");
            }
            var id = path.Contains("/runs/1/", StringComparison.Ordinal) ? 1 : 2;
            var attempt = path.Contains("/attempts/1/", StringComparison.Ordinal) ? 1 : 2;
            var wait = attempt == 1 ? id == 1 ? 3 : 11 : 0;
            var job = new JsonObject
            {
                ["id"] = fault == "invalid-job-id" && id == 1 && attempt == 1
                    ? 0 : id * 10 + (fault == "duplicate-attempt-job" ? 1 : attempt),
                ["run_id"] = fault == "wrong-run" ? 99 : id,
                ["run_attempt"] = fault == "wrong-attempt" ? 99 : attempt,
                ["status"] = fault == "incomplete-job" ? "queued" : "completed",
                ["name"] = "Windows",
                ["labels"] = new JsonArray("windows-latest"),
                ["created_at"] = From,
                ["started_at"] = DateTimeOffset.Parse(From).AddMinutes(wait).ToString("O")
            };
            if (fault == "missing-job-status") job.Remove("status");
            return Pages("jobs", fault == "duplicate-job" ? [job, job.DeepClone().AsObject()] : [job],
                fault == "partial-jobs");
        }

        string Pages(string key, JsonObject[] items, bool partial)
        {
            var pages = new JsonArray();
            foreach (var item in items)
                pages.Add(new JsonObject
                {
                    ["total_count"] = items.Length + (partial || fault == "changing-total" && pages.Count == 1 ? 1 : 0),
                    [key] = new JsonArray(item)
                });
            return pages.ToJsonString();
        }

        static JsonObject Run(int id, string kind) => new()
        {
            ["id"] = id,
            ["run_attempt"] = 2,
            ["status"] = "completed",
            ["created_at"] = From,
            ["event"] = kind,
            ["head_branch"] = "main",
            ["path"] = ".github/workflows/ci.yml"
        };
    }
}
