using AgentBridge.Host;
using Xunit;

// Settings a person may have meant as a refusal must not be read as permission: a long exclude list keeps every name,
// and an agentMessaging key or section this host does not know turns messaging off and is said (docs/host-config.md).
public sealed class ConfigOddInputTests
{
    static HostSettings Parse(string json) => HostSettings.Parse(json, "config.json").Settings;

    [Theory]
    [InlineData("sessions")]
    [InlineData("workspaces")]
    public void An_exclude_list_longer_than_64_names_keeps_every_name(string list)
    {
        // The sessions list takes session ids only.
        var names = Enumerable.Range(1, 130).Select(i => list == "sessions" ? $"00000000-0000-0000-0000-{i:d12}" : $"name-{i}").ToArray();
        var s = Parse("{\"agents\":{\"inbound\":{\"exclude\":{\"" + list + "\":[\"" + string.Join("\",\"", names) + "\"]}}}}");
        Assert.Equal(names, list == "sessions" ? s.Agents.ExcludedSessions : s.Agents.ExcludedWorkspaces);
        Assert.Empty(s.AgentsProblems);
    }

    [Theory]
    [InlineData("""["SG Lead"]""")]
    [InlineData("""["11111111-2222-3333-4444-555555555555","SG Lead"]""")]
    [InlineData("""["agent_bridge_1111111122223333"]""")]
    [InlineData("""["1111111122223333"]""")]
    [InlineData("""["11111111222233334444555555555555"]""")]
    [InlineData("""["{11111111-2222-3333-4444-555555555555}"]""")]
    [InlineData("""["AAAAAAAA-2222-3333-4444-555555555555"]""")]
    [InlineData("""[" 11111111-2222-3333-4444-555555555555"]""")]
    [InlineData("""["11111111-2222-3333-4444-555555555555",7]""")]
    [InlineData("""[""]""")]
    [InlineData("\"11111111-2222-3333-4444-555555555555\"")]
    [InlineData("null")]
    public void An_exclude_sessions_entry_that_is_not_a_session_id_denies_the_whole_policy(string sessions)
    {
        var s = Parse("{\"agents\":{\"enabled\":true,\"inbound\":{\"exclude\":{\"sessions\":" + sessions + "}}}}");
        Assert.Equal(AgentPolicy.Off, s.Agents);
        Assert.Contains(s.AgentsProblems, p => p.StartsWith("agents.inbound.exclude.sessions holds session ids only", StringComparison.Ordinal));
        Assert.Contains(s.AgentsProblems, p => p.Contains("the agents policy is off until this is fixed"));
        // The entry is not repeated into the log: it may be anything.
        Assert.DoesNotContain(s.AgentsProblems, p => p.Contains("SG Lead") || p.Contains("5555"));
    }

    [Theory]
    [InlineData("""{"enabled":false}""", "enabled")]
    [InlineData("""{"Remote":"off"}""", "Remote")]
    [InlineData("""{"remot":"off"}""", "remot")]
    [InlineData("""{"remote":"own-account","enabled":false}""", "enabled")]
    [InlineData("""{"scope":"same-person","scop":"off"}""", "scop")]
    [InlineData("""{"remote":"own-account","allowAllTargets":true,"allowAllLaunchedTargets":true,"laneDelivery":true,"claudeBusyQueue":true,"allowAllTargetSessions":["s"],"extra":1}""", "extra")]
    [InlineData("""{"other":null}""", "other")]
    public void An_unknown_agentMessaging_key_turns_messaging_off_and_is_said(string section, string key)
    {
        var s = Parse("{\"agentMessaging\":" + section + "}");
        AssertOff(s);
        Assert.Contains(s.SectionProblems, p => p.StartsWith($"agentMessaging.{key} is not a setting", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AgentMessaging")]
    [InlineData("agentmessaging")]
    [InlineData("agent_messaging")]
    [InlineData("agent-messaging ")]
    [InlineData("agentMesaging")]
    [InlineData("agentMassaging")]
    [InlineData("agentMesagin")]
    [InlineData("agentMessage")]
    [InlineData("messaging")]
    public void A_misspelt_agentMessaging_section_turns_messaging_off_and_is_said(string name)
    {
        foreach (var json in new[]
        {
            "{\"" + name + "\":{\"remote\":\"off\"}}",
            // Beside the real section too, in either order: which of the two was meant is not known.
            "{\"agentMessaging\":{\"remote\":\"own-account\",\"allowAllTargets\":true},\"" + name + "\":{}}",
            "{\"" + name + "\":null,\"agentMessaging\":{\"remote\":\"own-account\"}}",
        })
        {
            var s = Parse(json);
            AssertOff(s);
            Assert.Contains(s.SectionProblems, p => p.StartsWith($"{name} is not a section", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_long_unknown_name_is_cut_in_the_problem()
    {
        var name = "messaging" + new string('x', 500);
        var s = Parse("{\"" + name + "\":1,\"agentMessaging\":{\"" + name + "\":1}}");
        Assert.Equal(2, s.AgentMessagingProblems.Count);
        Assert.All(s.AgentMessagingProblems, p => Assert.True(p.Length < 200, p));
    }

    // Control: every key this host knows, and the other top-level sections, leave messaging as it was.
    [Fact]
    public void Known_keys_and_other_sections_leave_messaging_on_with_nothing_said()
    {
        var s = Parse("""
        { "version": 1, "name": "n", "permissions": {}, "push": {}, "delivery": {}, "sessions": {}, "fleet": {}, "fleetNames": {}, "load": {},
          "launch": {}, "homeAssistant": {}, "usage": {}, "devBox": {}, "agents": {}, "security": {}, "replies": {}, "reaper": {},
          "agentMessaging": { "remote": "own-account", "scope": "same-person", "allowAllTargets": true, "allowAllTargetSessions": ["s"],
            "allowAllLaunchedTargets": true, "laneDelivery": true, "claudeBusyQueue": true } }
        """);
        Assert.Empty(s.AgentMessagingProblems);
        var m = s.AgentMessaging;
        Assert.Equal((true, true, true, true, true), (m.RemoteEnabled, m.AllowAllTargets, m.AllowAllLaunchedTargets, m.LaneDelivery, m.ClaudeBusyQueue));
        Assert.Equal(["s"], m.AllowAllTargetSessions);
    }

    static void AssertOff(HostSettings s)
    {
        var m = s.AgentMessaging;
        Assert.False(m.RemoteEnabled);
        Assert.False(m.RemoteKeyOn);
        Assert.False(m.AllowAllTargets);
        Assert.False(m.AllowAllLaunchedTargets);
        Assert.False(m.LaneDelivery);
        Assert.False(m.ClaudeBusyQueue);
        Assert.Empty(m.AllowAllTargetSessions);
    }
}
