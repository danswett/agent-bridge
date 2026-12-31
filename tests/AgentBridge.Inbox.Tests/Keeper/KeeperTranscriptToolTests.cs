using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Protocol;
using Xunit;

// #10499: a headless tool call's ACP title is the whole command, which filled a phone's screen as the tool's name. The name is now its
// kind, the one line is the agent's description (never the command), and the title is kept whole enough to read in `detail`.
public sealed class KeeperTranscriptToolTests : IDisposable
{
    readonly string folder = Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(20000);

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    ToolCall Recorded(params object[] updates)
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "go");
        foreach (var u in updates) { kept.Apply(JsonSerializer.SerializeToElement(u)); }
        kept.End("sess_1");
        kept.Flush();
        return Assert.Single(Assert.Single(KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!).Parts).Tool!;
    }

    const string Command = "gh api graphql -f query='query { repository(owner:\"o\", name:\"r\") {\n  pullRequests(first: 50) { nodes { number title } } } }'";

    // S58's ruling B on #10512: no command text in history, so the title (the command) is kept nowhere in the call.
    static void NoCommand(ToolCall tool) => Assert.DoesNotContain("graphql", JsonSerializer.Serialize(tool), StringComparison.Ordinal);

    [Fact]
    public void A_tool_call_is_named_by_its_kind_with_the_agents_description_as_its_line_and_never_its_command()
    {
        var tool = Recorded(
            new { sessionUpdate = "tool_call", toolCallId = "t1", title = Command, kind = "execute", status = "pending", rawInput = new { command = Command, description = "List open PRs" } },
            new { sessionUpdate = "tool_call_update", toolCallId = "t1", status = "completed" });
        Assert.Equal(("execute", "List open PRs", ToolStatus.Done), (tool.Name, tool.Summary, tool.Status));
        NoCommand(tool);
    }

    [Fact]
    public void A_tool_call_without_a_description_has_no_line_of_its_own_so_its_command_is_never_shown()
    {
        var tool = Recorded(new { sessionUpdate = "tool_call", toolCallId = "t1", title = Command, kind = "execute", status = "completed", rawInput = new { command = Command } });
        Assert.Equal(("execute", null), (tool.Name, tool.Summary));
        NoCommand(tool);
    }

    [Fact]
    public void A_long_description_is_one_line_within_the_summary_limit()
    {
        var tool = Recorded(new { sessionUpdate = "tool_call", toolCallId = "t1", title = new string('x', 5000), status = "completed", rawInput = new { description = "first\n" + new string('é', 300) } });
        Assert.Equal("tool", tool.Name);
        Assert.StartsWith("first ", tool.Summary);
        Assert.InRange(Encoding.UTF8.GetByteCount(tool.Summary!), 1, Limits.ToolSummary);
    }
}
