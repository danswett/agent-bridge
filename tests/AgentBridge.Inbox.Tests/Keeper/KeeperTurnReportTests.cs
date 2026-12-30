using AgentBridge.Inbox.Adapters.Copilot;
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

    // N10b (#9758, Eng m906): usage rides keeper.turn until §11.4 lands, an optional additive field. Unknown usage is left out, never 0 or
    // null, and it rides between turns too.
    [Fact]
    public void The_report_carries_known_usage_and_leaves_it_out_when_unknown()
    {
        var request = Guid.NewGuid();
        foreach (var turn in new[] { Open, null })
        {
            var with = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, new KeeperUsage(1200, 200000)));
            Assert.Equal(1200, with.GetProperty("usage").GetProperty("used").GetInt64());
            Assert.Equal(200000, with.GetProperty("usage").GetProperty("size").GetInt64());
            Assert.Equal(2, with.GetProperty("usage").EnumerateObject().Count());
            Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, null)).TryGetProperty("usage", out _));
        }
    }

    [Fact]
    public void A_usage_change_makes_a_report_due_between_turns_and_in_one()
    {
        object a = new();
        var used = new KeeperUsage(1200, 200000);
        foreach (var turn in new[] { Open, null })
        {
            Assert.False(KeeperTurnReport.Due(turn, used with { }, a, (turn, used, a, T0), T0));
            Assert.True(KeeperTurnReport.Due(turn, used with { Used = 1300 }, a, (turn, used, a, T0), T0));
            Assert.True(KeeperTurnReport.Due(turn, used, a, (turn, null, a, T0), T0));
            Assert.True(KeeperTurnReport.Due(turn, null, a, (turn, used, a, T0), T0));
        }
    }

    [Fact]
    public async Task A_usage_change_alone_is_sent_with_the_usage_read_for_the_decision()
    {
        KeeperUsage?[] usages = [null, new KeeperUsage(10, 100), new KeeperUsage(10, 100), new KeeperUsage(50, 100), null];
        var (sent, pass) = (new List<KeeperUsage?>(), -1);
        using var done = new CancellationTokenSource();
        var channel = new object();
        // Each pass reads the channel first; the usage it reads is that pass's.
        await KeeperTurnReport.RunAsync(() => null, () => usages[pass],
            () => { if (++pass == usages.Length - 1) { done.Cancel(); } return channel; },
            (_, u, _) => { sent.Add(u); return Task.FromResult<string?>(null); }, () => T0, _ => { }, TimeSpan.Zero, done.Token);
        Assert.Equal([null, new KeeperUsage(10, 100), new KeeperUsage(50, 100), null], sent);
    }

    // N2b (#8288 row 2, Eng m1035): the session's slash commands ride keeper.turn as the §11.4 commands[], an optional additive field, left out
    // while the runtime has listed none (unknown, never empty), and bounded: a name too long or holding a control character is not sent.
    [Fact]
    public void The_report_carries_the_listed_slash_commands_and_leaves_them_out_while_unknown()
    {
        var request = Guid.NewGuid();
        foreach (var turn in new[] { Open, null })
        {
            var with = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, commands: ["compact", "model"]));
            Assert.Equal(["compact", "model"], with.GetProperty("commands").EnumerateArray().Select(c => c.GetString()));
            Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn)).TryGetProperty("commands", out _));
        }
        Assert.Null(KeeperTurnReport.Commands([]));
        Assert.Null(KeeperTurnReport.Commands(["", "bad\nname", new string('a', KeeperTurnReport.MaxCommandChars + 1)]));
        var listed = KeeperTurnReport.Commands(["bad\u0007", "compact", "compact", .. Enumerable.Range(0, KeeperTurnReport.MaxCommands + 10).Select(i => $"c{i}")]);
        Assert.Equal(KeeperTurnReport.MaxCommands, listed?.Count);
        Assert.Equal(["compact", "c0"], listed?.Take(2));
    }

    [Fact]
    public async Task A_change_in_the_slash_commands_alone_is_sent_with_the_list_read_for_the_decision()
    {
        IReadOnlyList<string>?[] lists = [null, ["compact"], ["compact"], ["compact", "model"], null];
        var (sent, pass) = (new List<string?>(), -1);
        using var done = new CancellationTokenSource();
        var channel = new object();
        await KeeperTurnReport.RunAsync(() => null, () => null, () => lists[pass],
            () => { if (++pass == lists.Length - 1) { done.Cancel(); } return channel; },
            (_, _, c, _) => { sent.Add(c is null ? null : string.Join(",", c)); return Task.FromResult<string?>(null); }, () => T0, _ => { }, TimeSpan.Zero, done.Token);
        Assert.Equal([null, "compact", "compact,model", null], sent);
    }

    // N9 (#8288 row 9, Eng m1040): how much background work the session still runs rides keeper.turn as the §11.4 backgroundWork, an optional
    // additive field: 0 is said (none), unknown is left out.
    [Fact]
    public void The_report_carries_the_background_work_and_leaves_it_out_while_unknown()
    {
        var request = Guid.NewGuid();
        foreach (var turn in new[] { Open, null })
        {
            foreach (var n in new[] { 0, 3 })
            {
                var with = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, backgroundWork: n));
                Assert.Equal(n, with.GetProperty("backgroundWork").GetInt32());
            }
            Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn)).TryGetProperty("backgroundWork", out _));
        }
    }

    [Fact]
    public async Task A_change_in_the_background_work_alone_is_sent_with_the_count_read_for_the_decision()
    {
        int?[] counts = [null, 0, 0, 2, 1, null];
        var (sent, pass) = (new List<int?>(), -1);
        using var done = new CancellationTokenSource();
        var channel = new object();
        await KeeperTurnReport.RunAsync(() => null, () => null, () => null, () => counts[pass],
            () => { if (++pass == counts.Length - 1) { done.Cancel(); } return channel; },
            (_, _, _, b, _) => { sent.Add(b); return Task.FromResult<string?>(null); }, () => T0, _ => { }, TimeSpan.Zero, done.Token);
        Assert.Equal([null, 0, 2, 1, null], sent);
    }

    // N6b (#8288 row 6, Eng m1040): the form the session has open rides keeper.turn as the §11.4 openQuestion, an optional additive field: its
    // bridge question id, null when the keeper says none is open (Guid.Empty), and left out while unknown.
    [Fact]
    public void The_report_carries_the_open_question_null_when_none_and_leaves_it_out_while_unknown()
    {
        var (request, q) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var turn in new[] { Open, null })
        {
            var open = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, openQuestion: q));
            Assert.Equal(q.ToString("D"), open.GetProperty("openQuestion").GetString());
            var none = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn, openQuestion: Guid.Empty));
            Assert.Equal(System.Text.Json.JsonValueKind.Null, none.GetProperty("openQuestion").ValueKind);
            Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, turn)).TryGetProperty("openQuestion", out _));
        }
    }

    [Fact]
    public async Task A_change_in_the_open_question_alone_is_sent_with_the_question_read_for_the_decision()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        Guid?[] asked = [null, Guid.Empty, Guid.Empty, a, a, b, Guid.Empty, null];
        var (sent, pass) = (new List<Guid?>(), -1);
        using var done = new CancellationTokenSource();
        var channel = new object();
        await KeeperTurnReport.RunAsync(() => null, () => null, () => null, () => 0, () => asked[pass],
            () => { if (++pass == asked.Length - 1) { done.Cancel(); } return channel; },
            (_, _, _, _, q, _) => { sent.Add(q); return Task.FromResult<string?>(null); }, () => T0, _ => { }, TimeSpan.Zero, done.Token);
        Assert.Equal([null, Guid.Empty, a, b, Guid.Empty, null], sent);
    }

    // #9148: a keeper that ends between turns on request says so in every report, open turn or not; one that does not leaves the field out.
    [Fact]
    public void The_report_says_the_keeper_ends_between_turns_only_when_it_does()
    {
        var request = Guid.NewGuid();
        Assert.Equal("if-between", System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, ends: KeeperEndIfBetween.Ends)).GetProperty("ends").GetString());
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, Open)).TryGetProperty("ends", out _));
        // Both optional fields ride one report: the usage (N10b) and the ending (#9148).
        var both = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, Open, new KeeperUsage(1, 2), KeeperEndIfBetween.Ends));
        Assert.Equal(("if-between", 1L), (both.GetProperty("ends").GetString(), both.GetProperty("usage").GetProperty("used").GetInt64()));
    }

    // #9758 N10c: the usage carries the last call and the total since the keeper started once known, each token count left out while
    // unknown (never 0 or null); a usage without them is the N10b shape an older host reads.
    [Fact]
    public void The_usage_carries_the_last_call_and_the_total_since_the_keeper_started_once_known()
    {
        var since = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var full = new KeeperUsage(1200, 200000, new AcpCall("m", 10, 2, null, 7), new AcpTotal(3, 30, null, 0, null, since));
        var usage = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(Guid.NewGuid(), Open, full)).GetProperty("usage");
        Assert.Equal("""{"model":"m","inputTokens":10,"outputTokens":2,"cacheWriteTokens":7}""", usage.GetProperty("lastCall").GetRawText());
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(
            """{"calls":3,"since":"2026-12-24T09:00:00.0000000+00:00","inputTokens":30,"cacheReadTokens":0}"""), System.Text.Json.Nodes.JsonNode.Parse(usage.GetProperty("total").GetRawText())));
        var bare = System.Text.Json.JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(Guid.NewGuid(), Open, full with { LastCall = new(null, null, null, null, null), Total = null }));
        Assert.Equal("""{"used":1200,"size":200000,"lastCall":{}}""", bare.GetProperty("usage").GetRawText());
        Assert.True(KeeperTurnReport.Due(Open, full with { Total = full.Total! with { Calls = 4 } }, Open, (Open, full, Open, T0), T0));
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
