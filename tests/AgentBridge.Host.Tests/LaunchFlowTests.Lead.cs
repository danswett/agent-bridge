using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #6866 slice 3 (audit R10): a launch records its lead, and the seat the lead held then as leadRoleId, never a name.
public sealed partial class LaunchFlowTests
{
    const string LeadSession = "55555555-5555-4555-8555-555555555555", LeadRole = "77777777-7777-4777-8777-777777777777";

    LaunchService IsolatedLauncher(Func<string, string?> launcherSeat)
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "fixture\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "fixture");
        return Launcher(Config(c => c with { Workspaces = [new("App", app, true)] }), credentials: new AgentCredentials(Path.Combine(f.Root, "profile"), "machine"),
            agentWorktreeCheck: (_, _, _) => null, launcherSeat: launcherSeat);
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("agent:machine/" + LeadSession, true)]
    [InlineData("agent:machine/" + LeadSession, false)]
    [InlineData("script:machine/dispatcher", false)]
    public async Task A_fleet_launch_by_an_agent_records_it_as_lead_and_the_seat_it_holds_as_lead_role_id(string principal, bool holdsSeat)
    {
        var asked = new List<string>();
        var launcher = IsolatedLauncher(id => { asked.Add(id); return holdsSeat ? LeadRole : null; });
        var result = await launcher.LaunchFleetAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Prompt = "go" },
            principal, _ => _ => { });
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var agent = principal.StartsWith("agent:", StringComparison.Ordinal);
        Assert.Equal(agent ? [LeadSession] : [], asked);
        Assert.Equal(agent ? (LeadSession, holdsSeat ? LeadRole : null) : null, Launcher(Config()).LeadOf(result.Session!));
    }

    [Fact]
    public async Task A_person_launch_has_no_lead_and_asks_no_seat()
    {
        var launcher = Launcher(Config(), launcherSeat: _ => throw new InvalidOperationException("a person holds no seat"));
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "API", Prompt = "go" }, "phone");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Null(launcher.LeadOf(result.Session!));
    }

    [Fact]
    public void A_lead_is_read_only_from_bound_records_that_agree()
    {
        var file = Path.Combine(f.Root, "lead", "launch-provenance.json");
        var provenance = new LaunchProvenance(file, logged.Enqueue);
        var (request, process) = (Guid.NewGuid(), new SessionProcess(10, DateTimeOffset.UnixEpoch.AddDays(1)));
        provenance.Preparing(request, Roled, leadSessionId: LeadSession, leadRoleId: LeadRole);
        Assert.Null(provenance.LeadOf(Roled));
        provenance.Bound(request, Roled, process);
        Assert.Equal((LeadSession, LeadRole), provenance.LeadOf(Roled));
        Assert.Equal((LeadSession, LeadRole), new LaunchProvenance(file, logged.Enqueue).LeadOf(Roled));
        // No lead session, no role id: a seat is never recorded without the exact session it was read for.
        var orphan = Guid.NewGuid();
        provenance.Preparing(orphan, FleetId, leadRoleId: LeadRole);
        provenance.Bound(orphan, FleetId, process with { Id = 11 });
        Assert.Null(provenance.LeadOf(FleetId));
        var other = Guid.NewGuid();
        provenance.Preparing(other, Roled, leadSessionId: "66666666-6666-4666-8666-666666666666");
        provenance.Bound(other, Roled, process with { Id = 12 });
        Assert.Null(provenance.LeadOf(Roled));
    }

    [Fact]
    public void A_launch_record_with_a_lead_role_id_that_is_not_canonical_is_unavailable()
    {
        var file = Path.Combine(f.Root, "lead-bad", "launch-provenance.json");
        var provenance = new LaunchProvenance(file, logged.Enqueue);
        var request = Guid.NewGuid();
        provenance.Preparing(request, Roled, leadSessionId: LeadSession, leadRoleId: LeadRole);
        provenance.Bound(request, Roled, new SessionProcess(10, DateTimeOffset.UnixEpoch.AddDays(1)));
        File.WriteAllText(file, File.ReadAllText(file).Replace(LeadRole, "SG-Quality-Lead", StringComparison.Ordinal));
        Assert.Null(new LaunchProvenance(file, logged.Enqueue).LeadOf(Roled));
    }

    [Fact]
    public void The_host_records_a_launchers_seat_and_routes_stale_notices_through_it()
    {
        var program = RepositoryText("src", "AgentBridge.Host", "Program.cs");
        Assert.Contains("LauncherSeat = launcherSeat,", program);
        Assert.Contains("ownerRecords.Record(session, principal, launchedAt), roleSeats.HeldBy);", program);
        Assert.Contains("reaper.RouteLead = (session, ct) => AgentBridge.Host.Supervision.LeadNoticeRouter.RouteAsync(launcher.LeadOf(session), roleSeats.ReadIdAsync,", program);
    }
}
