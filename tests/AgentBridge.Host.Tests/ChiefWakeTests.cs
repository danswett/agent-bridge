using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// S59 (owner, Jan 1, 2027 15:05 PT): the host wakes the seated Chief every agents.chiefWake minutes with one queued host mail.
public sealed class ChiefWakeTests : IDisposable
{
    const string Chief = "8b2c3d4e-5f60-4a7b-9c8d-0e1f2a3b4c5d", Next = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    static readonly DateTimeOffset Started = new(2027, 1, 1, 20, 0, 0, TimeSpan.Zero);
    readonly string folder = Directory.CreateTempSubdirectory("ab-chiefwake-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2027, 1, 1, 23, 0, 0, TimeSpan.Zero));
    readonly List<(string To, Guid Request, string Text)> sent = [];
    readonly List<string> log = [];
    readonly HashSet<string> live = [Chief, Next];
    readonly HashSet<Guid> read = [];
    int minutes = 15;

    public void Dispose() => Directory.Delete(folder, true);

    ChiefWake Wake() => new(time, log.Add)
    {
        Minutes = () => minutes,
        Holder = () => ChiefWake.Seated(folder, "chief", (session, pid, started) => live.Contains(session) && pid == 7100 && started == Started),
        Send = (to, request, text) => { sent.Add((to, request, text)); return Task.FromResult(true); },
        Pending = (_, request) => !read.Contains(request),
    };

    void Seat(string session, string role = "chief") =>
        Assert.True(ChiefSeat.Write(folder, new(ChiefSeat.Version, role, session, Started, "person", 7100, Started)));

    async Task Pass(ChiefWake wake, int by)
    {
        time.Advance(TimeSpan.FromMinutes(by));
        await wake.TickAsync();
    }

    void ReadAll() => sent.ForEach(s => read.Add(s.Request));

    [Fact]
    public async Task A_seated_chief_gets_a_wake_every_interval()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 14);
        Assert.Empty(sent);
        await Pass(wake, 1);
        var (to, _, text) = Assert.Single(sent);
        Assert.Equal(Chief, to);
        Assert.Equal("WAKE 15:15 PT (host chiefWake every 15 min): check releases, open PRs, reviewers, host health; update the owner.", text);
        Assert.Equal(["chief wake -> 8b2c3d4e"], log);
        ReadAll();
        await Pass(wake, 15);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task The_wake_follows_the_seat_to_a_new_chief()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 15);
        Seat(Next);
        await Pass(wake, 15);
        Assert.Equal([Chief, Next], sent.Select(s => s.To));
    }

    [Fact]
    public async Task No_wake_is_sent_when_no_chief_is_seated_or_it_is_not_live()
    {
        var wake = Wake();
        await Pass(wake, 15);
        Seat(Chief, role: "engineering-lead");
        await Pass(wake, 15);
        Seat(Chief);
        live.Remove(Chief);
        await Pass(wake, 15);
        File.WriteAllText(Path.Combine(folder, ChiefSeat.FileName), "{ not a seat");
        live.Add(Chief);
        await Pass(wake, 15);
        Assert.Empty(sent);
        Assert.Empty(log);
    }

    [Fact]
    public async Task An_unread_wake_is_not_queued_again()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 15);
        await Pass(wake, 15);
        Assert.Single(sent);
        // Left unread past one interval, a wake holds nothing back: a stuck receipt costs at most one wake.
        await Pass(wake, 15);
        Assert.Equal(2, sent.Count);
        ReadAll();
        await Pass(wake, 15);
        Assert.Equal(3, sent.Count);
        Assert.Equal(3, log.Count);
    }

    [Fact]
    public void A_settled_steer_wake_is_not_unread()
    {
        Assert.False(ChiefWake.HostMailPending(true, () => new(ReceiptState.ProviderAdmitted, false, Receipt.SteerSettled), () => null));
        Assert.False(ChiefWake.HostMailPending(true, () => new(ReceiptState.ProviderAdmitted, false, Receipt.RuntimeGone), () => null));
        Assert.False(ChiefWake.HostMailPending(true, () => null, () => null));
        Assert.True(ChiefWake.HostMailPending(true, () => new(ReceiptState.ProviderAdmitted), () => null));
        Assert.True(ChiefWake.HostMailPending(true, () => new(ReceiptState.Queued), () => null));
        Assert.Null(ChiefWake.HostMailPending(true, null, () => null));
        Assert.True(ChiefWake.HostMailPending(false, null, () => new(DeliveryOfferState.Queued)));
        Assert.False(ChiefWake.HostMailPending(false, null, () => new(DeliveryOfferState.Delivered)));
    }

    [Fact]
    public async Task A_wake_whose_state_cannot_be_told_does_not_stop_the_next()
    {
        Seat(Chief);
        var wake = Wake();
        wake.Pending = (_, _) => throw new IOException("the inbox is busy");
        await Pass(wake, 15);
        await Pass(wake, 15);
        wake.Pending = (_, _) => null;
        await Pass(wake, 15);
        Assert.Equal(3, sent.Count);
        Assert.Single(log, l => l.Contains("cannot be told", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_wake_is_off_unless_configured()
    {
        Assert.Equal(0, HostSettings.Parse("""{ "agents": { "enabled": true } }""", "config.json").Settings.Agents.ChiefWake);
        var set = HostSettings.Parse("""{ "agents": { "enabled": true, "chiefWake": 15 } }""", "config.json").Settings;
        Assert.Empty(set.AgentsProblems);
        Assert.Equal(15, set.Agents.ChiefWake);
        Assert.Empty(HostSettings.Parse("""{ "agents": { "enabled": true, "chiefWake": 0 } }""", "config.json").Settings.AgentsProblems);
        Seat(Chief);
        minutes = 0;
        var wake = Wake();
        await Pass(wake, 120);
        Assert.Empty(sent);
        var said = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.chiefWake", "15"], folder, said, TextWriter.Null));
        Assert.Contains("within a minute; no restart", said.ToString());
        Assert.Equal(15, HostSettings.Load(folder).Settings.Agents.ChiefWake);
    }

    [Fact]
    public async Task A_bad_chief_wake_turns_only_the_wake_off_and_is_said()
    {
        foreach (var bad in new[] { "4", "121", "\"15\"", "7.5" })
        {
            var s = HostSettings.Parse("{ \"agents\": { \"enabled\": true, \"chiefWake\": " + bad + " } }", "config.json").Settings;
            Assert.Empty(s.AgentsProblems);
            Assert.Empty(s.SectionProblems);
            Assert.True(s.Agents.Enabled && s.Agents.LaunchEnabled);
            Assert.Equal(0, s.Agents.ChiefWake);
            Assert.Contains("agents.chiefWake", s.Agents.ChiefWakeProblem);
        }
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "agents.chiefWake", "4"], folder, TextWriter.Null, TextWriter.Null));
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "version": 1, "agents": { "chiefWake": 4 } }""");
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.copilot", "false"], folder, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.Load(folder).Settings.Agents.HeadlessCopilot);
        Seat(Chief);
        var wake = Wake();
        wake.Problem = () => "agents.chiefWake is not 0 or a whole number from 5 to 120; the Chief wake is off";
        minutes = 0;
        await Pass(wake, 15);
        await Pass(wake, 15);
        Assert.Empty(sent);
        Assert.Single(log, l => l.Contains("agents.chiefWake", StringComparison.Ordinal));
    }

    // #10771: no wake held behind the Chief's quiet open turn makes it stuck-turn cancellable, however many are held (one left unread past
    // its interval and another sent, 15/30/45/55) and wherever the seat has gone since; ordinary mail held there still does.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task No_held_wake_makes_the_chiefs_quiet_open_turn_cancellable()
    {
        using var inbox = new HostInbox(Path.Combine(folder, "inbox"), () => "acct", () => time.GetUtcNow());
        var store = inbox.OrCreate()!;
        Assert.Null(store.SetOwner(Chief, AgentBridge.Inbox.Store.InputOwner.Legacy, AgentBridge.Inbox.Store.InputOwner.Inbox));
        using var delivery = new HostInboxDelivery(inbox, () => "acct", () => null, (_, _) => Task.FromResult(true), () => time.GetUtcNow(), log.Add);
        Task<AgentBridge.Protocol.ReplyResult> Mail(string from, string text) => delivery.ReplyAsync(new()
            { Id = Chief, Request = Guid.NewGuid().ToString(), Text = text, Sender = new AgentBridge.Protocol.DeliverySender(from) }, null, default);
        Seat(Chief);
        var wake = Wake();
        wake.Send = async (to, request, text) => (await delivery.ReplyAsync(new()
            { Id = to, Request = request.ToString(), Text = text, Sender = new AgentBridge.Protocol.DeliverySender(ChiefWake.Sender) }, null, default)).Outcome == AgentBridge.Protocol.AnswerOutcome.Queued;
        wake.Pending = (_, request) => ChiefWake.HostMailPending(true, () => store.Outcome(request)?.Receipt, () => null);
        var epoch = Guid.NewGuid();
        var since = time.GetUtcNow();
        var row = new AgentBridge.Protocol.Session
        {
            Id = Chief, Agent = AgentBridge.Protocol.AgentKind.Copilot, Status = AgentBridge.Protocol.SessionStatus.Idle, StatusSince = since, UpdatedAt = since, Activity = new(),
        };
        var cancels = 0;
        var stuck = new StuckTurnCancelService(() => [(row, true)], _ => true,
            (session, _) => new AgentBridge.Inbox.Keeper.KeeperTurn("t1", since, store.Waiting(session).Count, 0, epoch), () => true,
            (_, _, _, _, _) => { cancels++; return new AgentBridge.Protocol.ReplyResult(AgentBridge.Protocol.AnswerOutcome.Queued); }, time, log.Add)
        {
            HostWakesHeld = session => ChiefWake.WakesHeld(store, session),
        };
        await Pass(wake, 15);
        stuck.Pass();
        await Pass(wake, 15);
        await Pass(wake, 15);
        Assert.Equal(2, store.Waiting(Chief).Count);
        stuck.Pass();
        time.Advance(TimeSpan.FromMinutes(10));
        stuck.Pass();
        Seat(Next);
        await Pass(wake, 15);
        stuck.Pass();
        Assert.Equal(0, cancels);
        // A compaction alert is host mail too, but not a wake: it still counts.
        var alert = await Mail(ChiefWake.Sender, "agent-bridge-host: session x reached 15 compactions (the cap is 15); relaunch it.");
        Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Queued, 3), (alert.Outcome, store.Waiting(Chief).Count));
        // Its hold starts when it is held (a wake-only backlog is not watched).
        stuck.Pass();
        time.Advance(StuckTurnCancelService.Hold);
        stuck.Pass();
        Assert.Equal(1, cancels);
    }

    // #10771: a wake the keeper holds for good (or cannot run) is not behind the turn (KeeperDrain.Backlog), so it is not excluded either.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_wake_held_for_good_is_not_excluded_from_the_turns_backlog()
    {
        using var inbox = new HostInbox(Path.Combine(folder, "inbox"), () => "acct", () => time.GetUtcNow());
        var store = inbox.OrCreate()!;
        Assert.Null(store.SetOwner(Chief, AgentBridge.Inbox.Store.InputOwner.Legacy, AgentBridge.Inbox.Store.InputOwner.Inbox));
        using var delivery = new HostInboxDelivery(inbox, () => "acct", () => null, (_, _) => Task.FromResult(true), () => time.GetUtcNow(), log.Add);
        var request = Guid.NewGuid();
        await delivery.ReplyAsync(new() { Id = Chief, Request = request.ToString(), Text = ChiefWake.Text(time.GetUtcNow(), 15),
            Sender = new AgentBridge.Protocol.DeliverySender(ChiefWake.Sender) }, null, default);
        Assert.Equal(1, ChiefWake.WakesHeld(store, Chief));
        var (receipt, revision, _) = store.Outcome(request)!.Value;
        Assert.Null(store.Transition(request, revision, receipt with { Reason = AgentBridge.Inbox.Host.InboxHost.Held + "revision-limit" }));
        Assert.Equal(0, ChiefWake.WakesHeld(store, Chief));
    }
}