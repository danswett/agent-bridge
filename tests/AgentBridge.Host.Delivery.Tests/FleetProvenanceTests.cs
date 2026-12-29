using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetProvenanceTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-fleet-origin-").FullName;
    const string Session = "77777777-7777-4777-8777-777777777777";
    static readonly SessionProcess Process = new(700, DateTimeOffset.Parse("2026-11-17T00:00:00Z"));
    string Path => System.IO.Path.Combine(folder, "launch-provenance.json");
    LaunchProvenance Open() => new(Path, _ => { });
    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_durable_fleet_launch_marks_the_exact_session_and_process(bool fleet)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, fleet ? "fleet" : null);
        store.Bound(request, Session, Process);
        var reopened = Open();
        Assert.Equal(fleet, reopened.IsFleetWorker(Session, Process));
        Assert.Equal(fleet, reopened.IsAgentLaunched(Session, Process));
        Assert.False(reopened.IsFleetWorker(Guid.NewGuid().ToString(), Process));
        Assert.False(reopened.IsFleetWorker(Session, Process with { Id = 701 }));
        Assert.False(reopened.IsFleetWorker(Session, Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(2) }));
        Assert.False(reopened.IsFleetWorker(Session, null));
    }

    // #8939: a restarted host re-estimates the same process's start up to about a second off. Every persisted origin lookup still
    // finds that process within SessionProcess.StartSlack; outside it the same pid is a reused process and inherits nothing.
    [Theory]
    [InlineData(400, true)]
    [InlineData(-400, true)]
    [InlineData(1500, false)]
    public void A_restart_that_re_estimates_the_process_start_keeps_its_launch_origin_only_within_the_slack(int offsetMs, bool same)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, "fleet", sessionRole: SessionRoles.Lead, agentOrigin: true);
        store.Bound(request, Session, Process);
        Assert.True(store.HoldRecoveryTree(Session, Process, true));
        var live = Process with { StartedAt = Process.StartedAt!.Value.AddMilliseconds(offsetMs) };
        var reopened = Open();
        Assert.Equal(same, reopened.Matches(request, Session, live));
        Assert.Equal(same, reopened.Contains(Session, live));
        Assert.Equal(same, reopened.LaunchedBy(request, Session, live));
        Assert.Equal(same, reopened.BoundTo(request, Session, live));
        Assert.Equal(same, reopened.IsFleetWorker(Session, live));
        Assert.Equal(same, reopened.IsAgentLaunched(Session, live));
        Assert.Equal(same, reopened.RecoveryHeld(Session, live));
        Assert.Equal(same ? SessionRoles.Lead : null, reopened.SessionRoleOf(Session, live));
        Assert.Equal(same, reopened.HoldRecoveryTree(Session, live, false));
        Assert.Equal(same, !Open().RecoveryHeld(Session, Process));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_session_is_fleet_launched_by_its_record_alone_even_after_its_process_is_gone(bool fleet, bool expected)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, fleet ? "fleet" : null);
        store.Bound(request, Session, Process);
        var reopened = Open();
        Assert.Equal(expected, reopened.WasFleetLaunched(Session));
        Assert.False(reopened.WasFleetLaunched(Guid.NewGuid().ToString()));
    }

    [Fact]
    public void A_resumed_fleet_worker_replaces_its_old_record_so_only_its_new_process_is_a_fleet_worker()
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session, "fleet");
        store.Bound(first, Session, Process);
        Assert.True(Open().LaunchedBy(first, Session, Process));
        var again = Guid.NewGuid();
        var second = Process with { Id = 701 };
        store.Preparing(again, Session, "fleet", null, supersedes: true);
        Assert.Throws<InvalidOperationException>(() => store.WasFleetLaunched(Session));      // unfinished until bound
        store.Bound(again, Session, second);
        var reopened = Open();
        Assert.True(reopened.IsFleetWorker(Session, second));
        Assert.False(reopened.IsFleetWorker(Session, Process));
        Assert.True(reopened.WasFleetLaunched(Session));
        // The first launch's own record (and any end-when-idle it carried) never binds the resumed process (#5650).
        Assert.False(reopened.LaunchedBy(first, Session, second));
        Assert.True(reopened.LaunchedBy(again, Session, second));
    }

    // #10078 review: a fleet session reopened headless binds through BindUnfinished; its earlier records are superseded there as Bound does.
    [Fact]
    public void A_fleet_session_reopened_headless_is_superseded_when_its_new_runtime_binds()
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session, "fleet");
        store.Bound(first, Session, Process);
        var again = Guid.NewGuid();
        var second = Process with { Id = 701 };
        store.Preparing(again, Session, "fleet", headless: true, supersedesFleet: true);
        Assert.True(store.BindUnfinished(again, Session, second));
        var reopened = Open();
        Assert.True(reopened.IsFleetWorker(Session, second));
        Assert.True(reopened.LaunchedBy(again, Session, second));
        Assert.False(reopened.IsFleetWorker(Session, Process));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_person_launch_recorded_after_supersession_was_authorized_survives_the_resumes_binding(bool headless)
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session, "fleet");
        store.Bound(first, Session, Process);
        var again = Guid.NewGuid();
        if (headless) { store.Preparing(again, "", "fleet", headless: true, supersedesFleet: true, resumes: Session); }
        else { store.Preparing(again, Session, "fleet", null, supersedes: true); }
        var person = Guid.NewGuid();
        var personProcess = Process with { Id = 702 };
        store.Preparing(person, Session);
        store.Bound(person, Session, personProcess);
        var second = Process with { Id = 701 };
        if (headless) { Assert.True(store.BindUnfinished(again, Session, second)); }
        else { store.Bound(again, Session, second); }
        var reopened = Open();
        Assert.True(reopened.Contains(Session, personProcess));
    }

    [Fact]
    public void A_resume_never_supersedes_a_session_any_person_launch_touched()
    {
        var store = Open();
        var person = Guid.NewGuid();
        store.Preparing(person, Session);
        store.Bound(person, Session, Process);
        Assert.Throws<InvalidOperationException>(() => store.Preparing(Guid.NewGuid(), Session, "fleet", null, supersedes: true));
        Assert.False(Open().WasFleetLaunched(Session));
        Assert.True(Open().Contains(Session, Process));
    }

    [Fact]
    public void A_mixed_or_unfinished_record_never_proves_a_fleet_launch_and_an_unreadable_one_throws()
    {
        var store = Open();
        var fleet = Guid.NewGuid();
        store.Preparing(fleet, Session, "fleet");
        store.Bound(fleet, Session, Process);
        var person = Guid.NewGuid();
        store.Preparing(person, Session);
        store.Bound(person, Session, Process with { Id = 701 });
        Assert.False(Open().WasFleetLaunched(Session));
        Assert.True(Open().HasFleetLaunchProvenance(Session));
        store.Preparing(Guid.NewGuid(), "");
        Assert.Throws<InvalidOperationException>(() => store.WasFleetLaunched(Session));
        Assert.Throws<InvalidOperationException>(() => store.HasFleetLaunchProvenance(Session));
        // Left by an earlier host run, it can never name a session: reads by session read through it.
        Assert.False(Open().WasFleetLaunched(Session));
        Assert.True(Open().HasFleetLaunchProvenance(Session));
        File.WriteAllText(Path, "{ not json");
        Assert.Throws<InvalidOperationException>(() => Open().WasFleetLaunched(Session));
        Assert.Throws<InvalidOperationException>(() => Open().HasFleetLaunchProvenance(Session));
    }

    [Fact]
    public void The_launch_role_is_recorded_durably_and_a_conflicting_or_missing_one_reads_as_none()
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, null, "quality-lead");
        store.Bound(request, Session, Process);
        Assert.Equal("quality-lead", Open().RoleOf(Session));
        Assert.Null(Open().RoleOf(Guid.NewGuid().ToString()));
        var other = Guid.NewGuid();
        store.Preparing(other, Session, null, "builder");
        store.Bound(other, Session, Process);
        Assert.Null(Open().RoleOf(Session));
        var bare = Guid.NewGuid();
        var second = "88888888-8888-4888-8888-888888888888";
        store.Preparing(bare, second);
        store.Bound(bare, second, Process);
        Assert.Null(Open().RoleOf(second));
    }

    [Theory]
    [InlineData("fleet", null, null)]
    [InlineData(null, "quality-lead", null)]
    [InlineData(null, null, "one-shot")]
    [InlineData(null, null, null)]
    public void Any_retained_fleet_marker_survives_an_ordinary_resume_for_route_refusal(string? grant, string? role, string? sessionRole)
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session, grant, role, sessionRole: sessionRole);
        store.Bound(first, Session, Process);
        var resumed = Guid.NewGuid();
        store.Preparing(resumed, Session);
        store.Bound(resumed, Session, Process with { Id = 701 });

        var reopened = Open();
        Assert.False(reopened.WasFleetLaunched(Session));
        Assert.Equal(grant is not null || role is not null || sessionRole is not null, reopened.HasFleetLaunchProvenance(Session));
        Assert.False(reopened.HasFleetLaunchProvenance(Guid.NewGuid().ToString()));
    }

    [Fact]
    public void A_role_is_recorded_only_for_a_person_launch_never_for_a_new_launch_by_an_agent()
    {
        var store = Open();
        const string coordinator = "99999999-9999-4999-8999-999999999999", builder = "55555555-5555-4555-8555-555555555555";
        var own = Guid.NewGuid();
        store.Preparing(own, coordinator, null, "quality-lead");
        store.Bound(own, coordinator, Process);
        var plain = Guid.NewGuid();
        store.Preparing(plain, builder);
        store.Bound(plain, builder, Process);
        var reopened = Open();
        Assert.Equal("quality-lead", reopened.RoleFor("quality-lead", null));                      // a person's launch
        Assert.Null(reopened.RoleFor(null, null));
        // Owner decision Nov 23 19:52 PT, item 2: NEW coordinator sessions need the owner's direct approval, so even a coordinator launching a
        // child with its own role records none; a role survives only on the same session resumed in place (RoleKept).
        Assert.Null(reopened.RoleFor("quality-lead", $"agent:m/{coordinator}"));
        Assert.Null(reopened.RoleFor("chief", $"agent:m/{coordinator}"));                          // never a higher or other role
        Assert.Null(reopened.RoleFor("quality-lead", $"agent:m/{builder}"));                       // a builder never records a coordinator role
        Assert.Null(reopened.RoleFor("quality-lead", "agent:m/11111111-1111-4111-8111-111111111111")); // an unknown session has none
        store.Preparing(Guid.NewGuid(), "");                                                       // an unreadable record: none, not a throw
        Assert.Null(Open().RoleFor("quality-lead", $"agent:m/{coordinator}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_conflicting_person_or_process_record_never_inherits_fleet_authority(bool changedProcess)
    {
        var store = Open();
        var fleet = Guid.NewGuid();
        store.Preparing(fleet, Session, "fleet");
        store.Bound(fleet, Session, Process);
        var conflict = Guid.NewGuid();
        store.Preparing(conflict, Session, changedProcess ? "fleet" : null);
        store.Bound(conflict, Session, changedProcess ? Process with { Id = 701 } : Process);
        Assert.False(Open().IsFleetWorker(Session, Process));
    }

    [Theory]
    [InlineData("")]
    [InlineData(Session)]
    public void An_unfinished_unattributed_launch_blocks_fleet_origin_proof(string pendingSession)
    {
        var store = Open();
        var fleet = Guid.NewGuid();
        store.Preparing(fleet, Session, "fleet");
        store.Bound(fleet, Session, Process);
        store.Preparing(Guid.NewGuid(), pendingSession);
        Assert.Throws<InvalidOperationException>(() => store.IsFleetWorker(Session, Process));
        // Named for this session, it blocks the proof whichever host run reads it.
        if (pendingSession.Length > 0) { Assert.Throws<InvalidOperationException>(() => Open().IsFleetWorker(Session, Process)); }
    }

    // Chief S54, Dec 15: a launch an earlier host run prepared and never bound (one VM's, from Nov 22) silenced every --end-when-idle end on its
    // host. Nothing resumes it, so it can never bind: it no longer blocks a process another record holds, and still blocks every one none holds.
    [Fact]
    public void A_sessionless_launch_no_follow_can_bind_blocks_only_processes_no_record_holds()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var store = new LaunchProvenance(Path, _ => { }, time: time);
        var fleet = Guid.NewGuid();
        store.Preparing(fleet, Session, "fleet");
        store.Bound(fleet, Session, Process);
        store.Preparing(Guid.NewGuid(), "");
        Assert.Throws<InvalidOperationException>(() => store.IsFleetWorker(Session, Process));
        time.Advance(LaunchProvenance.FleetReservationLifetime - TimeSpan.FromSeconds(1));
        Assert.Throws<InvalidOperationException>(() => store.LaunchedBy(fleet, Session, Process));
        Assert.Throws<InvalidOperationException>(() => store.WasFleetLaunched(Session));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(store.LaunchedBy(fleet, Session, Process));
        Assert.True(store.WasFleetLaunched(Session));
        Assert.True(store.HasFleetLaunchProvenance(Session));
        Assert.Null(store.RoleOf(Session));
        Assert.Null(store.ScopeOf(Session));
        var reopened = Open();
        Assert.True(reopened.IsFleetWorker(Session, Process));
        Assert.True(reopened.LaunchedBy(fleet, Session, Process));
        Assert.True(reopened.WasFleetLaunched(Session));
        Assert.Throws<InvalidOperationException>(() => reopened.Contains("88888888-8888-4888-8888-888888888888", Process with { Id = 703 }));
        Assert.Throws<InvalidOperationException>(() => reopened.IsFleetWorker(Session, Process with { Id = 701 }));
    }

    [Fact]
    public void A_headless_launch_yet_to_name_its_session_blocks_only_processes_no_record_holds()
    {
        var store = Open();
        var fleet = Guid.NewGuid();
        store.Preparing(fleet, Session, "fleet");
        store.Bound(fleet, Session, Process);
        var headless = Guid.NewGuid();
        store.Preparing(headless, "", "fleet", headless: true);
        var reopened = Open();
        Assert.True(reopened.IsFleetWorker(Session, Process));
        Assert.True(reopened.IsAgentLaunched(Session, Process));
        Assert.True(reopened.LaunchedBy(fleet, Session, Process));
        Assert.Throws<InvalidOperationException>(() => reopened.WasFleetLaunched(Session));
        // A process no record holds may be the keeper's own Copilot, registered but not yet bound: never adoptable, never a worker.
        const string named = "88888888-8888-4888-8888-888888888888";
        var keepers = Process with { Id = 703 };
        Assert.Throws<InvalidOperationException>(() => reopened.Contains(named, keepers));
        Assert.Throws<InvalidOperationException>(() => reopened.IsFleetWorker(Session, Process with { Id = 701 }));
        Assert.True(store.BindUnfinished(headless, named, keepers));
        Assert.True(Open().LaunchedBy(headless, named, keepers));
    }

    // #7801: one write refused for a moment latched the record, and every launch was refused until the host restarted.
    [Fact]
    public void A_record_write_refused_for_a_moment_is_tried_again_and_later_launches_are_not_refused()
    {
        var waits = 0;
        var store = new LaunchProvenance(Path, _ => { }, wait: _ => { waits++; Directory.Delete(Path); });
        Directory.CreateDirectory(Path); // in the way of the rename, as a file another process holds is
        var request = Guid.NewGuid();
        store.Preparing(request, Session, "fleet");
        Assert.Equal(1, waits);
        store.Bound(request, Session, Process);
        store.Preparing(Guid.NewGuid(), Guid.NewGuid().ToString());
        Assert.True(Open().IsFleetWorker(Session, Process));
    }

    [Fact]
    public void A_record_write_refused_past_the_bounded_wait_still_refuses_every_later_launch()
    {
        var waits = 0;
        var store = new LaunchProvenance(Path, _ => { }, wait: _ => waits++);
        Directory.CreateDirectory(Path);
        Assert.Contains("could not be saved", Assert.Throws<InvalidOperationException>(() => store.Preparing(Guid.NewGuid(), Session)).Message);
        Assert.True(waits > 0);
        Directory.Delete(Path);
        Assert.Contains("unavailable", Assert.Throws<InvalidOperationException>(() => store.Preparing(Guid.NewGuid(), Session)).Message);
    }

    [Fact]
    public void Missing_or_corrupt_launch_records_never_grant_fleet_authority()
    {
        Assert.False(Open().IsFleetWorker(Session, Process));
        Assert.False(Open().IsAgentLaunched(Session, Process));
        File.WriteAllText(Path, "{");
        Assert.Throws<InvalidOperationException>(() => Open().IsFleetWorker(Session, Process));
        Assert.Throws<InvalidOperationException>(() => Open().IsAgentLaunched(Session, Process));
    }

    [Fact]
    public void Rebinding_preserves_both_person_launch_scope_and_an_unresolved_recovery_hold()
    {
        var request = Guid.NewGuid();
        var store = Open();
        store.Preparing(request, Session, "fleet", depth: 1, scope: "read+reply+launch", agentOrigin: true);
        store.Bound(request, Session, Process);
        Assert.True(store.HoldRecoveryTree(Session, Process, true));
        var reopened = Open();
        reopened.Bound(request, Session, Process);
        Assert.True(Open().IsAgentLaunched(Session, Process));
        Assert.Equal("read+reply+launch", Open().ScopeOf(Session));
        Assert.Throws<InvalidOperationException>(() => Open().Preparing(request, Session));
        Assert.Throws<InvalidOperationException>(() => Open().Preparing(Guid.NewGuid(), Session, "fleet", supersedes: true));
        Assert.Contains("1 live", Open().ReserveFleet(Guid.NewGuid(), "next", null, new(10, 1), DateTimeOffset.UtcNow, _ => null));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void Agent_origin_survives_restart_independently_of_credential_depth(bool agentOrigin, int depth)
    {
        Assert.False(Open().AgentOriginKept(Session));
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, depth: depth, agentOrigin: agentOrigin);
        Assert.False(Open().AgentOriginKept(Session));
        store.Bound(request, Session, Process);
        Assert.Equal(agentOrigin, Open().IsAgentLaunched(Session, Process));
        Assert.Equal(agentOrigin, Open().AgentOriginKept(Session));
        Assert.False(Open().IsAgentLaunched(Session, Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(2) }));
        store.Preparing(Guid.NewGuid(), Session, depth: 1);
        Assert.False(Open().AgentOriginKept(Session));
    }

    [Fact]
    public void Rebinding_preserves_person_launch_scope_and_recovery_hold_for_non_fleet_agent_origin()
    {
        var request = Guid.NewGuid();
        var store = Open();
        store.Preparing(request, Session, depth: 1, scope: "read+reply+launch", agentOrigin: true);
        store.Bound(request, Session, Process);
        Assert.True(store.HoldRecoveryTree(Session, Process, true));
        var reopened = Open();
        reopened.Bound(request, Session, Process);
        Assert.True(Open().IsAgentLaunched(Session, Process));
        Assert.Equal("read+reply+launch", Open().ScopeOf(Session));
        Assert.Throws<InvalidOperationException>(() => Open().Preparing(request, Session));
    }

    [Fact]
    public void Past_its_prune_size_a_save_drops_only_whole_ended_sessions_the_oldest_first()
    {
        // Processes from 900 up are ended; below 900 still run.
        var store = new LaunchProvenance(Path, _ => { }, ended: (_, p) => p.Id >= 900) { PruneAbove = 6000 };
        var at = Process.StartedAt!.Value;
        void Launch(string session, SessionProcess process, bool hold = false)
        {
            var request = Guid.NewGuid();
            store.Preparing(request, session, "fleet");
            store.Bound(request, session, process);
            if (hold) { Assert.True(store.HoldRecoveryTree(session, process, true)); }
        }
        const string Live = "11111111-1111-4111-8111-111111111111", Mixed = "22222222-2222-4222-8222-222222222222", Held = "33333333-3333-4333-8333-333333333333";
        Launch(Live, new(10, at.AddDays(-30)));
        Launch(Mixed, new(901, at.AddDays(-29)));
        var resumed = Guid.NewGuid();
        store.Preparing(resumed, Mixed, "fleet");
        store.Bound(resumed, Mixed, new(11, at.AddDays(-28)));
        Launch(Held, new(902, at.AddDays(-27)), hold: true);
        var unbound = Guid.NewGuid();
        store.Preparing(unbound, "44444444-4444-4444-8444-444444444444", "fleet");
        var ended = Enumerable.Range(0, 60).Select(i => Guid.NewGuid().ToString()).ToArray();
        for (var i = 0; i < ended.Length; i++) { Launch(ended[i], new(1000 + i, at.AddMinutes(i))); }

        Assert.True(new FileInfo(Path).Length <= 6000);
        var reopened = Open();
        Assert.False(reopened.WasFleetLaunched(ended[0]));
        Assert.True(reopened.WasFleetLaunched(ended[^1]));
        Assert.True(reopened.IsFleetWorker(Live, new(10, at.AddDays(-30))));
        Assert.True(reopened.WasFleetLaunched(Mixed));
        Assert.False(reopened.IsFleetWorker(Mixed, new(11, at.AddDays(-28))));    // its ended row stays, so it never reads as all-fleet
        Assert.True(reopened.RecoveryHeld(Held, new(902, at.AddDays(-27))));
        Assert.True(reopened.Unfinished(unbound));
    }
}
