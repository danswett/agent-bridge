namespace AgentBridge.Hooks;

// The Claude Code permission prompt answered from a device (#1003, docs/design/claude-approval-channel.md): the hook asks the host over its own pipe
// (ClaudeApprovalClient). The earlier decision-file contract is retired: a file any process of the user can write never drives an answer.
public static class ClaudeApproval
{
    // What the hook waits for a decision, and the timeout Claude is given for it: the wait is the shorter, so the hook ends itself with no output.
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(100);
    public static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(120);
}