using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8808): a Codex lane handoff is pressed on only when its box reads back as its own words with
    // nothing more than ASCII padding. A trailing non-breaking space or tab is not the host's, so the handoff stops on the
    // exact check before any Enter; plain padding spaces still read back as the words.
    [Theory]
    [InlineData("  ", false)]
    [InlineData("\u00A0", true)]
    [InlineData("\t", true)]
    public async Task Contract_a_Codex_lane_handoff_submits_only_over_padding_spaces(string trailing, bool stops)
    {
        console.Rows = CodexIdle();
        const string frame = "journal envelope q1 hello";
        console.OnInject = plan => { if (Typed(plan).Length > 0) { console.Rows = CodexIdle(Typed(plan) + trailing); } };
        await HandOffAsync(Replier(), CodexId, frame);
        Assert.Equal(stops, logged.Any(l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("check=exact", StringComparison.Ordinal)));
        Assert.Equal(!stops, console.Plans.SelectMany(p => p.Plan.Sends).Any(s => s.Submit != SubmitKey.None));
    }
}
