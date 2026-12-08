using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// agent-launch-scope.md §4: only a person's new session, or a resume of one the launch record shows is a person's, has depth 0.
public sealed partial class LaunchFlowTests
{
    // Earlier runs of the session, one per row: JSON text for the record's depth member, "" for a row without one.
    void EarlierDepths(params string[] depths) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName, "launch-provenance.json"),
        "{" + string.Join(",", depths.Select(depth => $$"""
            "{{Guid.NewGuid()}}":{"session":"{{FleetId}}","process":{"id":4242,"startedAt":"2026-11-23T00:00:00+00:00"}{{(depth.Length == 0 ? "" : ",\"depth\":" + depth)}}}
            """)) + "}");

    [Theory]
    [InlineData(0, "0")]
    [InlineData(0, "0", "0")]
    [InlineData(1, "1")]
    [InlineData(1, "0", "1")]
    [InlineData(1, "")]
    [InlineData(1, "0", "")]
    [InlineData(1, "null")]
    [InlineData(1, "2")]
    [InlineData(1, "-1")]
    [InlineData(1)] // no record at all
    public async Task A_resumed_session_has_depth_zero_only_when_every_record_of_it_says_so(int expected, params string[] earlier)
    {
        Resumable(FleetId, app, "Earlier");
        if (earlier.Length > 0) { EarlierDepths(earlier); }
        var profile = Directory.CreateDirectory(Path.Combine(f.Root, "depth-profile")).FullName;
        var launcher = Launcher(Config(c => c with { ResumeCount = 0 }), credentials: new AgentCredentials(profile, "machine"));

        var result = await launcher.ResumeAsync(new ResumeAsk(FleetId, AgentKind.Copilot,
            new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask), RestoreRecorder.RestorePrincipal));

        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal(expected, LaunchDepth.Credential(profile, FleetId));
        // The new record carries it on, so the next resume answers the same.
        Assert.Equal(expected, LaunchDepth.Records(f.Root, FleetId)[^1]);
        Assert.False(new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { })
            .IsAgentLaunched(FleetId, source.ProcessOf(FleetId)));
    }

    [Fact]
    public async Task A_proven_agent_origin_survives_a_real_resume_and_restart()
    {
        Resumable(FleetId, app, "Earlier");
        EarlierDepths("1,\"agentOrigin\":true");
        var launcher = Launcher(Config(c => c with { ResumeCount = 0 }));
        var result = await launcher.ResumeAsync(new ResumeAsk(FleetId, AgentKind.Copilot,
            new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask), RestoreRecorder.RestorePrincipal));
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.True(new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).AgentOriginKept(FleetId));
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("home-assistant")]
    public async Task A_persons_new_session_has_depth_zero_in_its_credential_and_its_record(string peer)
    {
        var profile = Directory.CreateDirectory(Path.Combine(f.Root, "depth-profile")).FullName;
        var launcher = Launcher(Config(), credentials: new AgentCredentials(profile, "machine"));

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, peer);

        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal(0, LaunchDepth.Credential(profile, result.Session!));
        Assert.Equal(0, Assert.Single(LaunchDepth.Records(f.Root, result.Session!)));
    }
}

// What the host stored, read from its files: a credential's depth and the depth in each launch record of a session.
static class LaunchDepth
{
    internal static int Credential(string profile, string session)
    {
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(profile, AgentCredentials.FileName)));
        return saved.RootElement.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("credential"))
            .Single(c => c.GetProperty("session").GetString() == session).GetProperty("depth").GetInt32();
    }

    internal static int?[] Records(string root, string session)
    {
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "profile", "launch-provenance.json")));
        return [.. saved.RootElement.EnumerateObject().Select(r => r.Value).Where(r => r.GetProperty("session").GetString() == session)
            .Select(r => r.TryGetProperty("depth", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : (int?)null)];
    }
}
