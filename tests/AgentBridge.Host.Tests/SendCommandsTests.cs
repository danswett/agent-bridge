using AgentBridge.Host;
using Xunit;

public sealed class SendCommandsTests
{
    static readonly string[] Send = ["send", "--machine", new string('a', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello"];

    [Fact]
    public void Urgent_CLI_carries_the_exact_reason_and_plain_send_stays_normal()
    {
        Assert.Equal("normal", SendCommands.Parse(Send).Input.Priority);
        var parsed = SendCommands.Parse([.. Send, "--urgent", "--reason", "stop stale work", "--profile", "receiver"]);
        Assert.Equal(("receiver", "urgent", "stop stale work"), (parsed.Profile, parsed.Input.Priority, parsed.Input.Reason));
    }

    [Theory]
    [InlineData("--urgent")]
    [InlineData("--reason", "no urgent flag")]
    [InlineData("--urgent", "--reason", " ")]
    [InlineData("--urgent", "--urgent")]
    public void Invalid_urgent_flags_fail_before_opening_a_pipe(params string[] flags) =>
        Assert.Throws<ArgumentException>(() => SendCommands.Parse([.. Send, .. flags]));
}
