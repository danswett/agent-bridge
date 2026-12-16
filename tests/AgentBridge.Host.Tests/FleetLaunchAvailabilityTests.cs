using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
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

    (FleetRemoteLaunchSender, AgentCredential, Link, Roster, Mode) Open(bool online)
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
            () => (new EcdsaEnvelopeSigner(key), [4, .. point.X!, .. point.Y!])) { AvailabilityRoster = roster };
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
        public int FailReads;
        public AgentCredentials? Credentials;
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            Reads++;
            Assert.True(RegistryReads.FreshRequested);
            DuringRead?.Invoke();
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
