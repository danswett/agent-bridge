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
    }

    // #8600 PR3: the report names the oldest op waiting behind the turn, and when it was queued. With none it is left out entirely, never
    // null, so a host from before #8660 (which refused any field it did not know) still takes it.
    [Fact]
    public void The_report_names_the_oldest_waiting_op_and_leaves_it_out_when_there_is_none()
    {
        var (request, op) = (Guid.NewGuid(), Guid.NewGuid());
        var with = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, Open with { Oldest = (op, T0.AddMinutes(-40)) }));
        Assert.Equal(op.ToString("D"), with.GetProperty("oldest").GetProperty("op").GetString());
        Assert.Equal("2026-12-16T17:20:00.0000000+00:00", with.GetProperty("oldest").GetProperty("since").GetString());
        Assert.Equal(2, with.GetProperty("held").GetInt32());
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, Open)).TryGetProperty("oldest", out _));
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null)).TryGetProperty("oldest", out _));
    }

    // #9148: a keeper that ends between turns on request says so in every report, open turn or not; one that does not leaves the field out.
    [Fact]
    public void The_report_says_the_keeper_ends_between_turns_only_when_it_does()
    {
        var request = Guid.NewGuid();
        Assert.Equal("if-between", System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, KeeperEndIfBetween.Ends)).GetProperty("ends").GetString());
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, Open)).TryGetProperty("ends", out _));
    }

    // #9148: the answer goes to the host whatever the decision, and a lost answer never undoes an ending.
    [Fact]
    public async Task The_keeper_answers_its_decision_and_a_lost_answer_never_undoes_an_ending()
    {
        var (request, log, sent) = (Guid.NewGuid(), new List<string>(), new List<string>());
        Assert.False(await KeeperEndIfBetween.AnswerAsync(request, () => (false, "acp-run-1"),
            (d, _) => { sent.Add(d.ToJsonString()); return Task.FromResult<string?>(null); }, log.Add, default));
        Assert.Equal($$"""{"request":"{{request:D}}","result":"turn-open","turn":"acp-run-1"}""", sent.Single());
        Assert.True(await KeeperEndIfBetween.AnswerAsync(request, () => (true, null), (_, _) => throw new IOException(), log.Add, default));
        Assert.Equal(["keeper: end-if-between: turn-open (acp-run-1)", "keeper: end-if-between: ending (-)",
            "keeper: the end-if-between answer was not taken (IOException)"], log);
    }
}
