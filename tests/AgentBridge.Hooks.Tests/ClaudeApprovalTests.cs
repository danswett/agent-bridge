using AgentBridge.Hooks;
using Xunit;

public sealed class ClaudeApprovalTests
{
    [Fact]
    public void The_hooks_wait_is_shorter_than_the_timeout_claude_is_given_so_the_hook_ends_itself() =>
        Assert.True(ClaudeApproval.Wait < ClaudeApproval.HookTimeout);
}
