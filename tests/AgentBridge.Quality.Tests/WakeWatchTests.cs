using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class WakeWatchTests
{
    const string Start = "2026-11-06T00:00:00Z";
    const string Revision = "2026-11-06T00:00:50Z";
    sealed record Comment(long id, string updated_at, string body = "[to:watch-test] act")
    {
        public string html_url => $"https://github.com/example/repo/issues/1#issuecomment-{id}";
        public object user => new { login = "test" };
    }

    sealed class Fixture : WakeWatchEnvironment
    {
        public DateTimeOffset Clock = DateTimeOffset.Parse(Start, CultureInfo.InvariantCulture);
        public override DateTimeOffset Now => Clock;
        public override string Home => Path.GetTempPath();
        public List<Comment> Comments = [];
        public List<(string Path, string? ETag)> Calls = [];
        public List<int> Sleeps = [];
        public Dictionary<string, string> Files = [];
        public Func<string, string?>? Read;
        public Action<string, string>? Save;
        public Func<string, string?, string>? Api;
        public int FailPage, SaveCalls, ReadCalls;
        public bool BlockSave;
        public override void Sleep(int seconds) { Sleeps.Add(seconds); Clock = Clock.AddSeconds(seconds); }
        public override string? ReadState(string path) { ReadCalls++; return Read is null ? Files.GetValueOrDefault(path) : Read(path); }
        public override void SaveState(string path, string json)
        {
            SaveCalls++;
            if (Save is not null) Save(path, json);
            else Files[path] = json;
        }
        public override string ReadApi(string path, string? etag, TimeSpan remaining)
        {
            Calls.Add((path, etag));
            if (Api is not null) return Api(path, etag);
            Assert.Contains("issues/comments?since=", path, StringComparison.Ordinal);
            var since = DateTimeOffset.Parse(path.Split("since=")[1].Split('&')[0], CultureInfo.InvariantCulture);
            var page = int.Parse(path.Split("page=").Last(), CultureInfo.InvariantCulture);
            if (page == FailPage) return "HTTP/2.0 500\n\n{}";
            var items = Comments.Where(c => DateTimeOffset.Parse(c.updated_at, CultureInfo.InvariantCulture) >= since)
                .Skip((page - 1) * 100).Take(100).ToArray();
            if (BlockSave) { Save = (_, _) => throw new IOException("blocked"); BlockSave = false; }
            var json = JsonSerializer.Serialize(items);
            var tag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}\"";
            return etag == tag ? "HTTP/2.0 304\n\n" : $"HTTP/2.0 200\nETag: {tag}\n\n{json}";
        }
        public string Watch(params string[] args)
        {
            using var output = new StringWriter();
            Assert.Equal(0, WakeWatchCommand.Run(["--team", "watch-test", "--max-minutes", "1", "--comment-seconds", "10", .. args], output, this));
            return output.ToString();
        }
        public void Later() => Clock = Clock.AddMinutes(5);
    }

    [Theory]
    [InlineData("--comment-seconds", "2147483648")]
    [InlineData("--ci-seconds", "2147483648")]
    [InlineData("--max-minutes", "2147483648")]
    [InlineData("--prs", "2147483648")]
    [InlineData("--ignore-ids", "9223372036854775808")]
    public void Oversized_numeric_arguments_exit_two_without_starting_or_writing_state(string option, string value)
    {
        var f = new Fixture();
        string[] args = ["--team", "watch-test", option, value];
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => WakeWatchCommand.Run(args, output, f));
        Assert.Equal("", output.ToString());
        Assert.Empty(f.Calls);
        Assert.Empty(f.Sleeps);
        Assert.Equal(0, f.ReadCalls);
        Assert.Equal(0, f.SaveCalls);
        Assert.Empty(f.Files);
        Assert.Equal(2, Program.Main(["wake-watch", .. args]));
    }

    [Fact]
    public void Wakes_for_a_comment_arriving_between_runs_without_since_or_ignore_ids()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        Assert.Contains("issuecomment-1 ", f.Watch(), StringComparison.Ordinal);
        f.Comments.Add(new(2, "2026-11-06T00:02:00Z")); f.Later();
        var output = f.Watch();
        Assert.Contains("issuecomment-2 ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("issuecomment-1 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"user\":null")]
    [InlineData(",\"user\":\"deleted\"")]
    [InlineData(",\"user\":[]")]
    [InlineData(",\"user\":{}")]
    [InlineData(",\"user\":{\"login\":null}")]
    [InlineData(",\"user\":{\"login\":123}")]
    public void Wakes_and_saves_progress_when_a_comment_author_is_unavailable(string author)
    {
        var f = new Fixture
        {
            Api = (_, _) => "HTTP/2 200\n\n" +
                $$"""[{"id":1,"updated_at":"{{Revision}}","body":"[to:watch-test] act","html_url":"https://example.test/comment/1"{{author}}}]"""
        };
        var output = f.Watch();
        Assert.Contains($"WAKE comment https://example.test/comment/1 by ghost at {Revision}", output, StringComparison.Ordinal);
        Assert.DoesNotContain("watch error", output, StringComparison.Ordinal);
        using var saved = JsonDocument.Parse(f.Files.Values.Single());
        Assert.Equal(Revision, saved.RootElement.GetProperty("handled").GetProperty("1").GetString());
        f.Later();
        output = f.Watch();
        Assert.Contains("WAKE timeout", output, StringComparison.Ordinal);
        Assert.DoesNotContain("WAKE comment", output, StringComparison.Ordinal);
        Assert.DoesNotContain("watch error", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Keeps_the_boundary_inclusive_without_repeating_a_handled_revision()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        f.Watch(); f.Comments.Add(new(2, Revision)); f.Later();
        var output = f.Watch();
        Assert.Contains("issuecomment-2 ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("issuecomment-1 ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Does_not_repeat_handled_comments_during_unchanged_polls_after_restart()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        f.Watch(); f.Later();
        var output = f.Watch();
        Assert.Contains("WAKE timeout", output, StringComparison.Ordinal);
        Assert.DoesNotContain("WAKE comment", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Wakes_again_when_a_handled_comment_is_edited_while_stopped()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        f.Watch(); f.Comments[0] = new(1, "2026-11-06T00:02:00Z"); f.Later();
        Assert.Contains("issuecomment-1 ", f.Watch(), StringComparison.Ordinal);
    }

    [Fact]
    public void Retains_progress_through_an_empty_timeout_and_uses_conditional_reads()
    {
        var f = new Fixture();
        Assert.Contains("WAKE timeout", f.Watch(), StringComparison.Ordinal);
        Assert.Contains(f.Calls, c => c.ETag is not null);
        Assert.Single(f.Calls.Select(c => c.Path).Distinct());
        f.Comments.Add(new(1, f.Clock.AddSeconds(1).ToString("O"))); f.Later();
        Assert.Contains("issuecomment-1 ", f.Watch(), StringComparison.Ordinal);
    }

    [Fact]
    public void Does_not_advance_past_comments_when_a_later_page_fails()
    {
        var f = new Fixture { FailPage = 2 };
        f.Comments = [.. Enumerable.Range(1, 100).Select(i => new Comment(i, "2026-11-06T00:01:00Z", "unrelated")), new(101, "2026-11-06T00:01:01Z")];
        Assert.Contains("watch error (continuing): GET", f.Watch(), StringComparison.Ordinal);
        f.FailPage = 0; f.Later();
        Assert.Contains("issuecomment-101 ", f.Watch(), StringComparison.Ordinal);
    }

    [Fact]
    public void Allows_an_explicit_since_to_replay_history_instead_of_saved_progress()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        f.Watch(); f.Later();
        Assert.Contains("issuecomment-1 ", f.Watch("--since", Start), StringComparison.Ordinal);
    }

    [Fact]
    public void Corrupt_startup_state_is_left_untouched_and_warned_about_once()
    {
        var f = new Fixture(); f.Watch();
        var path = f.Files.Keys.Single(); f.Files[path] = "not json";
        f.Comments.Add(new(1, f.Clock.AddSeconds(20).ToString("O")));
        var output = f.Watch();
        Assert.Contains(path, output, StringComparison.Ordinal);
        Assert.Contains("--since", output, StringComparison.Ordinal);
        Assert.Contains("issuecomment-1 ", output, StringComparison.Ordinal);
        Assert.Equal(1, output.Split("STATE WARNING").Length - 1);
        Assert.Equal("not json", f.Files[path]);
        Assert.Contains("issuecomment-1 ", f.Watch("--since", Start), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unreadable_startup_state_continues_in_memory_without_retrying(bool accessDenied)
    {
        var f = new Fixture();
        f.Read = _ => throw (accessDenied ? new UnauthorizedAccessException("denied") : new IOException("cannot probe"));
        f.Comments.Add(new(1, Revision));
        var output = f.Watch();
        Assert.Contains("STATE WARNING", output, StringComparison.Ordinal);
        Assert.Contains("issuecomment-1 ", output, StringComparison.Ordinal);
        Assert.Equal(1, f.ReadCalls);
        Assert.Equal(0, f.SaveCalls);
    }

    [Fact]
    public void Unwritable_startup_state_warns_once_and_still_wakes()
    {
        var f = new Fixture { Comments = [new(1, Revision)], Save = (_, _) => throw new IOException("blocked") };
        var output = f.Watch("--since", Start, "--state-path", Path.Combine(f.Home, "blocked-state"));
        Assert.Contains("STATE WARNING", output, StringComparison.Ordinal);
        Assert.Contains("--since", output, StringComparison.Ordinal);
        Assert.Contains("issuecomment-1 ", output, StringComparison.Ordinal);
        Assert.Equal(1, f.SaveCalls);
    }

    [Fact]
    public void Saving_progress_failure_does_not_hide_a_real_wake()
    {
        var f = new Fixture { Comments = [new(1, Revision)], BlockSave = true };
        var output = f.Watch();
        Assert.Contains("STATE WARNING", output, StringComparison.Ordinal);
        Assert.Contains("issuecomment-1 ", output, StringComparison.Ordinal);
    }

    sealed class Observer(Action<string?> observe) : StringWriter
    {
        public override void WriteLine(string? value) { observe(value); base.WriteLine(value); }
    }

    [Fact]
    public void Does_not_acknowledge_a_comment_before_its_wake_is_announced()
    {
        var f = new Fixture { Comments = [new(1, Revision)] };
        var observed = false;
        using var output = new Observer(line =>
        {
            if (line?.StartsWith("WAKE comment", StringComparison.Ordinal) != true) return;
            using var saved = JsonDocument.Parse(f.Files.Values.Single());
            Assert.False(saved.RootElement.GetProperty("handled").TryGetProperty("1", out _));
            Assert.True(DateTimeOffset.Parse(saved.RootElement.GetProperty("since").GetString()!, CultureInfo.InvariantCulture) <= DateTimeOffset.Parse(Revision, CultureInfo.InvariantCulture));
            observed = true;
        });
        Assert.Equal(0, WakeWatchCommand.Run(["--team", "watch-test"], output, f));
        Assert.True(observed);
    }

    [Fact]
    public void Caps_a_blocking_run_at_one_minute_and_says_to_run_async()
    {
        var f = new Fixture();
        var output = f.Watch("--max-minutes", "120");
        Assert.Contains("run me async", output, StringComparison.Ordinal);
        Assert.Contains("WAKE timeout after 1 min", output, StringComparison.Ordinal);
        Assert.Contains("not async", output, StringComparison.Ordinal);
        Assert.True(f.Calls.Count < 40);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Blocking_comment_and_failed_read_sleeps_end_within_one_minute(bool failed)
    {
        var f = new Fixture { Api = (_, _) => failed ? "HTTP/2 500\n\n{}" : "HTTP/2 200\n\n[]" };
        var start = f.Clock;
        Assert.Contains("WAKE timeout after 1 min", f.Watch("--max-minutes", "120", "--comment-seconds", "180"), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMinutes(1), f.Clock - start);
        Assert.Equal([60], f.Sleeps);
        Assert.Single(f.Calls);
    }

    [Fact]
    public void Startup_retries_share_the_deadline_and_start_no_reads_after_it()
    {
        var f = new Fixture();
        f.Api = (_, _) => { f.Clock = f.Clock.AddSeconds(55); return "HTTP/2 500\n\n{}"; };
        var start = f.Clock;
        Assert.Contains("WAKE timeout after 1 min", f.Watch("--prs", "12,13"), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMinutes(1), f.Clock - start);
        Assert.Equal([5], f.Sleeps);
        Assert.Single(f.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Starts_no_more_pages_or_ci_reads_when_a_read_uses_the_deadline(bool pages)
    {
        var f = new Fixture();
        f.Api = (_, _) => { f.Clock = f.Clock.AddMinutes(1); return "HTTP/2 200\n\n" + (pages
            ? JsonSerializer.Serialize(Enumerable.Range(1, 100).Select(i => new Comment(i, Start, "unrelated")))
            : """{"head":{"sha":"aaaaaaaa"},"state":"open","merged":false}"""); };
        Assert.Contains("WAKE timeout", f.Watch(pages ? [] : ["--prs", "12"]), StringComparison.Ordinal);
        Assert.Single(f.Calls);
    }

    [Fact]
    public void Async_keeps_the_requested_length_without_printing_a_cap()
    {
        var output = new Fixture().Watch("--max-minutes", "3", "--async");
        Assert.Contains("WAKE timeout after 3 min", output, StringComparison.Ordinal);
        Assert.DoesNotContain("run me async", output, StringComparison.Ordinal);
        Assert.DoesNotContain("not async", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_one_minute_run_is_unchanged_with_or_without_async(bool async)
    {
        var output = new Fixture().Watch(async ? ["--async"] : []);
        Assert.Contains("WAKE timeout after 1 min", output, StringComparison.Ordinal);
        Assert.DoesNotContain("run me async", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed", false, "CLOSED")]
    [InlineData("closed", true, "MERGED")]
    [InlineData("open", false, "head moved")]
    public void Wakes_when_a_pr_closes_merges_or_moves_head(string state, bool merged, string expected)
    {
        var reads = 0;
        var f = new Fixture();
        f.Api = (path, _) => path.Contains("issues/comments?", StringComparison.Ordinal) ? "HTTP/2 200\n\n[]" :
            path.Contains("check-runs?", StringComparison.Ordinal) ? "HTTP/2 200\n\n{\"check_runs\":[]}" :
            "HTTP/2 200\n\n" + JsonSerializer.Serialize(new { head = new { sha = ++reads == 1 ? "aaaaaaaa" : "bbbbbbbb" }, state, merged });
        Assert.Contains(expected, f.Watch("--prs", "12"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "all passed or skipped")]
    [InlineData(true, "FAILED: build")]
    public void Wakes_only_when_running_ci_finishes(bool failed, string expected)
    {
        var reads = 0;
        var f = new Fixture();
        f.Api = (path, _) => path.Contains("issues/comments?", StringComparison.Ordinal) ? "HTTP/2 200\n\n[]" :
            path.Contains("/pulls/", StringComparison.Ordinal) ? "HTTP/2 200\n\n{\"head\":{\"sha\":\"aaaaaaaa\"},\"state\":\"open\",\"merged\":false}" :
            "HTTP/2 200\n\n" + JsonSerializer.Serialize(new { check_runs = new[] {
                new { name = "build", status = ++reads == 1 ? "in_progress" : "completed", conclusion = failed ? "failure" : "success" },
                new { name = "merge-rule", status = "in_progress", conclusion = "failure" } } });
        Assert.Contains(expected, f.Watch("--prs", "12"), StringComparison.Ordinal);
        reads = 1;
        Assert.Contains("WAKE timeout", f.Watch("--prs", "12"), StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_read_errors_retry_three_times_but_never_wake_as_an_event()
    {
        var f = new Fixture { Api = (path, _) => path.Contains("issues/comments?", StringComparison.Ordinal) ? "HTTP/2 200\n\n[]" : "HTTP/2 500\n\n{}" };
        var output = f.Watch("--prs", "12");
        Assert.Contains("start-up read failed (retrying)", output, StringComparison.Ordinal);
        Assert.Contains("CI treated as not running", output, StringComparison.Ordinal);
        Assert.Contains("WAKE timeout", output, StringComparison.Ordinal);
        Assert.Equal(2, f.Sleeps.Count(s => s == 5));
    }

    [Fact]
    public void Tags_are_case_insensitive_and_ignore_ids_and_untagged_comments_do_not_wake()
    {
        var f = new Fixture { Comments = [new(1, Revision), new(2, Revision, "unrelated"), new(3, Revision, "[TO:ALL] act")] };
        var output = f.Watch("--ignore-ids", "1");
        Assert.Contains("issuecomment-3 ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("issuecomment-1 ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("issuecomment-2 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Native_transport_passes_conditional_headers_and_preserves_a_304_without_a_json_body(int unchangedExit)
    {
        var calls = new List<string[]>();
        var gh = new GhCli((args, token) =>
        {
            Assert.Null(token);
            calls.Add([.. args]);
            return (calls.Count == 1 ? 0 : unchangedExit, calls.Count == 1 ? "HTTP/2 200\nETag: \"v1\"\n\n[]" : "HTTP/2 304\n\n", "");
        });
        Assert.Contains("200", gh.RestHeaders("repos/o/r/issues/comments?since=2026-11-06T00:00:00Z", null), StringComparison.Ordinal);
        Assert.Equal("HTTP/2 304\n\n", gh.RestHeaders("repos/o/r/issues/comments?since=2026-11-06T00:00:00Z", "\"v1\""));
        Assert.Equal(["api", "-i", "repos/o/r/issues/comments?since=2026-11-06T00:00:00Z"], calls[0]);
        Assert.Equal(["-H", "If-None-Match: \"v1\""], calls[1][^2..]);
    }

    [Fact]
    public void Native_transport_reports_process_failures_without_an_http_response()
    {
        var gh = new GhCli((_, _) => (1, "", "connection refused"));
        Assert.Contains("connection refused", Assert.Throws<InvalidOperationException>(() => gh.RestHeaders("repos/o/r", null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Native_state_storage_atomically_replaces_a_file_and_reports_unreadable_or_unwritable_paths()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"wake-watch-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "state.json");
        var env = new WakeWatchEnvironment();
        try
        {
            Assert.Null(env.ReadState(path));
            env.SaveState(path, "{\"version\":1}");
            env.SaveState(path, "{\"version\":2}");
            Assert.Equal("{\"version\":2}", env.ReadState(path));
            Assert.Single(Directory.GetFiles(directory));
            var failure = Record.Exception(() => env.SaveState(directory, "{}"));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.ThrowsAny<UnauthorizedAccessException>(() => env.ReadState(directory));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void Cli_routes_wake_watch_before_catalog_loading_and_documents_the_async_cap()
    {
        Assert.Throws<ArgumentException>(() => Program.Run(["wake-watch"], new StringWriter()));
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("wake-watch --team TEAM", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("capped at one minute", output.ToString(), StringComparison.Ordinal);
    }
}
