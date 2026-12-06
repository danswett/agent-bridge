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
