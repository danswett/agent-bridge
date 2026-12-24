using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #4745: a session's role is what its launcher said once, about a new session. Absent is unknown.
public sealed partial class LaunchFlowTests
{
    const string Roled = "78787878-7878-4878-8878-787878787878";

    [Theory]
    [InlineData("lead")]
    [InlineData("builder")]
    [InlineData("reviewer")]
    [InlineData("helper")]
    public async Task A_display_role_is_an_explicit_persisted_launcher_claim_not_coordinator_authority(string role)
    {
        var result = await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(),
            Agent = "copilot", Workspace = "App", DisplayRole = role, SessionRole = "one-shot" }, "phone");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var restarted = Launcher(Config());
        var process = source.ProcessOf(result.Session!)!;
        Assert.Equal(role, restarted.DisplayRoleOf(result.Session!, process));
        Assert.Null(restarted.DisplayRoleOf(result.Session!, process with { Id = process.Id + 1 }));
        Assert.Equal("one-shot", restarted.SessionRoleOf(result.Session!, process));
        Assert.Null(restarted.LaunchRole(result.Session!));
    }

    [Fact]
    public void Display_role_binding_requires_registration_and_agreement_and_preserves_only_same_session_metadata()
    {
        var provenance = new LaunchProvenance(null, logged.Enqueue);
        var request = Guid.NewGuid();
        var process = new SessionProcess(10, DateTimeOffset.UnixEpoch.AddDays(1));
        provenance.Preparing(request, Roled, displayRole: "reviewer");
        Assert.Null(provenance.DisplayRoleOf(Roled, process));
        Assert.Null(provenance.DisplayRoleKept(Roled));
        provenance.Bound(request, Roled, process);
        Assert.Equal("reviewer", provenance.DisplayRoleKept(Roled));
        Assert.Null(provenance.DisplayRoleKept(FleetId));
        Assert.Null(provenance.DisplayRoleOf(Roled, process with { StartedAt = process.StartedAt!.Value.AddSeconds(1) }));
        var resumed = Guid.NewGuid();
        provenance.Preparing(resumed, Roled, displayRole: provenance.DisplayRoleKept(Roled));
        var next = process with { Id = 11 };
        provenance.Bound(resumed, Roled, next);
        Assert.Equal("reviewer", provenance.DisplayRoleOf(Roled, next));
        var conflict = Guid.NewGuid();
        provenance.Preparing(conflict, Roled, displayRole: "builder");
        Assert.Null(provenance.DisplayRoleOf(Roled, next));
        provenance.Bound(conflict, Roled, next);
        Assert.Null(provenance.DisplayRoleOf(Roled, next));
        Assert.Null(provenance.DisplayRoleKept(Roled));
    }

    [Theory]
    [InlineData("boss", null)]
    [InlineData("Builder", null)]
    [InlineData("", null)]
    [InlineData("builder", Roled)]
    public void Invalid_display_roles_and_resume_overrides_are_refused(string role, string? resume) =>
        Assert.NotNull(LaunchProtocol.Check(new LaunchRequest { Request = Guid.NewGuid().ToString(), DisplayRole = role, Resume = resume }));

    [Theory]
    [InlineData("boss", null, false, "unknown sessionRole")]
    [InlineData("One-Shot", null, false, "unknown sessionRole")]
    [InlineData("", null, false, "unknown sessionRole")]
    [InlineData("lead", null, false, "only one-shot")]   // a coordinator is given coordinatorRole, which only a person's launch may carry
    [InlineData("one-shot", Roled, false, "only for a new session")]
    [InlineData("one-shot", null, true, "only for a new session")]
    public void A_session_role_is_a_known_word_said_only_about_a_new_session(string role, string? resume, bool transfer, string why) =>
        Assert.Contains(why, LaunchProtocol.Check(new LaunchRequest { Request = Guid.NewGuid().ToString(), Resume = resume, SessionRole = role,
            Transfer = transfer ? new LaunchTransfer { From = new string('a', 32), Session = Roled } : null }));

    [Theory]
    [InlineData("phone", "one-shot", null, "one-shot")]
    [InlineData("home-assistant", "one-shot", null, "one-shot")]
    [InlineData("phone", null, "quality-lead", "lead")]
    [InlineData("phone", "one-shot", "quality-lead", "lead")]   // a coordinator role blocks, whatever else is said
    [InlineData("phone", null, null, null)]
    public async Task A_launch_records_the_session_role_its_launcher_may_say_and_keeps_it_across_a_host_restart(string peer, string? asked, string? coordinator, string? recorded)
    {
        var result = await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App",
            SessionRole = asked, CoordinatorRole = coordinator }, peer);

        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var process = source.ProcessOf(result.Session!)!;
        Assert.Equal(recorded, Launcher(Config()).SessionRoleOf(result.Session!, process));
        Assert.Null(Launcher(Config()).SessionRoleOf(result.Session!, process with { Id = process.Id + 1 }));
    }

    [Theory]
    [InlineData(true, null, "one-shot", "one-shot")]   // a restore after a reboot
    [InlineData(false, null, "one-shot", "one-shot")]  // a person's own resume
    [InlineData(false, "quality-lead", null, "lead")]
    [InlineData(true, "quality-lead", null, "lead")]
    [InlineData(false, null, null, null)]              // a session launched before it had one stays unknown
    public async Task A_resume_or_restore_keeps_the_recorded_session_role_and_invents_none(bool restore, string? coordinator, string? stored, string? expected)
    {
        Resumable(FleetId, app, "A builder");
        Earlier(null, coordinator, stored);
        var launcher = Launcher(Config());

        var result = restore
            ? await launcher.ResumeAsync(new ResumeAsk(FleetId, AgentKind.Copilot,
                new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask), RestoreRecorder.RestorePrincipal))
            : await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Resume = FleetId }, "phone");

        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal(expected, launcher.SessionRoleOf(FleetId, source.ProcessOf(FleetId)));
    }

    [Fact]
    public void A_session_role_is_read_only_from_the_running_process_records_once_they_are_finished_and_agree()
    {
        var provenance = new LaunchProvenance(null, logged.Enqueue);
        SessionProcess first = new(10, DateTimeOffset.UnixEpoch.AddDays(1)), second = first with { Id = 11 };
        Guid one = Guid.NewGuid(), two = Guid.NewGuid();
        provenance.Preparing(one, Roled, sessionRole: "one-shot");
        Assert.Null(provenance.SessionRoleOf(Roled, first));
        provenance.Bound(one, Roled, first);
        Assert.Equal("one-shot", provenance.SessionRoleOf(Roled.ToUpperInvariant(), first));
        Assert.Null(provenance.SessionRoleOf(Roled, second));
        Assert.Null(provenance.SessionRoleOf(Roled, null));
        provenance.Preparing(two, Roled, sessionRole: "lead");
        Assert.Null(provenance.SessionRoleOf(Roled, first));   // a launch of this session still unfinished
        provenance.Bound(two, Roled, first);
        Assert.Null(provenance.SessionRoleOf(Roled, first));   // two records that disagree
        Assert.Null(provenance.SessionRoleKept(Roled));
        // A process whose start time is unknown cannot be told from a later one that reuses its id.
        var (third, unstarted) = (Guid.NewGuid(), new SessionProcess(12, null));
        provenance.Preparing(third, FleetId, sessionRole: "one-shot");
        provenance.Bound(third, FleetId, unstarted);
        Assert.Null(provenance.SessionRoleOf(FleetId, unstarted));
    }

    [Fact]
    public void The_host_wires_in_the_session_role_and_sends_it_only_to_a_relay_that_takes_it()
    {
        var program = RepositoryText("src", "AgentBridge.Host", "Program.cs");
        Assert.Contains("sessionRole: launcher.SessionRoleOf", program);
        Assert.Contains("relaySupportsSessionRole: relay.Capabilities.Contains(SessionRoles.RelayCapability)", program);
    }

    // Audit item 5: the host publishes its lane-stopped health, and only to a relay that validates it.
    [Fact]
    public void The_host_wires_lane_delivery_stops_into_health_only_for_a_relay_that_takes_them()
    {
        var program = RepositoryText("src", "AgentBridge.Host", "Program.cs");
        Assert.Contains("LaneDelivery = laneComposition?.DeliveryStopped is { } stop ? new(stop.Reason, stop.Since, now) : null", program);
        Assert.Contains("relaySupportsLaneDelivery: relay.Capabilities.Contains(MachineHealth.LaneDeliveryCapability)", program);
    }

    [Fact]
    public void The_design_binds_a_listed_id_to_the_caller_condition_only() =>
        Assert.Contains("or the person lists the id explicitly, a listing that satisfies the caller condition only and overrides no other.",
            RepositoryText("docs", "design", "session-role.md"));

    static string RepositoryText(params string[] path) => File.ReadAllText(Path.Combine([AgentPipeLaunchTests.RepositoryRoot(), .. path]));

    [Fact]
    public void A_session_role_is_unknown_once_the_launch_record_can_no_longer_be_saved()
    {
        var file = Path.Combine(f.Root, "roles", "launch-provenance.json");
        var provenance = new LaunchProvenance(file, logged.Enqueue);
        var (request, process) = (Guid.NewGuid(), new SessionProcess(10, DateTimeOffset.UnixEpoch.AddDays(1)));
        provenance.Preparing(request, Roled, sessionRole: "one-shot");
        provenance.Bound(request, Roled, process);
        File.Delete(file);
        Directory.CreateDirectory(file);
        Assert.Throws<InvalidOperationException>(() => provenance.Preparing(Guid.NewGuid(), FleetId));
        Assert.Null(provenance.SessionRoleOf(Roled, process));
    }

    [Theory]
    [InlineData("preserved")]   // a word this host does not know
    [InlineData(null)]          // the file cannot be read at all
    public void An_unknown_word_or_unreadable_launch_record_reads_as_no_session_role(string? stored)
    {
        if (stored is null) { File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName, "launch-provenance.json"), "not-json"); }
        else { Earlier(null, sessionRole: stored); }

        Assert.Null(Launcher(Config()).SessionRoleOf(FleetId, new SessionProcess(4242, DateTimeOffset.Parse("2026-11-23T00:00:00Z"))));
    }

    // Slice D: a launch replacing Y durably records Y's own trusted chain after it; a lineage that cannot be read records none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replacing_launch_records_the_replaced_sessions_chain_and_fails_open(bool readable)
    {
        const string Y = "bbbbbbbb-0000-4000-8000-000000000002", X = "aaaaaaaa-0000-4000-8000-000000000001";
        var launcher = Launcher(Config());
        launcher.ReplacesLineage = (id, _) => readable && id == Y ? Task.FromResult<IReadOnlyList<string>>([X]) : throw new IOException("down");
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Replaces = Y }, "phone");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var restarted = Launcher(Config());
        var process = source.ProcessOf(result.Session!)!;
        Assert.Equal(Y, restarted.ReplacesOf(result.Session!, process));
        if (readable) { Assert.Equal([Y, X], restarted.ReplacesChainOf(result.Session!, process)!); }
        else { Assert.Null(restarted.ReplacesChainOf(result.Session!, process)); }
    }
}