using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

// Owner 13:4x (Dec 12): a fleet launch naming a catalog seat role claims that seat once its session registers on this host.
public sealed class RoleSeatLaunchHookTests
{
    sealed class Launcher : ISessionLauncher
    {
        public event Action<Guid, string>? RequestRegistered;
        public event Action<Guid>? RequestFailed;
        public event Action<Guid, string?>? RequestFollowingEnded;
        public void Register(Guid key, string session) => RequestRegistered?.Invoke(key, session);
        public void Fail(Guid key) => RequestFailed?.Invoke(key);
        public void EndFollowing(Guid key) => RequestFollowingEnded?.Invoke(key, null);
        public bool Available => true;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    sealed class Seats : IRoleSeatClient
    {
        public readonly List<(string Role, string Class, string Session, Guid Activation)> Claims = [];
        public Func<SeatClaim> Answer = () => new(null, Guid.NewGuid(), 1);
        public Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, Guid activationId, CancellationToken ct)
        { lock (Claims) { Claims.Add((roleName, roleClass, sessionId, activationId)); } return Task.FromResult(Answer()); }
        public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct) => throw new NotSupportedException();
        public Task EndAsync(string roleName, string sessionId, CancellationToken ct) => throw new NotSupportedException();
    }

    const string Session = "77777777-7777-4777-8777-777777777777";

    [Theory]
    [InlineData("started")]
    [InlineData("late")]
    [InlineData("follow-ended")]
    [InlineData("failed")]
    [InlineData("unseated")]
    [InlineData("unavailable")]
    public async Task A_seat_role_is_claimed_once_for_the_session_that_registered_and_never_fails_the_launch(string mode)
    {
        var (launcher, seats, log) = (new Launcher(), new Seats(), new List<string>());
        if (mode == "unavailable") { seats.Answer = () => throw new IOException("relay down"); }
        if (mode == "unseated") { seats.Answer = () => new("held", Guid.NewGuid(), 0); }
        var key = Guid.NewGuid();
        var request = new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", FleetName = "w", SeatRole = "lane-native", SeatClass = "builder" };
        var hook = new RoleSeatLaunchHook(launcher, seats, l => { lock (log) { log.Add(l); } });
        var result = await hook.Wrap((_, _, start) => start())(request, "agent:x", () => Task.FromResult(mode switch
        {
            "late" or "follow-ended" => new LaunchResult(LaunchOutcome.Unconfirmed) { Session = Session },
            "failed" => new LaunchResult(LaunchOutcome.Failed, "closed"),
            _ => new LaunchResult(LaunchOutcome.Started) { Session = Session },
        }));
        Assert.Equal(mode switch { "late" or "follow-ended" => LaunchOutcome.Unconfirmed, "failed" => LaunchOutcome.Failed, _ => LaunchOutcome.Started }, result.Outcome);
        if (mode is "late" or "follow-ended") { Assert.Empty(seats.Claims); }
        // Following ended unregistered: a registration seen later is not this launch's, so it claims nothing.
        if (mode == "follow-ended") { launcher.EndFollowing(key); }
        launcher.Register(key, Session);   // a second (or late) registration claims nothing more
        if (mode is "failed" or "follow-ended") { Assert.Empty(seats.Claims); return; }
        Assert.Equal([("lane-native", "builder", Session, key)], seats.Claims);
        lock (log)
        {
            Assert.Single(log, l => l.StartsWith("role seat: role=lane-native session=77777777", StringComparison.Ordinal)
                && l.Contains(mode switch { "unseated" => "not claimed (held)", "unavailable" => "not claimed (unavailable", _ => "claimed epoch=1" }, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_launch_without_a_seat_role_claims_nothing()
    {
        var (launcher, seats) = (new Launcher(), new Seats());
        var key = Guid.NewGuid();
        var hook = new RoleSeatLaunchHook(launcher, seats, _ => { });
        await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = key.ToString("D"), FleetName = "w" }, "agent:x",
            () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
        launcher.Register(key, Session);
        Assert.Empty(seats.Claims);
    }

    // The wire: seatRole is a role name and needs its catalog kind (displayRole); absent, the input binds exactly as before.
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("lane-native", "builder", true)]
    [InlineData("lane-native", null, false)]
    [InlineData("not a role", "builder", false)]
    public void A_fleet_launch_input_carries_a_seat_role_only_with_its_kind(string? seat, string? kind, bool valid)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "w", "App", "copilot", DisplayRole: kind, SeatRole: seat);
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        Assert.Equal(seat is not null, json.TryGetProperty("seatRole", out _));
        if (valid) { Assert.Equal(seat, FleetGrantLaunch.Parse(json).SeatRole); }
        else { Assert.Null(FleetGrantLaunch.TryParse(json)); }
    }
}
