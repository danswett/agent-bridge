using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ArmedBlockedAlarmTests : IDisposable
{
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-05T20:00:00Z");
    const string Quality = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    readonly string root = Path.Combine(Path.GetTempPath(), $"armed-blocked-{Guid.NewGuid():N}");
    readonly Clock clock = new();
    string State => Path.Combine(root, "alarms.json");
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    static ArmedBlockedSnapshot Snapshot => new("example/repo", 42, new('a', 40), true,
        "BLOCKED", new('a', 40), "SUCCESS", Start, ["threads"]);
    ArmedBlockedDecision Evaluate(ArmedBlockedSnapshot? snapshot = null) =>
        new ArmedBlockedAlarm(new FileAlarmStateStore(State), clock).Evaluate(snapshot ?? Snapshot);

    public ArmedBlockedAlarmTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Thirty_minute_boundary_and_repeated_windows_survive_one_shot_restarts()
    {
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(29).AddSeconds(59);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(30);
        Assert.True(Evaluate().Warn);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(59);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(60);
        Assert.True(Evaluate().Warn);
    }

    [Theory]
    [InlineData("threads")]
    [InlineData("conflict")]
    [InlineData("required-check")]
    [InlineData("hold")]
    public void Alarm_names_the_exact_PR_head_and_blocker(string reason)
    {
        var snapshot = Snapshot with { BlockingReasons = [reason] };
        Evaluate(snapshot);
        clock.Now = Start.AddMinutes(30);
        var decision = Evaluate(snapshot);
        Assert.True(decision.Warn);
        Assert.Contains("https://github.com/example/repo/pull/42", decision.Message, StringComparison.Ordinal);
        Assert.Contains(snapshot.Head, decision.Message, StringComparison.Ordinal);
        Assert.Contains(reason, decision.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unarmed")]
    [InlineData("recovered")]
    [InlineData("failed")]
    [InlineData("other-head")]
    public void Unarmed_recovered_and_non_successful_heads_reset_observation_not_dedupe(string reason)
    {
        Evaluate();
        clock.Now = Start.AddMinutes(29);
        var snapshot = reason switch {
            "unarmed" => Snapshot with { Armed = false }, "recovered" => Snapshot with { MergeStateStatus = "CLEAN" },
            "failed" => Snapshot with { MergeRuleState = "FAILURE" }, _ => Snapshot with { MergeRuleHead = new('b', 40) } };
        Assert.False(Evaluate(snapshot).Warn);
        clock.Now = Start.AddMinutes(28);
        Assert.False(Evaluate(snapshot).Warn);
        clock.Now = Start.AddMinutes(30);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(58);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(59);
        Assert.True(Evaluate().Warn);
        Evaluate(Snapshot with { Armed = false });
        Assert.False(Evaluate().Warn);
    }

    [Fact]
    public void Heads_PRs_and_repositories_have_independent_windows()
    {
        Evaluate();
        clock.Now = Start.AddMinutes(30);
        Assert.True(Evaluate().Warn);
        var head = Snapshot with { Head = new('b', 40), MergeRuleHead = new('b', 40) };
        Assert.True(Evaluate(head).Warn);
        Assert.True(Evaluate(Snapshot with { PullRequest = 43 }).Warn);
        Assert.True(Evaluate(Snapshot with { Repository = "other/repo" }).Warn);
        Assert.False(Evaluate(head).Warn);
    }

    [Fact]
    public void Old_success_is_flagged_on_first_observation_and_rollback_does_not_duplicate()
    {
        clock.Now = Start.AddMinutes(30);
        Assert.True(Evaluate().Warn);
        clock.Now = Start.AddMinutes(29);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(59);
        Assert.False(Evaluate().Warn);
        clock.Now = Start.AddMinutes(60);
        Assert.True(Evaluate().Warn);
    }

    [Fact]
    public void Later_merge_rule_success_has_its_own_thirty_minute_floor()
    {
        Evaluate(Snapshot with { MergeRuleState = "PENDING", MergeRuleSucceededAt = null });
        clock.Now = Start.AddMinutes(20);
        var success = Snapshot with { MergeRuleSucceededAt = clock.Now };
        Evaluate(success);
        clock.Now = Start.AddMinutes(49);
        Assert.False(Evaluate(success).Warn);
        clock.Now = Start.AddMinutes(50);
        Assert.True(Evaluate(success).Warn);
    }

    [Fact]
    public void Corrupt_or_busy_state_never_claims_an_alarm()
    {
        File.WriteAllText(State, "corrupt");
        Assert.Throws<InvalidDataException>(() => Evaluate());
        Assert.Equal("corrupt", File.ReadAllText(State));
        File.Delete(State);
        Evaluate();
        clock.Now = Start.AddMinutes(30);
        using var lease = new FileStream(State + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => Evaluate());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Notification_goes_only_to_explicit_Quality_session_and_is_not_retried_on_refusal(bool unconfirmed)
    {
        Evaluate();
        clock.Now = Start.AddMinutes(30);
        var sends = new List<(string Session, string Text)>();
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, JsonSerializer.Serialize(Snapshot));
        string[] args = ["--snapshot", path, "--state", State, "--quality-session", Quality];
        using var output = new StringWriter();
        Assert.Equal(2, ArmedBlockedCommand.Run(args, output, clock, (session, text) =>
        {
            sends.Add((session, text));
            if (unconfirmed) throw new IOException("send outcome unknown");
            return 1;
        }));
        Assert.Equal(Quality, Assert.Single(sends).Session);
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ArmedBlockedCommand.Run(args, new StringWriter(), clock, (_, _) =>
            throw new InvalidOperationException("must not resend")));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(6, 6)]
    [InlineData(2, 2)]
    public void Host_outcomes_are_explicit_and_never_report_queued_as_delivered(int hostExit, int expected)
    {
        Evaluate();
        clock.Now = Start.AddMinutes(30);
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, JsonSerializer.Serialize(Snapshot));
        using var output = new StringWriter();
        Assert.Equal(expected, ArmedBlockedCommand.Run(
            ["--snapshot", path, "--state", State, "--quality-session", Quality],
            output, clock, (_, _) => hostExit));
        Assert.Contains($"\"HostExit\":{hostExit}", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SG Quality Lead")]
    [InlineData("agent_bridge_aaaaaaaaaaaaaaaa")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void A_name_node_or_missing_session_is_HOLD_before_state_or_notification(string session)
    {
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, JsonSerializer.Serialize(Snapshot));
        Assert.Equal(2, ArmedBlockedCommand.Run(
            ["--snapshot", path, "--state", State, "--quality-session", session],
            new StringWriter(), clock, (_, _) => throw new InvalidOperationException("must not send")));
        Assert.False(File.Exists(State));
    }

    [Fact]
    public void Missing_unknown_or_future_evidence_is_HOLD_without_creating_state()
    {
        var path = Path.Combine(root, "snapshot.json");
        var json = JsonSerializer.Serialize(Snapshot);
        foreach (var invalid in new[] { "{}", "null", json.Replace("\"Armed\":true,", "", StringComparison.Ordinal),
            JsonSerializer.Serialize(Snapshot with { BlockingReasons = ["unknown"] }),
            JsonSerializer.Serialize(Snapshot with { MergeRuleSucceededAt = Start.AddSeconds(1) }),
            JsonSerializer.Serialize(Snapshot with { BlockingReasons = [] }),
            JsonSerializer.Serialize(Snapshot with { Head = "not-a-head" }) })
        {
            File.WriteAllText(path, invalid);
            Assert.Equal(2, ArmedBlockedCommand.Run(
                ["--snapshot", path, "--state", State, "--quality-session", Quality],
                new StringWriter(), clock, (_, _) => throw new InvalidOperationException("must not send")));
            Assert.False(File.Exists(State));
        }
    }

    [Fact]
    public void Failed_state_commit_prevents_notification_and_preserves_other_alarm_keys()
    {
        var store = new FileAlarmStateStore(State);
        store.Update("example/repo/merge-stall", _ => (new AlarmWindow(Start), true));
        Evaluate();
        clock.Now = Start.AddMinutes(30);
        var path = Path.Combine(root, "snapshot.json");
        File.WriteAllText(path, JsonSerializer.Serialize(Snapshot));
        var sent = false;
        using (var lease = new FileStream(State + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(2, ArmedBlockedCommand.Run(
                ["--snapshot", path, "--state", State, "--quality-session", Quality],
                new StringWriter(), clock, (_, _) => { sent = true; return 0; }));
        Assert.False(sent);
        Assert.Equal(Start, store.Update("example/repo/merge-stall", old => (old!, old!.FirstSeenAt)));
        Assert.True(Evaluate().Warn);
    }
}
