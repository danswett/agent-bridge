using AgentBridge.Protocol;
using Xunit;
using static ReplyPatienceTests;

public sealed class TypedDeliveryReplyPatienceTests
{
    [Fact]
    public async Task A_briefly_hintless_footer_waits_without_keys_then_delivers_once()
    {
        await using var h = await Harness.Create();
        h.HintlessReads = 3;
        var reply = h.Reply();
        for (var i = 0; i < 3; i++)
        {
            await h.Clock.NextTimer();
            Assert.Empty(h.Console.Recorded);
            Assert.Empty(h.Plans);
            h.Clock.Advance(Poll);
        }

        Assert.Equal(AnswerOutcome.Delivered, (await reply.WaitAsync(Watchdog)).Outcome);
        Assert.Equal("go on", Assert.Single(h.Console.Recorded));
        Assert.Single(h.Plans);
    }
}
