using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public class TelemetryMergesTests
{
    const string Now = "2026-12-07T16:30:00Z";
    const string Repo = "sample/product";
    static int Collect(IGitHub github, TextWriter output) =>
        TelemetryMergesCommand.Run(["--repo", Repo], output, github, DateTimeOffset.Parse(Now));

    static string Snapshot(string pulls, bool truncated = false, string stamp = Now, string repo = Repo,
        double days = 2) => JsonSerializer.Serialize(new
        {
            repo,
            generated_at_utc = stamp,
            window_days = days,
            truncated,
            pull_requests = JsonSerializer.Deserialize<JsonElement>(pulls)
        });

    static string Invoke(string snapshot, string repo = Repo, params string[] extra)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, snapshot);
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["telemetry-merges", "--repo", repo, "--now", Now,
                "--snapshot", path, .. extra], output));
            return output.ToString();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Hourly_counts_use_UTC_and_clip_both_exact_window_edges()
    {
        using var result = JsonDocument.Parse(Invoke(Snapshot("""
            [{"id":"old","mergedAt":"2026-12-05T16:29:59Z"},
             {"id":"start","mergedAt":"2026-12-05T16:30:00Z"},
             {"id":"offset","mergedAt":"2026-12-07T08:01:00-08:00"},
             {"id":"same","mergedAt":"2026-12-07T16:10:00Z"},
             {"id":"end","mergedAt":"2026-12-07T16:30:00Z"},
             {"id":"future","mergedAt":"2026-12-07T16:30:01Z"}]
            """)));
        var root = result.RootElement;
        Assert.Equal(Repo, root.GetProperty("repo").GetString());
        Assert.Equal(2, root.GetProperty("window_days").GetDouble());
        Assert.False(root.GetProperty("truncated").GetBoolean());
        var hours = root.GetProperty("merges_by_hour").EnumerateArray().ToArray();
        Assert.Equal(2, hours.Length);
        Assert.Equal("2026-12-05T16", hours[0].GetProperty("hour_utc").GetString());
        Assert.Equal(1, hours[0].GetProperty("merges").GetInt32());
        Assert.Equal("2026-12-07T16", hours[1].GetProperty("hour_utc").GetString());
        Assert.Equal(3, hours[1].GetProperty("merges").GetInt32());
    }

    [Fact]
    public void Fractional_windows_and_empty_complete_samples_remain_supported()
    {
        using var result = JsonDocument.Parse(Invoke(Snapshot("[]", days: 0.5), Repo, "--days", "0.5"));
        Assert.Empty(result.RootElement.GetProperty("merges_by_hour").EnumerateArray());
        Assert.Equal(0.5, result.RootElement.GetProperty("window_days").GetDouble());
    }

    [Fact]
    public void Incomplete_samples_keep_the_unknown_marker_and_original_collection_clock()
    {
        using var result = JsonDocument.Parse(Invoke(Snapshot(
            """[{"id":"one","mergedAt":"2026-12-07T16:00:00Z"}]""", true, "2026-12-07T16:29:00Z")));
        Assert.True(result.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T16:29:00Z"),
            result.RootElement.GetProperty("generated_at_utc").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""[{"id":"one"}]""")]
    [InlineData("""[{"id":"one","mergedAt":null}]""")]
    [InlineData("""[{"id":" ","mergedAt":"2026-12-07T16:00:00Z"}]""")]
    [InlineData("""[{"id":"one","mergedAt":"2026-12-07T16:00:00"}]""")]
    [InlineData("""[{"id":"one","mergedAt":"bad"}]""")]
    [InlineData("""[{"id":"one","mergedAt":"2026-12-07T16:00:00Z"},{"id":"one","mergedAt":"2026-12-07T16:01:00Z"}]""")]
    public void Malformed_or_duplicate_records_are_not_reported_as_zero(string pulls) =>
        Assert.Throws<FormatException>(() => Invoke(Snapshot(pulls)));

    [Theory]
    [InlineData("2026-12-07T16:24:59Z", Repo, 2)]
    [InlineData("2026-12-07T16:30:01Z", Repo, 2)]
    [InlineData(Now, "other/product", 2)]
    [InlineData(Now, Repo, 1)]
    public void Stale_future_unattributed_and_wrong_window_samples_are_refused(string stamp, string repo, double days) =>
        Assert.Throws<FormatException>(() => Invoke(Snapshot("[]", stamp: stamp, repo: repo, days: days)));

    [Theory]
    [InlineData("--days", "0")]
    [InlineData("--days", "NaN")]
    [InlineData("--days", "Infinity")]
    [InlineData("--days", "367")]
    [InlineData("--repo", "sample/product")]
    [InlineData("--unexpected", "value")]
    [InlineData("--pr-kpis", "--pr-kpis")]
    public void Invalid_or_duplicate_options_fail_before_producing_a_report(string name, string value) =>
        Assert.Throws<ArgumentException>(() => Invoke(Snapshot("[]"), Repo, name, value));

    [Theory]
    [InlineData("../product")]
    [InlineData("owner/.")]
    [InlineData("owner/..")]
    [InlineData("own.er/repo")]
    [InlineData("own_er/repo")]
    [InlineData("owner/repo is:open")]
    [InlineData("owner/repo/extra")]
    public void Invalid_repository_input_never_reaches_GitHub(string repo)
    {
        using var output = new StringWriter();
        var github = new FakeGitHub();
        Assert.Throws<ArgumentException>(() => TelemetryMergesCommand.Run(["--repo", repo], output, github));
        Assert.Empty(github.Reads);
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData(Repo)]
    [InlineData("sample/.github")]
    [InlineData("sample/_tools")]
    [InlineData("sample/-tools")]
    public void Repository_punctuation_works_with_live_transport_and_snapshot_replay(string repo)
    {
        var github = new GhCli((args, _) =>
        {
            Assert.Single(args, arg => arg.StartsWith("query=", StringComparison.Ordinal));
            Assert.Contains($"search=repo:{repo} is:pr is:merged merged:>=2026-12-05", args);
            Assert.DoesNotContain(args, arg => arg.Contains("createdAt", StringComparison.Ordinal));
            return (0, Page(0, 0, 0), "");
        });
        using var output = new StringWriter();
        Assert.Equal(0, TelemetryMergesCommand.Run(["--repo", repo], output, github, DateTimeOffset.Parse(Now)));
        using var replay = JsonDocument.Parse(Invoke(Snapshot("[]", repo: repo), repo));
        Assert.Equal(repo, replay.RootElement.GetProperty("repo").GetString());
    }

    [Fact]
    public void Replay_clocks_are_refused_before_any_live_read()
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() =>
            TelemetryMergesCommand.Run(["--repo", Repo, "--now", Now], output, new FakeGitHub()));
    }

    [Fact]
    public void Native_collection_paginates_one_search_and_keeps_repository_attribution()
    {
        var github = new FakeGitHub(Page(0, 1, 2, true, "next"), Page(1, 1, 2));
        using var output = new StringWriter();
        Assert.Equal(0, Collect(github, output));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.False(result.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, result.RootElement.GetProperty("merges_by_hour")[0].GetProperty("merges").GetInt32());
        Assert.Equal(2, github.Reads.Count);
        Assert.Equal($"repo:{Repo} is:pr is:merged merged:>=2026-12-05", github.Reads[0]["search"]);
        Assert.False(github.Reads[0].ContainsKey("cursor"));
        Assert.Equal("next", github.Reads[1]["cursor"]);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 2, true)]
    public void Empty_complete_and_short_incomplete_searches_remain_distinct(int rows, int total, bool truncated)
    {
        var github = new FakeGitHub(Page(0, rows, total));
        using var output = new StringWriter();
        Collect(github, output);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(truncated, result.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void The_legacy_cap_and_search_page_budget_never_claim_complete_coverage()
    {
        foreach (var rows in new[] { 1, 100 })
        {
            var pages = Enumerable.Range(0, 10).Select(i => Page(i * rows, rows, 1000, true, $"c{i}")).ToArray();
            var github = new FakeGitHub(pages);
            using var output = new StringWriter();
            Collect(github, output);
            using var result = JsonDocument.Parse(output.ToString());
            Assert.True(result.RootElement.GetProperty("truncated").GetBoolean());
            Assert.Equal(10, github.Reads.Count);
        }
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("repeat")]
    [InlineData("empty")]
    [InlineData("duplicate")]
    public void Foreign_records_and_broken_pagination_fail_without_a_success_report(string fault)
    {
        var pages = fault switch
        {
            "foreign" => new[] { Page(0, 1, 1, repo: "other/product") },
            "empty" => [Page(0, 0, 1, true, "next")],
            "duplicate" => [Page(0, 1, 2, true, "next"), Page(0, 1, 2)],
            _ => [Page(0, 1, 3, true, "same"), Page(1, 1, 3, true, "same")]
        };
        using var output = new StringWriter();
        Assert.Throws<FormatException>(() =>
            Collect(new FakeGitHub(pages), output));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void Changing_search_totals_missing_completeness_and_duplicate_properties_are_not_silently_trusted()
    {
        using var output = new StringWriter();
        Collect(new FakeGitHub(Page(0, 1, 1, true, "next"), Page(1, 1, 2)), output);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.True(result.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Throws<FormatException>(() => Invoke(Snapshot("[]").Replace("\"truncated\":false,", "", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => Invoke(Snapshot("[]").Replace(
            "\"truncated\":false", "\"truncated\":false,\"truncated\":true", StringComparison.Ordinal)));
    }

    [Fact]
    public void Opt_in_PR_KPIs_clip_the_window_and_preserve_legacy_percentile_rounding()
    {
        var pulls = JsonSerializer.Serialize(new[]
        {
            Pull("old", "2026-12-05T16:29:59Z", 900, 999),
            Pull("start", "2026-12-05T16:30:00Z", 10.04, 10),
            Pull("offset", "2026-12-07T08:01:00-08:00", 30.06, 30),
            Pull("end", Now, 20.05, 20),
            Pull("future", "2026-12-07T16:30:01Z", 900, 999)
        });
        using var result = JsonDocument.Parse(Invoke(Snapshot(pulls), Repo, "--pr-kpis"));
        var kpis = result.RootElement.GetProperty("pr_kpis");
        Assert.Equal(3, kpis.GetProperty("merges").GetInt32());
        Assert.Equal(0.06, kpis.GetProperty("merges_per_hour").GetDouble());
        Assert.Equal(2, kpis.GetProperty("merges_last_24h").GetInt32());
        Assert.Equal(2, kpis.GetProperty("best_hour_merges").GetInt32());
        Assert.Equal(20.0, kpis.GetProperty("created_to_merged_min").GetProperty("p50").GetDouble());
        Assert.Equal(20.0, kpis.GetProperty("created_to_merged_min").GetProperty("p90").GetDouble());
        Assert.Equal(20, kpis.GetProperty("pr_size_lines").GetProperty("p50").GetDouble());
        Assert.Equal(20, kpis.GetProperty("pr_size_lines").GetProperty("p90").GetDouble());
        using var legacy = JsonDocument.Parse(Invoke(Snapshot(pulls)));
        Assert.False(legacy.RootElement.TryGetProperty("pr_kpis", out _));
        Assert.Equal(legacy.RootElement.GetProperty("merges_by_hour").GetRawText(),
            result.RootElement.GetProperty("merges_by_hour").GetRawText());
    }

    [Fact]
    public void Complete_empty_incomplete_and_short_windows_do_not_invent_KPIs()
    {
        using var empty = JsonDocument.Parse(Invoke(Snapshot("[]"), Repo, "--pr-kpis"));
        var kpis = empty.RootElement.GetProperty("pr_kpis");
        Assert.Equal(0, kpis.GetProperty("merges").GetInt32());
        Assert.Equal(0, kpis.GetProperty("merges_per_hour").GetDouble());
        Assert.Equal(0, kpis.GetProperty("merges_last_24h").GetInt32());
        Assert.Equal(0, kpis.GetProperty("best_hour_merges").GetInt32());
        Assert.Equal(JsonValueKind.Null, kpis.GetProperty("created_to_merged_min").GetProperty("p50").ValueKind);
        Assert.Equal(JsonValueKind.Null, kpis.GetProperty("pr_size_lines").GetProperty("p90").ValueKind);
        using var incomplete = JsonDocument.Parse(Invoke(Snapshot("[]", true), Repo, "--pr-kpis"));
        Assert.Equal(JsonValueKind.Null, incomplete.RootElement.GetProperty("pr_kpis").ValueKind);
        using var shortWindow = JsonDocument.Parse(Invoke(Snapshot("[]", days: 0.5), Repo, "--days", "0.5", "--pr-kpis"));
        Assert.Equal(JsonValueKind.Null,
            shortWindow.RootElement.GetProperty("pr_kpis").GetProperty("merges_last_24h").ValueKind);
    }

    [Theory]
    [InlineData("\"createdAt\":\"2026-12-07T17:00:00Z\",\"additions\":1,\"deletions\":0")]
    [InlineData("\"createdAt\":\"2026-12-07T15:00:00\",\"additions\":1,\"deletions\":0")]
    [InlineData("\"createdAt\":null,\"additions\":1,\"deletions\":0")]
    [InlineData("\"createdAt\":\"2026-12-07T15:00:00Z\",\"additions\":-1,\"deletions\":0")]
    [InlineData("\"createdAt\":\"2026-12-07T15:00:00Z\",\"additions\":1.5,\"deletions\":0")]
    [InlineData("\"createdAt\":\"2026-12-07T15:00:00Z\",\"additions\":1")]
    [InlineData("\"createdAt\":\"2026-12-07T15:00:00Z\",\"additions\":1,\"deletions\":\"0\"")]
    public void Missing_or_invalid_KPI_evidence_fails_before_output_even_when_truncated(string fields)
    {
        var pulls = "[{\"id\":\"one\",\"mergedAt\":\"2026-12-07T16:00:00Z\"," + fields + "}]";
        Assert.Throws<FormatException>(() => Invoke(Snapshot(pulls, true), Repo, "--pr-kpis"));
        using var legacy = JsonDocument.Parse(Invoke(Snapshot(pulls)));
        Assert.False(legacy.RootElement.TryGetProperty("pr_kpis", out _));
    }

    [Fact]
    public void Native_KPI_collection_reuses_one_bounded_search_and_sums_sizes_without_integer_overflow()
    {
        var page = Page(0, 1, 1).Replace("\"mergedAt\":",
            "\"createdAt\":\"2026-12-07T15:00:00Z\",\"additions\":2147483647,\"deletions\":2147483647,\"mergedAt\":",
            StringComparison.Ordinal);
        var reads = 0;
        var github = new GhCli((args, _) =>
        {
            reads++;
            Assert.Single(args, arg => arg.StartsWith("query=", StringComparison.Ordinal)
                && arg.Contains("createdAt additions deletions", StringComparison.Ordinal));
            Assert.DoesNotContain(args, arg => arg.StartsWith("includeKpis=", StringComparison.Ordinal));
            return (0, page, "");
        });
        using var output = new StringWriter();
        Assert.Equal(0, TelemetryMergesCommand.Run(["--pr-kpis", "--repo", Repo],
            output, github, DateTimeOffset.Parse(Now)));
        Assert.Equal(1, reads);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(4294967294, result.RootElement.GetProperty("pr_kpis")
            .GetProperty("pr_size_lines").GetProperty("p50").GetDouble());
        Assert.Equal(60, result.RootElement.GetProperty("pr_kpis")
            .GetProperty("created_to_merged_min").GetProperty("p50").GetDouble());
    }

    static object Pull(string id, string mergedAt, double minutes, int size) => new
    {
        id,
        mergedAt,
        createdAt = DateTimeOffset.Parse(mergedAt).AddMinutes(-minutes),
        additions = size,
        deletions = 0
    };

    [Fact]
    public void Lifecycle_KPIs_use_latest_ready_and_final_commit_with_the_same_window_and_percentiles()
    {
        var pulls = JsonSerializer.Serialize(new[]
        {
            LifecyclePull("old", "2026-12-05T16:29:59Z", 900, 999, 999),
            LifecyclePull("start", "2026-12-05T16:30:00Z", 10, 20, 40),
            LifecyclePull("offset", "2026-12-07T08:01:00-08:00", 30, 60, 120),
            LifecyclePull("end", Now, 20, 40, 80),
            LifecyclePull("future", "2026-12-07T16:30:01Z", 900, 999, 999)
        });
        using var result = JsonDocument.Parse(Invoke(Snapshot(pulls), Repo, "--lifecycle-kpis", "--pr-kpis"));
        var kpis = result.RootElement.GetProperty("lifecycle_kpis");
        Assert.Equal(20, kpis.GetProperty("created_to_ready_min").GetProperty("p50").GetDouble());
        Assert.Equal(40, kpis.GetProperty("ready_to_merged_min").GetProperty("p90").GetDouble());
        Assert.Equal(80, kpis.GetProperty("final_head_to_merged_min").GetProperty("p50").GetDouble());
        Assert.Equal(3, result.RootElement.GetProperty("pr_kpis").GetProperty("merges").GetInt32());
        using var legacy = JsonDocument.Parse(Invoke(Snapshot(pulls)));
        Assert.False(legacy.RootElement.TryGetProperty("lifecycle_kpis", out _));
        Assert.Equal(legacy.RootElement.GetProperty("merges_by_hour").GetRawText(),
            result.RootElement.GetProperty("merges_by_hour").GetRawText());
    }

    [Fact]
    public void Directly_ready_PRs_use_creation_but_missing_final_commits_and_partial_connections_stay_unknown()
    {
        var pull = JsonSerializer.Serialize(LifecyclePull("one", Now, 0, 60, 90, direct: true));
        using var direct = JsonDocument.Parse(Invoke(Snapshot("[" + pull + "]"), Repo, "--lifecycle-kpis"));
        var kpis = direct.RootElement.GetProperty("lifecycle_kpis");
        Assert.Equal(0, kpis.GetProperty("created_to_ready_min").GetProperty("p50").GetDouble());
        Assert.Equal(60, kpis.GetProperty("ready_to_merged_min").GetProperty("p50").GetDouble());
        foreach (var unknown in new[]
        {
            pull.Replace("\"hasNextPage\":false", "\"hasNextPage\":true", StringComparison.Ordinal),
            JsonSerializer.Serialize(LifecyclePull("one", Now, 0, 60, 90, missingHead: true))
        })
        {
            var known = pull.Replace("\"id\":\"one\"", "\"id\":\"two\"", StringComparison.Ordinal);
            using var result = JsonDocument.Parse(Invoke(Snapshot("[" + unknown + "," + known + "]"),
                Repo, "--lifecycle-kpis"));
            Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("lifecycle_kpis").ValueKind);
        }
        using var truncated = JsonDocument.Parse(Invoke(Snapshot("[" + pull + "]", true), Repo, "--lifecycle-kpis"));
        Assert.Equal(JsonValueKind.Null, truncated.RootElement.GetProperty("lifecycle_kpis").ValueKind);
        using var empty = JsonDocument.Parse(Invoke(Snapshot("[]"), Repo, "--lifecycle-kpis"));
        Assert.Equal(JsonValueKind.Null, empty.RootElement.GetProperty("lifecycle_kpis")
            .GetProperty("final_head_to_merged_min").GetProperty("p90").ValueKind);
    }

    [Theory]
    [InlineData("\"createdAt\":\"2026-12-07T16:00:00+00:00\"", "\"createdAt\":null")]
    [InlineData("\"createdAt\":\"2026-12-07T16:20:00+00:00\"", "\"createdAt\":\"2026-12-07T15:59:59Z\"")]
    [InlineData("\"createdAt\":\"2026-12-07T16:20:00+00:00\"", "\"createdAt\":\"2026-12-07T16:30:01Z\"")]
    [InlineData("\"committedDate\":\"2026-12-07T16:00:00+00:00\"", "\"committedDate\":\"2026-12-07T16:00:00\"")]
    [InlineData("\"hasNextPage\":false", "\"hasNextPage\":null")]
    [InlineData("\"ready\":", "\"unavailable\":")]
    [InlineData("\"commits\":", "\"unavailable\":")]
    public void Invalid_lifecycle_evidence_never_produces_a_report_even_if_the_sample_is_incomplete(
        string before, string after)
    {
        var pull = JsonSerializer.Serialize(LifecyclePull("one", Now, 20, 10, 30));
        Assert.Contains(before, pull, StringComparison.Ordinal);
        var snapshot = Snapshot("[" + pull.Replace(before, after, StringComparison.Ordinal) + "]", true);
        Assert.Throws<FormatException>(() => Invoke(snapshot, Repo, "--lifecycle-kpis"));
    }

    [Fact]
    public void Skewed_committer_clocks_are_unknown_without_losing_hourly_counts_or_poisoning_other_windows()
    {
        var known = LifecyclePull("known", Now, 20, 10, 30);
        var skewed = LifecyclePull("skewed", Now, 20, 10, -1);
        using var result = JsonDocument.Parse(Invoke(Snapshot(JsonSerializer.Serialize(new[] { known, skewed })),
            Repo, "--lifecycle-kpis"));
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("lifecycle_kpis").ValueKind);
        Assert.Equal(2, result.RootElement.GetProperty("merges_by_hour")[0].GetProperty("merges").GetInt32());
        var old = LifecyclePull("old", "2026-12-05T16:29:59Z", 20, 10, -1);
        using var clipped = JsonDocument.Parse(Invoke(Snapshot(JsonSerializer.Serialize(new[] { known, old })),
            Repo, "--lifecycle-kpis"));
        Assert.Equal(20, clipped.RootElement.GetProperty("lifecycle_kpis")
            .GetProperty("created_to_ready_min").GetProperty("p50").GetDouble());
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("commits")]
    public void Lifecycle_connections_cannot_choose_arbitrarily_between_multiple_latest_records(string name)
    {
        var pull = JsonNode.Parse(JsonSerializer.Serialize(LifecyclePull("one", Now, 20, 10, 30)))!;
        var nodes = pull[name]!["nodes"]!.AsArray();
        nodes.Add(nodes[0]!.DeepClone());
        Assert.Throws<FormatException>(() => Invoke(Snapshot("[" + pull.ToJsonString() + "]"),
            Repo, "--lifecycle-kpis"));
    }

    [Fact]
    public void Lifecycle_collection_adds_only_latest_event_and_commit_to_the_existing_bounded_search()
    {
        var pull = JsonSerializer.Serialize(LifecyclePull("one", "2026-12-07T16:00:00Z", 20, 10, 30));
        var node = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(pull)!;
        node["repository"] = JsonSerializer.SerializeToElement(new { nameWithOwner = Repo });
        var page = JsonSerializer.Serialize(new { data = new { search = new
        {
            issueCount = 1, pageInfo = new { hasNextPage = false, endCursor = (string?)null },
            nodes = new[] { node }
        } } });
        var github = new GhCli((args, _) =>
        {
            Assert.Single(args, arg => arg.StartsWith("query=", StringComparison.Ordinal)
                && arg.Contains("timelineItems(last:1", StringComparison.Ordinal)
                && arg.Contains("commits(last:1)", StringComparison.Ordinal));
            Assert.DoesNotContain(args, arg => arg.Contains("additions", StringComparison.Ordinal));
            return (0, page, "");
        });
        using var output = new StringWriter();
        Assert.Equal(0, TelemetryMergesCommand.Run(["--repo", Repo, "--lifecycle-kpis"],
            output, github, DateTimeOffset.Parse(Now)));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.False(result.RootElement.TryGetProperty("pr_kpis", out _));
        Assert.Equal(20, result.RootElement.GetProperty("lifecycle_kpis")
            .GetProperty("created_to_ready_min").GetProperty("p50").GetDouble());
        Assert.Throws<ArgumentException>(() => Invoke(Snapshot("[]"), Repo, "--lifecycle-kpis", "--lifecycle-kpis"));
    }

    static object LifecyclePull(string id, string mergedAt, int toReady, int toMerge, int headToMerge,
        bool direct = false, bool missingHead = false)
    {
        var merged = DateTimeOffset.Parse(mergedAt).ToUniversalTime();
        var readyAt = merged.AddMinutes(-toMerge);
        return new
        {
            id, mergedAt, createdAt = readyAt.AddMinutes(-toReady), additions = 1, deletions = 0,
            ready = new { pageInfo = new { hasNextPage = false },
                nodes = direct ? [] : new[] { new { createdAt = readyAt } } },
            commits = new { pageInfo = new { hasNextPage = false },
                nodes = missingHead ? [] : new[] { new { commit = new { committedDate = merged.AddMinutes(-headToMerge) } } } }
        };
    }

    static string Page(int first, int count, int total, bool more = false, string? cursor = null, string repo = Repo) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                search = new
                {
                    issueCount = total,
                    pageInfo = new { hasNextPage = more, endCursor = cursor },
                    nodes = Enumerable.Range(first, count).Select(i => new
                    {
                        id = $"pr{i}",
                        mergedAt = "2026-12-07T16:00:00Z",
                        repository = new { nameWithOwner = repo }
                    })
                }
            }
        });

    sealed class FakeGitHub(params string[] pages) : IGitHub
    {
        readonly Queue<string> responses = new(pages);
        internal List<Dictionary<string, object>> Reads { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables)
        {
            Assert.Contains("... on PullRequest", query, StringComparison.Ordinal);
            Reads.Add(new(variables));
            return JsonDocument.Parse(responses.Dequeue());
        }
        public JsonDocument Rest(string path) => throw new InvalidOperationException("No REST or Actions reads.");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) =>
            throw new InvalidOperationException("No GitHub writes.");
    }
}
