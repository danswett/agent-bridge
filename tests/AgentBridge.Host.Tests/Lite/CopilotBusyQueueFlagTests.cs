using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

// agentMessaging.copilotBusyQueue (docs/design/busy-session-delivery.md, #6154): default off.
public sealed class CopilotBusyQueueFlagTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "copilot-busy-flag-" + Guid.NewGuid().ToString("N"));
    public CopilotBusyQueueFlagTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    static (bool On, IReadOnlyList<string> Problems) Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var (settings, problems) = AgentMessagingSettings.Read(doc.RootElement);
        return (settings.CopilotBusyQueue, problems);
    }

    [Fact]
    public void It_is_on_only_with_an_own_account_remote_and_a_true_value_and_odd_values_are_reported()
    {
        Assert.False(AgentMessagingSettings.Read(null).Settings.CopilotBusyQueue);
        Assert.False(Read("""{"remote":"own-account"}""").On);
        Assert.True(Read("""{"remote":"own-account","copilotBusyQueue":true}""").On);
        Assert.False(Read("""{"copilotBusyQueue":true}""").On);
        Assert.False(Read("""{"remote":"off","copilotBusyQueue":true}""").On);
        var odd = Read("""{"remote":"own-account","copilotBusyQueue":"yes"}""");
        Assert.False(odd.On);
        Assert.Contains(odd.Problems, p => p.Contains("copilotBusyQueue"));
    }

    [Fact]
    public void A_person_can_set_it_with_config_and_a_kill_or_unreadable_file_leaves_it_off()
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "own-account"], root, TextWriter.Null, TextWriter.Null));
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.copilotBusyQueue", "true"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgentMessaging(root).CopilotBusyQueue);
        new LiteKill(root).Kill();
        Assert.False(HostSettings.CurrentAgentMessaging(root).CopilotBusyQueue);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), "{ not json");
        Assert.False(HostSettings.CurrentAgentMessaging(root).CopilotBusyQueue);
    }
}
