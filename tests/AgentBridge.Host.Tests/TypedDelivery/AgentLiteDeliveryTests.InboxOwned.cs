using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// r-l staging: mail to an inbox-owned session is one inbox append. It never enters the typed lane, rings its doorbell or reads its screen;
// a session the gate does not name keeps the lane exactly as before.
public sealed partial class AgentLiteDeliveryTests
{
    sealed class InboxOwned(params string[] ids) : IInputOwnership { public bool InboxOwns(string sessionId) => ids.Contains(sessionId); }

    static LiteDeliver InboxDeliver(Fixture f, List<(ReplyRequest Mail, string? Peer)> routed, AnswerOutcome says = AnswerOutcome.Delivered,
        LaneComposition? lane = null, Func<bool>? fence = null, string owned = Target) =>
        new([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => fence ?? (() => true), () => f.Account)
        {
            Composition = lane, InputOwnership = new InboxOwned(owned),
            InboxReply = (mail, peer, _) => { routed.Add((mail, peer)); return Task.FromResult(new ReplyResult(says, "why")); },
        };

    [Theory]
    [InlineData(AnswerOutcome.Delivered, LiteKind.Delivered)]
    [InlineData(AnswerOutcome.Queued, LiteKind.Queued)]
    [InlineData(AnswerOutcome.Busy, LiteKind.Pending)]
    [InlineData(AnswerOutcome.Unconfirmed, LiteKind.Unconfirmed)]
    [InlineData(AnswerOutcome.Refused, LiteKind.Refused)]
    public async Task Mail_to_an_inbox_owned_session_is_one_inbox_append_and_never_typed_or_read(AnswerOutcome inboxSays, LiteKind senderHears)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var reads = 0; f.OnReadScreen = () => reads++;
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, inboxSays, lane);

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.Equal(senderHears, result.Outcome);
        Assert.Equal(inboxSays == AnswerOutcome.Queued, result.Durable);
        var (mail, peer) = Assert.Single(routed);
        Assert.Equal((Target, Req), (mail.Id, mail.Request));
        Assert.Contains("hello", mail.Text);
        Assert.NotNull(mail.Sender);
        Assert.NotNull(peer);
        Assert.Empty(f.Typed);
        Assert.Equal(0, reads);

        // A duplicate arrives as a replay query: it re-drives the same request, which the inbox dedups, with the same sender-set fields.
        await ((ILiteReplayQuery)deliver).QueryAsync(Envelope("hello"), "hello", default);
        Assert.Equal(2, routed.Count);
        Assert.Equal((mail.Id, mail.Request, mail.Text, mail.Sender, peer), (routed[1].Mail.Id, routed[1].Mail.Request, routed[1].Mail.Text, routed[1].Mail.Sender, routed[1].Peer));
        Assert.Empty(f.Typed);
    }

    [Theory]
    [InlineData("fence")]
    [InlineData("account")]
    public async Task Inbox_mail_whose_authority_lapses_before_the_inbox_takes_it_is_refused(string lapse)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var allowed = true;
        var deliver = InboxDeliver(f, routed, fence: () => allowed);
        if (lapse == "fence") { allowed = false; } else { f.Account = "another"; }

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.Equal(LiteKind.Refused, result.Outcome ?? LiteKind.Refused);
        Assert.False(result.Typed);
        Assert.Empty(routed);
        Assert.Empty(f.Typed);
    }

    [Fact]
    public async Task A_session_the_gate_does_not_name_keeps_the_typed_path()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, owned: "someone-else");

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.Empty(routed);
        Assert.True(result.Typed);
        Assert.Single(f.Typed);
    }
}
