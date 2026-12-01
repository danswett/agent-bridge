using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReplyConfirmDelaysTests : IDisposable
{
    readonly string folder = Fixture.ScratchFolder();
    string Log(string name, params string[] lines)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllLines(path, lines);
        return path;
    }
    static string Confirm(string id, string recorded = "never", string typed = "25", string agent = "copilot",
        string state = "working", int timeout = 60, string outcome = "unconfirmed") =>
        $"reply {id} to target confirm: {agent}, {state}, typed {typed}, recorded {recorded}, timeout {timeout} s, {outcome}";
    static JsonElement Json(params string[] paths)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["reply-confirm-delays", "--as-json", .. paths.SelectMany(p => new[] { "--path", p })], output));
        return JsonDocument.Parse(output.ToString()).RootElement.Clone();
    }
    public void Dispose() => Fixture.Delete(folder);

    [Fact]
    public void Rotated_logs_join_late_records_and_keep_outcomes_percentiles_and_sorted_timeouts()
    {
        var old = Log("old", Confirm("00000001", "125", outcome: "delivered"),
            Confirm("00000002", timeout: 120), Confirm("00000003", "~325"),
            Confirm("00000004", "999", "?"), Confirm("00000005", "10", agent: "claude", state: "idle"));
        var current = Log("current", "reply 00000002 late: recorded ~225", Confirm("00000001", "75", outcome: "delivered"));
        var rows = Json(old, current);
        Assert.Equal("claude", rows[0].GetProperty("Agent").GetString());
        var row = rows[1];
        foreach (var (key, value) in new[] { ("Replies", 4), ("Delivered", 1), ("Unconfirmed", 3),
            ("RecordedLate", 1), ("P50Ms", 200), ("P90Ms", 300), ("P99Ms", 300), ("MaxMs", 300) })
            Assert.Equal(value, row.GetProperty(key).GetInt32());
        Assert.Equal("60/120", row.GetProperty("TimeoutS").GetString());
    }

    [Theory]
    [InlineData(299, "", 0)]
    [InlineData(300, "", 1)]
    [InlineData(301, "2026-01-01 00:00:00 stopped", 0)]
    [InlineData(301, "2026-01-01 00:05:00 watching 2 live session(s) as test", 0)]
    [InlineData(301, "2026-01-01 00:05:01 stopped", 1)]
    [InlineData(1, "reply 00000001 late: not recorded within 300 s more", 1)]
    [InlineData(301, "reply 00000001 late: its transcript could not be read: unavailable", 0)]
    public void Never_recorded_requires_a_completed_observable_watch(int seconds, string extra, int never)
    {
        var end = new DateTime(2026, 1, 1).AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss");
        var row = Json(Log("watch", "2026-01-01 00:00:00 " + Confirm("00000001"), extra, end + " heartbeat"));
        Assert.Equal(never, row.GetProperty("NeverRecorded").GetInt32());
        Assert.Equal(1 - never, row.GetProperty("PendingOrNotObservable").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("P50Ms").ValueKind);
    }

    [Fact]
    public void Another_files_end_cannot_complete_a_watch_and_unstamped_confirms_stay_pending()
    {
        var row = Json(Log("one", Confirm("00000001"), "2026-01-01 00:00:00 " + Confirm("00000002")),
            Log("two", "2026-01-02 00:00:00 heartbeat"));
        Assert.Equal(2, row.GetProperty("PendingOrNotObservable").GetInt32());
    }

    [Fact]
    public void Default_discovery_reads_both_rotations_in_each_profile_but_not_other_files()
    {
        var logs = Path.Combine(folder, "profile", "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "host.log"), "");
        File.WriteAllText(Path.Combine(logs, "host.log.1"), "");
        File.WriteAllText(Path.Combine(logs, "host.log.2"), "");
        Assert.Equal(new[] { Path.Combine(logs, "host.log.1"), Path.Combine(logs, "host.log") }, ReplyConfirmDelays.DefaultPaths(folder));
        Assert.Empty(ReplyConfirmDelays.DefaultPaths(Path.Combine(folder, "missing")));
    }

    [Fact]
    public void Empty_json_is_empty_and_table_keeps_columns_and_the_watch_explanation()
    {
        using var output = new StringWriter();
        Program.Run(["reply-confirm-delays", "--path", Log("empty", "unrelated"), "--as-json"], output);
        Assert.Equal("", output.ToString());
        Program.Run(["reply-confirm-delays", "--path", Log("table", Confirm("00000001", "75"))], output);
        Assert.Contains("TimeoutS", output.ToString());
        Assert.EndsWith("so they are in neither NeverRecorded nor the delays." + Environment.NewLine, output.ToString());
        Assert.Throws<FileNotFoundException>(() => Program.Run(["reply-confirm-delays", "--path", Path.Combine(folder, "missing")], output));
    }
}
