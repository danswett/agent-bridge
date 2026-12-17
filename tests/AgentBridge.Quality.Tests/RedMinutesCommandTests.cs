using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public class RedMinutesCommandTests
{
    const string Now = "2026-11-09T08:00:00Z";
    static object Run(string conclusion, string at, string sha = "first") =>
        new { conclusion, updated_at = at, head_sha = sha, html_url = $"https://example.test/{sha}" };

    static JsonElement Report(object runs, string hours = "24", string now = Now)
    {
        var (exit, text) = Invoke(JsonSerializer.Serialize(runs), "--hours", hours, "--now", now);
        Assert.Equal(0, exit);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    static (int Exit, string Text) Invoke(string json, params string[] args)
    {
        var file = Path.Combine(Path.GetTempPath(), $"red-minutes-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, json);
            using var output = new StringWriter();
            var exit = Program.Run(["red-minutes", "--runs-file", file, .. args], output);
            return (exit, output.ToString());
        }
        finally { File.Delete(file); }
    }

    static double Number(JsonElement report, string name) => report.GetProperty(name).GetDouble();

    // Main's CI runs finish in any order: run 101 fails at 02:40, older run 100 succeeds at 02:50; main has been red since 02:40.
    [Fact]
    public void An_older_run_finishing_green_after_a_newer_red_does_not_end_the_spell()
    {
        var report = Report(new[] { new { id = 101L, conclusion = "failure", updated_at = "2026-11-09T02:40:00Z" },
            new { id = 100L, conclusion = "success", updated_at = "2026-11-09T02:50:00Z" } }, "1", "2026-11-09T03:00:00Z");
        Assert.Equal(20, Number(report, "red_minutes"));
    }

    [Fact]
    public void Pinned_spell_fixture_matches_the_legacy_script_report()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
        var folder = Path.Combine(root, "tests", "fixtures", "red-minutes");
        var (exit, text) = Invoke(File.ReadAllText(Path.Combine(folder, "runs.json")), "--hours", "24", "--now", Now);
        Assert.Equal(0, exit);
        var expected = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(folder, "expected.json")));
        Assert.True(JsonElement.DeepEquals(expected, JsonSerializer.Deserialize<JsonElement>(text)), text);
    }

    [Fact]
    public void Empty_and_success_only_snapshots_have_no_red_or_over_target_fields()
    {
        foreach (var runs in new object[] { Array.Empty<object>(), Run("success", "2026-11-08T00:00:00Z") })
        {
            var report = Report(runs);
            Assert.Equal(24, Number(report, "hours"));
            foreach (var field in new[] { "red_minutes", "p90_per_hour", "mean_per_hour", "longest_spell_min", "spells" })
                Assert.Equal(0, Number(report, field));
            Assert.Empty(report.GetProperty("spell_list").EnumerateArray());
            Assert.Empty(report.GetProperty("over_target").EnumerateArray());
            Assert.EndsWith("Within target.", report.GetProperty("line").GetString());
        }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("timed_out")]
    [InlineData("startup_failure")]
    public void Red_conclusions_open_sorted_spells_and_only_success_closes_them(string red)
    {
        var report = Report(new[] {
            Run("success", "2026-11-09T01:20:00Z"),
            Run(red, "2026-11-09T01:00:00Z"),
            Run("failure", "2026-11-09T01:05:00Z", "later"),
            Run("cancelled", "2026-11-09T01:10:00Z"),
            Run("skipped", "not a completion"),
            Run("in_progress", "not a completion"),
            Run("failure", "2026-11-10T00:00:00Z") });
        Assert.Equal(20, Number(report, "red_minutes"));
        Assert.Equal(20, Number(report, "longest_spell_min"));
        Assert.Equal(0.8, Number(report, "mean_per_hour"));
        Assert.Equal(0, Number(report, "p90_per_hour"));
        Assert.Equal(1, Number(report, "spells"));
        var spell = Assert.Single(report.GetProperty("spell_list").EnumerateArray());
        Assert.Equal("first", spell.GetProperty("first_red_sha").GetString());
        Assert.Equal("https://example.test/first", spell.GetProperty("run").GetString());
        Assert.Equal("2026-11-09T01:20:00.0000000Z", spell.GetProperty("to").GetString());
    }

    [Fact]
    public void Open_spell_runs_to_now_ignoring_future_success_and_null_in_progress()
    {
        var report = Report(new object[] { Run("success", "2026-11-09T09:00:00Z"),
            new { conclusion = (string?)null, status = "in_progress" }, Run("failure", "2026-11-09T06:00:00Z") });
        Assert.Equal(120, Number(report, "red_minutes"));
        Assert.Equal(120, Number(report, "longest_spell_min"));
        Assert.Equal(5, Number(report, "mean_per_hour"));
        Assert.Equal(new[] { "mean", "longest spell" },
            report.GetProperty("over_target").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("2026-11-09T08:00:00.0000000Z", report.GetProperty("spell_list")[0].GetProperty("to").GetString());
    }

    [Fact]
    public void Window_clips_buckets_but_not_spell_duration_and_excludes_spells_ending_at_start()
    {
        var report = Report(new[] { Run("failure", "2026-11-08T08:30:00+01:00"),
            Run("success", "2026-11-08T08:30:00Z") });
        Assert.Equal(30, Number(report, "red_minutes"));
        Assert.Equal(60, Number(report, "longest_spell_min"));
        Assert.Equal(60, report.GetProperty("spell_list")[0].GetProperty("minutes").GetDouble());
        Assert.Equal(1, Number(report, "spells"));
        var ended = Report(new[] { Run("failure", "2026-11-08T05:00:00Z"), Run("success", "2026-11-08T08:00:00Z") });
        Assert.Equal(0, Number(ended, "spells"));
        Assert.Equal(0, Number(ended, "longest_spell_min"));
    }

    [Fact]
    public void Hourly_buckets_use_ceiling_p90_and_exact_10_3_30_boundaries_are_not_over_target()
    {
        var runs = new[] { Run("failure", "2026-11-08T22:30:00Z"), Run("success", "2026-11-08T23:00:00Z"),
            Run("failure", "2026-11-09T00:00:00Z"), Run("success", "2026-11-09T00:10:00Z"),
            Run("failure", "2026-11-09T01:00:00Z"), Run("success", "2026-11-09T01:10:00Z"),
            Run("failure", "2026-11-09T02:00:00Z"), Run("success", "2026-11-09T02:10:00Z") };
        var report = Report(runs, "20");
        Assert.Equal(60, Number(report, "red_minutes"));
        Assert.Equal(10, Number(report, "p90_per_hour"));
        Assert.Equal(3, Number(report, "mean_per_hour"));
        Assert.Equal(30, Number(report, "longest_spell_min"));
        Assert.Empty(report.GetProperty("over_target").EnumerateArray());
        Assert.Equal("Main red, last 20 h: 60 of 1200 min (5%); per hour p90 10 min (target 10), mean 3 (target 3); longest spell 30 min (target 30); 4 spell(s). Within target.",
            report.GetProperty("line").GetString());
        var over = Report(new[] { Run("failure", "2026-11-09T07:00:00Z") }, "1");
        Assert.Equal(new[] { "p90", "mean", "longest spell" },
            over.GetProperty("over_target").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Round_each_bucket_before_total_and_mean_and_round_spell_minutes_to_even()
    {
        var report = Report(new[] { Run("failure", "2026-11-09T06:59:54Z"),
            Run("success", "2026-11-09T07:00:03Z"), Run("failure", "2026-11-09T07:01:00Z"),
            Run("success", "2026-11-09T07:03:30Z") }, "2");
        Assert.Equal(2.7, Number(report, "red_minutes"));
        Assert.Equal(1.4, Number(report, "mean_per_hour"));
        Assert.Equal(2.6, Number(report, "p90_per_hour"));
        Assert.Equal(2, Number(report, "longest_spell_min"));
        Assert.Equal(2, report.GetProperty("spell_list")[1].GetProperty("minutes").GetDouble());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [InlineData("[{\"conclusion\":42}]")]
    [InlineData("[{\"conclusion\":\"success\"}]")]
    [InlineData("[{\"conclusion\":\"success\",\"updated_at\":\"secret-invalid\"}]")]
    public void Malformed_snapshots_fail_explicitly_without_echoing_input(string json)
    {
        var (exit, text) = Invoke(json, "--hours", "24", "--now", Now);
        Assert.Equal(2, exit);
        Assert.StartsWith("red-minutes:", text);
        Assert.DoesNotContain("secret-invalid", text);
    }

    [Theory]
    [InlineData("--hours", "0", "--now", Now)]
    [InlineData("--hours", "-1", "--now", Now)]
    [InlineData("--hours", "1.5", "--now", Now)]
    [InlineData("--hours", "2147483647", "--now", Now)]
    [InlineData("--hours", "24", "--now", "secret-invalid")]
    [InlineData("--hours", "24", "--now", "2026-11-09T08:00:00")]
    [InlineData("--hours", "24")]
    [InlineData("--now", Now)]
    [InlineData("--hours", "24", "--hours", "1", "--now", Now)]
    [InlineData("--hours", "24", "--now", Now, "--repo", "secret-invalid")]
    public void Bad_or_missing_options_are_nonzero_and_do_not_echo_supplied_values(params string[] args)
    {
        var (exit, text) = Invoke("[]", args);
        Assert.Equal(2, exit);
        Assert.DoesNotContain("secret-invalid", text);
    }

    [Fact]
    public void Missing_or_unreadable_file_is_not_a_healthy_report_and_help_documents_offline_json()
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["red-minutes", "--now", Now, "--hours", "24"], output));
        Assert.Equal(2, Program.Run(["red-minutes", "--runs-file", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
            "--now", Now, "--hours", "24"], output));
        Assert.DoesNotContain("red_minutes", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("red-minutes --runs-file FILE --now", output.ToString());
    }
}
