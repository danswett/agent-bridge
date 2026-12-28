using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Keeper-turn-never-ends: a turn open over an idle runtime past the bound is recovered once; anything working or asking is left alone.
public sealed class KeeperTurnWatchTests
{
    const string Id = "11111111-2222-3333-4444-555555555555";
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);
    const string K = "keeper-1";

    static Session Idle(DateTimeOffset since) => new() { Id = Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = since, UpdatedAt = since, Activity = new Activity() };

    static readonly DateTimeOffset B = T0.AddMinutes(-1);

    // Fable's read of #8458: only an idle transition read since the turn began ends it; any other reading leaves it alone.
    [Fact]
    public void Only_a_turn_open_and_idle_past_the_bound_with_nothing_running_or_asked_is_stuck()
    {
        var now = T0 + Ten;
        Assert.True(KeeperTurnWatch.Stuck(Idle(T0), B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0.AddMinutes(1)), B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0), T0, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(B.AddMinutes(-30)), B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Status = SessionStatus.Working }, B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Agent = AgentKind.Claude }, B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Question = new Question { Id = "q", Kind = QuestionKind.Form, Message = "Proceed?", AskedAt = T0 } }, B, now, Ten));
        Assert.False(KeeperTurnWatch.Stuck(Idle(T0) with { Activity = new Activity { CurrentTool = new ToolCall { Id = "t1", Name = "powershell", Status = ToolStatus.Running, StartedAt = T0 } } }, B, now, Ten));
    }

    // Fable's read of #8458: the reading is current only if the transcript holds nothing the host has not read.
    [Fact]
    public void Only_a_reading_that_covers_the_whole_transcript_now_is_current()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keeper-turn-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllText(path, "{\"type\":\"assistant.turn_end\"}\n");
            long? read = new FileInfo(path).Length;
            var anchor = File.ReadAllBytes(path);
            Assert.True(KeeperTurnWatch.Current(read, path, anchor));
            Assert.False(KeeperTurnWatch.Current(null, path, anchor));
            Assert.False(KeeperTurnWatch.Current(read, null, anchor));
            File.WriteAllText(path, "{\"type\":\"assistant.turn_xyz\"}\n");
            Assert.False(KeeperTurnWatch.Current(read, path, anchor));
            File.AppendAllText(path, "{\"type\":\"assistant.turn_start\"}\n");
            Assert.False(KeeperTurnWatch.Current(read, path, anchor));
            File.Delete(path);
            Assert.False(KeeperTurnWatch.Current(read, path, anchor));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_stuck_turn_is_recovered_once_and_a_new_turn_of_the_same_session_again()
    {
        var now = T0 + Ten;
        (string, string, DateTimeOffset)? open = (K, "acp-turn-1", B);
        var recovered = new List<(string, string, DateTimeOffset)>();
        var lines = new List<string>();
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => open, (s, t, _) => { recovered.Add((s, t.Turn, t.Since)); return Task.FromResult<string?>(null); }, () => now, lines.Add);

        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([(Id, "acp-turn-1", B)], recovered);
        Assert.Contains(lines, l => l.Contains("resumed after its turn never ended"));

        // #8458 review: a report missing for a sweep, or another turn read between, never makes a turn already tried new again.
        open = (K, "acp-turn-2", B);
        await watch.SweepAsync(CancellationToken.None);
        open = null;
        await watch.SweepAsync(CancellationToken.None);
        open = (K, "acp-turn-1", B);
        await watch.SweepAsync(CancellationToken.None);
        open = (K, "acp-turn-1", B.AddSeconds(-30));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([(Id, "acp-turn-1", B), (Id, "acp-turn-2", B), (Id, "acp-turn-1", B.AddSeconds(-30))], recovered);
    }

    // Turn ids restart in every keeper (Fable's read, Eng R5): a new keeper's turn with the same id is its own.
    [Fact]
    public async Task A_new_keepers_turn_with_the_same_id_is_its_own_turn()
    {
        var (idle, now) = (T0, T0 + Ten);
        (string, string, DateTimeOffset)? open = (K, "acp-turn-1", B);
        var recovered = new List<DateTimeOffset>();
        var watch = new KeeperTurnWatch(() => [Idle(idle)], (_, _) => open, (_, _, _) => { recovered.Add(open!.Value.Item3); return Task.FromResult<string?>(null); }, () => now);
        await watch.SweepAsync(CancellationToken.None);
        (open, idle, now) = ((K, "acp-turn-1", T0 + Ten), T0 + Ten + TimeSpan.FromMinutes(1), T0 + Ten + Ten + TimeSpan.FromMinutes(1));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([B, T0 + Ten], recovered);
    }

    // Fable's read: a per-session cap. A session recovered Cap times within CapWindow is left alone and said, once, until the window allows.
    [Fact]
    public async Task A_session_recovered_too_often_is_left_alone()
    {
        var lines = new List<string>();
        var (turn, now) = (0, T0 + Ten);
        var recovered = 0;
        var watch = new KeeperTurnWatch(() => [Idle(now - Ten)], (_, _) => (K, $"acp-turn-{turn}", now - Ten - TimeSpan.FromMinutes(1)),
            (_, _, _) => { recovered++; return Task.FromResult<string?>(null); }, () => now, lines.Add);
        for (; turn < KeeperTurnWatch.Cap + 2; turn++) { await watch.SweepAsync(CancellationToken.None); now += TimeSpan.FromMinutes(1); }
        Assert.Equal(KeeperTurnWatch.Cap, recovered);
        Assert.Single(lines, l => l.Contains("left alone"));
        now += KeeperTurnWatch.CapWindow;
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(KeeperTurnWatch.Cap + 1, recovered);
    }

    [Fact]
    public async Task A_turn_is_its_keepers_own()
    {
        (string, string, DateTimeOffset)? open = (K, "acp-turn-1", B);
        var recovered = new List<string>();
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => open, (_, _, _) => { recovered.Add(open!.Value.Item1); return Task.FromResult<string?>(null); }, () => T0 + Ten);
        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        open = ("keeper-2", "acp-turn-1", B);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal([K, "keeper-2"], recovered);
    }

    // #8458's threads: a host serving read-only (its own reason, or G5) recovers nothing; the turn is recovered once it serves again.
    [Fact]
    public async Task A_read_only_host_recovers_nothing_until_it_serves_again()
    {
        string? readOnly = "read-only";
        var recovered = 0;
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => (K, "acp-turn-1", B), (_, _, _) => { recovered++; return Task.FromResult<string?>(null); },
            () => T0 + Ten) { ReadOnly = () => readOnly };
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(0, recovered);
        readOnly = null;
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(1, recovered);
    }

    [Fact]
    public async Task A_recovery_still_waiting_on_its_keeper_does_not_hold_up_another_sessions()
    {
        const string Other = "99999999-2222-3333-4444-555555555555";
        var never = new TaskCompletionSource<string?>();
        var recovered = new List<string>();
        var watch = new KeeperTurnWatch(() => [Idle(T0), Idle(T0) with { Id = Other }], (_, _) => (K, "acp-turn-1", B),
            (s, _, _) => { recovered.Add(s); return s == Id ? never.Task : Task.FromResult<string?>(null); }, () => T0 + Ten);
        await watch.SweepAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Id, Other], recovered);
    }

    // Eng R5: a recovery that could not end its turn is tried again after its backoff, outside the session's cap.
    [Fact]
    public async Task A_recovery_that_could_not_end_its_turn_is_tried_again_after_its_backoff()
    {
        var lines = new List<string>();
        var calls = 0;
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => (K, "acp-turn-1", B),
            (_, _, _) => Task.FromResult<string?>(++calls <= KeeperTurnWatch.Cap ? AgentBridge.Host.Delivery.Launch.HeadlessStart.RetryPrefix + "its keeper could not be reached to end it" : null),
            () => T0 + Ten, lines.Add) { EndBackoff = [TimeSpan.Zero] };
        for (var i = 0; i < KeeperTurnWatch.Cap + 2; i++)
        {
            await watch.SweepAsync(CancellationToken.None);
            await Task.Delay(50);
        }
        Assert.Equal(KeeperTurnWatch.Cap + 1, calls);
        Assert.Equal(KeeperTurnWatch.Cap, lines.Count(l => l.Contains("could not be reached to end it; trying again in")));
        Assert.DoesNotContain(lines, l => l.Contains("left alone"));
    }

    [Fact]
    public async Task A_failed_recovery_is_logged_and_not_retried_for_that_turn()
    {
        var lines = new List<string>();
        var calls = 0;
        var watch = new KeeperTurnWatch(() => [Idle(T0)], (_, _) => (K, "acp-turn-1", B),
            (_, _, _) => { calls++; throw new IOException("pipe"); }, () => T0 + Ten, lines.Add);
        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Contains(lines, l => l.Contains("not resumed: IOException"));
    }
}
