using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// #1003 C1: a Claude permission prompt the host holds is listed as the session's approval while it waits, never over a question Claude asks itself,
// and the answer service never types into it (Home Assistant answers through it directly).
public sealed partial class AgentAnswerFlowTests
{
    [Fact]
    public async Task A_held_Claude_approval_is_listed_while_it_waits_and_the_answer_service_never_types_it()
    {
        var approvals = new ClaudeApprovalQuestions(new ClaudeApprovalBroker()) { Changed = id => _ = source.HeldApprovalChangedAsync(id) };
        source.HeldApproval = approvals.For;
        var wait = approvals.Register(ClaudeId, "r-1", "Bash: git push", [])!;
        var held = approvals.For(ClaudeId)!;

        // Claude's own question is shown while it is asked.
        await source.HeldApprovalChangedAsync(ClaudeId);
        Assert.Equal("toolu_1", source.Get(ClaudeId)!.Question!.Id);

        Fixture.Append(claude, Recorded());
        await source.RefreshAsync();
        var shown = source.Get(ClaudeId)!;
        Assert.Equal((held.Id, SessionStatus.Waiting), (shown.Question?.Id, shown.Status));

        var result = await Answerer().AnswerAsync(Request(ClaudeId, held.Id, new { decision = "approve" }));
        Assert.Equal((AnswerOutcome.Refused, AnswerService.AnswerRequiresPerson), (result.Outcome, result.Reason));
        Assert.Empty(injector.Plans);
        Assert.False(wait.IsCompleted);

        approvals.Withdraw(ClaudeId);
        Assert.Null(await wait);
        await HostWait.UntilAsync(() => source.Get(ClaudeId)!.Question is null, "the settled prompt to leave the listing");
    }
}
