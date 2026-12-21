using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8527): a stopped lane handoff takes back out only the words its sends provably wrote. A box
    // holding exactly those is cleared (Ctrl+E Ctrl+U) and reported cleared; one character more is not the host's, so the box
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

    // #8623: the occupied mark of a stopped Codex handoff outlives a host restart for the same process (id and start time),
    // so the restarted host still refuses to type on the end of the words it could not take out; a mark kept for an
    // earlier process that had the same id is dropped, not obeyed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_handoffs_occupied_mark_outlives_a_host_restart_for_the_same_process_only(bool sameProcess)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var marks = new MemoryMarks();
        if (sameProcess)
        {
            var frame = "journal envelope q1 " + new string('x', 110);
            var typed = "";
            console.OnInject = plan => { typed += Typed(plan); console.Rows = CodexIdle(typed[..^10]); };
            var before = Replier();
            before.UseMarks(marks);
            Assert.Equal(AnswerOutcome.Unconfirmed, (await HandOffAsync(before, CodexId, frame)).Outcome);
            Assert.Single(marks.Kept.Values);
        }
        else
        {
            marks.Save(new FragmentMark(CodexId, 400, Fixture.T0.AddHours(-3)));
        }
        console.OnInject = null;
        var plans = console.Plans.Count;
        var restarted = Replier();
        restarted.UseMarks(marks);
        var next = await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        if (sameProcess)
        {
            Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
            Assert.Equal(plans, console.Plans.Count);
            Assert.Single(marks.Kept.Values);
        }
        else
        {
            Assert.NotEqual(ReplyRefusal.Occupied, next.Refusal);
            Assert.Empty(marks.Kept);
        }
    }

    sealed class MemoryMarks : IFragmentMarks
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, FragmentMark> Kept = new(StringComparer.Ordinal);
        public void Save(FragmentMark mark) => Kept[mark.Session] = mark;
        public void Drop(string session) => Kept.TryRemove(session, out _);
        public IReadOnlyList<FragmentMark> All() => [.. Kept.Values];
    }
}