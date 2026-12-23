using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Protocol;
using Xunit;

// FABLE-TURNS-REVIEW step 7, host half: turn.cancel cancels the open turn a session's keeper last reported, fenced on that turn and runtime
// epoch, for the person or a lead only, and never the caller's own turn.
public sealed class TurnCancelOpTests
{
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    readonly Guid launch = Guid.NewGuid(), epoch = Guid.NewGuid();
    readonly DateTimeOffset now = DateTimeOffset.Parse("2026-12-16T18:05:00Z");
    readonly List<(string Session, Guid Key, string Turn, Guid Epoch, Origin Origin)> cancels = [];

    (TurnCancelOp Op, KeeperChannels Turns, KeeperChannelsTests.Chan Keeper) Op()
    {
        var turns = new KeeperChannels(s => s == Session ? launch : null);
        var keeper = new KeeperChannelsTests.Chan();
        turns.Registered(launch, keeper);
        return (new(turns, (s, k, t, e, o) => { cancels.Add((s, k, t, e, o)); return new(AnswerOutcome.Queued, "inbox:cancel-requested"); }), turns, keeper);
    }

    static JsonElement Data(string request, string session) => JsonSerializer.SerializeToElement(new { request, session });

    [Fact]
    public void The_reported_turn_is_cancelled_as_its_caller_and_nothing_else_is()
    {
        var (op, turns, keeper) = Op();
        var key = Guid.NewGuid();
        Assert.Equal(new ReplyResult(AnswerOutcome.Stale, "no-open-turn"), op.Handle(null, Data(key.ToString("D"), Session), now));
        turns.Report(keeper, KeeperChannelsTests.Turn(launch, "acp-turn-1"), now);
        Assert.Equal(new ReplyResult(AnswerOutcome.Stale, "no-open-turn"), op.Handle(null, Data(key.ToString("D"), Session), now));
        turns.Report(keeper, KeeperChannelsTests.Turn(launch, "acp-turn-1", epoch: epoch.ToString("D")), now);

        Assert.Equal(AnswerOutcome.Refused, op.Handle(Session, Data(key.ToString("D"), Session), now).Outcome);
        Assert.Equal(AnswerOutcome.Refused, op.Handle(null, Data("not-a-uuid", Session), now).Outcome);
        Assert.Equal(AnswerOutcome.Refused, op.Handle(null, JsonSerializer.SerializeToElement(new { request = key.ToString("D"), session = Session, turn = "x" }), now).Outcome);
        Assert.Empty(cancels);

        Assert.Equal(AnswerOutcome.Queued, op.Handle(null, Data(key.ToString("D"), Session), now).Outcome);
        Assert.Equal(AnswerOutcome.Queued, op.Handle("chief-session", Data(key.ToString("D"), Session), now).Outcome);
        Assert.Equal([(Session, key, "acp-turn-1", epoch, new Origin(OriginKind.Person, "local", null)),
            (Session, key, "acp-turn-1", epoch, new Origin(OriginKind.Agent, "local", "chief-session"))], cancels);
    }

    // A retry of a request key is answered by the first cancel's retained outcome (HostInboxDelivery.CancelRetry), so it reports that first
    // receipt even once the turn ended or a newer one opened; a key that is not such a retry is fenced on the current turn as usual.
    [Fact]
    public void A_retry_goes_to_the_first_cancels_turn_after_that_turn_ended()
    {
        var (key, other) = (Guid.NewGuid(), Guid.NewGuid());
        var person = new Origin(OriginKind.Person, "local", null);
        var asked = new List<(Guid, string, Origin)>();
        var turns = new KeeperChannels(s => s == Session ? launch : null);
        var op = new TurnCancelOp(turns, (s, k, t, e, o) => { cancels.Add((s, k, t, e, o)); return new(AnswerOutcome.Queued); },
            (k, s, o) => { asked.Add((k, s, o)); return k == key ? new(AnswerOutcome.Delivered) : null; });
        Assert.Equal(AnswerOutcome.Delivered, op.Handle(null, Data(key.ToString("D"), Session), now).Outcome);
        Assert.Equal(new ReplyResult(AnswerOutcome.Stale, "no-open-turn"), op.Handle(null, Data(other.ToString("D"), Session), now));
        Assert.Empty(cancels);
        Assert.Equal([(key, Session, person), (other, Session, person)], asked);
    }

    // Through the local API: the person's app reaches it; an agent without a lead session's credential, the CLI or a script never does.
    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.HostCli)]
    [InlineData(CallerKind.Other)]
    public async Task Only_the_app_or_a_lead_reaches_it(CallerKind kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (op, _, _) = Op();
        var data = Data(Guid.NewGuid().ToString("D"), Session);
        var refused = LocalApi.Handler(null!, null!, new FixedCallerGuard(new(kind, "fixture")), turnCancel: op);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => refused(new KeeperChannelsTests.Chan(), TurnCancelOp.Op, data));
        Assert.Contains("for the person or a lead", error.Message);

        var app = LocalApi.Handler(null!, null!, new FixedCallerGuard(new(CallerKind.App, "person")), turnCancel: op);
        Assert.Equal(new ReplyResult(AnswerOutcome.Stale, "no-open-turn"), await app(new KeeperChannelsTests.Chan(), TurnCancelOp.Op, data));
        Assert.Empty(cancels);
    }
}
