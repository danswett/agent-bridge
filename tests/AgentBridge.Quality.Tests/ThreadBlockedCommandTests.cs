using System.Text.Json.Nodes;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ThreadBlockedCommandTests : IDisposable
{
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Quality = "11111111-2222-4333-8444-555555555555";
    const string Chief = "66666666-7777-4888-8999-aaaaaaaaaaaa";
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

    (int Exit, string Output) Run(JsonObject? snapshot = null, string quality = Quality, string? raw = null,
        string? chief = null)
    {
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, raw ?? (snapshot ?? Snapshot()).ToJsonString());
        using var output = new StringWriter();
        List<string> args = ["--snapshot", path, "--state", Path.Combine(root, "state.json"),
            "--quality-session-id", quality];
        if (chief is not null) args.AddRange(["--chief-session-id", chief]);
        var exit = ThreadBlockedCommand.Run(args, output, start =>
            {
                Assert.Equal("agent-bridge-host", start.FileName);
                Assert.False(start.UseShellExecute);
                Assert.True(File.Exists(Path.Combine(root, "state.json")));
                using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "state.json")));
                Assert.Contains(state.RootElement.GetProperty("Windows").EnumerateObject(),
                    window => window.Value.GetProperty("LastWarningAt") is { ValueKind: System.Text.Json.JsonValueKind.String } warning &&
                        warning.GetDateTimeOffset() == clock.Now);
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

    [Fact]
    public void Same_head_reraises_Quality_at_thirty_and_Chief_at_sixty_across_one_shot_runs()
    {
        var firstSeen = clock.Now;
        Assert.Equal(0, Run(chief: Chief).Exit);
        clock.Now = firstSeen.AddMinutes(29);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(30);
        const string successor = "77777777-8888-4999-8aaa-bbbbbbbbbbbb";
        Assert.Equal(0, Run(quality: successor, chief: Chief).Exit);
        Assert.Equal(successor, sends[1][2]);
        clock.Now = firstSeen.AddMinutes(59);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(60);
        var escalation = Run(chief: successor);
        Assert.Equal(0, escalation.Exit);
        Assert.Equal(3, sends.Count);
        Assert.Equal(successor, sends[2][2]);
        Assert.Contains("\"Role\":\"Chief\"", escalation.Output);
        Assert.Contains("Chief", sends[2][4]);
        Assert.Contains("https://github.com/example/repo/pull/42", sends[2][4]);
        Assert.Contains(Head, sends[2][4]);
        Assert.Contains("60 minutes", sends[2][4]);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(119);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(120);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(Chief, sends[3][2]);
        var state = File.ReadAllText(Path.Combine(root, "state.json"));
        Assert.DoesNotContain(Quality, state);
        Assert.DoesNotContain(successor, state);
        Assert.DoesNotContain(Chief, state);
        Assert.Equal(4, sends.Count);
    }

    [Fact]
    public void New_head_and_other_PR_start_fresh_clocks_without_erasing_the_old_head_window()
    {
        var firstSeen = clock.Now;
        Assert.Equal(0, Run(chief: Chief).Exit);
        clock.Now = firstSeen.AddMinutes(60);
        Assert.Equal(0, Run(chief: Chief).Exit);
        var next = Snapshot();
        var head = new string('b', 40);
        next["Head"] = head;
        next["EvidenceHead"] = head;
        next["ReceiptHeads"] = new JsonArray(head);
        Assert.Equal(0, Run(next, chief: Chief).Exit);
        Assert.Equal(Quality, sends[2][2]);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(90);
        Assert.Equal(0, Run(next, chief: Chief).Exit);
        Assert.Equal(Quality, sends[3][2]);
        clock.Now = firstSeen.AddMinutes(120);
        Assert.Equal(0, Run(next, chief: Chief).Exit);
        Assert.Equal(Chief, sends[4][2]);
        next["PullRequest"] = 43;
        Assert.Equal(0, Run(next, chief: Chief).Exit);
        Assert.Equal(Quality, sends[5][2]);
    }

    [Fact]
    public void Missed_thirty_minute_run_does_not_delay_Chief_and_rollback_cannot_repeat_it()
    {
        var firstSeen = clock.Now;
        Assert.Equal(0, Run(chief: Chief).Exit);
        clock.Now = firstSeen.AddMinutes(61);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(Chief, sends[1][2]);
        clock.Now = firstSeen.AddMinutes(30);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(120);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(121);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(3, sends.Count);
    }

    [Theory]
    [InlineData(0, "delivered")]
    [InlineData(1, "HOLD")]
    [InlineData(2, "HOLD")]
    [InlineData(6, "queued")]
    [InlineData(99, "HOLD")]
    public void Chief_attempt_is_durable_before_send_and_never_blindly_retried(int exit, string expected)
    {
        Assert.Equal(0, Run(chief: Chief).Exit);
        clock.Now = clock.Now.AddHours(1);
        sendExit = exit;
        var result = Run(chief: Chief);
        Assert.Equal(exit is 0 or 1 or 2 or 6 ? exit : 2, result.Exit);
        Assert.Contains(expected, result.Output);
        Assert.Equal(Chief, sends[1][2]);
        using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "state.json")));
        var window = Assert.Single(state.RootElement.GetProperty("Windows").EnumerateObject()).Value;
        Assert.Equal(clock.Now, window.GetProperty("LastWarningAt").GetDateTimeOffset());
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        Assert.Equal(2, sends.Count);
    }

    [Theory]
    [InlineData("SG Chief")]
    [InlineData("agent_bridge_1111111122224333")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(Quality)]
    public void Invalid_or_same_Chief_holder_cannot_consume_the_observation_clock(string chief)
    {
        Assert.Equal(2, Run(chief: chief).Exit);
        Assert.Empty(sends);
        Assert.False(File.Exists(Path.Combine(root, "state.json")));
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Single(sends);
    }

    [Fact]
    public void Losing_eligibility_restarts_the_blocked_clock_without_releasing_recent_attempts()
    {
        var firstSeen = clock.Now;
        Assert.Equal(0, Run(chief: Chief).Exit);
        clock.Now = firstSeen.AddMinutes(30);
        Assert.Equal(0, Run(chief: Chief).Exit);
        var held = Snapshot(); held["Held"] = true;
        clock.Now = firstSeen.AddMinutes(31);
        Assert.Contains("not-thread-only", Run(held, chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(90);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(Quality, sends[2][2]);
        clock.Now = firstSeen.AddMinutes(120);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(Quality, sends[3][2]);
        clock.Now = firstSeen.AddMinutes(150);
        Assert.Equal(0, Run(chief: Chief).Exit);
        Assert.Equal(Chief, sends[4][2]);
        clock.Now = firstSeen.AddMinutes(151);
        Assert.Contains("not-thread-only", Run(held, chief: Chief).Output);
        clock.Now = firstSeen.AddMinutes(152);
        Assert.Contains("suppressed", Run(chief: Chief).Output);
        Assert.Equal(5, sends.Count);
    }

    [Fact]
    public void Quality_only_mode_keeps_its_thirty_minute_cadence_past_the_Chief_threshold()
    {
        var firstSeen = clock.Now;
        Assert.Equal(0, Run().Exit);
        clock.Now = firstSeen.AddMinutes(30);
        Assert.Equal(0, Run().Exit);
        clock.Now = firstSeen.AddMinutes(60);
        Assert.Equal(0, Run().Exit);
        clock.Now = firstSeen.AddMinutes(90);
        Assert.Equal(0, Run().Exit);
        Assert.Equal(4, sends.Count);
        Assert.All(sends, send =>
        {
            Assert.Equal(Quality, send[2]);
            Assert.DoesNotContain("Chief", send[4]);
            Assert.DoesNotContain("60 minutes", send[4]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ineligible_unseen_heads_do_not_create_windows_or_change_existing_state(bool existing)
    {
        var path = Path.Combine(root, "state.json");
        if (existing) Assert.Equal(0, Run(chief: Chief).Exit);
        var before = existing ? File.ReadAllText(path) : null;
        var unseen = Snapshot();
        var head = new string('b', 40);
        unseen["Head"] = head;
        unseen["EvidenceHead"] = head;
        unseen["ReceiptHeads"] = new JsonArray(head);
        unseen["Held"] = true;
        Assert.Contains("not-thread-only", Run(unseen, chief: Chief).Output);
        if (existing) Assert.Equal(before, File.ReadAllText(path));
        else Assert.False(File.Exists(path));
        Assert.Equal(existing ? 1 : 0, sends.Count);

        clock.Now = clock.Now.AddHours(2);
        unseen["Held"] = false;
        Assert.Equal(0, Run(unseen, chief: Chief).Exit);
        Assert.Equal(Quality, sends[^1][2]);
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
