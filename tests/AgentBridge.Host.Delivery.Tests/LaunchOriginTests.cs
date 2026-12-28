using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

// #4972 R4a: the roster launch group comes from the committed launch record of the process that runs now. A record an
// older host wrote never said who launched, so it stays unknown rather than reading as a person.
public sealed class LaunchOriginTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-launch-origin-").FullName;
    const string Session = "7a7a7a7a-7a7a-4a7a-8a7a-7a7a7a7a7a7a";
    static readonly SessionProcess Process = new(760, DateTimeOffset.Parse("2026-12-19T00:00:00Z"));
    readonly List<string> logged = [];
    string Path => System.IO.Path.Combine(folder, "launch-provenance.json");
    LaunchProvenance Open() => new(Path, logged.Add);
    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData(null, false, "person")]
    [InlineData(null, true, "agent")]
    [InlineData("fleet", false, "agent")]
    public void The_bound_process_reads_its_request_and_who_launched_it_after_a_restart(string? grant, bool agentOrigin, string kind)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, grant, agentOrigin: agentOrigin);
        Assert.Null(store.LaunchOf(Session, Process));
        store.Bound(request, Session, Process);
        var reopened = Open();
        Assert.Equal(new LaunchOrigin(request, kind), reopened.LaunchOf(Session, Process));
        Assert.Equal(new LaunchOrigin(request, kind), reopened.LaunchOf(Session.ToUpperInvariant(), Process));
        Assert.Null(reopened.LaunchOf(Session, Process with { Id = 761 }));
        // A restart that re-estimates the start within SessionProcess.StartSlack is the same process; beyond it is not (#9130 review).
        Assert.Equal(new LaunchOrigin(request, kind), reopened.LaunchOf(Session, Process with { StartedAt = Process.StartedAt!.Value.AddMilliseconds(500) }));
        Assert.Null(reopened.LaunchOf(Session, Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(2) }));
        Assert.Null(reopened.LaunchOf(Session, null));
        Assert.Null(reopened.LaunchOf(Guid.NewGuid().ToString(), Process));
    }

    // A resume keeps the session's agent origin for admission, but the launch group names who asked for this launch (#9130 review).
    [Theory]
    [InlineData(true, false, "person")]
    [InlineData(false, true, "agent")]
    public void A_resume_names_its_own_caller_while_keeping_the_sessions_origin(bool keptOrigin, bool agentCaller, string kind)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, agentOrigin: keptOrigin, agentCaller: agentCaller);
        store.Bound(request, Session, Process);
        var reopened = Open();
        Assert.Equal(new LaunchOrigin(request, kind), reopened.LaunchOf(Session, Process));
    }

    [Fact]
    public void A_reserved_fleet_launch_is_an_agent_launch()
    {
        var store = Open();
        var request = Guid.NewGuid();
        Assert.Null(store.ReserveFleet(request, Session, null, new FleetLimits(5, 5), DateTimeOffset.UtcNow, _ => null));
        store.Bound(request, Session, Process);
        Assert.Equal(new LaunchOrigin(request, "agent"), Open().LaunchOf(Session, Process));
    }

    [Fact]
    public void Two_records_for_one_process_or_an_unfinished_launch_are_unknown()
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session);
        store.Bound(first, Session, Process);
        var pending = Guid.NewGuid();
        store.Preparing(pending, Session, agentOrigin: true);
        Assert.Null(store.LaunchOf(Session, Process));
        store.Bound(pending, Session, Process);
        Assert.Null(store.LaunchOf(Session, Process));
    }

    [Fact]
    public void A_record_an_older_host_wrote_has_no_launcher_kind_and_stays_unknown()
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, agentOrigin: true);
        store.Bound(request, Session, Process);
        var stored = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        Assert.Equal("agent", stored[request.ToString()]!["launcherKind"]!.GetValue<string>());
        stored[request.ToString()]!.AsObject().Remove("launcherKind");
        File.WriteAllText(Path, stored.ToJsonString());
        Assert.Null(Open().LaunchOf(Session, Process));
        Assert.DoesNotContain(logged, l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("robot")]
    [InlineData("Agent")]
    [InlineData("")]
    public void A_stored_launcher_kind_outside_person_or_agent_makes_the_record_unreadable(string kind)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session);
        store.Bound(request, Session, Process);
        var stored = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        stored[request.ToString()]!["launcherKind"] = kind;
        File.WriteAllText(Path, stored.ToJsonString());
        var reopened = Open();
        Assert.Null(reopened.LaunchOf(Session, Process));
        Assert.Contains(logged, l => l.Contains("could not be read", StringComparison.Ordinal));
    }
}
