using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(true, "pin")]
    [InlineData(true, "account")]
    [InlineData(true, "process")]
    [InlineData(true, "reestimate")]
    [InlineData(false, "reestimate")]
    [InlineData(true, "skew")]
    [InlineData(false, "skew")]
    [InlineData(false, "working")]
    [InlineData(false, "idle")]
    [InlineData(false, "disconnect")]
    [InlineData(true, "draft")]
    [InlineData(true, "off")]
    [InlineData(true, "off-at-restart")]
    [InlineData(false, "delivered-off")]
    public async Task An_owner_reply_to_an_unreadable_working_box_is_durable_and_types_once_only_when_safe(bool restart, string revoke)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        if (revoke == "idle") { Fixture.Append(events, Copilot.TurnEnd(3)); }
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        using var replay = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "screens", "copilot-unanchored-owner.json")));
        var rows = replay.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetString()!).ToArray();
        Assert.Equal("unknown anchor=notFooter", LaneScreens.CopilotFooter(rows));
        var console = new BatchConsole(events, "", "") { Footer = rows[^1] };
        if (revoke == "working") { console.Footer = " Working \u00B7 esc interrupt"; }
        var account = "account"; var authorized = true;
        var connected = true;
        var proof = new OwnerReplyAuthority("person-device", Local: true);
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "owner queued words", IntentSource = () => ReplyIntent.Steer };
        var folder = Path.Combine(fixture.Root, "profile");
        var settings = new AgentMessagingSettings { LaneDelivery = true };
        OwnerReplyQueue? owner = null; ReplyService? typist = null;
        LaneComposition Open()
        {
            var gate = new DeliveryGate();
            var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
                new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
                    ConfirmTimeout = TimeSpan.Zero, UnreadableBoxPatience = TimeSpan.Zero });
            var lane = new LaneComposition(() => settings, () => true, gate, replier,
                LaneScreens.Create(source, console, fixture.Time), folder, _ => { }, fixture.Time,
                recovery: _ => (() => false, () => true));
            typist = replier;
            owner = new(lane, source, replier, console, () => account, _ => authorized, () => null, _ => null);
            return lane;
        }
        using var first = Open();
        var accepted = await owner!.OfferAsync(request, proof, () => connected);
        Assert.Equal("queued", accepted?.Outcome.ToString().ToLowerInvariant());
        var wire = JsonSerializer.Serialize(accepted, ProtocolJson.Options);
        Assert.Equal(accepted, JsonSerializer.Deserialize<ReplyResult>(wire, ProtocolJson.Options));
        Assert.DoesNotContain("person-device", wire);
        if (revoke == "working") { console.Footer = rows[^1]; }
        var lane = first;
        try
        {
            if (restart)
            {
                if (revoke == "off-at-restart") { settings = settings with { LaneDelivery = false }; }
                first.Dispose(); lane = Open();
            }
            if (revoke == "off-at-restart")
            {
                Assert.Equal(AnswerOutcome.Unconfirmed, (await owner!.OfferAsync(request, proof, () => true))?.Outcome);
                Assert.Equal(0, console.Submits);
                settings = settings with { LaneDelivery = true };
            }
            var scheduler = lane.Resolve().Scheduler!;
            await lane.Screens.RefreshAsync(id);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Empty(console.Text); Assert.Equal(0, console.Submits);
            if (revoke == "disconnect") { connected = false; }
            if (revoke == "pin") { authorized = false; }
            if (revoke == "account") { account = "another-account"; }
            // Copilot review (#9653): only another process revokes the reply; the same pid at another start is held (#8939).
            if (revoke == "process")
            {
                File.Delete(Path.Combine(fixture.CopilotHome, "session-state", id, "inuse.100.lock"));
                fixture.CopilotSession(id, 101);
                fixture.Processes.Exit(AgentKind.Copilot, 100); fixture.Processes.Run(AgentKind.Copilot, 101); await source.RefreshAsync();
            }
            if (revoke == "skew") { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddHours(-1).AddMilliseconds(1500)); await source.RefreshAsync(); }
            // #8939: a restarted host re-estimates the same process's start within SessionProcess.StartSlack; the reply still types.
            if (revoke == "reestimate") { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddHours(-1).AddMilliseconds(400)); await source.RefreshAsync(); }
            Fixture.Append(events, Copilot.TurnEnd(3)); await source.RefreshAsync();
            console.Footer = null;
            if (revoke == "draft") { console.Text = "new person's draft"; }
            if (revoke == "off") { settings = settings with { LaneDelivery = false }; }
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            // A start outside the slack types nothing but stays queued: once the start reads back, the reply types.
            if (revoke == "skew") { Assert.Equal(0, console.Submits); fixture.Processes.Run(AgentKind.Copilot, 100); await source.RefreshAsync(); await lane.Screens.RefreshAsync(id); }
            if (revoke is "draft" or "off")
            {
                Assert.Equal(0, console.Submits);
                if (revoke == "draft") { Assert.Equal("new person's draft", console.Text); console.Text = ""; }
                settings = settings with { LaneDelivery = true };
                await lane.Screens.RefreshAsync(id);
            }
            await scheduler.DeliverNextAsync(id);
            var revoked = revoke is "pin" or "account" or "process";
            Assert.Equal(revoked ? 0 : 1, console.Submits);
            if (!revoked)
            {
                // The person's own words, typed as written: no audit envelope reaches their transcript.
                Assert.Equal(request.Text, console.Text);
                var changed = await owner!.OfferAsync(request with { Text = "changed reply" }, proof, () => true);
                Assert.Equal(AnswerOutcome.Refused, changed?.Outcome);
                var again = await owner!.OfferAsync(request, proof, () => true);
                Assert.Equal(AnswerOutcome.Delivered, again?.Outcome);
                Assert.Equal(1, console.Submits);
            }
            if (revoke == "delivered-off")
            {
                // Delivery collects the payload; a restart with the lane off must still never retype the same UUID.
                settings = settings with { LaneDelivery = false };
                lane.Dispose(); lane = Open(); console.Text = "";
                var retried = await owner!.OfferAsync(request, proof, () => true) ?? await typist!.ReplyAsync(request);
                Assert.Equal(AnswerOutcome.Unconfirmed, retried.Outcome);
                Assert.Equal(1, console.Submits);
            }
        }
        finally { if (lane != first) { lane.Dispose(); } }
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("long")]
    [InlineData("authority")]
    [InlineData("wrong-session")]
    [InlineData("off")]
    [InlineData("kill")]
    [InlineData("stopped")]
    public async Task Owner_queueing_does_not_accept_a_draft_invalid_text_or_unproven_authority(string failure)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Text = failure == "draft" ? "person's draft" : "" };
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false });
        using var lane = new LaneComposition(() => new() { LaneDelivery = failure != "off" }, () => failure != "kill", gate, replier,
            LaneScreens.Create(source, console, fixture.Time), fixture.Root, _ => { }, fixture.Time);
        if (failure == "stopped") { lane.ObservePump(() => false); }
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => failure != "authority", () => null, _ => null);
        var request = new ReplyRequest
        {
            Id = failure == "wrong-session" ? Guid.NewGuid().ToString() : id, Request = Guid.NewGuid().ToString(),
            Text = failure == "long" ? new string('x', Limits.ReplyText + 1) : "reply",
            IntentSource = () => ReplyIntent.Steer,
        };
        var reply = await owner.OfferAsync(request, new("person", Local: true), () => failure != "authority");
        if (failure is "off" or "kill" or "stopped")
        {
            Assert.Null(reply);
            Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request)).Outcome);
            Assert.Equal(1, console.Submits);
            return;
        }
        Assert.NotEqual("queued", reply?.Outcome.ToString().ToLowerInvariant());
        Assert.Equal(0, console.Submits);
        Assert.False(lane.HasPending(id));
        if (failure == "draft") { Assert.Equal("person's draft", console.Text); }
    }

    // A discovery hold (an unrecognised process of any kind) is no fence: the reply binds its own process, which typing proves live.
    [Theory]
    [InlineData(AgentKind.Claude, "claude.exe")]
    [InlineData(AgentKind.Copilot, "copilot")]
    public async Task An_owner_reply_is_queued_and_typed_while_discovery_is_held(AgentKind heldKind, string exe)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        fixture.Processes.RunUndated(heldKind, 701, exe);
        if (heldKind == AgentKind.Claude) { fixture.ClaudeSessionFile(701, "99999999-9999-4999-8999-999999999999"); fixture.Processes.Unidentify(heldKind, 701); }
        await using var source = fixture.Source(); await source.RefreshAsync();
        Assert.Equal([heldKind], source.Held?.Agents);
        var console = new BatchConsole(events, "", "");
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false });
        using var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, replier,
            LaneScreens.Create(source, console, fixture.Time), fixture.Root, _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null);
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "reply", IntentSource = () => ReplyIntent.Steer };
        var reply = await owner.OfferAsync(request, new("person", Local: true), () => true);
        Assert.True(reply?.Outcome == AnswerOutcome.Queued, reply?.Reason);
        Assert.True(lane.HasPending(id));
        await lane.Screens.RefreshAsync(id);
        await lane.Resolve().Scheduler!.DeliverNextAsync(id);
        Assert.NotNull(source.Held);
        Assert.Equal(1, console.Submits);
    }

    // L5 (gpt G1 on #7317): a person's reply to an inbox-owned session, through the production ingress (SessionService offers it to the owner
    // queue and gives the replier what the queue declines), is one inbox append: the fenced console can never type a queued reply.
    [Fact]
    public async Task An_owner_reply_to_an_inbox_owned_session_is_one_inbox_append_and_never_a_lane_entry()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        var owned = new InboxOwnsOne(id);
        var fenced = new InboxOwnedConsoleFence(console, pid => source.Snapshot().Where(s => s.ProcessId == pid).Select(s => s.Id), owned, _ => { });
        var appends = new List<string>();
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, fenced, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = owned,
            InboxReply = (r, _, _) => { appends.Add(r.Request); return Task.FromResult(new ReplyResult(AnswerOutcome.Queued)); },
        });
        using var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, replier,
            LaneScreens.Create(source, fenced, fixture.Time), fixture.Root, _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, fenced, () => "account", _ => true, () => null, _ => null) { InputOwnership = owned };
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "reply", IntentSource = () => ReplyIntent.Steer };

        var queued = await owner.OfferAsync(request, new("person", Local: true), () => true);
        var reply = queued ?? await replier.ReplyAsync(request, "person");
        Assert.Null(queued);
        Assert.Equal(AnswerOutcome.Queued, reply.Outcome);
        Assert.Equal([request.Request], appends);
        Assert.False(lane.HasPending(id));
        Assert.Equal(0, console.Submits);
    }

    sealed class InboxOwnsOne(string session) : IInputOwnership
    {
        public bool InboxOwns(string sessionId) => sessionId == session;
    }

    [Fact]
    public async Task A_direct_person_reply_retried_after_a_restart_into_a_ready_lane_is_not_typed_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        using var key = P256KeyPair.Generate();
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "reply", IntentSource = () => ReplyIntent.Steer };
        (LaneComposition, OwnerReplyQueue, ReplyService) Host(bool pump)
        {
            var ledger = new ReplyClaimLedger(Path.Combine(fixture.Root, "claims"), key, _ => { }, fixture.Time);
            Assert.True(ledger.Initialize());
            var gate = new DeliveryGate();
            var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
            { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, History = new PersonReplyHistory(ledger) });
            var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, replier,
                LaneScreens.Create(source, console, fixture.Time), Path.Combine(fixture.Root, "lane"), _ => { }, fixture.Time);
            if (!pump) { lane.ObservePump(() => false); }
            return (lane, new(lane, source, replier, console, () => "account", _ => true, () => null, _ => null), replier);
        }
        var (first, owner, replier) = Host(pump: false);
        using (first)
        {
            Assert.Null(await owner.OfferAsync(request, new("person", Local: true), () => true));
            Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request, "person")).Outcome);
        }
        // An unreadable box is the screen the lane accepts new owner work for.
        using var screen = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "screens", "copilot-unanchored-owner.json")));
        console.Footer = screen.RootElement.GetProperty("rows").EnumerateArray().Last().GetString();
        var (lane, restarted, _) = Host(pump: true);
        using (lane)
        {
            Assert.Equal(AnswerOutcome.Delivered, (await restarted.OfferAsync(request, new("person", Local: true), () => true))?.Outcome);
            Assert.False(lane.HasPending(id));
            Assert.Equal(1, console.Submits);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_direct_and_owner_lane_routes_share_one_person_claim(bool directFirst)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        using var key = P256KeyPair.Generate();
        var ledger = new ReplyClaimLedger(Path.Combine(fixture.Root, "claims"), key, _ => { }, fixture.Time);
        Assert.True(ledger.Initialize());
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, History = new PersonReplyHistory(ledger) });
        LaneComposition Open() => new(() => new() { LaneDelivery = true }, () => true, gate, replier,
            LaneScreens.Create(source, console, fixture.Time), Path.Combine(fixture.Root, "lane"), _ => { }, fixture.Time);
        using var lane = Open();
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "reply", IntentSource = () => ReplyIntent.Steer };
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null)
        { BeforeAdmission = () => { if (directFirst) { Assert.Equal(AnswerOutcome.Delivered, replier.ReplyAsync(request, "person").GetAwaiter().GetResult().Outcome); console.Text = ""; } } };
        var offered = await owner.OfferAsync(request, new("person", Local: true), () => true);
        if (!directFirst)
        {
            fixture.Time.Advance(TimeSpan.FromHours(25));
            Assert.Equal(AnswerOutcome.Unconfirmed, (await replier.ReplyAsync(request, "person")).Outcome);
        }
        lane.Dispose(); using var restarted = Open();
        _ = new OwnerReplyQueue(restarted, source, replier, console, () => "account", _ => true, () => null, _ => null);
        await restarted.Screens.RefreshAsync(id);
        await restarted.Resolve().Scheduler!.DeliverNextAsync(id);
        Assert.Equal(1, console.Submits);
        Assert.Equal(directFirst ? AnswerOutcome.Delivered : AnswerOutcome.Queued, offered?.Outcome);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("delivered")]
    [InlineData("uncertain")]
    [InlineData("dropped")]
    public async Task Queued_person_claims_reclaim_capacity_only_after_durable_terminal_retention(string outcome)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        using var key = P256KeyPair.Generate();
        List<DeliveryJournalRecord> disk = [];
        ReplyClaimLedger ledger = null!; PersonReplyHistory history = null!; OwnerReplyQueue owner = null!;
        var authorized = true;
        LaneComposition Open()
        {
            ledger = new(Path.Combine(fixture.Root, "claims"), key, _ => { }, fixture.Time, null, maxClaims: 1, compactBytes: 1);
            Assert.True(ledger.Initialize()); history = new(ledger);
            var gate = new DeliveryGate();
            var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
            { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, History = history });
            var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, replier,
                LaneScreens.Create(source, console, fixture.Time), Path.Combine(fixture.Root, "lane"), _ => { }, fixture.Time,
                open: () => new DeliveryJournal(new byte[32], bytes => {
                    var row = JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!;
                    if (outcome == "uncertain" && row.State == "delivered") { throw new IOException("terminal write failed"); }
                    disk.Add(row);
                }, _ => { }, disk, time: fixture.Time));
            owner = new(lane, source, replier, console, () => "account", _ => authorized, () => null, _ => null);
            return lane;
        }
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "reply", IntentSource = () => ReplyIntent.Steer };
        using var first = Open();
        Assert.Equal(AnswerOutcome.Queued, (await owner.OfferAsync(request, new("person", Local: true), () => true))?.Outcome);
        fixture.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(AnswerOutcome.Unconfirmed, history.Find(request, "person", true)?.Outcome);
        if (outcome != "pending")
        {
            authorized = outcome != "dropped";
            await first.Screens.RefreshAsync(id);
            await first.Resolve().Scheduler!.DeliverNextAsync(id);
            Assert.Equal(outcome == "uncertain", first.JournalUncertain);
            Assert.Equal(outcome == "dropped" ? 0 : 1, console.Submits);
        }
        fixture.Time.Advance(TimeSpan.FromHours(23));
        first.Dispose(); using var restarted = Open();
        Assert.NotNull(history.Find(request, "person", true));
        fixture.Time.Advance(TimeSpan.FromHours(2));
        var terminal = outcome is "delivered" or "dropped";
        Assert.Equal(terminal, history.Find(request, "person", true) is null);
        Assert.Equal(terminal ? ReplyClaimState.Acquired : ReplyClaimState.Full,
            ledger.Acquire(id, "next", new('A', 64), new('B', 64)).State);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("expiry")]
    [InlineData("reset")]
    public void Queued_owner_authority_does_not_reacquire_a_changed_pin(string change)
    {
        using var fixture = new Fixture();
        using var host = P256KeyPair.Generate(); using var person = P256KeyPair.Generate();
        var store = new TrustedPeerStore(fixture.Root, host.Public, () => "account", fixture.Time);
        store.Reset(); store.Put(person.Public, TrustedPeerStore.Person, fixture.Time.GetUtcNow().AddHours(1));
        using var trust = new RemoteAuthorization(true, store, fixture.Time);
        var proof = new OwnerReplyAuthority(Wire.DeviceId(person.Public), store.Find(person.Public, "account"));
        Assert.True(proof.Current(trust, "account"));
        if (change == "revoke") { store.Revoke(person.Public); }
        if (change == "expiry") { fixture.Time.Advance(TimeSpan.FromHours(2)); }
        if (change == "reset") { store.Reset(); }
        Assert.False(proof.Current(trust, "account"));
        store.Put(person.Public, TrustedPeerStore.Person, fixture.Time.GetUtcNow().AddHours(1));
        Assert.False(proof.Current(trust, "account"));
    }

    // #6215: an owner reply the app queues is sized against the composer OfferAsync read, so one a short window cannot show is
    // refused at offer by name (no mailbox covers this session), never queued to fail at its turn; a short one is queued.
    [Fact]
    public async Task A_queued_owner_reply_too_large_for_the_composer_read_at_offer_is_refused_by_name_and_a_short_one_is_queued()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Height = 12 };
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false });
        using var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, replier,
            LaneScreens.Create(source, console, fixture.Time), fixture.Root, _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null);
        ReplyRequest Reply(string text) => new() { Id = id, Request = Guid.NewGuid().ToString(), Text = text, IntentSource = () => ReplyIntent.Steer };
        var big = await owner.OfferAsync(Reply(new string('w', 1000)), new("person", Local: true), () => true);
        Assert.NotEqual(AnswerOutcome.Queued, big?.Outcome);
        Assert.Matches(@"about \d+ characters fit now", big?.Reason ?? "");
        Assert.False(lane.HasPending(id));
        Assert.Equal(0, console.Submits);
        var small = await owner.OfferAsync(Reply("short reply"), new("person", Local: true), () => true);
        Assert.True(small?.Outcome == AnswerOutcome.Queued, small?.Reason);
    }

    // #6215: a typed offer the composer cannot show is refused at offer by name, telling the sender about how much fits now
    // (always less than the body, never the documented limit), and a body of emoji is sized between scalars, never thrown on.
    [Fact]
    public void A_typed_offer_too_large_for_the_composer_names_about_how_much_fits_now()
    {
        using var f = new Fake(dispatch: true);
        foreach (var sender in new[] { new DeliverySender("agent"), new DeliverySender("me", Owner: true) })
        {
            var refused = f.Scheduler.Offer(Guid.NewGuid(), "target", sender, new string('x', 4096), () => true, composerFit: t => t.Length <= 512);
            Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (refused.State, refused.Code));
            var room = int.Parse(System.Text.RegularExpressions.Regex.Match(refused.Reason ?? "", @"about (\d+) characters fit now").Groups[1].Value);
            Assert.InRange(room, 1, 511);
            var emoji = f.Scheduler.Offer(Guid.NewGuid(), "target", sender, string.Concat(Enumerable.Repeat("\U0001F600", 500)), () => true,
                composerFit: t => t.Length <= 512);
            Assert.Equal("tooLargeToVerify", emoji.Code);
            Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "short", () => true, composerFit: t => t.Length <= 512).State);
        }
    }
}
