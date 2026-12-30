using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #10503 S2 (owner ruling A): the Chief seat. A Chief an agent launched (S57 -> S58) records no role, so it is the Chief only while
// the host-local seat names its own session for the role agents.chiefRole names, as the launch-recorded incarnation the seat was given,
// and never one-shot. One holder; the seat fails closed.
public sealed partial class FleetStopTests
{
    string SeatFile => Path.Combine(Folder, ChiefSeat.FileName);
    void Seat(string session, string role = "chief", int pid = 100) =>
        Assert.True(ChiefSeat.Write(Folder, new(1, role, session, started, "person", pid, started)));
    FleetStopCommands Seated() => ChiefHandler(asked: null, by: $"agent:{Device}/{Guid.NewGuid()}");

    [Fact]
    public async Task A_seated_chief_an_agent_launched_ends_a_session_at_read_reply_and_it_is_audited()
    {
        ChiefRole("chief");
        Seat(chiefSession);
        var receipt = await Seated().HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal("chief", Assert.Single(ChiefRows()).Reason);
    }

    // Jz-6U: the seat's holder runs headless too, so it is a live lead through the runtime its keeper started, proven by that runtime's ancestry.
    [Theory]
    [InlineData(50, "ended")]
    [InlineData(60, "policy")]
    public async Task A_seated_headless_chief_is_the_chief_through_the_runtime_its_keeper_started(int parent, string expected)
    {
        ChiefRole("chief");
        Seat(chiefSession);
        var prior = source.Binding;
        source.Binding = s => s == chiefSession ? new(100, started) : prior(s);
        var keeper = credentials.Check(credentials.Mint(chiefSession, "h" + Guid.NewGuid().ToString("N"), 50, started, AgentProtocol.ScopeReadReply, 1, ["s57"]),
            new([new PeerProcess(50, started, "agent-bridge-host.exe")], true)).Accepted!;
        var receipt = await ChiefHandler(asked: null, by: $"agent:{Device}/{Guid.NewGuid()}",
            ancestry: _ => new([new(100, started, "copilot.exe"), new(parent, started, "agent-bridge-host.exe")], true)).HandleAsync(keeper, EndBody());
        Assert.Equal(expected, receipt.Reason ?? receipt.Outcome);
    }

    [Theory]
    [InlineData("other-role", false)]  // the seat's role is not the one agents.chiefRole names
    [InlineData("chief", true)]        // the seat names another session
    public async Task A_seat_that_does_not_name_this_session_for_this_role_is_no_chief(string seatRole, bool otherSession)
    {
        ChiefRole("chief");
        Seat(otherSession ? Guid.NewGuid().ToString() : chiefSession, seatRole);
        var receipt = await Seated().HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    [Fact]
    public async Task Clearing_the_chief_role_makes_the_seat_inert()
    {
        ChiefRole(null);
        Seat(chiefSession);
        var receipt = await Seated().HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    // Fail closed, like FleetAssignments: an unreadable or malformed seat seats nobody and is never overwritten.
    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"version":2,"role":"chief","session":"SESSION","since":"2026-01-01T00:00:00Z","from":"person"}""")]
    [InlineData("""{"version":1,"role":"chief","session":"not-a-session","since":"2026-01-01T00:00:00Z","from":"person","pid":100,"started":"2026-01-01T00:00:00Z"}""")]
    [InlineData("""{"version":1,"role":"chief","session":"SESSION","since":"2026-01-01T00:00:00Z","from":"person"}""")]   // no incarnation
    public async Task A_malformed_seat_seats_nobody_and_is_never_overwritten(string text)
    {
        ChiefRole("chief");
        text = text.Replace("SESSION", chiefSession);
        File.WriteAllText(SeatFile, text);
        var receipt = await Seated().HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.False(ChiefSeat.Write(Folder, new(1, "chief", chiefSession, started, "person", 100, started)));
        Assert.Equal(text, File.ReadAllText(SeatFile));
    }

    // Transfer only, one holder: once a seat exists for the role, a person-launched Chief is Chief only while the seat names it,
    // and an unreadable seat makes no one Chief.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_seat_for_the_role_is_the_only_holder_even_over_a_person_launched_chief(bool readable)
    {
        ChiefRole("chief");
        if (readable) { Seat(Guid.NewGuid().ToString()); } else { File.WriteAllText(SeatFile, "{not json"); }
        var receipt = await ChiefHandler().HandleAsync(ChiefCaller(), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    [Fact]
    public void The_seat_holds_one_session_and_refuses_what_it_cannot_name()
    {
        var next = Guid.NewGuid().ToString();
        Seat(chiefSession);
        Seat(next);
        Assert.Equal(next, ChiefSeat.Read(Folder).Seat!.Session);
        Assert.False(ChiefSeat.Write(Folder, new(1, "chief", "not-a-session", started, "person", 100, started)));
        Assert.False(ChiefSeat.Write(Folder, new(1, new string('a', 65), next, started, "person", 100, started)));
        Assert.Equal(next, JsonDocument.Parse(File.ReadAllText(SeatFile)).RootElement.GetProperty("session").GetString());
    }

    // r5080630975: an agent's --role chief launch is recorded as production records it (FleetGrantLaunch sends no session role, RoleFor
    // keeps no role), so it is no lead. Seated, it is the Chief as that recorded incarnation; a one-shot launch is never the Chief.
    [Theory]
    [InlineData(null, "ended")]
    [InlineData(SessionRoles.OneShot, "policy")]
    public async Task A_seated_chief_an_agent_launched_as_production_records_it_is_the_chief_and_never_one_shot(string? sessionRole, string expected)
    {
        ChiefRole("chief");
        Seat(chiefSession);
        var receipt = await ChiefHandler(asked: "chief", by: $"agent:{Device}/{Guid.NewGuid()}", sessionRole: sessionRole).HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal(expected, receipt.Reason ?? receipt.Outcome);
    }

    // r5081523497: a Make Chief press seats only a session that could then be the Chief, by the seat holder's own check: a one-shot
    // launch is refused and the holder kept, never evicted for a seat nobody can hold.
    [Theory]
    [InlineData(SessionRoles.OneShot, false)]
    [InlineData(null, true)]
    public void A_make_chief_press_seats_only_a_session_that_could_then_be_the_chief(string? sessionRole, bool seated)
    {
        ChiefRole("chief", restrictions: false);
        var holder = Guid.NewGuid().ToString();
        Seat(holder);
        var record = new LaunchProvenance(ChiefProvenance, _ => { });
        var request = Guid.NewGuid();
        record.Preparing(request, chiefSession, null, record.RoleFor("chief", $"agent:{Device}/{Guid.NewGuid()}"), depth: 1, sessionRole: sessionRole, agentOrigin: true);
        record.Bound(request, chiefSession, new(100, started));
        var launcher = new LaunchService(deliveryGate, source, probe, injector, null!, null!, null!,
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.Root, CodexHome = f.Root, ProvenanceFile = ChiefProvenance });
        var sessions = new SessionService(source, new(Device, "fixture", "windows", "1"), stops: stops, launcher: launcher);
        source.Binding = s => s == chiefSession ? new(100, started) : null;

        var (outcome, _, _) = ManageAgents.Apply(Folder, new(null, null, null, null, false, null, ChiefSessionNamed: true, ChiefSession: chiefSession),
            new(sessions.SeatableProcess, (_, _) => true));

        Assert.Equal((seated ? ManageOutcome.Done : ManageOutcome.Refused, seated ? chiefSession : holder), (outcome, ChiefSeat.Read(Folder).Seat!.Session));
    }

    // r5082045160: the seat reads role evidence from its bound incarnation's own record, so another launch whose keeper has not yet
    // named its session neither unseats the Chief nor stops a press (or a handoff) seating a session that could be the Chief.
    [Fact]
    public async Task An_unrelated_unfinished_launch_neither_unseats_the_chief_nor_blocks_a_press()
    {
        ChiefRole("chief", restrictions: false);
        Seat(chiefSession);
        var receipt = await ChiefHandler(asked: "chief", by: $"agent:{Device}/{Guid.NewGuid()}", pendingElsewhere: true).HandleAsync(ChiefCaller(depth: 1), EndBody());
        Assert.Equal("ended", receipt.Reason ?? receipt.Outcome);

        var holder = Guid.NewGuid().ToString();
        Seat(holder);
        var launcher = new LaunchService(deliveryGate, source, probe, injector, null!, null!, null!,
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.Root, CodexHome = f.Root, ProvenanceFile = ChiefProvenance });
        var sessions = new SessionService(source, new(Device, "fixture", "windows", "1"), stops: stops, launcher: launcher);
        source.Binding = s => s == chiefSession ? new(100, started) : null;
        var (outcome, _, _) = ManageAgents.Apply(Folder, new(null, null, null, null, false, null, ChiefSessionNamed: true, ChiefSession: chiefSession),
            new(sessions.SeatableProcess, (_, _) => true));
        Assert.Equal((ManageOutcome.Done, chiefSession), (outcome, ChiefSeat.Read(Folder).Seat!.Session));
    }

    // Q37: the seat binds the incarnation it was given. An agent's resume of an ended seated Chief, even one recorded as a lead, is a new
    // incarnation: not the Chief until a person's press (or the Chief's handoff) seats it.
    [Theory]
    [InlineData(false, "policy")]
    [InlineData(true, "ended")]
    public async Task An_agent_resuming_an_ended_seated_chief_is_not_the_chief_until_it_is_seated_again(bool reseated, string expected)
    {
        ChiefRole("chief");
        Seat(chiefSession);
        ChiefHandler(asked: null, by: $"agent:{Device}/{Guid.NewGuid()}");
        var resumed = ChiefHandler(asked: null, by: $"agent:{Device}/{Guid.NewGuid()}", sessionRole: SessionRoles.Lead, bound: new(101, started));
        if (reseated) { Seat(chiefSession, pid: 101); }
        var receipt = await resumed.HandleAsync(ChiefCaller(depth: 1, pid: 101), EndBody());
        Assert.Equal(expected, receipt.Reason ?? receipt.Outcome);
    }

    // r5080630945: only a missing file is no seat; a seat path that cannot be read as a file (a directory, an access error) seats no one.
    [Fact]
    public async Task A_seat_path_that_is_not_a_readable_file_is_unreadable_not_absent()
    {
        ChiefRole("chief");
        Directory.CreateDirectory(SeatFile);
        Assert.Equal((null, false), ChiefSeat.Read(Folder));
        var receipt = await ChiefHandler().HandleAsync(ChiefCaller(), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    sealed class FlushRecording(string path, List<string> events, string published) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
    {
        public override void Flush(bool flushToDisk)
        {
            events.Add($"flush:{flushToDisk} published:{(File.Exists(published) ? File.ReadAllText(published) : "")}");
            base.Flush(flushToDisk);
        }
    }

    // r5080630996: as config.json (DurableText, #7809), the new seat is on disk before the rename that publishes it.
    [Fact]
    public void A_new_seat_is_flushed_to_disk_while_the_old_one_still_stands()
    {
        Seat(chiefSession);
        var next = Guid.NewGuid().ToString();
        var events = new List<string>();
        Assert.True(ChiefSeat.Write(Folder, new(1, "chief", next, started, "person", 100, started), open: file => new FlushRecording(file, events, SeatFile)));
        Assert.Contains(events, e => e.StartsWith("flush:True", StringComparison.Ordinal) && e.Contains(chiefSession, StringComparison.Ordinal));
        Assert.Equal(next, ChiefSeat.Read(Folder).Seat!.Session);
        Assert.Empty(Directory.GetFiles(Folder, ChiefSeat.FileName + "*.tmp"));
    }
}
