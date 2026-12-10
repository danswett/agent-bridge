using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public class RedMinutesCommandTests : IDisposable
{
    const string Now = "2026-11-09T08:00:00Z";
    readonly string cache = Path.Combine(Path.GetTempPath(), $"red-minutes-{Guid.NewGuid():N}.json");
    string[] Args(string now = Now) => ["--repository", "owner/repo", "--now", now, "--cache-file", cache];
    sealed class AcquisitionClock(Func<TimeSpan> elapsed) : TimeProvider
    {
        public override long GetTimestamp() => elapsed().Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
    public void Dispose() => File.Delete(cache);
    static object Run(string conclusion, string at, string sha = "first", string? branch = "main", string trigger = "push") =>
        new { conclusion, updated_at = at, head_sha = sha, html_url = $"https://example.test/{sha}", head_branch = branch, @event = trigger, payload = "discarded-payload" };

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

    [Fact]
    public void Text_report_keeps_the_digest_and_Pacific_spell_details()
    {
        var (exit, text) = Invoke(JsonSerializer.Serialize(new[] {
            Run("failure", "2026-11-09T07:00:00Z", "1234567890"),
            Run("success", "2026-11-09T07:20:00Z") }), "--hours", "24", "--now", Now, "--text");
        Assert.Equal(0, exit);
        Assert.StartsWith("Main red, last 24 h: 20 of 1440 min", text);
        Assert.Contains("11-08 23:00 PT to 11-08 23:20 PT", text);
        Assert.Contains("20 min  first red 12345678  cause: (name it)  https://example.test/1234567890", text);
    }

    static string Page(object[] runs, string etag = "\"v1\"", int? total = null) =>
        $"HTTP/2 200 OK\r\nETag: {etag}\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n" +
        JsonSerializer.Serialize(new { total_count = total ?? runs.Length, workflow_runs = runs });

    [Fact]
    public void Acquired_snapshots_discard_nested_payloads_and_keep_all_six_run_fields()
    {
        var run = new { conclusion = "failure", updated_at = Now, head_sha = "first", html_url = "https://example.test/first",
            head_branch = "main", @event = "push", repository = new { owner = new { login = "unused" } } };
        using var snapshot = JsonDocument.Parse(RedMinutesCommand.ReadRuns("owner/repo", cache, DateTimeOffset.Parse(Now),
            (_, _) => Page([run]), TimeProvider.System, null, out _));
        var fields = snapshot.RootElement[0].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(new[] { "conclusion", "event", "head_branch", "head_sha", "html_url", "updated_at" }, fields.Keys.Order());
        foreach (var field in JsonSerializer.SerializeToElement(run).EnumerateObject().Where(p => p.Name != "repository"))
            Assert.Equal(field.Value.GetString(), fields[field.Name].GetString());
    }

    [Fact]
    public void Repository_pages_are_cached_conditionally_despite_a_pre_window_success()
    {
        File.WriteAllText(cache, "{\"legacy\":{\"etag\":null,\"body\":\"{}\"}}");
        var calls = new List<string>();
        var hits = 0;
        string Read(string path, string? etag)
        {
            calls.Add(path);
            Assert.Contains("branch=main&event=push&created=", path);
            var second = path.EndsWith("page=2", StringComparison.Ordinal);
            if (etag is not null)
            {
                hits++;
                Assert.Equal(second ? "\"p2\"" : "\"v1\"", etag);
                return "HTTP/2 304 Not Modified\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n";
            }
            Assert.Contains("&per_page=100&page=", path);
            var range = path.Split("created=")[1].Split('&')[0].Split("..");
            var created = DateTimeOffset.Parse(Now).AddDays(-2);
            if (created < DateTimeOffset.Parse(range[0]) || created > DateTimeOffset.Parse(range[1])) return Page([]);
            return second ? Page([Run("failure", "2026-11-09T07:00:00Z")], "\"p2\"", 101) :
                Page(Enumerable.Repeat(Run("cancelled", "2026-11-09T07:30:00Z"), 97)
                    .Append(Run("failure", "2026-11-08T08:00:00Z", branch: "feature"))
                    .Append(Run("success", "2026-11-09T07:30:00Z", trigger: "pull_request"))
                    .Prepend(Run("success", "2026-11-08T07:00:00Z")).ToArray(), total: 101);
        }
        using var first = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), first, Read));
        Assert.Equal(60, Number(JsonSerializer.Deserialize<JsonElement>(first.ToString()), "red_minutes"));
        var initial = calls.Count;
        using var repeat = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(DateTimeOffset.Parse(Now).AddSeconds(1).ToString("o")), repeat, Read));
        Assert.Equal(60, Number(JsonSerializer.Deserialize<JsonElement>(repeat.ToString()), "red_minutes"));
        Assert.Equal(initial - 1, hits);
        Assert.Equal(calls.Take(initial - 1), calls.Skip(initial).Take(initial - 1));
        Assert.DoesNotContain("legacy", File.ReadAllText(cache));
        Assert.DoesNotContain("discarded-payload", File.ReadAllText(cache));
    }

    [Theory]
    [InlineData("HTTP/2 403 Forbidden\r\n\r\nsecret-invalid")]
    [InlineData("HTTP/2 304 Not Modified\r\n\r\n")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{\"workflow_runs\":[]}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{\"total_count\":-1,\"workflow_runs\":[]}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 499\r\n\r\n{\"total_count\":0,\"workflow_runs\":[]}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 500\r\n\r\n{\"total_count\":0,\"workflow_runs\":[]}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{\"total_count\":1,\"workflow_runs\":[{\"event\":\"push\",\"conclusion\":\"success\",\"updated_at\":\"2026-11-09T07:00:00Z\"}]}")]
    [InlineData("HTTP/2 200 OK\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n{\"total_count\":1,\"workflow_runs\":[{\"head_branch\":\"main\",\"conclusion\":\"success\",\"updated_at\":\"2026-11-09T07:00:00Z\"}]}")]
    public void Failed_or_incomplete_pages_never_become_a_healthy_report_or_cache(string response)
    {
        using var output = new StringWriter();
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) => response));
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.DoesNotContain("secret-invalid", output.ToString());
        Assert.False(File.Exists(cache));
    }

    [Fact]
    public void Quota_just_above_ten_percent_allows_a_complete_report_and_cache()
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([]).Replace("4999", "501", StringComparison.Ordinal)));
        Assert.Equal(0, Number(JsonSerializer.Deserialize<JsonElement>(output.ToString()), "red_minutes"));
        Assert.True(File.Exists(cache));
    }

    [Theory]
    [InlineData(0, 101)]
    [InlineData(1, 101)]
    [InlineData(1, 100)]
    [InlineData(1, 1200)]
    [InlineData(6, 601)]
    [InlineData(9, 901)]
    public void Incomplete_inconsistent_or_overfull_pagination_never_becomes_a_healthy_report(int fullPages, int secondTotal)
    {
        using var output = new StringWriter();
        var calls = 0;
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) => ++calls <= fullPages || fullPages >= 6
                ? Page(Enumerable.Repeat(Run("failure", Now), 100).ToArray(), total: fullPages >= 6 ? secondTotal : 101) : Page([], total: secondTotal)));
        Assert.Equal(fullPages + 1, calls);
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.False(File.Exists(cache));
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(2001)]
    public void Acquisition_budget_exhaustion_preserves_an_existing_cache_without_a_partial_report(int total)
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([])));
        var saved = File.ReadAllText(cache);
        output.GetStringBuilder().Clear();
        var calls = 0;
        var clock = new AcquisitionClock(() => TimeSpan.FromSeconds(calls * 30));
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) =>
            Page(Enumerable.Repeat(Run("success", Now), ++calls <= 20 ? 100 : 1).ToArray(), total: total), clock));
        Assert.Equal(20, calls);
        Assert.Contains("10-minute acquisition budget", output.ToString());
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.Equal(saved, File.ReadAllText(cache));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(600)]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(2000)]
    [InlineData(11936)]
    public void Bounded_main_push_history_survives_new_runs_and_includes_old_created_completions(int total)
    {
        using var output = new StringWriter();
        var calls = 0;
        var seen = new HashSet<int>();
        var now = DateTimeOffset.Parse(Now);
        var clock = new AcquisitionClock(() => TimeSpan.FromSeconds(calls));
        Assert.Equal(0, RedMinutesCommand.Run([.. Args(), "--hours", "1"], output, (path, _) =>
            {
                calls++;
                Assert.Contains("branch=main&event=push&created=", path);
                var range = Uri.UnescapeDataString(path.Split("created=")[1].Split('&')[0]).Split("..");
                var from = DateTimeOffset.Parse(range[0]);
                var to = DateTimeOffset.Parse(range[1]);
                Assert.True(to <= now);
                var matching = Enumerable.Range(-calls, total + calls).Where(i =>
                    now.AddMinutes(-i) >= from && now.AddMinutes(-i) <= to).ToArray();
                var offset = (int.Parse(path.Split("page=")[^1]) - 1) * 100;
                var batch = matching.Take(1000).Skip(offset).Take(100).ToArray();
                if (matching.Length < 1000) foreach (var i in batch) Assert.True(seen.Add(i), $"Duplicate run {i}");
                return Page(batch.Select(i =>
                    Run(i == total - 1 ? "failure" : "success", i == total - 1 ? "2026-11-09T07:00:00Z" : "2026-11-08T07:00:00Z")).ToArray(),
                    total: matching.Length);
            }, clock));
        Assert.Equal(total, seen.Count);
        Assert.True(File.Exists(cache));
        Assert.Equal(60, Number(JsonSerializer.Deserialize<JsonElement>(output.ToString()), "red_minutes"));
    }

    [Theory]
    [InlineData("{\"head_branch\":\"main\",\"event\":\"push\",\"conclusion\":\"failure\"}")]
    [InlineData("{\"head_branch\":\"main\",\"event\":\"push\",\"conclusion\":42}")]
    [InlineData("{\"head_branch\":\"main\",\"event\":\"push\",\"conclusion\":\"success\",\"updated_at\":\"secret-invalid\"}")]
    [InlineData("{\"head_branch\":\"main\",\"event\":\"push\",\"conclusion\":\"failure\",\"updated_at\":\"2026-11-09T07:00:00Z\",\"head_sha\":42}")]
    public void Rejected_records_preserve_the_valid_cache_for_subsequent_304_responses(string record)
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([Run("failure", "2026-11-09T07:00:00Z")])));
        var saved = File.ReadAllText(cache);
        output.GetStringBuilder().Clear();
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) => Page([JsonSerializer.Deserialize<JsonElement>(record)])));
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.Equal(saved, File.ReadAllText(cache));
        output.GetStringBuilder().Clear();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) =>
            "HTTP/2 304 Not Modified\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n"));
        Assert.Equal(60, Number(JsonSerializer.Deserialize<JsonElement>(output.ToString()), "red_minutes"));
    }

    [Fact]
    public void Failed_partial_cache_writes_preserve_the_previous_snapshot_and_remove_temporary_files()
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([])));
        var saved = File.ReadAllText(cache);
        output.GetStringBuilder().Clear();
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) => Page([Run("failure", Now)]),
            writeCache: (path, _) => { File.WriteAllText(path, "{"); throw new IOException("secret-invalid"); }));
        Assert.Equal(saved, File.ReadAllText(cache));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cache)!, Path.GetFileName(cache) + ".*.tmp"));
        Assert.Contains("cannot read or persist run snapshot", output.ToString());
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.DoesNotContain("secret-invalid", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) =>
            "HTTP/2 304 Not Modified\r\nX-RateLimit-Limit: 5000\r\nX-RateLimit-Remaining: 4999\r\n\r\n"));
    }

    [Fact]
    public void Cache_readers_see_the_previous_complete_snapshot_until_the_new_write_finishes()
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([])));
        var saved = File.ReadAllText(cache);
        output.GetStringBuilder().Clear();
        using var reader = RedMinutesCommand.OpenCache(cache);
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([Run("failure", "2026-11-09T07:00:00Z")]),
            writeCache: (path, json) => { File.WriteAllText(path, json); Assert.Equal(saved, File.ReadAllText(cache)); }));
        Assert.Equal(saved, reader.ReadToEnd());
        Assert.NotEqual(saved, File.ReadAllText(cache));
        Assert.Equal(60, Number(JsonSerializer.Deserialize<JsonElement>(output.ToString()), "red_minutes"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cache)!, Path.GetFileName(cache) + ".*.tmp"));
    }

    [Fact]
    public void Repository_defaults_are_24_hours_and_read_errors_never_replay_a_cached_report()
    {
        using var output = new StringWriter();
        Assert.Equal(0, RedMinutesCommand.Run(Args(), output, (_, _) => Page([])));
        Assert.Equal(24, Number(JsonSerializer.Deserialize<JsonElement>(output.ToString()), "hours"));
        var saved = File.ReadAllText(cache);
        output.GetStringBuilder().Clear();
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, etag) =>
        {
            Assert.Equal("\"v1\"", etag);
            throw new InvalidOperationException("secret-invalid");
        }));
        Assert.DoesNotContain("red_minutes", output.ToString());
        Assert.DoesNotContain("secret-invalid", output.ToString());
        Assert.Equal(saved, File.ReadAllText(cache));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transport_deadlines_and_start_failures_are_explicit_nonzero_reports(bool timeout)
    {
        using var output = new StringWriter();
        Assert.Equal(2, RedMinutesCommand.Run(Args(), output, (_, _) => timeout ? throw new TimeoutException("secret-invalid") :
                throw new System.ComponentModel.Win32Exception("secret-invalid")));
        Assert.Contains("cannot acquire a complete run snapshot", output.ToString());
        Assert.DoesNotContain("secret-invalid", output.ToString());
        Assert.False(File.Exists(cache));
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
    [InlineData("--hours", "24", "--now", Now, "--repository", "owner/repo")]
    [InlineData("--hours", "24", "--now", Now, "--cache-file", "secret-invalid")]
    [InlineData("--hours", "24", "--now", Now, "--text", "--text")]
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
