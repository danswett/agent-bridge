using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Transport;
using Xunit;

// L4 of headless launch (inbox-contract §6, MESSAGING's stop seam #7191): the host reaches a session's keeper on the keeper's own pipe connection,
// recorded when its registration is acked. Ending sends keeper.end (StopService then waits on the process and terminates past the grace, as
// after /exit); a wake sends keeper.wake. A session with no connected keeper is answered false, never guessed.
public sealed class KeeperChannelsTests
{
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    readonly Guid request = Guid.NewGuid();

    internal sealed class Chan : IProtocolChannel
    {
        public readonly List<string> Sent = [];
        // Continuations run inline on close, so the forgetting is done when SetResult returns (no sleeps).
        public readonly TaskCompletionSource Closing = new();
        public Exception? Fails;
        // Set: a keeper that stops reading, whose send never completes until cancelled.
        public bool Stalls;
        public string PeerId => "keeper";
        public string PeerName => "keeper";
        public string PeerKind => "keeper";
        public bool IsOpen => !Closing.Task.IsCompleted;
        public Task Closed => Closing.Task;
        // #10759 review: the probe id each probe carried, in send order.
        public readonly List<string> Probes = [];
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
        {
            if (data is System.Text.Json.Nodes.JsonObject { } o && o["probe"]?.GetValue<string>() is { } probe) { Probes.Add(probe); }
            return Fails is { } e ? Task.FromException<long>(e) : Stalls ? Stall(name, ct) : Send(name);
        }
        async Task<long> Stall(string name, CancellationToken ct) { Sent.Add(name); await Task.Delay(Timeout.Infinite, ct); return 0; }
        Task<long> Send(string name) { Sent.Add(name); return Task.FromResult(0L); }
    }

    KeeperChannels Channels() => new(s => s == Session ? request : null);

    [Fact]
    public async Task End_and_wake_reach_the_keeper_of_the_sessions_launch()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);

        Assert.True(await channels.WakeAsync(Session, default));
        Assert.True(await channels.EndAsync(Session, default));
        Assert.Equal(["keeper.wake", "keeper.end"], keeper.Sent);
    }

    [Fact]
    public async Task No_connected_keeper_or_an_unknown_session_is_answered_false()
    {
        var channels = Channels();
        Assert.False(await channels.EndAsync(Session, default));

        var keeper = new Chan();
        channels.Registered(request, keeper);
        Assert.False(await channels.EndAsync("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", default));

        keeper.Closing.SetResult();
        Assert.False(await channels.EndAsync(Session, default));
        Assert.Empty(keeper.Sent);
    }

    // #8396 review: what a keeper reported is forgotten with the connection it came over, and only with that one: an old connection's
    // close never takes a reconnect's.
    [Fact]
    public void A_closed_connection_takes_only_its_own_report_heard_with_it()
    {
        var channels = Channels();
        var before = new Chan();
        channels.Registered(request, before);
        channels.Report(before, Turn(request, null, null), DateTimeOffset.UtcNow);
        before.Closing.SetResult();
        Assert.Equal(0, channels.HeardCount);

        var (old, fresh) = (new Chan(), new Chan());
        channels.Registered(request, old);
        channels.Registered(request, fresh);
        channels.Report(fresh, Turn(request, null, null), DateTimeOffset.UtcNow);
        old.Closing.SetResult();
        Assert.True(channels.Heard(request));
    }

    [Fact]
    public async Task A_reconnected_keeper_replaces_the_old_connection()
    {
        var channels = Channels();
        var before = new Chan();
        var after = new Chan();
        channels.Registered(request, before);
        channels.Registered(request, after);
        before.Closing.SetResult();

        Assert.True(await channels.EndAsync(Session, default));
        Assert.Empty(before.Sent);
        Assert.Equal(["keeper.end"], after.Sent);
    }

    internal static JsonElement Turn(Guid request, string? turn, string? since = "2026-12-16T18:00:00.0000000+00:00", int held = 0, int urgent = 0, string? epoch = null) =>
        JsonSerializer.SerializeToElement(new { request = request.ToString("D"), turn, since = turn is null ? null : since, held, urgent, epoch });

    static string? Result(object answer) => JsonSerializer.SerializeToElement(answer) is var e && e.TryGetProperty("result", out var r) ? r.GetString() : null;
    static string? Reason(object answer) => JsonSerializer.SerializeToElement(answer).TryGetProperty("reason", out var r) ? r.GetString() : null;

    // FABLE-TURNS-REVIEW step 1: the keeper's turn report, taken only over its own registered connection, said in the log when it changes,
    // forgotten when the turn ends or the connection closes, and not believed once stale.
    [Fact]
    public void A_keeper_reports_its_turn_over_its_own_connection()
    {
        var log = new List<string>();
        var channels = new KeeperChannels(s => s == Session ? request : null) { Log = log.Add };
        var (keeper, other) = (new Chan(), new Chan());
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        Assert.Equal("not-registered", Reason(channels.Report(keeper, Turn(request, "acp-turn-1"), now)));
        channels.Registered(request, keeper);
        Assert.Equal("not-registered", Reason(channels.Report(other, Turn(request, "acp-turn-1"), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Turn(request, "acp-turn-1", held: 1, urgent: 2), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Turn(request, "acp-turn-1", since: "yesterday"), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Turn(request, "acp-turn-1", epoch: "epoch-1"), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Turn(request, "acp-turn-1", epoch: Guid.Empty.ToString("D")), now)));
        Assert.Empty(log);
        var epoch = Guid.NewGuid();
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", epoch: epoch.ToString("D")), now)));
        Assert.Equal(epoch, channels.TurnOf(Session, now)?.Turn.Epoch);

        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 0), now)));
        Assert.Null(channels.TurnOf(Session, now)?.Turn.Epoch);
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 2, urgent: 1), now)));
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 2, urgent: 1), now)));
        Assert.Equal(("acp-turn-1", 2, 1, now), channels.TurnOf(Session, now) is { } t ? (t.Turn.Turn, t.Turn.Held, t.Turn.Urgent, t.At) : default);
        Assert.Null(channels.TurnOf(Session, now + KeeperTurnReport.Stale));
        Assert.Null(channels.TurnOf("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now));

        channels.Report(keeper, Turn(request, "acp-turn-2", held: 1), now);
        Assert.Equal("reported", Result(channels.Report(keeper, JsonSerializer.SerializeToElement(new { request = request.ToString("D"), held = 0, urgent = 0 }), now)));
        Assert.Null(channels.TurnOf(Session, now));
        channels.Report(keeper, Turn(request, "acp-turn-3"), now);
        keeper.Closing.SetResult();
        Assert.Null(channels.TurnOf(Session, now));
        Assert.Equal([
            $"[keeper-turn] launch {request:D} turn acp-turn-1 opened 18:00:00Z, 0 held (0 urgent)",
            $"[keeper-turn] launch {request:D} turn acp-turn-1: 2 held (1 urgent)",
            $"[keeper-turn] launch {request:D} turn acp-turn-1 ended",
            $"[keeper-turn] launch {request:D} turn acp-turn-2 opened 18:00:00Z, 1 held (0 urgent)",
            $"[keeper-turn] launch {request:D} turn acp-turn-2 ended",
            $"[keeper-turn] launch {request:D} turn acp-turn-3 opened 18:00:00Z, 0 held (0 urgent)"], log);
    }

    // #8458 review: a reconnect replacing a keeper's connection drops the old connection's turn at once, so the replacement is never asked to
    // end a turn it did not report; its own turn is only what it reports.
    [Fact]
    public void A_replaced_connections_turn_is_forgotten_with_it()
    {
        var channels = new KeeperChannels(s => s == Session ? request : null, r => r == request ? Session : null);
        var (old, replacement, now) = (new Chan(), new Chan(), DateTimeOffset.Parse("2026-12-16T18:05:00Z"));
        channels.Registered(request, old);
        channels.Report(old, Turn(request, "acp-turn-1"), now);
        Assert.NotNull(channels.OpenTurnSince(Session, now));
        channels.Registered(request, replacement);
        Assert.Null(channels.TurnOf(Session, now));
        Assert.Null(channels.OpenTurnSince(Session, now));
    }

    // Fable's read of #8463 (P1): the fleet row reads an open turn from memory alone, never the store, even while turns are open. A turn's
    // session is resolved once, when its keeper first reports it open, and forgotten when the turn ends or the connection closes (#8458 c).
    [Fact]
    public void The_rows_turn_reading_never_looks_up_the_store()
    {
        var (looked, resolved) = (0, 0);
        var channels = new KeeperChannels(s => { looked++; return s == Session ? request : null; }, r => { resolved++; return r == request ? Session : null; });
        var (keeper, now) = (new Chan(), DateTimeOffset.Parse("2026-12-16T18:01:00Z"));
        channels.Registered(request, keeper);
        Assert.Null(channels.OpenTurnSince(Session, now));
        Assert.Null(channels.TurnOf(Session, now));
        channels.Report(keeper, Turn(request, "acp-turn-1"), now);
        channels.Report(keeper, Turn(request, "acp-turn-1", held: 1), now);
        for (var i = 0; i < 100; i++) { Assert.Null(channels.OpenTurnSince("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now)); }
        Assert.Equal(DateTimeOffset.Parse("2026-12-16T18:00:00Z"), channels.OpenTurnSince(Session, now));
        Assert.Null(channels.OpenTurnSince(Session, now + KeeperTurnReport.Stale));
        Assert.Equal((0, 1), (looked, resolved));
        channels.Report(keeper, Turn(request, null), now);
        Assert.Null(channels.OpenTurnSince(Session, now));
        channels.Report(keeper, Turn(request, "acp-turn-2"), now);
        Assert.NotNull(channels.OpenTurnSince(Session, now));
        keeper.Closing.SetResult();
        Assert.Null(channels.OpenTurnSince(Session, now));
        Assert.Equal((0, 2), (looked, resolved));
    }

    // A session the store cannot name yet (or a store fault) is retried on a report at least SessionRetry later, not on every report (#8458
    // read, P3), and the report itself is still taken.
    [Fact]
    public void A_turn_whose_session_cannot_be_resolved_yet_is_resolved_on_a_later_report()
    {
        var (fail, asked) = (true, 0);
        var channels = new KeeperChannels(_ => null, r => { asked++; return fail ? throw new InvalidOperationException("store") : Session; });
        var (keeper, now) = (new Chan(), DateTimeOffset.Parse("2026-12-16T18:01:00Z"));
        channels.Registered(request, keeper);
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1"), now)));
        Assert.Null(channels.OpenTurnSince(Session, now));
        fail = false;
        for (var i = 0; i < 10; i++) { Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1"), now + TimeSpan.FromSeconds(i)))); }
        Assert.Null(channels.OpenTurnSince(Session, now));
        Assert.Equal(1, asked);
        channels.Report(keeper, Turn(request, "acp-turn-1"), now + KeeperChannels.SessionRetry);
        Assert.NotNull(channels.OpenTurnSince(Session, now + KeeperChannels.SessionRetry));
        Assert.Equal(2, asked);
    }

    // #8555 review: a second report while the store is still asked for a turn's session waits on that one lookup, not a second.
    [Fact]
    public async Task A_report_while_its_session_is_being_looked_up_asks_the_store_no_second_time()
    {
        using ManualResetEventSlim looking = new(), release = new();
        var asked = 0;
        var channels = new KeeperChannels(_ => null, _ => { if (Interlocked.Increment(ref asked) == 1) { looking.Set(); release.Wait(TimeSpan.FromSeconds(30)); } return Session; });
        var (keeper, now) = (new Chan(), DateTimeOffset.Parse("2026-12-16T18:01:00Z"));
        channels.Registered(request, keeper);
        var first = Task.Run(() => channels.Report(keeper, Turn(request, "acp-turn-1"), now));
        Assert.True(looking.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 1), now)));
        release.Set();
        await first;
        Assert.Equal(1, asked);
        Assert.NotNull(channels.OpenTurnSince(Session, now));
    }

    // #8555 review: a lookup that a turn's end or its connection's close overtook installs nothing, so the next turn, or the reconnected
    // keeper's, is looked up afresh and read.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lookup_overtaken_by_the_turns_end_or_a_reconnect_is_not_installed(bool reconnect)
    {
        using ManualResetEventSlim looking = new(), release = new();
        var asked = 0;
        var channels = new KeeperChannels(_ => null, _ => { if (Interlocked.Increment(ref asked) == 1) { looking.Set(); release.Wait(TimeSpan.FromSeconds(30)); } return Session; });
        var (old, now) = (new Chan(), DateTimeOffset.Parse("2026-12-16T18:01:00Z"));
        channels.Registered(request, old);
        var first = Task.Run(() => channels.Report(old, Turn(request, "acp-turn-1"), now));
        Assert.True(looking.Wait(TimeSpan.FromSeconds(30)));
        var keeper = old;
        if (reconnect) { old.Closing.SetResult(); keeper = new Chan(); channels.Registered(request, keeper); }
        else { channels.Report(old, Turn(request, null), now); }
        release.Set();
        await first;
        Assert.Null(channels.OpenTurnSince(Session, now));
        channels.Report(keeper, Turn(request, "acp-turn-2"), now);
        Assert.Equal(2, asked);
        Assert.NotNull(channels.OpenTurnSince(Session, now));
    }

    // A launch's turn ending never forgets the session's turn under a newer launch that took the session over.
    [Fact]
    public void An_older_launchs_turn_ending_leaves_a_newer_launchs_turn()
    {
        var newer = Guid.Parse("5f0c2a7e-1b3d-4e5f-8a9b-0c1d2e3f4a5b");
        var channels = new KeeperChannels(s => s == Session ? newer : null, _ => Session);
        var (old, fresh, now) = (new Chan(), new Chan(), DateTimeOffset.Parse("2026-12-16T18:01:00Z"));
        channels.Registered(request, old);
        channels.Registered(newer, fresh);
        channels.Report(old, Turn(request, "acp-turn-1"), now);
        channels.Report(fresh, Turn(newer, "acp-turn-9"), now);
        channels.Report(old, Turn(request, null), now);
        Assert.NotNull(channels.OpenTurnSince(Session, now));
        old.Closing.SetResult();
        Assert.NotNull(channels.OpenTurnSince(Session, now));
        channels.Report(fresh, Turn(newer, null), now);
        Assert.Null(channels.OpenTurnSince(Session, now));
    }

    // #8600 (Eng R7b): fields a newer keeper adds are ignored, not refused, so a host is not cut off from a newer keeper's turn (and turn.cancel).
    [Fact]
    public void A_turn_report_with_fields_this_host_does_not_know_is_taken()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        var report = JsonSerializer.SerializeToElement(new
        {
            request = request.ToString("D"), turn = "acp-turn-1", since = "2026-12-16T18:00:00.0000000+00:00", held = 2, urgent = 0,
            oldest = new { op = Guid.NewGuid().ToString("D"), since = "2026-12-16T17:00:00.0000000+00:00" }, later = 7,
        });
        Assert.Equal("reported", Result(channels.Report(keeper, report, now)));
        Assert.Equal(("acp-turn-1", 2), channels.TurnOf(Session, now) is { } t ? (t.Turn.Turn, t.Turn.Held) : default);
    }

    // #8600 PR3: the oldest op waiting behind the turn, when the keeper names it, is kept with the turn and said in the host's log; a malformed
    // one is refused like any other known field.
    [Fact]
    public void A_turn_report_naming_its_oldest_waiting_op_keeps_it()
    {
        var log = new List<string>();
        var channels = new KeeperChannels(s => s == Session ? request : null) { Log = log.Add };
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var (now, op) = (DateTimeOffset.Parse("2026-12-16T18:05:00Z"), Guid.NewGuid());
        JsonElement With(object oldest) => JsonSerializer.SerializeToElement(new
        {
            request = request.ToString("D"), turn = "acp-turn-1", since = "2026-12-16T18:00:00.0000000+00:00", held = 2, urgent = 0, oldest,
        });

        Assert.Equal("bad-argument", Reason(channels.Report(keeper, With(new { op = "op-1", since = "2026-12-16T17:00:00.0000000+00:00" }), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, With(new { op = op.ToString("D"), since = "an hour ago" }), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, With(7), now)));
        // #9334: the empty GUID names no op, as for epoch, and the writer leaves oldest out when there is none, so a null oldest is malformed.
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, With(new { op = Guid.Empty.ToString("D"), since = "2026-12-16T17:00:00.0000000+00:00" }), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, With(null!), now)));
        // The writer names an oldest op only behind an open turn holding mail, so one between turns or with nothing held is malformed.
        var waiting = new { op = op.ToString("D"), since = "2026-12-16T17:00:00.0000000+00:00" };
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, JsonSerializer.SerializeToElement(new
        {
            request = request.ToString("D"), turn = (string?)null, since = (string?)null, held = 0, urgent = 0, oldest = waiting,
        }), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, JsonSerializer.SerializeToElement(new
        {
            request = request.ToString("D"), turn = "acp-turn-1", since = "2026-12-16T18:00:00.0000000+00:00", held = 0, urgent = 0, oldest = waiting,
        }), now)));
        Assert.Null(channels.TurnOf(Session, now));
        Assert.Equal("reported", Result(channels.Report(keeper, With(new { op = op.ToString("D"), since = "2026-12-16T17:00:00.0000000+00:00" }), now)));
        Assert.Equal((op, DateTimeOffset.Parse("2026-12-16T17:00:00Z")), channels.TurnOf(Session, now)?.Turn.Oldest);
        Assert.Equal([$"[keeper-turn] launch {request:D} turn acp-turn-1 opened 18:00:00Z, 2 held (0 urgent), the oldest op {op:D} queued 17:00:00Z"], log);
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 2), now)));
        Assert.Null(channels.TurnOf(Session, now)?.Turn.Oldest);
    }

    // N10b (#9758, Eng m906): the keeper's usage rides keeper.turn, in a turn or between turns, and becomes the session's context use. A report
    // without it leaves the use unknown (null, never 0); a malformed one is unknown too, never a refused turn; a stale report or a closed
    // connection forgets it. The report built by the keeper is taken whole, so a host that knows no usage still takes its turn.
    [Fact]
    public void A_keepers_usage_becomes_the_sessions_context_use_and_its_absence_is_unknown()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        JsonElement With(string? turn, object? usage)
        {
            var data = KeeperTurnReport.Payload(request, turn is null ? null : new KeeperTurn(turn, now, 0, 0));
            if (usage is not null) { data["usage"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(usage)); }
            return JsonSerializer.SerializeToElement(data);
        }

        Assert.Equal("reported", Result(channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request,
            new KeeperTurn("acp-turn-1", now, 0, 0), new KeeperUsage(1200, 200000))), now)));
        Assert.Equal("acp-turn-1", channels.TurnOf(Session, now)?.Turn.Turn);
        Assert.Equal(new AgentBridge.Protocol.ContextWindowUse(200000, 1200, 0.6, "complete"), channels.ContextOf(Session, now));
        Assert.Null(channels.ContextOf(Session, now + KeeperTurnReport.Stale));
        Assert.Null(channels.ContextOf("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now));

        Assert.Equal("reported", Result(channels.Report(keeper, With(null, new { used = 50000, size = 200000, lastCall = new { model = "m" } }), now)));
        Assert.Null(channels.TurnOf(Session, now));
        Assert.Equal(25, channels.ContextOf(Session, now)?.Percent);

        Assert.Equal("reported", Result(channels.Report(keeper, With(null, null), now)));
        Assert.Null(channels.ContextOf(Session, now));

        foreach (var bad in new object[] { new { used = 3, size = 2 }, new { used = 0, size = 0 }, new { used = -1, size = 2 }, new { used = 1.5, size = 2 },
            new { used = "1", size = 2 }, new { size = 2 }, 7, new object[0] })
        {
            channels.Report(keeper, With(null, new { used = 1, size = 2 }), now);
            Assert.Equal("reported", Result(channels.Report(keeper, With("acp-turn-2", bad), now)));
            Assert.Equal("acp-turn-2", channels.TurnOf(Session, now)?.Turn.Turn);
            Assert.Null(channels.ContextOf(Session, now));
        }

        channels.Report(keeper, With(null, new { used = 1, size = 2 }), now);
        Assert.NotNull(channels.ContextOf(Session, now));
        keeper.Closing.SetResult();
        Assert.Null(channels.ContextOf(Session, now));
    }

    // N2b (#8288 row 2, Eng m1035): the keeper's slash commands ride keeper.turn (§11.4 commands[]), in a turn or between turns, and become the
    // session's. A report without them leaves them unknown (null, never empty); a malformed list is unknown too, never a refused turn; a stale
    // report or a closed connection forgets them.
    [Fact]
    public void A_keepers_slash_commands_are_the_sessions_and_their_absence_is_unknown()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        JsonElement With(string? turn, object? commands)
        {
            var data = KeeperTurnReport.Payload(request, turn is null ? null : new KeeperTurn(turn, now, 0, 0));
            if (commands is not null) { data["commands"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(commands)); }
            return JsonSerializer.SerializeToElement(data);
        }

        Assert.Equal("reported", Result(channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request,
            new KeeperTurn("acp-turn-1", now, 0, 0), commands: ["compact", "model"])), now)));
        Assert.Equal("acp-turn-1", channels.TurnOf(Session, now)?.Turn.Turn);
        Assert.Equal(["compact", "model"], channels.CommandsOf(Session, now));
        Assert.Null(channels.CommandsOf(Session, now + KeeperTurnReport.Stale));
        Assert.Null(channels.CommandsOf("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now));

        Assert.Equal("reported", Result(channels.Report(keeper, With(null, new[] { "compact" }), now)));
        Assert.Equal(["compact"], channels.CommandsOf(Session, now));
        Assert.Equal("reported", Result(channels.Report(keeper, With(null, null), now)));
        Assert.Null(channels.CommandsOf(Session, now));

        foreach (var bad in new object[] { 7, "compact", new object[0], new object[] { 1 }, new[] { "" }, new[] { "a\nb" },
            new[] { new string('a', KeeperTurnReport.MaxCommandChars + 1) }, Enumerable.Range(0, KeeperTurnReport.MaxCommands + 1).Select(i => $"c{i}").ToArray() })
        {
            channels.Report(keeper, With(null, new[] { "compact" }), now);
            Assert.Equal("reported", Result(channels.Report(keeper, With("acp-turn-2", bad), now)));
            Assert.Equal("acp-turn-2", channels.TurnOf(Session, now)?.Turn.Turn);
            Assert.Null(channels.CommandsOf(Session, now));
        }

        channels.Report(keeper, With(null, new[] { "compact" }), now);
        Assert.NotNull(channels.CommandsOf(Session, now));
        keeper.Closing.SetResult();
        Assert.Null(channels.CommandsOf(Session, now));
    }

    // N9 (#8288 row 9, Eng m1040): the keeper's background work count rides keeper.turn (§11.4 backgroundWork) and becomes the session's.
    // A report without it leaves it unknown (null; 0 is "none"); a malformed count is unknown too, never a refused turn; a stale report or a
    // closed connection forgets it.
    [Fact]
    public void A_keepers_background_work_is_the_sessions_and_its_absence_is_unknown()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        JsonElement With(string? turn, object? count)
        {
            var data = KeeperTurnReport.Payload(request, turn is null ? null : new KeeperTurn(turn, now, 0, 0));
            if (count is not null) { data["backgroundWork"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(count)); }
            return JsonSerializer.SerializeToElement(data);
        }

        Assert.Equal("reported", Result(channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request,
            new KeeperTurn("acp-turn-1", now, 0, 0), backgroundWork: 2)), now)));
        Assert.Equal(2, channels.BackgroundOf(Session, now));
        Assert.Null(channels.BackgroundOf(Session, now + KeeperTurnReport.Stale));
        Assert.Null(channels.BackgroundOf("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now));

        Assert.Equal("reported", Result(channels.Report(keeper, With(null, 0), now)));
        Assert.Equal(0, channels.BackgroundOf(Session, now));
        Assert.Equal("reported", Result(channels.Report(keeper, With(null, null), now)));
        Assert.Null(channels.BackgroundOf(Session, now));

        foreach (var bad in new object[] { -1, 1.5, "2", true, new[] { 1 }, KeeperTurnReport.MaxBackgroundWork + 1 })
        {
            channels.Report(keeper, With(null, 1), now);
            Assert.Equal("reported", Result(channels.Report(keeper, With("acp-turn-2", bad), now)));
            Assert.Equal("acp-turn-2", channels.TurnOf(Session, now)?.Turn.Turn);
            Assert.Null(channels.BackgroundOf(Session, now));
        }

        channels.Report(keeper, With(null, 1), now);
        Assert.Equal(1, channels.BackgroundOf(Session, now));
        keeper.Closing.SetResult();
        Assert.Null(channels.BackgroundOf(Session, now));
    }

    // N6b (#8288 row 6, Eng m1040): the form the keeper's session has open rides keeper.turn (§11.4 openQuestion) and becomes the session's:
    // an id is open, null is none (Guid.Empty here), absent or malformed is unknown (null), never a refused turn; a stale report or a closed
    // connection forgets it.
    [Fact]
    public void A_keepers_open_question_is_the_sessions_and_its_absence_is_unknown()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        var q = Guid.Parse("5f0c8f1e-2b7a-4c3d-9e1f-0a1b2c3d4e5f");
        JsonElement With(string? turn, string? json)
        {
            var data = KeeperTurnReport.Payload(request, turn is null ? null : new KeeperTurn(turn, now, 0, 0));
            if (json is not null) { data["openQuestion"] = System.Text.Json.Nodes.JsonNode.Parse(json); }
            return JsonSerializer.SerializeToElement(data);
        }

        Assert.Equal("reported", Result(channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request,
            new KeeperTurn("acp-turn-1", now, 0, 0), openQuestion: q)), now)));
        Assert.Equal(q, channels.OpenQuestionOf(Session, now));
        Assert.Null(channels.OpenQuestionOf(Session, now + KeeperTurnReport.Stale));
        Assert.Null(channels.OpenQuestionOf("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", now));

        Assert.Equal("reported", Result(channels.Report(keeper, With(null, "null"), now)));
        Assert.Equal(Guid.Empty, channels.OpenQuestionOf(Session, now));
        Assert.Equal("reported", Result(channels.Report(keeper, With(null, null), now)));
        Assert.Null(channels.OpenQuestionOf(Session, now));

        foreach (var bad in new[] { "\"\"", "\"not-a-guid\"", "\"00000000-0000-0000-0000-000000000000\"", "\"5f0c8f1e2b7a4c3d9e1f0a1b2c3d4e5f\"", "1", "true", "[]", "{}" })
        {
            channels.Report(keeper, With(null, "null"), now);
            Assert.Equal("reported", Result(channels.Report(keeper, With("acp-turn-2", bad), now)));
            Assert.Equal("acp-turn-2", channels.TurnOf(Session, now)?.Turn.Turn);
            Assert.Null(channels.OpenQuestionOf(Session, now));
        }

        channels.Report(keeper, With(null, $"\"{q:D}\""), now);
        Assert.Equal((q, now), channels.OpenQuestionReportOf(Session, now));

        // N8 (#8288 row 8): a change in it is said, so the list is made again; the same again is not.
        var changed = new List<Guid>();
        channels.OpenQuestionChanged = changed.Add;
        channels.Report(keeper, With(null, $"\"{q:D}\""), now);
        Assert.Empty(changed);
        channels.Report(keeper, With(null, "null"), now);
        channels.Report(keeper, With(null, null), now);
        channels.Report(keeper, With(null, null), now);
        Assert.Equal([request, request], changed);
        keeper.Closing.SetResult();
        Assert.Null(channels.OpenQuestionOf(Session, now));
    }

    // #10017 CCR: a connection replacing another takes none of its open form report: until the new keeper reports, the form is unknown, and the
    // change is said so the list is made again; the old connection's close, landing later, says nothing more.
    [Fact]
    public void A_reconnect_forgets_the_old_connections_open_form_report()
    {
        var channels = Channels();
        var old = new Chan();
        channels.Registered(request, old);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        var none = KeeperTurnReport.Payload(request, null);
        none["openQuestion"] = null;
        channels.Report(old, JsonSerializer.SerializeToElement(none), now);
        Assert.Equal(Guid.Empty, channels.OpenQuestionOf(Session, now));
        var changed = new List<Guid>();
        channels.OpenQuestionChanged = changed.Add;

        channels.Registered(request, new Chan());
        Assert.Null(channels.OpenQuestionOf(Session, now));
        Assert.Equal([request], changed);
        old.Closing.SetResult();
        Assert.Equal([request], changed);
    }

    // #10017 Q37 (r5055642219): a failing list rebuild (the store behind SessionOf) is the host's, never the keeper's: a report is still taken,
    // and a replacing registration still forgets its connection's state on close.
    [Fact]
    public void A_failing_open_form_change_handler_neither_refuses_a_report_nor_skips_the_close()
    {
        var logged = new List<string>();
        var channels = new KeeperChannels(s => s == Session ? request : null) { Log = logged.Add };
        var old = new Chan();
        channels.Registered(request, old);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        var none = KeeperTurnReport.Payload(request, null);
        none["openQuestion"] = null;
        channels.OpenQuestionChanged = _ => throw new IOException("store");

        Assert.Equal("reported", Result(channels.Report(old, JsonSerializer.SerializeToElement(none), now)));
        var keeper = new Chan();
        channels.Registered(request, keeper);
        channels.Report(keeper, JsonSerializer.SerializeToElement(none), now);
        keeper.Closing.SetResult();

        Assert.Null(channels.OpenQuestionOf(Session, now));
        Assert.Contains(logged, l => l.Contains("store", StringComparison.Ordinal));
    }

    // #10009 CCR: a close landing between a report's registration check and its writes forgets the connection first, so the report is refused
    // and caches nothing a closed connection could leave behind.
    [Fact]
    public void A_report_racing_its_connections_close_caches_nothing()
    {
        var keeper = new Chan();
        var channels = new KeeperChannels(s => s == Session ? request : null) { ReportChecked = () => keeper.Closing.TrySetResult() };
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        var data = KeeperTurnReport.Payload(request, null, backgroundWork: 2);

        Assert.Equal("not-registered", Reason(channels.Report(keeper, JsonSerializer.SerializeToElement(data), now)));
        Assert.Null(channels.BackgroundOf(Session, now));
    }

    // #9772 CCR: context use is optional on a roster row, so publishing it never depends on the inbox: with no usage cached the session is not
    // looked up at all, and a lookup that fails is unknown, not a failed roster.
    [Fact]
    public void Context_use_never_looks_up_a_session_without_usage_and_a_failed_lookup_is_unknown()
    {
        var lookups = 0;
        var fail = false;
        var channels = new KeeperChannels(s => { lookups++; if (fail) { throw new IOException("inbox locked"); } return s == Session ? request : null; });
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");

        Assert.Null(channels.ContextOf(Session, now));
        Assert.Equal(0, lookups);

        channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, new KeeperUsage(1200, 200000))), now);
        Assert.NotNull(channels.ContextOf(Session, now));
        fail = true;
        Assert.Null(channels.ContextOf(Session, now));
        Assert.Null(channels.UsageOf(Session, now));
    }

    // #9758 N10c: a newer host reading an older keeper's usage (no lastCall, no total) keeps both unknown, never 0, and its context use stands;
    // a newer keeper's are taken whole, a malformed one is unknown alone, and a restarted keeper's total (a new since) replaces the old.
    [Fact]
    public void The_last_call_and_total_are_unknown_from_an_older_keeper_and_taken_from_a_newer_one()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-24T09:05:00Z");
        JsonElement With(object usage)
        {
            var data = KeeperTurnReport.Payload(request, null);
            data["usage"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(usage));
            return JsonSerializer.SerializeToElement(data);
        }

        channels.Report(keeper, With(new { used = 1200, size = 200000 }), now);
        Assert.Equal(new KeeperUsage(1200, 200000, null, null), channels.UsageOf(Session, now));
        Assert.Equal(0.6, channels.ContextOf(Session, now)?.Percent);

        var since = now.AddHours(-1);
        var full = new KeeperUsage(1200, 200000, new AcpCall("m", 10, 2, null, null), new AcpTotal(3, 30, 6, null, null, since));
        channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, full)), now);
        Assert.Equal(full, channels.UsageOf(Session, now));

        foreach (var (call, total) in new (object, object)[] { (new { inputTokens = -1 }, new { calls = 0, since = since.ToString("O") }),
            (new { model = 7 }, new { calls = 1 }), (new { outputTokens = 1.5 }, new { calls = 1, since = "yesterday" }), (3, new { calls = 1, since = since.ToString("O"), inputTokens = "9" }) })
        {
            channels.Report(keeper, With(new { used = 1200, size = 200000, lastCall = call, total }), now);
            Assert.Equal(new KeeperUsage(1200, 200000, null, null), channels.UsageOf(Session, now));
        }

        var restarted = full with { Total = new(1, 5, 1, null, null, now) };
        channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, restarted)), now);
        Assert.Equal(restarted, channels.UsageOf(Session, now));
        Assert.Null(channels.UsageOf(Session, now + KeeperTurnReport.Stale));
    }

    // #10017 CCR: whether a form is open is asked inside SessionSource.Commit, so like context use it never depends on the inbox (none cached:
    // no lookup; a failed lookup: unknown). And a keeper reporting another form proves nothing of this one (it names only one of those open,
    // the lowest): only its own id is open and only none is closed.
    [Fact]
    public void A_forms_openness_is_only_its_own_id_or_none_and_never_costs_a_lookup_that_can_fail()
    {
        var lookups = 0;
        var fail = false;
        var channels = new KeeperChannels(s => { lookups++; if (fail) { throw new IOException("inbox locked"); } return s == Session ? request : null; });
        var keeper = new Chan();
        channels.Registered(request, keeper);
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        Guid form = Guid.Parse("5f0c8f1e-2b7a-4c3d-9e1f-0a1b2c3d4e5f"), other = Guid.Parse("0a0c8f1e-2b7a-4c3d-9e1f-0a1b2c3d4e5f");
        void Open(Guid? q) => channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, openQuestion: q)), now);

        Assert.Null(channels.FormOpenOf(Session, form, now));
        Assert.Equal(0, lookups);
        Open(form);
        Assert.Equal((true, now), channels.FormOpenOf(Session, form, now));
        Open(other);
        Assert.Null(channels.FormOpenOf(Session, form, now));
        Open(Guid.Empty);
        Assert.Equal((false, now), channels.FormOpenOf(Session, form, now));
        fail = true;
        Assert.Null(channels.FormOpenOf(Session, form, now));
    }

    // A connection that broke between the open check and the send is the same as none: the stop then terminates the keeper.
    [Fact]
    public async Task A_send_on_a_broken_connection_is_answered_false()
    {
        var channels = Channels();
        channels.Registered(request, new Chan { Fails = new IOException("pipe broken") });
        Assert.False(await channels.EndAsync(Session, default));
        Assert.False(await channels.WakeAsync(Session, default));
    }
    // #8353 part 2: a keeper's turn report carries its fault (turn-silent), only on an open turn, said in the log when it is raised or cleared.
    [Fact]
    public void A_turn_report_carries_the_turns_fault_and_the_log_says_when_it_changes()
    {
        var log = new List<string>();
        var channels = new KeeperChannels(s => s == Session ? request : null) { Log = log.Add };
        var keeper = new Chan();
        var now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
        channels.Registered(request, keeper);
        JsonElement Faulted(string? turn, object? fault) => JsonSerializer.SerializeToElement(new { request = request.ToString("D"), turn,
            since = turn is null ? null : "2026-12-16T18:00:00.0000000+00:00", held = 1, urgent = 0, fault });
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted(null, "turn-silent"), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted("acp-turn-1", ""), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted("acp-turn-1", 7), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted("acp-turn-1", new string('x', 65)), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted("acp-turn-1", "Turn-Silent"), now)));
        Assert.Equal("bad-argument", Reason(channels.Report(keeper, Faulted("acp-turn-1", "turn silent\nforged log line"), now)));
        Assert.Equal("reported", Result(channels.Report(keeper, Faulted("acp-turn-1", null), now)));
        Assert.Equal("reported", Result(channels.Report(keeper, Faulted("acp-turn-1", "turn-silent"), now)));
        Assert.Equal("turn-silent", channels.TurnOf(Session, now)?.Turn.Fault);
        Assert.Equal("reported", Result(channels.Report(keeper, Faulted("acp-turn-1", "turn-silent"), now)));
        Assert.Equal("reported", Result(channels.Report(keeper, Turn(request, "acp-turn-1", held: 1), now)));
        Assert.Null(channels.TurnOf(Session, now)?.Turn.Fault);
        Assert.Equal([
            $"[keeper-turn] launch {request:D} turn acp-turn-1 opened 18:00:00Z, 1 held (0 urgent)",
            $"[keeper-turn] launch {request:D} turn acp-turn-1: fault turn-silent",
            $"[keeper-turn] launch {request:D} turn acp-turn-1: recovered",
        ], log);
    }

    // #8439: each connected keeper's release, read by the host at registration. Keepers on an older release than this host's are named, one
    // whose release could not be read is counted as unknown (never as current), and a keeper is forgotten with its connection.
    [Fact]
    public void Keepers_on_an_older_release_are_named_and_an_unread_release_is_never_current()
    {
        var log = new List<string>();
        var channels = new KeeperChannels(_ => null) { Log = log.Add };
        var (old, same, unread, newer) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var oldChan = new Chan();
        channels.Registered(old, oldChan, "1.4.9");
        channels.Registered(same, new Chan(), "1.5.0");
        channels.Registered(unread, new Chan(), null);
        channels.Registered(newer, new Chan(), "1.6.0-beta.2");

        var (older, unknown) = channels.Releases("1.5.0");
        Assert.Equal([old], older);
        Assert.Equal(1, unknown);
        Assert.Equal("1.4.9", channels.ReleaseOf(old));
        Assert.Contains($"[keeper-release] launch {old:D} registered on release 1.4.9", log);
        Assert.Contains($"[keeper-release] launch {unread:D} registered on release unknown", log);

        oldChan.Closing.SetResult();
        (older, unknown) = channels.Releases("1.5.0");
        Assert.Empty(older);
        Assert.Equal(1, unknown);
        Assert.Null(channels.ReleaseOf(old));
    }

    // #8649 (Q17 on #8618): build metadata is not a prerelease. A host built as 1.5.0+git-hash is the stable 1.5.0, so a keeper on 1.5.0-beta.2
    // is older; a keeper's own metadata, hyphen or not, leaves it the same release as the host.
    [Fact]
    public void Build_metadata_with_a_hyphen_is_not_read_as_a_prerelease()
    {
        var channels = new KeeperChannels(_ => null);
        var (beta, built) = (Guid.NewGuid(), Guid.NewGuid());
        channels.Registered(beta, new Chan(), "1.5.0-beta.2");
        channels.Registered(built, new Chan(), "1.5.0+ci-7");

        Assert.Equal([beta], channels.Releases("1.5.0+git-hash").Older);
        Assert.Equal([beta], channels.Releases("1.5.0").Older);
    }

    // #8649 (Q17 on #8618): an old connection closing while its keeper reconnects never takes the new connection's release with it.
    [Fact]
    public void A_close_racing_a_reconnect_never_erases_the_new_connections_release()
    {
        for (var i = 0; i < 2000; i++)
        {
            var channels = new KeeperChannels(_ => null);
            var key = Guid.NewGuid();
            var old = new Chan();
            channels.Registered(key, old, "1.0.0");
            using var go = new Barrier(2);
            var closing = new Thread(() => { go.SignalAndWait(); old.Closing.SetResult(); });
            closing.Start();
            go.SignalAndWait();
            var fresh = new Chan();
            channels.Registered(key, fresh, "1.0.1");
            closing.Join();
            Assert.Equal("1.0.1", channels.ReleaseOf(key));
        }
    }

    static JsonElement Ends(Guid request) => JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, ends: KeeperEndIfBetween.Ends));
    static JsonElement Answer(Guid request, bool ending, string? turn = null) => JsonSerializer.SerializeToElement(KeeperEndIfBetween.Payload(request, ending, turn));

    // #9148: end-if-between is asked only of a keeper whose last report on this connection said it can be, and is answered only by that
    // keeper while asked. No answer in time, or a connection that closes first, is unanswered; the host infers neither ending nor turn-open.
    [Fact]
    public async Task End_if_between_is_asked_only_of_a_keeper_that_said_it_can_and_no_answer_is_a_turn_open()
    {
        var channels = new KeeperChannels(s => s == Session ? request : null) { EndAnswer = TimeSpan.FromMilliseconds(200) };
        var keeper = new Chan();
        channels.Registered(request, keeper);
        Assert.NotNull(channels.Report(keeper, Turn(request, null), DateTimeOffset.UtcNow));
        Assert.False(channels.EndsBetween(request));
        Assert.Equal("reported", Result(channels.Report(keeper, Ends(request), DateTimeOffset.UtcNow)));
        Assert.True(channels.EndsBetween(request));
        Assert.Equal("unexpected", Reason(channels.EndResult(keeper, Answer(request, true))));

        var asked = channels.EndIfBetweenAsync(request, default);
        Assert.Equal([KeeperEndIfBetween.Event], keeper.Sent);
        Assert.Equal("not-registered", Reason(channels.EndResult(new Chan(), Answer(request, true))));
        Assert.Equal("bad-argument", Reason(channels.EndResult(keeper, JsonSerializer.SerializeToElement(new { request = request.ToString("D"), result = "maybe" }))));
        Assert.Equal("taken", Result(channels.EndResult(keeper, Answer(request, false, "t2"))));
        Assert.Equal(new KeeperEndAnswer(false, "t2"), await asked);
        Assert.True(channels.Live(request));

        Assert.Equal(KeeperEndAnswer.Unanswered, await channels.EndIfBetweenAsync(request, default));
        Assert.Equal("unexpected", Reason(channels.EndResult(keeper, Answer(request, true))));
        asked = channels.EndIfBetweenAsync(request, default);
        Assert.Equal("taken", Result(channels.EndResult(keeper, Answer(request, true))));
        Assert.Equal(new KeeperEndAnswer(true, null), await asked);
        Assert.False(channels.Live(request));

        // A report without it (a reconnect's first, or an older keeper) is not asked; a connection that closes while asked is unanswered.
        Assert.NotNull(channels.Report(keeper, Turn(request, null), DateTimeOffset.UtcNow));
        Assert.False(channels.EndsBetween(request));
        var fresh = new Chan();
        channels.Registered(request, fresh);
        Assert.False(channels.EndsBetween(request));
        Assert.NotNull(channels.Report(fresh, Ends(request), DateTimeOffset.UtcNow));
        asked = channels.EndIfBetweenAsync(request, default);
        fresh.Closing.SetResult();
        Assert.Equal(KeeperEndAnswer.Unanswered, await asked);
        Assert.Null(await channels.EndIfBetweenAsync(request, default));
    }

    // #10759 review: each probe carries its own id and takes only an answer echoing it: a late answer to a probe that timed out, arriving
    // while a later probe waits, is refused and never answers the later one.
    [Fact]
    public async Task A_late_answer_to_a_timed_out_probe_never_answers_the_next()
    {
        var channels = new KeeperChannels(s => s == Session ? request : null) { EndAnswer = TimeSpan.FromMilliseconds(200) };
        var keeper = new Chan();
        channels.Registered(request, keeper);
        Assert.NotNull(channels.Report(keeper, JsonSerializer.SerializeToElement(KeeperTurnReport.Payload(request, null, ends: KeeperEndIfBetween.Ends, probe: true)), DateTimeOffset.UtcNow));
        JsonElement Probed(bool between, string? probe) => JsonSerializer.SerializeToElement(KeeperEndIfBetween.Payload(request, between, null, probe));

        Assert.Equal(KeeperEndAnswer.Unanswered, await channels.ProbeBetweenAsync(request, default));
        var second = channels.ProbeBetweenAsync(request, default);
        Assert.Equal(2, keeper.Probes.Distinct().Count());
        Assert.Equal("unexpected", Reason(channels.EndResult(keeper, Probed(true, keeper.Probes[0]))));
        Assert.Equal("bad-argument", Reason(channels.EndResult(keeper, JsonSerializer.SerializeToElement(new { request = request.ToString("D"), result = KeeperEndIfBetween.Between }))));
        Assert.Equal("taken", Result(channels.EndResult(keeper, Probed(false, keeper.Probes[1]))));
        Assert.Equal(new KeeperEndAnswer(false, null), await second);
    }

    // #9796 review: the answer's bound starts before the send, so a keeper that stops reading holds the ask no longer than EndAnswer.
    [Fact]
    public async Task End_if_between_is_bounded_from_before_its_send()
    {
        var channels = new KeeperChannels(s => s == Session ? request : null) { EndAnswer = TimeSpan.FromMilliseconds(200) };
        var keeper = new Chan { Stalls = true };
        channels.Registered(request, keeper);
        Assert.NotNull(channels.Report(keeper, Ends(request), DateTimeOffset.UtcNow));
        Assert.Equal(KeeperEndAnswer.Unanswered, await channels.EndIfBetweenAsync(request, default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([KeeperEndIfBetween.Event], keeper.Sent);
    }

    // #10271 Q36: a refresh ends only the connection it found idle; one that replaced it since (registered mid-refresh) is sent nothing.
    [Fact]
    public async Task A_refresh_end_reaches_only_the_connection_it_found_idle()
    {
        var channels = new KeeperChannels(s => s == Session ? request : null);
        var (idle, replacement) = (new Chan(), new Chan());
        channels.Registered(request, idle);
        Assert.NotNull(channels.Report(idle, Ends(request), DateTimeOffset.UtcNow));
        Assert.Same(idle, channels.Idle(request, DateTimeOffset.UtcNow));
        channels.Registered(request, replacement);
        Assert.Null(await channels.EndAsync(request, idle, default));
        Assert.Equal(new KeeperEndAnswer(false, null), await channels.EndIfBetweenAsync(request, default, idle));
        Assert.Empty(replacement.Sent);
        Assert.Empty(idle.Sent);
    }
}