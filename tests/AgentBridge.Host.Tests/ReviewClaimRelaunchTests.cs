using AgentBridge.Blueprint.Briefs;
using System.Net;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReviewClaimRelaunchTests : IDisposable
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    const string Key = "review:danswett/agent-bridge#6894@" + Head + "/gpt";
    readonly string folder = Directory.CreateTempSubdirectory("ab-review-relaunch-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    readonly List<LaunchRequestRecord> records = [];
    readonly List<string> lines = [];
    readonly Actions actions = new();

    sealed class Actions : IReviewClaimActions
    {
        public string? Head = ReviewClaimRelaunchTests.Head;
        public bool Off;
        public int HeadReads;
        public readonly List<(string Key, string Prompt)> Relaunches = [];
        public readonly List<string> Sends = [];
        public bool RelaunchOff => Off;
        public Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct) { HeadReads++; return Task.FromResult(Head); }
        public Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct)
        { Relaunches.Add((claim.Key, prompt)); return Task.FromResult<string?>("req-" + Relaunches.Count); }
        public bool Sent = true;
        public Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct) { Sends.Add(text); return Task.FromResult(Sent); }
    }

    public void Dispose() => Directory.Delete(folder, true);

    string LedgerPath => Path.Combine(folder, ReviewRelaunchLedger.FileName);
    ReviewClaimSweeper Sweeper() => new(() => records, _ => false, () => [], () => (TimeSpan.FromMinutes(45), folder), time, lines.Add,
        new ReviewRelaunchLedger(LedgerPath, time), actions);

    void Launch(string id) => records.Add(new(id, LaunchRequestState.Failed, "hash", time.GetUtcNow(), time.GetUtcNow()) { Claim = Key });

    async Task Pass(ReviewClaimSweeper sweeper)
    {
        foreach (var claim in sweeper.Sweep()) { await sweeper.FollowAsync(claim, CancellationToken.None); }
    }

    [Fact]
    public async Task A_dead_claim_is_relaunched_once_with_the_same_key_and_a_second_death_escalates_once_even_after_a_restart()
    {
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        var (key, prompt) = Assert.Single(actions.Relaunches);
        Assert.Equal(Key, key);
        Assert.Contains(Head, prompt);
        Assert.Contains(lines, l => l == $"review-claim relaunched claim={Key} new=req-1");

        Launch("r2");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Contains(Key, Assert.Single(actions.Sends));
        Assert.Contains(lines, l => l == $"review-claim escalated claim={Key} sent=True new=-");

        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Single(actions.Sends);
    }

    [Fact]
    public async Task An_escalation_that_is_not_sent_stays_pending_and_a_later_pass_sends_it()
    {
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        actions.Sent = false;
        Launch("r2");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Single(actions.Sends);
        Assert.Null(new ReviewRelaunchLedger(LedgerPath, time).Get(Key).Entry!.EscalatedAt);
        Assert.Contains(lines, l => l == $"review-claim escalation pending claim={Key}");

        actions.Sent = true;
        await Pass(Sweeper());
        Assert.Equal(2, actions.Sends.Count);
        Assert.NotNull(new ReviewRelaunchLedger(LedgerPath, time).Get(Key).Entry!.EscalatedAt);
        Assert.Contains(lines, l => l == $"review-claim escalated claim={Key} sent=True new=-");
        Assert.Single(actions.Relaunches);

        await Pass(Sweeper());
        Assert.Equal(2, actions.Sends.Count);
    }

    // The in-memory released set starts empty after a restart, so the same dead launch is released again; the durable ledger alone
    // must then escalate it rather than relaunch it a second time.
    [Fact]
    public async Task After_a_restart_the_same_dead_claim_is_escalated_by_the_ledger_and_never_relaunched_again()
    {
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);

        time.Advance(TimeSpan.FromMinutes(5));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Contains(Key, Assert.Single(actions.Sends));
        Assert.Equal(2, lines.Count(l => l.StartsWith($"review-claim released claim={Key} ", StringComparison.Ordinal)));

        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Single(actions.Sends);
    }

    [Theory]
    [InlineData("fedcba9876543210fedcba9876543210fedcba98", "moved")]
    [InlineData(null, "head-unread")]
    public async Task A_moved_or_unread_head_is_released_with_no_relaunch_and_no_ledger_entry(string? live, string reason)
    {
        actions.Head = live;
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Empty(actions.Relaunches);
        Assert.Contains(lines, l => l == $"review-claim not relaunched claim={Key} reason={reason}");
        Assert.False(File.Exists(LedgerPath));
    }

    // P2b ships dark: with relaunch off (no agents.reviewClaims.relaunchWorkspace) a release reads no PR head, writes no ledger entry
    // and relaunches nothing, so turning it on later starts every claim with its one relaunch.
    [Fact]
    public async Task With_relaunch_off_a_release_reads_no_head_and_writes_no_ledger_entry()
    {
        actions.Off = true;
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Equal(0, actions.HeadReads);
        Assert.Empty(actions.Relaunches);
        Assert.False(File.Exists(LedgerPath));
        Assert.Contains(lines, l => l == $"review-claim not relaunched claim={Key} reason=off");
    }

    [Fact]
    public async Task An_unreadable_ledger_relaunches_and_escalates_nothing()
    {
        File.WriteAllText(LedgerPath, "{not json");
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Empty(actions.Relaunches);
        Assert.Empty(actions.Sends);
        Assert.Contains(lines, l => l == $"review-claim not relaunched claim={Key} reason=ledger-unreadable");
    }

    sealed class Reply(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public Uri? Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Asked = request.RequestUri; return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) }); }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"head\":{\"sha\":\"" + Head + "\"}}", Head)]
    [InlineData(HttpStatusCode.OK, "{\"head\":{\"sha\":\"not-a-sha\"}}", null)]
    [InlineData(HttpStatusCode.Forbidden, "{}", null)]
    public async Task The_live_head_is_read_from_the_pull_request(HttpStatusCode code, string body, string? expected)
    {
        var reply = new Reply(code, body);
        using var http = new HttpClient(reply);
        Assert.Equal(expected, await ReviewClaimSweeper.LiveHeadAsync(http, ReviewClaimSweeper.Parse(Key)!, CancellationToken.None));
        Assert.Equal("https://api.github.com/repos/danswett/agent-bridge/pulls/6894", reply.Asked!.ToString());
    }

    const string Roles = """{"reader-gpt":{"kind":"reviewer","agent":"copilot","models":[{"model":"gpt-6-sol","effort":"high"}],"brief":"Read only."}}""";

    (ReviewClaimHostActions Host, List<(AgentCredential Caller, JsonElement Body)> Sent, AgentCredential Caller) HostActions(string config)
    {
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), config);
        var caller = new AgentCredentials(folder, "machine").HostCaller(ReviewClaimHostActions.Principal);
        var sent = new List<(AgentCredential, JsonElement)>();
        return (new ReviewClaimHostActions(new HttpClient(), () => caller, (c, data) =>
        {
            sent.Add((c, data.Clone()));
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = "s-new" });
        }, folder), sent, caller);
    }

    // P2b: the relaunch is the catalog role reader-<family>, its brief before the head prompt, in agents.reviewClaims.relaunchWorkspace,
    // under the same claim key and a new request id, as the host's review-sweeper caller.
    [Fact]
    public async Task The_host_relaunch_launches_the_family_catalog_role_in_the_set_workspace_under_the_same_claim()
    {
        var (host, sent, caller) = HostActions("""{"agents":{"reviewClaims":{"relaunchWorkspace":"App"}},"fleet":{"roles":""" + Roles + "}}");
        Assert.False(host.RelaunchOff);

        Assert.Equal("s-new", await host.RelaunchAsync(ReviewClaimSweeper.Parse(Key)!, "Review it.", CancellationToken.None));
        var (who, body) = Assert.Single(sent);
        Assert.Same(caller, who);
        var r = body.Deserialize<LaunchRequest>(ProtocolJson.Options)!;
        Assert.True(Guid.TryParseExact(r.Request, "D", out _));
        Assert.Equal(("copilot", "App", "gpt-6-sol", "high", "reviewer", Key, "Read only.\n\nReview it."),
            (r.Agent, r.Workspace, r.Model, r.Effort, r.DisplayRole, r.Claim, r.Prompt));
        Assert.Null(AgentLaunchRequestCheck.Check(body, [], false));
    }

    // r5091685042 (Eng R8): a reader class with a briefRole relaunches with its brief composed as launch does, the provider taken from the
    // claim's repository form (owner/repo is GitHub, org/project/repo is ADO); an unrecognised form is refused and logged, never guessed.
    [Theory]
    [InlineData("danswett/agent-bridge", "github")]
    [InlineData("org/project/repo", "ado")]
    [InlineData("solo", null)]
    public async Task A_reader_class_with_a_brief_role_relaunches_with_the_brief_for_its_repository_form(string repository, string? provider)
    {
        var (host, sent, _) = HostActions("""{"agents":{"reviewClaims":{"relaunchWorkspace":"App"}},"fleet":{"roles":{"reader-gpt":{"kind":"reviewer","agent":"copilot","models":[{"model":"m"}],"briefRole":"reviewer"}}}}""");
        var log = new List<string>();
        host.Log = log.Add;
        var claim = ReviewClaimSweeper.Parse(Key)! with { Repository = repository };
        var session = await host.RelaunchAsync(claim, "Review it.", CancellationToken.None);
        if (provider is null)
        {
            Assert.Null(session);
            Assert.Empty(sent);
            Assert.Equal($"review-claim relaunch not sent claim={Key} reason=no provider for repository solo", Assert.Single(log));
            return;
        }
        Assert.Equal("s-new", session);
        Assert.Equal(LaunchBrief.Compose("reviewer", provider, "Review it.").Brief!.Prompt,
            Assert.Single(sent).Body.Deserialize<LaunchRequest>(ProtocolJson.Options)!.Prompt);
    }

    [Theory]
    [InlineData("""{"fleet":{"roles":""" + Roles + "}}")]
    [InlineData("""{"agents":{"reviewClaims":{"relaunchWorkspace":"App"}},"fleet":{"roles":{"reader-sonnet":{"kind":"reviewer","agent":"copilot","models":[{"model":"m"}]}}}}""")]
    [InlineData("""{"agents":{"reviewClaims":{"relaunchWorkspace":"App"}},"fleet":{"roles":{"reader-gpt":{"kind":"reviewer","models":[{"model":"m"}]}}}}""")]
    public async Task Without_a_relaunch_workspace_a_family_role_or_its_agent_nothing_is_launched(string config)
    {
        var (host, sent, _) = HostActions(config);
        Assert.Equal(!config.Contains("relaunchWorkspace"), host.RelaunchOff);
        Assert.Null(await host.RelaunchAsync(ReviewClaimSweeper.Parse(Key)!, "Review it.", CancellationToken.None));
        Assert.Empty(sent);
    }

    const string Holder = "6ad257a4-ad2b-418d-9e4f-768c03114e23";
    const string HolderNode = "agent_bridge_6ad257a4ad2b418d";

    sealed class Seats(SeatHolder holder) : IRoleSeatClient
    {
        public readonly List<string> Read = [];
        public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default) { Read.Add(roleName); return Task.FromResult(holder); }
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    sealed class Roster(params FleetMachine[] machines) : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>(machines);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot("account-a", machines));
    }

    sealed class Sender(LiteKind kind) : ILiteSender
    {
        public bool Throws;
        public readonly List<(AgentCredential Caller, LiteSendInput Input)> Sent = [];
        public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct)
        {
            Sent.Add((caller, input));
            return Throws ? throw new IOException("relay gone") : Task.FromResult(new LiteOutcome(kind, null, "r"));
        }
    }

    static FleetMachine Machine(string node) =>
        new("dev-quality", true, [new FleetSession(node, "Quality", "idle", DateTimeOffset.UnixEpoch, SessionId: Holder)]);

    // P2c: a claim that died twice is escalated with one send to the holder of agents.reviewClaims.escalateRole's seat, found in the
    // roster by its full session id and sent to its node with that seat, as the host's review-sweeper caller.
    [Fact]
    public async Task The_escalation_is_one_seat_fenced_send_to_the_escalate_role_holder_as_the_host_caller()
    {
        var (host, _, caller) = HostActions("""{"agents":{"reviewClaims":{"escalateRole":"quality"}}}""");
        var seats = new Seats(new(null, RoleSeatId.For("quality"), Holder, 4));
        var sender = new Sender(LiteKind.Queued);
        (host.Seats, host.Roster, host.Sender, host.Log) = (seats, new Roster(Machine(HolderNode)), sender, lines.Add);

        Assert.True(await host.EscalateAsync(ReviewClaimSweeper.Parse(Key)!, "A reader is needed.", CancellationToken.None));

        Assert.Equal(["quality"], seats.Read);
        var (who, input) = Assert.Single(sender.Sent);
        Assert.Same(caller, who);
        Assert.Equal(("dev-quality", HolderNode, "A reader is needed.", new RoleSeatPut(RoleSeatId.For("quality"), 4, Holder)),
            (input.Machine, input.Session, input.Text, input.Seat));
        Assert.Empty(lines);
    }

    // P2c: no role set, an unread seat, no holder, no roster row, or a send that is refused or throws: one log line, no retry, false.
    [Theory]
    [InlineData("no-role", 0, 0)]
    [InlineData("seat-error", 1, 0)]
    [InlineData("no-holder", 1, 0)]
    [InlineData("no-row", 1, 0)]
    [InlineData("send-refused", 1, 1)]
    [InlineData("send-error", 1, 1)]
    public async Task A_failed_escalation_logs_its_reason_once_and_is_never_retried(string reason, int seatReads, int sends)
    {
        var (host, _, _) = HostActions(reason == "no-role" ? "{}" : """{"agents":{"reviewClaims":{"escalateRole":"quality"}}}""");
        var seats = new Seats(reason switch
        {
            "seat-error" => new("unavailable", RoleSeatId.For("quality"), null, 0),
            "no-holder" => new(null, RoleSeatId.For("quality"), null, 0),
            _ => new(null, RoleSeatId.For("quality"), Holder, 4),
        });
        var sender = new Sender(reason == "send-refused" ? LiteKind.Refused : LiteKind.Delivered) { Throws = reason == "send-error" };
        (host.Seats, host.Roster, host.Sender, host.Log) = (seats, new Roster(Machine(reason == "no-row" ? "agent_bridge_0000000000000000" : HolderNode)), sender, lines.Add);

        Assert.False(await host.EscalateAsync(ReviewClaimSweeper.Parse(Key)!, "A reader is needed.", CancellationToken.None));

        Assert.Equal((seatReads, sends), (seats.Read.Count, sender.Sent.Count));
        Assert.Equal($"review-claim escalation not sent claim={Key} reason={reason}", Assert.Single(lines));
    }
}
