using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // #5802 (#804 slice 2): a refused Claude or Codex reply shows a person the box, as Copilot's does; it is never clearable, since only
    // Copilot's box is cleared. An agent or an unclassified sender gets no input.
    [Theory]
    [InlineData(ClaudeId, true)]
    [InlineData(ClaudeId, false)]
    [InlineData(CodexId, true)]
    [InlineData(CodexId, false)]
    public async Task A_refused_Claude_or_Codex_reply_shows_a_person_the_box_and_never_offers_clear(string id, bool person)
    {
        console.Rows = id == ClaudeId ? ClaudeIdle("half a thought") : CodexIdle("half a thought");
        var request = new ReplyRequest
        {
            Id = id, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireEmptyBox = true, StillCurrent = () => true,
            IntentSource = () => person ? ReplyIntent.Steer : ReplyIntent.Unknown,
        };

        var result = await (replier ??= Replier()).ReplyAsync(request, Peer);

        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Occupied), (result.Outcome, result.Refusal));
        Assert.Equal(person ? ("half a thought", ComposerInput.From("half a thought").Digest, false) : default((string, string, bool)?),
            result.Input is { } input ? (input.Text, input.Digest, input.Clearable) : null);
        Assert.Empty(console.Plans);
    }
}
