using System.Text.Json;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class SendsCommandsTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "sends-command-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    void Fixture(string day, string content, string profile = "default")
    {
        var audit = Path.Combine(root, profile, AgentAuditLog.FolderName);
        Directory.CreateDirectory(audit);
        File.WriteAllText(Path.Combine(audit, $"agents-{day}.jsonl"), content);
    }

    (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = SendsCommands.Run(["sends", .. args], root, output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reports_send_records_and_outcome_counts_without_message_text_or_writes(bool json)
    {
        Fixture("2026-11-10", """
            {"v":1,"previousSha256":""}
            {"at":"2026-11-10T23:59:00Z","principal":"agent:test/session","action":"agent.send","outcome":"off","request":"old"}

            """);
        Fixture("2026-11-11", """
            {"at":"2026-11-11T00:00:00Z","principal":"agent:test/session","action":"agent.send","outcome":"attempted","request":"one","target":"machine/session","direction":"out","text":"private message","reason":"private message","prompt":"private prompt"}
            {"at":"2026-11-11T00:01:00Z","principal":"agent:test/session","action":"agent.send","outcome":"delivered","request":"one"}
            {"at":"2026-11-11T00:02:00Z","principal":"agent:test/session","action":"session.launch","outcome":"started","request":"launch"}
            {"at":"2026-11-11T00:03:00Z","principal":"agent:test/session","action":"agent.send","outcome":"refused","request":"two"}
            {"at":"2026-11-11T00:04:00Z","principal":"agent:test/session","action":"agent.send","outcome":"unconfirmed","request":"three"}
            {"at":"2026-11-11T00:05:00Z","principal":"agent:test/session","action":"agent.send","outcome":"delivered","request":"four"}

            """);
        File.WriteAllText(Path.Combine(root, "default", "config.json"), "private invalid config");
        var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        var result = Run(["list", "--since", "2026-11-10T16:00:00-08:00", .. json ? new[] { "--json" } : []]);

        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        Assert.DoesNotContain("private", result.Output);
        Assert.DoesNotContain("launch", result.Output);
        Assert.DoesNotContain("old", result.Output);
        if (json)
        {
            using var doc = JsonDocument.Parse(result.Output);
            Assert.True(doc.RootElement.GetProperty("complete").GetBoolean());
            var counts = doc.RootElement.GetProperty("counts");
            Assert.Equal(4, counts.EnumerateObject().Count());
            Assert.Equal(2, counts.GetProperty("delivered").GetInt32());
            foreach (var outcome in new[] { "attempted", "refused", "unconfirmed" })
            { Assert.Equal(1, counts.GetProperty(outcome).GetInt32()); }
            var records = doc.RootElement.GetProperty("records");
            Assert.Equal(5, records.GetArrayLength());
            Assert.Equal("one", records[0].GetProperty("request").GetString());
            Assert.Equal("machine/session", records[0].GetProperty("target").GetString());
            Assert.Equal(TimeSpan.FromHours(-8), records[0].GetProperty("at").GetDateTimeOffset().Offset);
        }
        else
        {
            Assert.Contains("5 audit records (complete)", result.Output);
            Assert.Contains("\"delivered\": 2", result.Output);
            Assert.Contains("\"refused\": 1", result.Output);
            Assert.Contains("\"request\":\"one\"", result.Output);
        }
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order());
        foreach (var (file, bytes) in files) { Assert.Equal(bytes, File.ReadAllBytes(file)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Groups_send_history_per_sender_receiver_pair_with_outcome_counts_and_first_and_last_times(bool json)
    {
        Fixture("2026-11-11", """
            {"at":"2026-11-11T00:00:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"attempted","request":"r1","target":"m2/b"}
            {"at":"2026-11-11T00:00:01Z","principal":"agent:m1/a","action":"agent.send","outcome":"delivered","request":"r1","target":"m2/b"}
            {"at":"2026-11-11T00:10:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"attempted","request":"r2","target":"m2/b"}
            {"at":"2026-11-11T00:10:01Z","principal":"agent:m1/a","action":"agent.send","outcome":"queued","request":"r2","target":"m2/b"}
            {"at":"2026-11-11T00:20:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"attempted","request":"r3","target":"m3/c"}
            {"at":"2026-11-11T00:20:01Z","principal":"agent:m1/a","action":"agent.send","outcome":"refused","request":"r3","target":"m3/c"}
            {"at":"2026-11-11T00:30:00Z","principal":"agent:m2/b","action":"agent.send","outcome":"refused","request":"r4"}

            """);

        var result = Run(["list", .. json ? new[] { "--json" } : []]);

        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        if (json)
        {
            using var doc = JsonDocument.Parse(result.Output);
            var pairs = doc.RootElement.GetProperty("pairs");
            Assert.Equal(3, pairs.GetArrayLength());
            var first = pairs[0];
            Assert.Equal("agent:m1/a", first.GetProperty("principal").GetString());
            Assert.Equal("m2/b", first.GetProperty("target").GetString());
            Assert.Equal(2, first.GetProperty("counts").GetProperty("attempted").GetInt32());
            Assert.Equal(1, first.GetProperty("counts").GetProperty("delivered").GetInt32());
            Assert.Equal(1, first.GetProperty("counts").GetProperty("queued").GetInt32());
            Assert.Equal(DateTimeOffset.Parse("2026-11-11T00:00:00Z"), first.GetProperty("first").GetDateTimeOffset());
            Assert.Equal(DateTimeOffset.Parse("2026-11-11T00:10:01Z"), first.GetProperty("last").GetDateTimeOffset());
            Assert.Equal(TimeSpan.FromHours(-8), first.GetProperty("last").GetDateTimeOffset().Offset);
            Assert.Equal("m3/c", pairs[1].GetProperty("target").GetString());
            Assert.Equal(1, pairs[1].GetProperty("counts").GetProperty("refused").GetInt32());
            Assert.Equal("agent:m2/b", pairs[2].GetProperty("principal").GetString());
            Assert.Equal(JsonValueKind.Null, pairs[2].GetProperty("target").ValueKind);
        }
        else
        {
            Assert.Contains("3 sender-receiver pairs", result.Output);
            var pair = result.Output.Split('\n').Single(l => l.StartsWith("pair ", StringComparison.Ordinal) && l.Contains("\"target\":\"m2/b\""));
            Assert.Contains("\"principal\":\"agent:m1/a\"", pair);
            Assert.Contains("\"delivered\":1", pair);
            Assert.Contains("\"queued\":1", pair);
            Assert.Contains("\"last\":\"2026-11-10T16:10:01-08:00\"", pair);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Buckets_send_history_by_pacific_hour_with_outcome_counts_keeping_the_repeated_fall_back_hour_apart(bool json)
    {
        // 2026-11-01 01:00-02:00 Pacific happens twice (PDT, then PST); each is its own hour.
        Fixture("2026-11-01", """
            {"at":"2026-11-01T08:30:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"delivered","request":"d1","target":"m2/b"}
            {"at":"2026-11-01T09:30:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"refused","request":"d2","target":"m2/b"}

            """);
        Fixture("2026-11-11", """
            {"at":"2026-11-11T00:00:00Z","principal":"agent:m1/a","action":"agent.send","outcome":"attempted","request":"r1","target":"m2/b"}
            {"at":"2026-11-11T00:59:59Z","principal":"agent:m1/a","action":"agent.send","outcome":"delivered","request":"r1","target":"m2/b"}
            {"at":"2026-11-11T01:00:00Z","principal":"agent:m2/b","action":"agent.send","outcome":"queued","request":"r2","target":"m1/a"}

            """);

        var result = Run(["list", .. json ? new[] { "--json" } : []]);

        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        if (json)
        {
            using var doc = JsonDocument.Parse(result.Output);
            var hours = doc.RootElement.GetProperty("hours");
            Assert.Equal(4, hours.GetArrayLength());
            Assert.Equal("2026-11-01T01:00:00-07:00", hours[0].GetProperty("hour").GetString());
            Assert.Equal(1, hours[0].GetProperty("counts").GetProperty("delivered").GetInt32());
            Assert.Equal("2026-11-01T01:00:00-08:00", hours[1].GetProperty("hour").GetString());
            Assert.Equal(1, hours[1].GetProperty("counts").GetProperty("refused").GetInt32());
            Assert.Equal("2026-11-10T16:00:00-08:00", hours[2].GetProperty("hour").GetString());
            Assert.Equal(1, hours[2].GetProperty("counts").GetProperty("attempted").GetInt32());
            Assert.Equal(1, hours[2].GetProperty("counts").GetProperty("delivered").GetInt32());
            Assert.Equal(2, hours[2].GetProperty("counts").EnumerateObject().Count());
            Assert.Equal("2026-11-10T17:00:00-08:00", hours[3].GetProperty("hour").GetString());
            Assert.Equal(1, hours[3].GetProperty("counts").GetProperty("queued").GetInt32());
        }
        else
        {
            Assert.Contains("4 hours", result.Output);
            var lines = result.Output.Split('\n').Where(l => l.StartsWith("hour ", StringComparison.Ordinal)).ToList();
            Assert.Equal(4, lines.Count);
            Assert.Contains("\"hour\":\"2026-11-10T16:00:00-08:00\"", lines[2]);
            Assert.Contains("\"attempted\":1", lines[2]);
            Assert.Contains("\"delivered\":1", lines[2]);
        }
    }

    [Fact]
    public void Reads_only_the_selected_profile_and_missing_profiles_stay_missing()
    {
        Fixture("2026-11-11", """
            {"at":"2026-11-11T00:00:00Z","principal":"agent:test/session","action":"agent.send","outcome":"off","request":"other"}

            """, "other");
        var selected = Run("list", "--profile", "other", "--json");
        Assert.Equal(0, selected.Code);
        Assert.Empty(selected.Error);
        Assert.Contains("\"off\":1", selected.Output);
        var empty = Run("list", "--json");
        Assert.Equal(0, empty.Code);
        using var doc = JsonDocument.Parse(empty.Output);
        Assert.Empty(doc.RootElement.GetProperty("counts").EnumerateObject());
        Assert.Empty(doc.RootElement.GetProperty("records").EnumerateArray());
        Assert.Empty(doc.RootElement.GetProperty("pairs").EnumerateArray());
        Assert.Empty(doc.RootElement.GetProperty("hours").EnumerateArray());
        Assert.False(Directory.Exists(Path.Combine(root, "default")));
    }

    [Theory]
    [InlineData()]
    [InlineData("unknown")]
    [InlineData("list", "--json", "--json")]
    [InlineData("list", "--since")]
    [InlineData("list", "--since", "2026-11-11T00:00:00")]
    [InlineData("list", "--since", "bad")]
    [InlineData("list", "--profile", "..")]
    [InlineData("list", "--profile", "")]
    [InlineData("list", "--since", "2026-11-11T00:00:00Z", "--since", "2026-11-11T00:00:00Z")]
    [InlineData("list", "--action", "agent.send")]
    public void Invalid_arguments_are_visible_and_create_nothing(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(2, result.Code);
        Assert.Contains("usage: agent-bridge-host sends list", result.Error);
        Assert.Empty(result.Output);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Malformed_files_fail_without_printing_partial_counts_or_content()
    {
        Fixture("2026-11-11", """
            {"at":"2026-11-11T00:00:00Z","principal":"agent:test/session","action":"agent.send","outcome":"attempted"}
            private corrupt record

            """);
        var result = Run("list", "--json");
        Assert.Equal(1, result.Code);
        Assert.Contains("malformed", result.Error);
        Assert.DoesNotContain("private", result.Error);
        Assert.Empty(result.Output);
    }

    [Fact]
    public void A_torn_final_record_marks_the_report_incomplete_and_returns_nonzero()
    {
        Fixture("2026-11-11", "{\"at\":\"unfinished");
        var result = Run("list", "--json");
        Assert.Equal(1, result.Code);
        Assert.Contains("incomplete", result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.False(doc.RootElement.GetProperty("complete").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("records").EnumerateArray());
    }
}
