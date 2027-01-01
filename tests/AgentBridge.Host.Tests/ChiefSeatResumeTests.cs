using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// S59 (owner, Dec 31, 2026 22:05 PT): a session this host launched stays this host's launch when the host itself resumes it into a new
// keeper runtime, so a person can still make it the Chief and a seated Chief keeps its seat; a person's press may also seat a live session
// whose launch record was lost, but never a one-shot.
public sealed class ChiefSeatResumeTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    const string Session = "8b2c3d4e-5f60-4a7b-9c8d-0e1f2a3b4c5d";
    static readonly DateTimeOffset Before = DateTimeOffset.UtcNow.AddHours(-1);
    string Seats => Directory.CreateDirectory(Path.Combine(f.Root, "host")).FullName;

    // An app update's resume of the session into a new keeper whose runtime (pid 7100) registers at once.
    sealed class Resuming(Fixture f, Guid key, string dir) : IHeadlessLauncher
    {
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public IReadOnlyList<HeadlessSuspended> Suspended() => [new(key, Session, dir, "gpt-6.1-sol", true, 1)];
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
        {
            f.CopilotSession(Session, 7100, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
            f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", DateTimeOffset.UtcNow);
            start.Committed?.Invoke(session);
            return Task.FromResult<string?>(null);
        }
        // Its keeper also runs the live runtime a lost-record seat finds (7300), when it is that keeper's.
        public int Also, KeeperFails;
        public bool Proven = true;
        public Action? OnOwns;
        public bool Owns(Guid k, SessionProcess process) { OnOwns?.Invoke(); return Proven && k == key && (process.Id == 7100 || process.Id == Also); }
        public Guid? KeeperOf(string session, SessionProcess process) =>
            KeeperFails-- > 0 ? throw new IOException("the launch store is busy") : session == Session && Owns(key, process) ? key : null;
    }

    SessionService Sessions(LaunchService launcher) => new(source, new("dev", "fixture", "windows", "1"), launcher: launcher);

    static AgentsChange MakeChief(string session) => new(null, null, null, null, true, "chief", ChiefSessionNamed: true, ChiefSession: session);

    // Launched here headless as pid 7099, then resumed by an app update into its keeper's new runtime.
    LaunchService ResumedAfterAnUpdate(Action<LaunchService>? before = null, bool recorded = true, int also = 0, int keeperFails = 0)
    {
        var key = Guid.NewGuid();
        var launcher = Launcher(Config(), headless: new Resuming(f, key, app) { Also = also, KeeperFails = keeperFails }, follow: TimeSpan.FromSeconds(30));
        if (recorded)
        {
            launcher.Provenance.Preparing(key, Session, headless: true);
            launcher.Provenance.Bound(key, Session, new(7099, Before));
        }
        before?.Invoke(launcher);
        launcher.ResumeSuspended(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => logged.ToArray().Any(l => l.Contains("registered (pid 7100)")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged.ToArray()));
        return launcher;
    }

    [Fact]
    public void A_session_resumed_after_an_app_update_can_still_be_made_Chief()
    {
        var sessions = Sessions(ResumedAfterAnUpdate());
        var (outcome, _, detail) = ManageAgents.Apply(Seats, MakeChief(Session), new(sessions.PersonSeatableProcess, (_, _) => true, sessions.RecordSeat));
        Assert.True(outcome == ManageOutcome.Done, detail);
        Assert.Equal((Session, 7100), (ChiefSeat.Read(Seats).Seat!.Session, ChiefSeat.Read(Seats).Seat!.Pid));
        Assert.NotNull(sessions.SeatableProcess(Session));
    }

    [Fact]
    public void A_Chief_keeps_its_seat_when_the_host_resumes_its_session()
    {
        Assert.True(ChiefSeat.Write(Seats, new(ChiefSeat.Version, "chief", Session, Before, "person", 7099, Before)));
        var launcher = ResumedAfterAnUpdate(l => ChiefSeat.Track(l, Seats));
        var live = source.ProcessOf(Session)!;
        var seat = ChiefSeat.Read(Seats).Seat!;
        Assert.True(live.Is(seat.Pid, seat.Started.UtcTicks), $"seat {seat.Pid}, live {live.Id}");
        Assert.Equal(live, Sessions(launcher).SeatableProcess(Session));
    }

    // A live session in an approved workspace whose launch record was lost (expired or pruned).
    async Task<LaunchService> LiveWithoutRecord(string? sessionRole = null, int? recorded = null)
    {
        Live(Session, 7300);
        Resumable(Session, app, "lost record");
        await source.RefreshAsync();
        var launcher = Launcher(Config());
        if (recorded is { } pid)
        {
            var key = Guid.NewGuid();
            launcher.Provenance.Preparing(key, Session, sessionRole: sessionRole);
            launcher.Provenance.Bound(key, Session, pid == 7300 ? source.ProcessOf(Session)! : new(pid, Before));
        }
        return launcher;
    }

    [Fact]
    public async Task A_person_can_seat_a_live_session_whose_launch_record_was_lost()
    {
        var launcher = await LiveWithoutRecord();
        var sessions = Sessions(launcher);
        Assert.Null(sessions.SeatableProcess(Session));
        var (outcome, _, detail) = ManageAgents.Apply(Seats, MakeChief(Session), new(sessions.PersonSeatableProcess, (_, _) => true, sessions.RecordSeat));
        Assert.True(outcome == ManageOutcome.Done, detail);
        Assert.Equal((Session, 7300), (ChiefSeat.Read(Seats).Seat!.Session, ChiefSeat.Read(Seats).Seat!.Pid));
        // Recorded as it was seated, so the seat's holder check reads it.
        Assert.Equal(source.ProcessOf(Session), sessions.SeatableProcess(Session));
    }

    // r5115108893: a headless session seated with its record lost is recorded under its keeper's launch, so the host's next resume moves the seat.
    // r5115226177: a keeper that cannot be read refuses the press to be tried again, never recorded under a key no resume can follow.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_headless_session_seated_with_its_record_lost_keeps_its_seat_when_the_host_resumes_it(int keeperFails)
    {
        await LiveWithoutRecord();
        ResumedAfterAnUpdate(l =>
        {
            ChiefSeat.Track(l, Seats);
            var sessions = Sessions(l);
            var access = new ManageAgents.SeatAccess(sessions.PersonSeatableProcess, (_, _) => true, sessions.RecordSeat);
            if (keeperFails > 0)
            {
                var (refused, _, said) = ManageAgents.Apply(Seats, MakeChief(Session), access);
                Assert.Equal((ManageOutcome.Failed, null), (refused, ChiefSeat.Read(Seats).Seat));
                Assert.Contains("try again", said);
            }
            var (outcome, _, detail) = ManageAgents.Apply(Seats, MakeChief(Session), access);
            Assert.True(outcome == ManageOutcome.Done, detail);
            f.Processes.Exit(AgentKind.Copilot, 7300);
        }, recorded: false, also: 7300, keeperFails: keeperFails);
        Assert.Equal(7100, ChiefSeat.Read(Seats).Seat!.Pid);
    }

    // r5115108906: a stop between the record following the resume and the seat's write leaves the seat behind; the next start moves it on.
    [Fact]
    public void A_seat_left_behind_by_a_stop_after_the_record_followed_is_moved_on_at_the_next_start()
    {
        Assert.True(ChiefSeat.Write(Seats, new(ChiefSeat.Version, "chief", Session, Before, "person", 7099, Before)));
        ResumedAfterAnUpdate();
        Assert.Equal(7099, ChiefSeat.Read(Seats).Seat!.Pid);
        var restarted = Launcher(Config());
        ChiefSeat.Track(restarted, Seats);
        var seat = ChiefSeat.Read(Seats).Seat!;
        Assert.True(source.ProcessOf(Session)!.Is(seat.Pid, seat.Started.UtcTicks), $"seat {seat.Pid}");
    }

    // r5115108922: a press whose seat already names the live process, but whose launch record was lost, restores the record, audited.
    [Fact]
    public async Task A_press_on_a_seat_whose_launch_record_was_lost_restores_the_record()
    {
        var sessions = Sessions(await LiveWithoutRecord());
        var live = source.ProcessOf(Session)!;
        Assert.True(ChiefSeat.Write(Seats, new(ChiefSeat.Version, "chief", Session, Before, "person", live.Id, live.StartedAt!.Value)));
        var audited = new List<string>();
        var (outcome, _, detail) = ManageAgents.Apply(Seats, MakeChief(Session),
            new(sessions.PersonSeatableProcess, (_, o) => { audited.Add(o); return true; }, sessions.RecordSeat, sessions.Unrecorded));
        Assert.True(outcome == ManageOutcome.Done, detail);
        Assert.Equal(["attempted", "done"], audited);
        Assert.Equal(live, sessions.SeatableProcess(Session));
    }

    // r5115226201: the seat's holder check after the host resumed the seated Chief, by the keeper-rooted credential its new runtime uses (Jz-6U).
    static readonly DateTimeOffset KeeperStart = DateTimeOffset.UtcNow.AddMinutes(-2);
    static AgentCredential KeeperCredential() => new("cred", Session, "h" + Guid.NewGuid().ToString("N"), 50, KeeperStart, AgentProtocol.ScopeReadReply, 0, [],
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));

    [Theory]
    [InlineData(false, true, true)]    // the record follows the resume at the check itself
    [InlineData(true, true, true)]     // the record followed, and a stop left the seat on its predecessor
    [InlineData(false, false, false)]  // a runtime its launch's keeper does not prove is never the Chief
    public async Task A_seated_Chief_the_host_resumed_is_still_the_Chief_only_under_its_own_keeper(bool followedFirst, bool proven, bool chief)
    {
        var key = Guid.NewGuid();
        var launcher = Launcher(Config(), headless: new Resuming(f, key, app) { Proven = proven });
        launcher.Provenance.Preparing(key, Session, headless: true);
        launcher.Provenance.Bound(key, Session, new(7099, Before));
        f.CopilotSession(Session, 7100, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
        f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", DateTimeOffset.UtcNow);
        await source.RefreshAsync();
        var live = source.ProcessOf(Session)!;
        var sessions = new SessionService(source, new("dev", "fixture", "windows", "1"), launcher: launcher)
        {
            Ancestry = pid => new(pid == live.Id ? [new(live.Id, live.StartedAt!.Value, "copilot.exe"), new(50, KeeperStart, "agent-bridge-host.exe")] : [], true),
        };
        if (followedFirst) { Assert.NotEmpty(launcher.Follow(Session, live)); }
        Assert.Equal(chief, sessions.HoldsSeat(KeeperCredential(), 7099, Before));
    }

    // r5115322055: a launch of the session prepared while its keeper is checked (outside the record's lock) leaves it unfinished, so
    // neither its record nor the Chief seat follows.
    [Fact]
    public async Task A_launch_prepared_while_the_keeper_is_checked_keeps_the_record_and_seat_from_following()
    {
        Assert.True(ChiefSeat.Write(Seats, new(ChiefSeat.Version, "chief", Session, Before, "person", 7099, Before)));
        var key = Guid.NewGuid();
        var resuming = new Resuming(f, key, app);
        var launcher = Launcher(Config(), headless: resuming);
        launcher.Provenance.Preparing(key, Session, headless: true);
        launcher.Provenance.Bound(key, Session, new(7099, Before));
        ChiefSeat.Track(launcher, Seats);
        f.CopilotSession(Session, 7100, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
        f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", DateTimeOffset.UtcNow);
        await source.RefreshAsync();
        resuming.OnOwns = () => { resuming.OnOwns = null; launcher.Provenance.Preparing(Guid.NewGuid(), Session, headless: true); };
        Assert.Empty(launcher.Follow(Session, source.ProcessOf(Session)!));
        Assert.Equal(7099, ChiefSeat.Read(Seats).Seat!.Pid);
    }

    // r5115322072: while an earlier process's recovery holds its tree, a person record beside it would keep the hold from being released.
    [Fact]
    public async Task A_session_still_being_recovered_is_not_seated_until_it_is_tried_again()
    {
        var launcher = await LiveWithoutRecord();
        var key = Guid.NewGuid();
        var earlier = new SessionProcess(7299, Before);
        launcher.Provenance.Preparing(key, Session, "fleet", agentOrigin: true);
        launcher.Provenance.Bound(key, Session, earlier);
        Assert.True(launcher.Provenance.HoldRecoveryTree(Session, earlier, pending: true));
        var sessions = Sessions(launcher);
        var (outcome, _, said) = ManageAgents.Apply(Seats, MakeChief(Session), new(sessions.PersonSeatableProcess, (_, _) => true, sessions.RecordSeat));
        Assert.Equal((ManageOutcome.Failed, null), (outcome, ChiefSeat.Read(Seats).Seat));
        Assert.Contains("still being recovered", said);
        Assert.True(launcher.Provenance.IsAgentLaunched(Session, earlier));
    }

    [Theory]
    [InlineData(7300)]  // its live process's record says one-shot
    [InlineData(7299)]  // an earlier incarnation's record says one-shot
    public async Task A_one_shot_still_cannot_be_made_Chief(int recorded)
    {
        var sessions = Sessions(await LiveWithoutRecord(SessionRoles.OneShot, recorded));
        var (outcome, _, _) = ManageAgents.Apply(Seats, MakeChief(Session), new(sessions.PersonSeatableProcess, (_, _) => true, sessions.RecordSeat));
        Assert.Equal((ManageOutcome.Refused, null), (outcome, ChiefSeat.Read(Seats).Seat));
    }
}
