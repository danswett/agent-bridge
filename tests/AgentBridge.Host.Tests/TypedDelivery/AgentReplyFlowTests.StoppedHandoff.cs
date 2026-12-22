using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8527): a stopped lane handoff takes back out only the words its sends provably wrote. A box
    // holding exactly those is cleared (Ctrl+U to the proved cursor, then Ctrl+E) and reported cleared; one character more is not the host's, so the box
    // is never pressed on, the handoff is parked as a foreign draft, and the next reply finds the box occupied.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contract_a_stopped_lane_handoff_withdraws_only_its_own_written_words(bool foreign)
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { console.Rows = ClaudeCleared(); return; }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : foreign ? 106 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (!foreign)
        {
            AssertWithdrew();
            Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
            return;
        }
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }
}