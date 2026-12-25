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

    // #9003: a written chunk holding a dialog phrase ("Enter to confirm") is still the host's own words: the box is read
    // against what the sends provably wrote, not the whole plan, so it is taken out and offered again. A box holding the
    // phrase but not exactly those words is never pressed on, nor is one that showed the whole plan, more than was
    // written, and is put back to the written start before the resume (#9061 review zjFn), nor one that showed the written
    // start and one character more and is put back the same way (#9061 review t__).
    [Theory]
    [InlineData("own")]
    [InlineData("foreign")]
    [InlineData("whole-plan")]
    [InlineData("foreign-restored")]
    public async Task A_stopped_Claude_handoff_whose_written_chunk_holds_a_dialog_phrase_is_withdrawn_and_offered_again(string box)
    {
        var foreign = box != "own";
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 Enter to confirm " + new string('x', 110);
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Typed(plan) == "\u0005\u0015") { console.Rows = ClaudeIdle(); return; }
            if (++injects == 1) { console.Rows = ClaudeIdle(frame[..100]); }
            else if (box is "foreign" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100] + "Z"); }
            else if (box == "whole-plan") { console.Rows = ClaudeIdle(frame); }
        };
        console.Result = plan => injects < 2 || Typed(plan) == "\u0005\u0015" ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 0, SubmitWritten = false, EnterWritten = false };

        var result = await HandOffAsync(Replier(), ClaudeId, frame);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (foreign)
        {
            Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
            if (box is "whole-plan" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100]); }
            var resumed = await result.ResumeHandoff!();
            Assert.NotEqual(ReplyResult.ResumeCleared, resumed);
            if (box == "foreign-restored") { Assert.Equal("foreign-draft", resumed); }
            Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
            return;
        }
        Assert.Equal("\u0005\u0015", Typed(console.Plans[^1].Plan));
        Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8624: the transcript moves while the take-back press's worker attaches, after its Proceed and before its keys. The
    // press's own fence stops the keys, and the handoff is settled as met by a moved transcript: no take-back is offered again.
    [Fact]
    public async Task A_stopped_lane_handoff_whose_transcript_moves_while_its_press_attaches_is_not_offered_again()
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan =>
        {
            if (Typed(plan) == "\u0005\u0015") { typed = ""; console.Rows = ClaudeIdle(); return; }
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed[..^10]);
            console.Attached = () => { console.Attached = null; Fixture.Append(claude, ClaudePrompt("something else")); };
        };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Null(result.ResumeHandoff);
        Assert.Contains(logged, l => l.Contains("withdraw transcript-advanced", StringComparison.Ordinal));
    }

    // #8504 (c), CCR r4987534367: Codex shows a pasted burst only after buffering it, two to four seconds on (docs/host-replies.md),
    // so its box reading empty just after the stop is not yet proof: the paste that then shows stays marked, and no reply joins it.
    [Fact]
    public async Task A_stopped_Codex_lane_handoff_waits_out_paste_buffering_before_believing_an_empty_box()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        long? injected = null;
        console.OnInject = _ => injected ??= clock.GetTimestamp();
        console.AfterRead = _ =>
        {
            if (injected is { } at && clock.GetElapsedTime(at) > TimeSpan.FromSeconds(1)) { console.Rows = CodexIdle(frame[..100]); }
        };
        var service = Replier();
        var result = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw composer-unverified", StringComparison.Ordinal));
        console.AfterRead = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Single(console.Plans);
    }
}
