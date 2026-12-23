using AgentBridge.Inbox.Keeper;
using Xunit;

// FABLE-TURNS-REVIEW step 1: the keeper reports its turn to its host on each change, over each new connection, and every Refresh, in a turn or between turns (#9046),
// stays open; a failed report is tried again, logged once per run of failures.
public sealed class KeeperTurnReportTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
    static readonly KeeperTurn Open = new("acp-turn-1", T0, 2, 1);

    [Fact]
    public void A_report_is_due_on_a_change_a_new_connection_or_an_open_turn_unrefreshed()
    {
        object a = new(), b = new();
        Assert.True(KeeperTurnReport.Due(null, a, null, T0));
        // #9046 review: a report that the session is between turns is refreshed too, so the host can tell it from a keeper gone silent.
        Assert.False(KeeperTurnReport.Due(null, a, (null, a, T0), T0 + KeeperTurnReport.Refresh - TimeSpan.FromSeconds(1)));
        Assert.True(KeeperTurnReport.Due(null, a, (null, a, T0), T0 + KeeperTurnReport.Refresh));
        Assert.True(KeeperTurnReport.Due(Open, a, (null, a, T0), T0));
        Assert.False(KeeperTurnReport.Due(Open with { }, a, (Open, a, T0), T0 + KeeperTurnReport.Refresh - TimeSpan.FromSeconds(1)));
        Assert.True(KeeperTurnReport.Due(Open, a, (Open, a, T0), T0 + KeeperTurnReport.Refresh));
        Assert.True(KeeperTurnReport.Due(Open with { Held = 3 }, a, (Open, a, T0), T0));
        Assert.True(KeeperTurnReport.Due(Open, b, (Open, a, T0), T0));
        Assert.True(KeeperTurnReport.Due(null, a, (Open, a, T0), T0));
    }

    [Fact]
    public async Task Each_change_is_sent_once_and_a_refused_report_is_retried()
    {
        var turns = new Queue<KeeperTurn?>([null, Open, Open, Open, Open, null]);
        var sent = new List<KeeperTurn?>();
        var log = new List<string>();
        var refuse = 2;
        using var done = new CancellationTokenSource();
        var channel = new object();
        await KeeperTurnReport.RunAsync(() => { if (turns.Count == 1) { done.Cancel(); } return turns.Count > 0 ? turns.Dequeue() : null; }, () => channel,
            (t, _) => { sent.Add(t); return Task.FromResult(t is not null && refuse-- > 0 ? "unavailable" : null); },
            () => T0, log.Add, TimeSpan.Zero, done.Token);
        Assert.Equal([null, Open, Open, Open, null], sent);
        Assert.Equal(["keeper: the turn report was not taken (unavailable); retrying"], log);
    }

    [Fact]
    public async Task A_host_that_refuses_the_fault_is_sent_the_turn_without_it_and_the_log_says_so_once()
    {
        var silent = Open with { Fault = "turn-silent" };
        var turns = new Queue<KeeperTurn?>([silent, silent with { Held = 3 }, null]);
        var sent = new List<KeeperTurn?>();
        var log = new List<string>();
        using var done = new CancellationTokenSource();
        var channel = new object();
        await KeeperTurnReport.RunAsync(() => { if (turns.Count == 1) { done.Cancel(); } return turns.Count > 0 ? turns.Dequeue() : null; }, () => channel,
            (t, _) => { sent.Add(t); return Task.FromResult(t?.Fault is not null ? "bad-argument" : null); },
            () => T0, log.Add, TimeSpan.Zero, done.Token);
        Assert.Equal([silent, Open, silent with { Held = 3 }, Open with { Held = 3 }, null], sent);
        Assert.Equal(["keeper: the host does not take turn faults; the turn is reported without them"], log);
    }}
