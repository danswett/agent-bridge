using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class FleetHostBuildTests
{
    static readonly string Self = new('a', 32), Peer = new('b', 32);
    const string Minimum = "0.1.10000.0";

    [Theory]
    [InlineData("0.1.9999.0", false, false)]
    [InlineData("0.1.10000.0", false, true)]
    [InlineData("0.1.10000", false, true)]
    [InlineData("0.1.10001.0+commit", false, true)]
    [InlineData("0.1.10000.0+git-hash", false, true)]
    [InlineData("0.1.10000.0-preview", false, false)]
    [InlineData(null, false, true)]
    [InlineData("unavailable", false, true)]
    [InlineData("publishing", false, true)]
    [InlineData("account-changed", false, false)]
    [InlineData("off", false, false)]
    [InlineData("0.1.9999.0", true, true)]
    [InlineData("0.1.10000.0", false, false)]
    [InlineData("0.1.9999.0", false, true, true)]
    [InlineData("0.1.0", false, true, true)]
    public async Task Placement_skips_old_builds_and_rechecks_the_selected_host_build(string? version, bool stale, bool peerSelected, bool dev = false)
    {
        using var f = new Fixture();
        var now = DateTimeOffset.UtcNow;
        var credentials = new AgentCredentials(f.Root, Self);
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link();
        var roster = new Roster(version, stale, now, downgrade: version == Minimum && !peerSelected);
        var authorityRefusal = version is "account-changed" or "off";
        var minimum = dev ? "unknown" : Minimum;
        var unknown = dev || stale || version is null or "unavailable" or "publishing";
        var sends = new List<string>();
        var logs = new List<string>();
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        await using var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!, (_, _) => Task.FromResult(Candidate(Self, 2)), (_, sent) =>
            {
                sends.Add(sent.Target!);
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1, new(LaunchOutcome.Unconfirmed),
                    null, false, null, null, "unconfirmed"));
            }, log: logs.Add)
        { BuildRoster = roster, MinimumHostVersion = dev ? FleetHostBuild.Minimum("0.1.0", localDev: true) : Minimum };
        var receipt = await adapter.RunAsync(caller, input);
        if (authorityRefusal)
        {
            Assert.Empty(sends); Assert.Equal("unavailable", receipt.Reason); Assert.Null(receipt.Target);
        }
        else if (roster.Downgrade)
        {
            Assert.Empty(sends); Assert.Equal("policy", receipt.Reason); Assert.Equal(Peer, receipt.Target);
        }
        else { Assert.Equal(peerSelected ? Peer : Self, Assert.Single(sends)); }
        if (!authorityRefusal && (!peerSelected || unknown))
        {
            var warning = Assert.Single(logs, l => l.Contains(Peer) && l.Contains(minimum));
            Assert.Contains(unknown ? "unknown" : roster.Downgrade ? "0.1.9999.0" : version!, warning);
            Assert.Contains(minimum, receipt.PlacementReason);
        }
        Assert.True(Assert.Single(LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!.All()).Finished);
        Assert.Equal(authorityRefusal ? 0 : roster.Downgrade ? 1 : peerSelected ? 2 : 0, link.Reads);
    }

    [Theory]
    [InlineData("0.1.9999.0", 0)]
    [InlineData(null, 0)]
    [InlineData(null, 1)]
    [InlineData(null, 2)]
    [InlineData(null, 3)]
    public async Task Build_changes_during_the_final_probe_and_warnings_before_probe_failures_are_retained(
        string? finalVersion, int failingProbe)
    {
        using var f = new Fixture();
        var now = DateTimeOffset.UtcNow;
        var credentials = new AgentCredentials(f.Root, Self);
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var roster = new Roster(failingProbe == 0 ? Minimum : null, false, now, false);
        var link = new Link
        {
            OnProbe = read =>
            {
                if (failingProbe is 1 or 3) { throw new InvalidOperationException("fixture placement verb refused"); }
                if (read == 2) { roster.Version = finalVersion; }
            }
        };
        var requests = LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!;
        var sends = new List<string>();
        var logs = new List<string>();
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        await using var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), requests,
            (_, _) => failingProbe is 2 or 3 ? throw new TimeoutException("fixture later probe timed out") : Task.FromResult(Candidate(Self, 2)),
            (_, sent) =>
            {
                sends.Add(sent.Target!);
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1,
                    new(LaunchOutcome.Unconfirmed), null, false, null, null, "unconfirmed"));
            }, log: logs.Add)
        { BuildRoster = roster, MinimumHostVersion = Minimum };

        var receipt = await adapter.RunAsync(caller, input);
        // #7793: one host that cannot be observed (1 the peer, 2 this host) is passed over and the other takes the
        // launch; the request is refused, with the first failure's reason, only when neither can be (3).
        if (failingProbe == 3 || finalVersion is not null)
        {
            Assert.Empty(sends);
            Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
            Assert.Equal(failingProbe == 3 ? "unavailable" : "policy", receipt.Reason);
        }
        else { Assert.Equal(failingProbe == 1 ? Self : Peer, Assert.Single(sends)); }
        var warning = Assert.Single(logs, l => l.Contains(Peer) && l.Contains(Minimum));
        Assert.Contains(finalVersion ?? "unknown", warning);
        Assert.Contains(Peer, receipt.PlacementReason);
        Assert.Contains(finalVersion ?? "unknown", receipt.PlacementReason);
        Assert.Contains(Minimum, receipt.PlacementReason);
        Assert.True(Assert.Single(requests.All()).Finished);
    }

    [Fact]
    public void Prerelease_remains_outdated_when_the_minimum_has_build_metadata()
    {
        var now = DateTimeOffset.UtcNow;
        var health = new MachineHealth(new("0.1.10000.0-preview", now), null);
        Assert.Equal("outdated", FleetHostBuild.Read(health, Minimum + "+git-hash", now).Status);
    }

    [Theory]
    [InlineData("0.1.0-preview", "0.1.0")]
    [InlineData("0.1.0", "0.1.0-preview")]
    [InlineData("0.1.0-preview", "0.1.0+commit")]
    public void A_stable_build_outranks_a_prerelease_of_the_same_number_as_the_minimum(string host, string cli)
    {
        var minimum = FleetHostBuild.Minimum(host, cli);
        Assert.DoesNotContain('-', minimum.Split('+')[0]);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("outdated", FleetHostBuild.Read(new MachineHealth(new(host.Contains('-') ? host : cli, now), null), minimum, now).Status);
    }

    static FleetPlacementCandidate Candidate(string id, double queue = 0) => new(id,
        new(1, "", DateTimeOffset.UtcNow, 20, null, 4, null, 1, null, queue, null),
        new(id, DateTimeOffset.UtcNow, true, true, false, true, true));

    sealed class Mode : ILiteMode
    {
        public bool On => true;
        public long KillEpoch => 0;
        public void TurnOff(string why) { }
        public void RaiseEpoch(long epoch) { }
    }
    sealed class Link : IFleetLaunchLink
    {
        readonly PresenceSnapshot snapshot = new([new(Peer, "fake-host", "host", DateTimeOffset.UtcNow)], null);
        public string Self => FleetHostBuildTests.Self;
        public string Account => "fixture-account";
        public IReadOnlyList<PresenceEntry> Presence => [new(Peer, "fake-host", "host", DateTimeOffset.UtcNow)];
        public PresenceSnapshot AuthenticatedPresence => snapshot;
        public int Reads { get; private set; }
        public Action<int>? OnProbe { get; init; }
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Reads++;
            Assert.Equal(Peer, peerId); Assert.Equal(FleetAutoLaunch.Op, op);
            OnProbe?.Invoke(Reads);
            return Task.FromResult(JsonSerializer.SerializeToElement(Candidate(Peer), ProtocolJson.Options));
        }
    }
    sealed class Roster(string? version, bool stale, DateTimeOffset now, bool downgrade) : IScopedFleetRoster
    {
        int reads;
        public bool Downgrade => downgrade;
        public string? Version { get; set; } = version;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>([]);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            if (Version is "unavailable" or "publishing" or "off")
            {
                throw new InvalidOperationException(Version switch
                {
                    "unavailable" => "refused: local fleet registry unavailable: not-ready",
                    "publishing" => "refused: local fleet registry update is still being published",
                    _ => "refused: off: own-account messaging is off or killed"
                });
            }
            var observed = downgrade && ++reads > 1 ? "0.1.9999.0" : Version;
            FleetMachine Machine(string id, string? build, bool old = false) => new(id, true, [], Name: "fake-host",
                HasRegistryRecord: true, Order: ("1234567890abcdef", 1, now))
            { Health = build is null ? null : new(new(build, old ? now.AddMinutes(-2) : now), null) };
            return Task.FromResult(new FleetRosterSnapshot(Version == "account-changed" ? "wrong-account" : "fixture-account",
                [Machine(Self, Minimum), Machine(Peer, observed, stale)]));
        }
    }
}
