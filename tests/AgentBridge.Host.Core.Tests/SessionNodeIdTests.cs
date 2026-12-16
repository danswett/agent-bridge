using AgentBridge.Host.Core;
using Xunit;

public class SessionNodeIdTests
{
    [Theory]
    [InlineData("A92902D6-A52B-4A20-9999-000000000000", "agent_bridge_a92902d6a52b4a20")]
    [InlineData("abc", "agent_bridge_abc")]
    [InlineData("é1_z", "agent_bridge_1z")]
    [InlineData("\u212A1z", "agent_bridge_k1z")]
    [InlineData("---", "agent_bridge_cb3f91d54eee")]
    [InlineData("", "agent_bridge_e3b0c44298fc")]
    public void A_session_keeps_the_node_id_it_was_published_under(string sessionId, string node) =>
        Assert.Equal(node, SessionNodeId.For(sessionId));
}
