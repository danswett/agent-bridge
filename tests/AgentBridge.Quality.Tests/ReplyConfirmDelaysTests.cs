using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

[Collection("Reply confirm process state")]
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
    [InlineData(299, "", 0, "en-US")]
    [InlineData(300, "", 1, "en-US")]
    [InlineData(301, "2026-01-01 00:00:00 stopped", 0, "en-US")]
    [InlineData(301, "2026-01-01 00:05:00 watching 2 live session(s) as test", 0, "en-US")]
    [InlineData(301, "2026-01-01 00:05:01 stopped", 1, "en-US")]
    [InlineData(1, "reply 00000001 late: not recorded within 300 s more", 1, "en-US")]
    [InlineData(301, "reply 00000001 late: its transcript could not be read: unavailable", 0, "en-US")]
    [InlineData(299, "", 0, "th-TH")]
    public void Never_recorded_requires_a_completed_observable_watch(int seconds, string extra, int never, string culture)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var end = new DateTime(2026, 1, 1).AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var row = Json(Log("watch", "2026-01-01 00:00:00 " + Confirm("00000001"), extra, end + " heartbeat"));
            Assert.Equal(never, row.GetProperty("NeverRecorded").GetInt32());
            Assert.Equal(1 - never, row.GetProperty("PendingOrNotObservable").GetInt32());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("P50Ms").ValueKind);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void Live_log_can_be_read_while_the_host_has_an_append_handle_open()
    {
        var path = Log("live", Confirm("00000001", "75"));
        using var host = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(1, Json(path).GetProperty("Replies").GetInt32());
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("missing")]
    [InlineData("typed 9223372036854775808, recorded 75, timeout 60")]
    [InlineData("typed 25, recorded 9223372036854775808, timeout 60")]
    [InlineData("typed 25, recorded ~9223372036854775808, timeout 60")]
    [InlineData("typed 25, recorded 75, timeout 2147483648")]
    public void Unreadable_missing_and_out_of_range_logs_return_one_diagnostic_and_exit_two(string input)
    {
        var path = input == "missing" ? Path.Combine(folder, "missing") : input == "unreadable" ? folder :
            Log("overflow", Confirm("00000001", "75").Replace("typed 25, recorded 75, timeout 60", input));
        using var error = new StringWriter();
        var saved = Console.Error;
        try
        {
            Console.SetError(error);
            Assert.Equal(2, Program.Main(["reply-confirm-delays", "--path", path]));
            Assert.StartsWith("agent-bridge-quality: ", error.ToString());
            Assert.Single(error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        }
        finally { Console.SetError(saved); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Default_discovery_honors_absolute_profile_roots_and_refuses_relative_ones(bool relative)
    {
        var logs = Path.Combine(folder, "profile", "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "host.log"), Confirm("00000001", "75"));
        const string variable = "AGENT_BRIDGE_PROFILE_ROOT";
        var saved = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, relative ? "relative-root" : folder);
            using var output = new StringWriter();
            if (relative)
                Assert.Contains("must be an absolute path", Assert.Throws<InvalidOperationException>(() =>
                    Program.Run(["reply-confirm-delays", "--as-json"], output)).Message);
            else
                Assert.Equal(1, Json().GetProperty("Replies").GetInt32());
        }
        finally { Environment.SetEnvironmentVariable(variable, saved); }
    }

    [Fact]
    public void Another_files_end_cannot_complete_a_watch_and_unstamped_confirms_stay_pending()
    {
        var row = Json(Log("one", Confirm("00000001"), "2026-01-01 00:00:00 " + Confirm("00000002")),
            Log("two", "2026-01-02 00:00:00 heartbeat"));
        Assert.Equal(2, row.GetProperty("PendingOrNotObservable").GetInt32());
    }

    [CollectionDefinition("Reply confirm process state", DisableParallelization = true)]
    public sealed class ReplyConfirmProcessStateCollection { }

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
