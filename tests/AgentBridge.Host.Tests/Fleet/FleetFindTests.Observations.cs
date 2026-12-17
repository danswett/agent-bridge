using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class FleetFindTests
{
    [WindowsFact("FleetList agent credentials use Windows process attribution")]
    public async Task Field_observations_follow_name_disclosure_and_live_role_gates()
    {
        foreach (var (content, online) in new[] { (true, true), (false, true), (true, false), (false, false) })
        {
            var row = new FleetSession(Node, "Builder", "idle", Started, SessionRole: "builder", DisplayRole: "builder",
                FieldObservedAt: new(Started, Started.AddSeconds(1), Started.AddSeconds(2), Started.AddSeconds(3)));
            var op = Op(new FleetMachine("machine1", online, [row]));
            var result = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead),
                Body(new { include = content ? "content" : "metadata" })), ProtocolJson.Options);
            var fields = result.GetProperty("sessions")[0].GetProperty("fieldObservedAt");
            Assert.True(fields.TryGetProperty("state", out _));
            Assert.Equal(content, fields.TryGetProperty("name", out _));
            Assert.Equal(online, fields.TryGetProperty("sessionRole", out _));
            Assert.Equal(online, fields.TryGetProperty("displayRole", out _));
        }
    }
}
