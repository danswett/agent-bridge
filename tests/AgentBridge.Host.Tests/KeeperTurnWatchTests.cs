using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Keeper-turn-never-ends, host side: a keeper reporting a turn open while the runtime has been idle, with nothing running or asked, for the
// bound is resumed under a new keeper, once for that turn; anything still working or asking is left alone.
public sealed class KeeperTurnWatchTests
{
    const string Id = "11111111-2222-3333-4444-555555555555";
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);

    static Session Idle(DateTimeOffset since) => new() { Id = Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = since, UpdatedAt = since, Activity = new Activity() };

    [Fact]
    public void Only_a_turn_open_and_idle_past_the_bound_with_nothing_running_or_asked_is_stuck()
    {
        var now = T0 + Ten;
        Assert.True(KeeperTurnWatch.Stuck(Idle(T0), T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0.AddMinutes(1)), T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0), T0.AddMinutes(1), now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Status = SessionStatus.Working }, T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Agent = AgentKind.Claude }, T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Question = new Question { Id = "q", Kind = QuestionKind.Form, Message = "Proceed?", AskedAt = T0 } }, T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Activity = new Activity { CurrentTool = new ToolCall { Id = "t1", Name = "powershell", Status = ToolStatus.Running, StartedAt = T0 } } }, T0, now, Ten));
    }

    [Fact]
    public async Task A_stuck_turn_is_recovered_once_and_a_new_turn_of_the_same_session_again()
    {
        var now = T0 + Ten;
        (string, DateTimeOffset)? open = ("acp-turn-1", T0);
        var recovered = new List<(string, string)>();
        var lines = new List<string>();
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => open, (s, t, _) => { recovered.Add((s, t)); return Task.FromResult<string?>(null); }, () => now, lines.Add);

        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([(Id, "acp-turn-1")], recovered);
        Assert.Contains(lines, l => l.Contains("resumed after its turn never ended"));

        open = ("acp-turn-2", T0);
        await watch.SweepAsync(CancellationToken.None);
        open = null;
        await watch.SweepAsync(CancellationToken.None);
        open = ("acp-turn-1", T0);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([(Id, "acp-turn-1"), (Id, "acp-turn-2"), (Id, "acp-turn-1")], recovered);
    }

    [Fact]
    public async Task A_recovery_still_waiting_on_its_keeper_does_not_hold_up_another_sessions()
    {
        const string Other = "99999999-2222-3333-4444-555555555555";
        var never = new TaskCompletionSource<string?>();
        var recovered = new List<string>();
        var watch = new KeeperTurnWatch(() => [Idle(T0), Idle(T0) with { Id = Other }], (_, _) => ("acp-turn-1", T0),
            (s, _, _) => { recovered.Add(s); return s == Id ? never.Task : Task.FromResult<string?>(null); }, () => T0 + Ten);
        await watch.SweepAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Id, Other], recovered);
    }

    [Fact]
    public async Task A_failed_recovery_is_logged_and_not_retried_for_that_turn()
    {
        var lines = new List<string>();
        var calls = 0;
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => ("acp-turn-1", T0),
            (_, _, _) => { calls++; throw new IOException("pipe"); }, () => T0 + Ten, lines.Add);
        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Contains(lines, l => l.Contains("not resumed: IOException"));
    }

    // Fable, Eng R5 (18:29): a failed resume after a stuck turn is never a remembered give-up. Every try keeps the launch suspended (retry) and
    // is tried again after its backoff, the last wait repeated for as long as it fails, each logged; once the backoff is spent it is said, once.
    [Fact]
    public async Task A_failed_resume_is_retried_with_backoff_and_never_given_up()
    {
        var lines = new List<string>();
        var asked = new List<bool>();
        var stalled = new List<string>();
        TimeSpan[] backoff = [TimeSpan.Zero, TimeSpan.Zero];
        var tries = 0;
        Task<string?> Failing(bool retry, CancellationToken _) { asked.Add(retry); return Task.FromResult(++tries < 5 ? HeadlessStartRetry("keeper ended") : null); }
        Assert.Null(await KeeperTurnWatch.ResumeWithBackoffAsync(Id, Failing, backoff, lines.Add, CancellationToken.None, stalled.Add));
        Assert.Equal([true, true, true, true, true], asked);
        Assert.Equal(4, lines.Count(l => l.Contains("resume failed (keeper ended); trying again in")));
        Assert.Equal(["keeper ended"], stalled);

        asked.Clear();
        var n = 0;
        Task<string?> Second(bool retry, CancellationToken _) { asked.Add(retry); return Task.FromResult(n++ == 0 ? HeadlessStartRetry("io") : null); }
        Assert.Null(await KeeperTurnWatch.ResumeWithBackoffAsync(Id, Second, backoff, lines.Add, CancellationToken.None));
        Assert.Equal([true, true], asked);

        asked.Clear();
        Task<string?> Refused(bool retry, CancellationToken _) { asked.Add(retry); return Task.FromResult<string?>("account refused"); }
        Assert.Equal("account refused", await KeeperTurnWatch.ResumeWithBackoffAsync(Id, Refused, backoff, lines.Add, CancellationToken.None));
        Assert.Equal([true], asked);
    }

    static string HeadlessStartRetry(string why) => AgentBridge.Host.Delivery.Launch.HeadlessStart.RetryPrefix + why;
}
