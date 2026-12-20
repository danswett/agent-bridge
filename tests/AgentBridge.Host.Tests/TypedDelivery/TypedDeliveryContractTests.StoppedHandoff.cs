using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8527): a stopped lane handoff takes back out only the words its sends provably wrote. A box
    // holding exactly those is cleared (Ctrl+E Ctrl+U) and reported cleared; one character more is not the host's, so the box
    // is never pressed on, the handoff is parked as a foreign draft, and the next reply finds the box occupied.
    // The body runs on AgentReplyFlowTests' fixture as a TypedDeliveryContractTests case, so the ring's filter, the
    // never-retried contract and the runtime-skip scan all take it (#9007).
    internal async Task StoppedHandoffWithdrawsOnlyItsOwnWordsAsync(bool foreign)
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Typed(plan) == "\u0005\u0015") { console.Rows = ClaudeIdle(); return; }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : foreign ? 106 : 105)]);
        };
        console.Result = plan => injects < 2 || Typed(plan) == "\u0005\u0015" ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (!foreign)
        {
            Assert.Equal("\u0005\u0015", Typed(console.Plans[^1].Plan));
            Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
            return;
        }
        Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }

    // A case on this fixture, set up and torn down as xUnit does for one of its own.
    internal static async Task RunAsync(Func<AgentReplyFlowTests, Task> test)
    {
        var flow = new AgentReplyFlowTests();
        await flow.InitializeAsync();
        try { await test(flow); }
        finally { await flow.DisposeAsync(); }
    }
}

public sealed partial class TypedDeliveryContractTests
{
    [Theory, InlineData(false), InlineData(true)]
    public Task Contract_a_stopped_lane_handoff_withdraws_only_its_own_written_words(bool foreign) =>
        AgentReplyFlowTests.RunAsync(t => t.StoppedHandoffWithdrawsOnlyItsOwnWordsAsync(foreign));
}
