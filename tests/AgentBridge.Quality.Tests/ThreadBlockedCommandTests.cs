using System.Text.Json.Nodes;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ThreadBlockedCommandTests : IDisposable
{
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Quality = "11111111-2222-4333-8444-555555555555";
    readonly string root = Directory.CreateTempSubdirectory("thread-blocked-").FullName;
    readonly List<string[]> sends = [];
    readonly Clock clock = new();
    int sendExit;
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T08:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static JsonObject Snapshot() => new()
    {
        ["Repository"] = "example/repo",
        ["PullRequest"] = 42,
        ["Head"] = Head,
        ["EvidenceHead"] = Head,
        ["Open"] = true,
        ["Draft"] = false,
        ["Held"] = false,
        ["Mergeable"] = true,
        ["CiGreen"] = true,
        ["MergeRuleGreen"] = true,
        ["QualityGateGreen"] = true,
        ["CleanReceipts"] = true,
        ["ReceiptHeads"] = new JsonArray(Head, Head),
        ["MissingFamilies"] = new JsonArray(),
        ["UnresolvedThreads"] = 2,
        ["OtherBlockers"] = new JsonArray()
    };

    (int Exit, string Output) Run(JsonObject? snapshot = null, string quality = Quality, string? raw = null)
    {
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, raw ?? (snapshot ?? Snapshot()).ToJsonString());
        using var output = new StringWriter();
        var exit = ThreadBlockedCommand.Run(["--snapshot", path, "--state", Path.Combine(root, "state.json"),
            "--quality-session-id", quality], output, start =>
            {
                Assert.Equal("agent-bridge-host", start.FileName);
                Assert.False(start.UseShellExecute);
                Assert.True(File.Exists(Path.Combine(root, "state.json")));
                sends.Add(start.ArgumentList.ToArray());
                return sendExit;
            }, clock);
        return (exit, output.ToString());
    }

    [Fact]
    public void Native_entry_point_exposes_explicit_current_Quality_holder_routing()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["thread-blocked", "--help"], output));
        Assert.Contains("--quality-session-id", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_current_Quality_holder_is_a_reported_hold_not_an_Engineering_fallback()
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["thread-blocked", "--snapshot", "absent.json", "--state", "absent-state.json"], output));
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Reaped_builder_and_Engineering_fallback_never_change_the_Quality_destination()
    {
        var result = Run();
        Assert.Equal(0, result.Exit);
        var send = Assert.Single(sends);
        Assert.Equal(["send", "--session-id", Quality, "--text"], send[..4]);
        Assert.Contains("https://github.com/example/repo/pull/42", send[4]);
        Assert.Contains(Head, send[4]);
        Assert.Contains("Quality", send[4]);
        Assert.DoesNotContain("Engineering", send[4]);
        Assert.Contains("\"Result\":\"delivered\"", result.Output);
    }

    [Fact]
    public void Restarts_dedupe_each_head_for_thirty_minutes_and_read_the_new_holder_each_time()
    {
        Assert.Equal(0, Run().Exit);
        clock.Now = clock.Now.AddMinutes(29);
        Assert.Contains("suppressed", Run().Output);
        clock.Now = clock.Now.AddMinutes(1);
        const string successor = "66666666-7777-4888-8999-aaaaaaaaaaaa";
        Assert.Equal(0, Run(quality: successor).Exit);
        Assert.Equal(successor, sends[1][2]);
        var next = Snapshot();
        next["Head"] = new string('b', 40);
        next["EvidenceHead"] = new string('b', 40);
        next["ReceiptHeads"] = new JsonArray(new string('b', 40));
        Assert.Equal(0, Run(next).Exit);
        Assert.Equal(3, sends.Count);
        var state = File.ReadAllText(Path.Combine(root, "state.json"));
        Assert.DoesNotContain(Quality, state);
        Assert.DoesNotContain(successor, state);
    }

    [Theory]
    [InlineData("Open", "false")]
    [InlineData("Draft", "true")]
    [InlineData("Held", "true")]
    [InlineData("Mergeable", "false")]
    [InlineData("CiGreen", "false")]
    [InlineData("MergeRuleGreen", "false")]
    [InlineData("QualityGateGreen", "false")]
    [InlineData("CleanReceipts", "false")]
    [InlineData("UnresolvedThreads", "0")]
    [InlineData("EvidenceHead", "\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"")]
    [InlineData("ReceiptHeads", "[\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"]")]
    [InlineData("ReceiptHeads", "[]")]
    [InlineData("MissingFamilies", "[\"Claude\"]")]
    [InlineData("OtherBlockers", "[\"conflicts\"]")]
    public void Anything_but_exact_head_green_thread_only_evidence_does_not_send_or_claim(string field, string json)
    {
        var snapshot = Snapshot(); snapshot[field] = JsonNode.Parse(json);
        var result = Run(snapshot);
        Assert.Equal(0, result.Exit);
        Assert.Contains("not-thread-only", result.Output);
        Assert.Empty(sends);
        Assert.False(File.Exists(Path.Combine(root, "state.json")));
        Assert.Equal(0, Run().Exit);
        Assert.Single(sends);
    }

    [Theory]
    [InlineData("Head", "\"bad\"")]
    [InlineData("EvidenceHead", "\"bad\"")]
    [InlineData("Repository", "\"bad\\nrepo\"")]
    [InlineData("PullRequest", "0")]
    [InlineData("UnresolvedThreads", "-1")]
    [InlineData("CleanReceipts", "null")]
    [InlineData("ReceiptHeads", "null")]
    [InlineData("MissingFamilies", "null")]
    [InlineData("OtherBlockers", "null")]
    public void Missing_or_malformed_input_is_a_reported_hold(string field, string json)
    {
        var snapshot = Snapshot(); snapshot[field] = JsonNode.Parse(json);
        Assert.Equal(2, Run(snapshot).Exit);
        snapshot.Remove(field);
        Assert.Equal(2, Run(snapshot).Exit);
        Assert.Empty(sends);
    }

    [Theory]
    [InlineData("SG Quality Lead")]
    [InlineData("agent_bridge_1111111122224333")]
    [InlineData("1111111122224333")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Display_names_cached_node_ids_and_missing_holder_are_refused(string target)
    {
        Assert.Equal(2, Run(quality: target).Exit);
        Assert.Empty(sends);
    }

    [Theory]
    [InlineData(1, "HOLD")]
    [InlineData(2, "HOLD")]
    [InlineData(6, "queued")]
    [InlineData(99, "HOLD")]
    public void Refused_unconfirmed_and_queued_sends_are_never_retried_or_rerouted(int exit, string expected)
    {
        sendExit = exit;
        var result = Run();
        Assert.Equal(exit is 1 or 2 or 6 ? exit : 2, result.Exit);
        Assert.Contains(expected, result.Output);
        Assert.Contains("suppressed", Run().Output);
        Assert.Single(sends);
    }

    [Fact]
    public void Corrupt_or_busy_state_holds_without_sending()
    {
        var path = Path.Combine(root, "state.json");
        File.WriteAllText(path, "broken");
        Assert.Equal(2, Run().Exit);
        Assert.Equal("broken", File.ReadAllText(path));
        File.Delete(path);
        using var lease = new FileStream(path + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(2, Run().Exit);
        Assert.Empty(sends);
    }

    [Fact]
    public void Ambiguous_snapshot_is_refused_and_clock_rollback_does_not_repeat_a_send()
    {
        var unknown = Snapshot(); unknown["EngineeringFallback"] = Quality;
        Assert.Equal(2, Run(unknown).Exit);
        Assert.Equal(2, Run(raw: Snapshot().ToJsonString().Replace("\"CiGreen\":true",
            "\"CiGreen\":false,\"CiGreen\":true", StringComparison.Ordinal)).Exit);
        Assert.Empty(sends);
        Assert.Equal(0, Run().Exit);
        clock.Now = clock.Now.AddHours(-1);
        Assert.Contains("suppressed", Run().Output);
        Assert.Single(sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Host_start_failure_is_reported_without_releasing_the_attempt_claim(bool unsupported)
    {
        var snapshot = Path.Combine(root, "snapshot.json");
        File.WriteAllText(snapshot, Snapshot().ToJsonString());
        using var output = new StringWriter();
        Exception error = unsupported ? new NotSupportedException("host unsupported") : new IOException("host unavailable");
        Assert.Equal(2, ThreadBlockedCommand.Run(["--snapshot", snapshot, "--state", Path.Combine(root, "state.json"),
            "--quality-session-id", Quality], output, _ => throw error, clock));
        Assert.Contains("HOLD", output.ToString());
        Assert.Contains("suppressed", Run().Output);
        Assert.Empty(sends);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
