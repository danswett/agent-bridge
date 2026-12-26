using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetLaunchAvailabilityTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-launch-availability-").FullName;
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    const string Target = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_roster_availability_decides_launch_with_no_HA_connection(bool online)
    {
        var (sender, caller, link, roster, _) = Open(online);
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal(1, roster.Reads);
        Assert.Equal(online ? LaunchOutcome.Started : LaunchOutcome.Refused, result.Result.Outcome);
        Assert.Equal(online ? null : "target-offline", result.Reason);
        Assert.Equal(online ? 1 : 0, link.Launches);
    }

    [Theory]
    [InlineData("account", "policy")]
    [InlineData("kill", "kill-switch")]
    [InlineData("offline", "target-offline")]
    [InlineData("credential", "policy")]
    public async Task A_host_or_authority_change_during_the_fresh_read_sends_nothing(string change, string reason)
    {
        var (sender, caller, link, roster, mode) = Open(true);
        roster.DuringRead = () =>
        {
            if (change == "account") { link.Account = "other"; }
            if (change == "kill") { mode.On = false; }
            if (change == "offline") { link.Presence = []; }
            if (change == "credential") { roster.Credentials!.Revoke(caller.Session, "fixture"); }
        };
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, reason), (result.Result.Outcome, result.Reason));
        Assert.Equal(0, link.Launches);
    }

    // Owner (Dec 14): never refused for the host's own bookkeeping. A roster that can't be read twice skips only the availability precheck;
    // it never falls back to presence, which still has to name the target.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unavailable_or_invalidated_native_roster_skips_only_the_availability_precheck(bool invalidated)
    {
        var (sender, caller, link, roster, _) = Open(true);
        roster.Unavailable = !invalidated;
        roster.Invalidated = invalidated;
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Started, 2, 1), (result.Result.Outcome, roster.Reads, link.Launches));
    }

    [Fact]
    public async Task An_unread_roster_still_sends_nothing_to_a_host_presence_does_not_name()
    {
        var (sender, caller, link, roster, _) = Open(true);
        roster.Unavailable = true;
        link.Presence = [];
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, "target-offline"), (result.Result.Outcome, result.Reason));
        Assert.Equal(0, link.Launches);
    }

    // Dec 15: a sender still publishing its own registry update after a restart waits it out rather than refusing.
    [Fact]
    public async Task A_roster_read_still_publishing_is_waited_out_then_the_launch_is_sent()
    {
        var (sender, caller, link, roster, _) = Open(true);
        roster.PendingReads = 4;
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Started, 5, 1), (result.Result.Outcome, roster.Reads, link.Launches));
    }

    // #7659 follow-up: a registry that is not ready yet is waited out too; one the relay cannot serve (unsupported) is not.
    [Theory]
    [InlineData("refused: local fleet registry unavailable: not-ready", 5, null)]
    [InlineData("refused: local fleet registry unavailable: unsupported: relay does not advertise registryStreamV1", 2, "roster-registryUnavailable")]
    public async Task Only_a_transient_registry_reason_is_waited_out(string message, int reads, string? unread)
    {
        string? refused = null;
        var (sender, caller, link, roster, _) = Open(true, refused: why => refused = why);
        (roster.PendingReads, roster.PendingMessage) = (4, message);
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Started, reads, 1, unread), (result.Result.Outcome, roster.Reads, link.Launches, refused));
    }

    // #7659 follow-up: a read that stays pending is waited out only until the same 30 s deadline, then the launch is sent unchecked.
    [Fact]
    public async Task A_roster_read_pending_past_the_deadline_stops_waiting()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        string? refused = null;
        var (sender, caller, link, roster, _) = Open(true, clock, why => refused = why);
        roster.PendingReads = int.MaxValue;
        var send = sender.SendAsync(caller, Input(), CancellationToken.None);
        for (var i = 0; i < 400 && !send.IsCompleted; i++) { clock.Advance(FleetRemoteLaunchSender.PendingRetry); await Task.Delay(1); }
        var result = await send;

        Assert.Equal((LaunchOutcome.Started, 1, "roster-publicationPending"), (result.Result.Outcome, link.Launches, refused));
        Assert.InRange(roster.Reads, 100, 125);
    }

    // Dec 15: a refused roster read says which refusal it was, in a fixed word, never the message.
    [Theory]
    [InlineData("refused: off: own-account messaging is off or killed", "roster-off")]
    [InlineData("refused: notConnected: this host has no relay connection right now (signed in as account ...1234)", "roster-notConnected")]
    [InlineData("refused: notSameAccount: this host is signed in as account ...1234 but its relay connection is for account ...5678", "roster-notSameAccount")]
    [InlineData("refused: this host isn't connected to the relay", "roster-disconnected")]
    [InlineData("refused: the fleet connection changed during lookup", "roster-connectionChanged")]
    [InlineData("refused: the fleet connection has no authenticated account scope", "roster-accountChanged")]
    [InlineData("refused: the host account changed during lookup", "roster-accountChanged")]
    [InlineData("refused: local fleet registry update is still being published", "roster-publicationPending")]
    [InlineData("refused: fleet membership changed during lookup", "roster-membershipChanged")]
    [InlineData("refused: retained fleet history expired", "roster-retainedChanged")]
    [InlineData("refused: local fleet registry unavailable: not-ready", "roster-registryUnavailable")]
    [InlineData("something else", "roster-InvalidOperationException")]
    public void A_refused_roster_read_names_its_refusal(string message, string cause) =>
        Assert.Equal(cause, FleetRemoteLaunchSender.RosterCause(new InvalidOperationException(message)));

    // Eng (#7524 follow-up): one failed roster read is read again, and a second read that succeeds sends the launch.
    [Fact]
    public async Task A_roster_read_that_fails_once_is_read_again_before_sending()
    {
        var (sender, caller, link, roster, _) = Open(true);
        roster.FailReads = 1;
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Started, 2, 1), (result.Result.Outcome, roster.Reads, link.Launches));
    }

    [Fact]
    public async Task Another_accounts_roster_cannot_select_a_target()
    {
        var (sender, caller, link, roster, _) = Open(true);
        roster.Account = "other";
        var result = await sender.SendAsync(caller, Input(), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, "policy"), (result.Result.Outcome, result.Reason));
        Assert.Equal(0, link.Launches);
    }

    (FleetRemoteLaunchSender, AgentCredential, Link, Roster, Mode) Open(bool online, TimeProvider? clock = null, Action<string>? refused = null)
    {
        var credentials = new AgentCredentials(folder, "machine");
        var started = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, started,
            AgentProtocol.ScopeReadReplyLaunch);
        var caller = credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "fixture")], true)).Accepted!;
        var roster = new Roster(online) { Credentials = credentials };
        var link = new Link();
        var mode = new Mode();
        var point = key.ExportParameters(false).Q;
        var sender = new FleetRemoteLaunchSender(link, credentials, mode,
            () => (new EcdsaEnvelopeSigner(key), [4, .. point.X!, .. point.Y!]), clock) { AvailabilityRoster = roster, RosterRefused = refused };
        return (sender, caller, link, roster, mode);
    }

    static FleetLaunchInput Input() => new(1, Guid.NewGuid(), Guid.Empty, "Fixture", "App", "claude",
        Target: Target, Permissions: "ask", Prompt: "fixture");

    sealed class Roster(bool online) : IScopedFleetRoster
    {
        public int Reads;
        public string Account = "123";
        public Action? DuringRead;
        public bool Unavailable, Invalidated;
        public int FailReads, PendingReads;
        public string PendingMessage = "refused: local fleet registry update is still being published";
        public AgentCredentials? Credentials;
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            Reads++;
            Assert.True(RegistryReads.FreshRequested);
            DuringRead?.Invoke();
            if (Reads <= PendingReads) { throw new InvalidOperationException(PendingMessage); }
            if (Unavailable || Reads <= FailReads) { throw new InvalidOperationException("fixture registry unavailable"); }
            return Task.FromResult(new FleetRosterSnapshot(Account,
                [new(Target, online, [], LastSeen: DateTimeOffset.UtcNow)])
            {
                Completion = build => Invalidated ? throw new InvalidOperationException("fixture connection changed") : build()
            });
        }
    }

    sealed class Link : IFleetLaunchLink
    {
        public string Self => new('b', 32);
        public string Account { get; set; } = "123";
        public IReadOnlyList<PresenceEntry> Presence { get; set; } = [new(Target, "Fixture", "host", DateTimeOffset.UtcNow)];
        public int Launches;
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Assert.Equal(Target, peerId);
            Assert.Equal("123", account);
            Assert.Equal(FleetRemoteLaunch.Op, op);
            Launches++;
            var input = request.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
            return Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null,
                new(LaunchOutcome.Started) { Session = Guid.NewGuid().ToString("D") }, input, null), ProtocolJson.Options));
        }
    }

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) { }
    }
}
