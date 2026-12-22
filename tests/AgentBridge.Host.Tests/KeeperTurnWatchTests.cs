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
    const string K = "keeper-1";

    static Session Idle(DateTimeOffset since) => new() { Id = Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = since, UpdatedAt = since, Activity = new Activity() };

    // The turn began at B (the keeper's clock); the runtime's idle at T0 is read from its own transcript.
    static readonly DateTimeOffset B = T0.AddMinutes(-1);

    // Fable's read of #8458: only positive evidence ends a turn, the runtime's own idle transition read since that turn began. A reading that
    // is absent, behind or not understood (a parser's default Idle, events unread or renamed) is dated before the turn and leaves it alone.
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

    // Fable's read of #8463 (P2): once its launch is suspended the old keeper's report is gone, so the row's attention is held by the recovery
    // itself until the session runs again under a new keeper: through every failed resume, and after one refused for good, until it is seen
    // working after the mark.
    [Fact]
    public void A_suspended_stuck_session_keeps_the_rows_attention_until_it_runs_again()
    {
        var recoveries = new KeeperTurnWatch.Recoveries();
        Assert.False(recoveries.Holds(Idle(T0)));
        recoveries.Suspended(Id, T0 + Ten);
        Assert.True(recoveries.Holds(Idle(T0)));
        Assert.True(recoveries.Holds(Idle(T0 + Ten) with { Status = SessionStatus.Working }));
        Assert.True(recoveries.Holds(Idle(T0 + Ten + Ten)));
        Assert.False(recoveries.Holds(Idle(T0 + Ten + Ten) with { Id = "other" }));
        Assert.False(recoveries.Holds(Idle(T0 + Ten + Ten) with { Status = SessionStatus.Working }));
        Assert.False(recoveries.Holds(Idle(T0 + Ten + Ten)));
        recoveries.Suspended(Id, T0 + Ten);
        recoveries.Resumed(Id);
        Assert.False(recoveries.Holds(Idle(T0)));
    }

    // Fable's read of #8458: the host's reading must be current when it acts. It is only if the transcript holds nothing the host has not read
    // (its size now is the size the host's last pass saw); one that grew since, or a size the host never had, leaves the turn alone.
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
            // #8458 review: rewritten to the same size since it was read is not the transcript the host read.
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

    // Turn ids restart at acp-turn-1 in every keeper (Fable's read): the new keeper's first turn, stuck too, is its own turn, not the old one's.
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

    // Eng R5 (18:53): once per turn means once per keeper instance and turn id. The same id and start reported by a new keeper is its own turn.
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

    // Eng R5 (18:53): a recovery that could not end its turn (RetryPrefix: the suspension was cleared) is tried again after its backoff, for
    // the same turn, without using up the session's cap.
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
