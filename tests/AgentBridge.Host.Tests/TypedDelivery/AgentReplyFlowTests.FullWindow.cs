using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Claude P0: on a full window Claude 2.1.334 grows its box upward as the words wrap, its bottom rule fixed, so every
    // chunk must still go; a box whose bottom rule moved too is not the box the last chunk went into, so nothing more goes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Claude_lane_handoff_on_a_full_window_types_every_chunk_as_the_box_grows_upward(bool moved)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        List<string> Full(string typed)
        {
            List<string> lines = typed.Length == 0 ? [">"] : [.. typed.Chunk(Rule.Length - 4).Select((c, i) => (i == 0 ? "> " : "  ") + new string(c))];
            List<string> box = [Rule, .. lines, Rule, "  ⏵⏵ auto mode on (shift+tab to cycle)"];
            List<string> above = ["> plan it", "", "● Planned.", ""];
            return [.. above.Skip(above.Count - (8 - box.Count)), .. box];
        }
        console.Rows = Full("");
        var typed = "";
        var frame = "journal envelope q1" + new string('x', 110);
        console.OnInject = plan =>
        {
            // #8504: the stopped handoff takes its words back out.
            if (Typed(plan) == "\u0005\u0015") { typed = ""; console.Rows = Full(""); return; }
            typed += Typed(plan);
            var rows = Full(typed);
            // The whole box drawn a row higher, a row under its footer: its bottom rule is no longer where it was.
            if (moved && typed.Length < frame.Length) { rows = [.. rows.Skip(1), ""]; }
            console.Rows = rows;
            if (plan.Sends.Any(s => s.Submit != SubmitKey.None)) { Fixture.Append(claude, ClaudePrompt(frame)); }
        };
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);
        Assert.Equal(moved ? AnswerOutcome.Unconfirmed : AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(moved ? 2 : 3, console.Plans.Count);
        Assert.Equal(moved ? "" : frame, typed);
    }

    // #8624: the transcript moving while the injector attaches for the take-back press (after Proceed, before Final) stops it too.
    [Fact]
    public async Task A_stopped_lane_handoff_presses_nothing_once_the_transcript_moves_during_attach()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        var typed = "";
        console.OnInject = plan =>
        {
            if (Typed(plan) == "\u0005\u0015") { console.Rows = ClaudeIdle(); return; }
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed[..^10]);
            console.Attached = () => { console.Attached = null; Fixture.Append(claude, ClaudePrompt(frame[..20])); };
        };
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
        Assert.True(result.ResumeHandoff is null || await result.ResumeHandoff() != ReplyResult.ResumeCleared);
    }
}
