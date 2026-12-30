using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionWindowTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static JsonElement Body(string id = Id) => JsonSerializer.SerializeToElement(new { id });

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public async Task Only_a_current_dated_session_reaches_the_window_control(bool offered, bool dated, bool present, bool shown)
    {
        using var fixture = new Fixture();
        fixture.CopilotSession(Id, 100);
        if (dated) { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0); }
        else { fixture.Processes.RunUndated(AgentKind.Copilot, 100); }
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        SessionProcess? captured = null;
        var service = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ShowSessionWindow = offered ? process =>
            {
                captured = process;
                return Task.FromResult(new ShowWindowResult(ShowWindowOutcome.Shown, "Windows kept the foreground window"));
            } : null,
        };
        var hello = Assert.IsType<HelloResult>(await service.HandleAsync(new Channel(), Ops.Hello, default));
        Assert.Equal(offered, hello.Capabilities.Contains(SessionWindows.Capability));
        var result = Assert.IsType<ShowWindowResult>(await service.HandleAsync(new Channel(), SessionWindows.Show, Body(present ? Id : "missing")));
        Assert.Equal(shown ? ShowWindowOutcome.Shown : ShowWindowOutcome.Refused, result.Outcome);
        if (shown) { Assert.Equal(new SessionProcess(100, Fixture.T0), captured); Assert.Contains("foreground", result.Reason); }
        else { Assert.Null(captured); Assert.NotEmpty(result.Reason!); }
    }

    [Theory]
    [InlineData(true, true, null, ToHeadlessOutcome.Converted)]
    [InlineData(true, true, "in-turn", ToHeadlessOutcome.Refused)]
    [InlineData(true, false, null, ToHeadlessOutcome.Refused)]
    [InlineData(false, true, null, ToHeadlessOutcome.Refused)]
    public async Task Only_a_session_this_host_sees_is_converted_and_a_refusal_says_why(bool offered, bool present, string? refusal, ToHeadlessOutcome outcome)
    {
        using var fixture = new Fixture();
        fixture.CopilotSession(Id, 100);
        fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        string? asked = null;
        var service = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ToHeadless = offered ? id => { asked = id; return Task.FromResult(refusal); } : null,
        };
        var hello = Assert.IsType<HelloResult>(await service.HandleAsync(new Channel(), Ops.Hello, default));
        Assert.Equal(offered, hello.Capabilities.Contains(SessionHeadless.Capability));
        var result = Assert.IsType<ToHeadlessResult>(await service.HandleAsync(new Channel(), SessionHeadless.Op, Body(present ? Id : "missing")));
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(offered && present ? Id : null, asked);
        if (outcome == ToHeadlessOutcome.Converted) { Assert.Null(result.Reason); }
        else { Assert.Equal(refusal ?? "", refusal is null ? "" : result.Reason); Assert.NotEmpty(result.Reason!); }
    }

    [Theory]
    [InlineData(CallerKind.App, SessionWindows.Show)]
    [InlineData(CallerKind.Agent, SessionWindows.Show)]
    [InlineData(CallerKind.HostCli, SessionWindows.Show)]
    [InlineData(CallerKind.Other, SessionWindows.Show)]
    [InlineData(CallerKind.App, SessionInput.Clear)]
    [InlineData(CallerKind.Agent, SessionInput.Clear)]
    [InlineData(CallerKind.HostCli, SessionInput.Clear)]
    [InlineData(CallerKind.App, SessionHeadless.Op)]
    [InlineData(CallerKind.Agent, SessionHeadless.Op)]
    [InlineData(CallerKind.HostCli, SessionHeadless.Op)]
    [InlineData(CallerKind.App, SessionQueueActions.Op)]
    [InlineData(CallerKind.Agent, SessionQueueActions.Op)]
    [InlineData(CallerKind.HostCli, SessionQueueActions.Op)]
    public async Task A_claimed_local_caller_cannot_show_a_window_or_clear_a_box_over_another_transport(CallerKind kind, string op)
    {
        var callers = new FreshCaller(kind);
        var handler = LocalApi.Handler(null!, null!, callers);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Channel(), op, Body()));
        Assert.Contains("for the person in the app", error.Message);
        Assert.True(callers.Fresh);
    }

    [Theory]
    [InlineData(CallerKind.App, true, false, true)]
    [InlineData(CallerKind.App, true, true, false)]
    [InlineData(CallerKind.App, false, false, false)]
    [InlineData(CallerKind.Agent, true, false, false)]
    [InlineData(CallerKind.HostCli, true, false, false)]
    [InlineData(CallerKind.Other, true, false, false)]
    public async Task Window_discovery_and_changes_follow_the_unscoped_local_app_gate(CallerKind kind, bool local, bool scoped, bool offered)
    {
        using var fixture = new Fixture();
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        var clock = new FakeTimeProvider(Fixture.T0);
        var machine = new MachineInfo("machine", "Fixture", "windows", "0.1.0");
        var service = new SessionService(source, machine) { Time = clock, ShowSessionWindow = _ => Task.FromResult(new ShowWindowResult(ShowWindowOutcome.Shown)),
            ClearInput = _ => Task.FromResult(new ClearInputResult(ClearInputOutcome.Cleared)), ToHeadless = _ => Task.FromResult<string?>(null) };
        var control = new HostControl(new HostControlOptions
        {
            Profile = "fixture", Folder = fixture.Root, Version = "0.1.0", Machine = machine, Running = new(RemoteApproval: true),
            SignIn = (_, _, _) => throw new InvalidOperationException("no sign-in"), SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { },
        });
        using var stream = new MemoryStream();
        var constructor = typeof(LocalChannel).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        await using var pipe = (LocalChannel)constructor.Invoke([stream, "fixture", "fixture", "local", null, ProtocolJson.Options, 8]);
        var other = new Channel();
        IProtocolChannel channel = local ? pipe : other;
        var credentials = new AgentCredentials(fixture.Root, "machine", clock, rootAlive: (_, _) => true);
        void Scope()
        {
            var token = credentials.Mint(Id, "launch", 100, Fixture.T0, AgentProtocol.ScopeRead);
            credentials.Accept(channel, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, Fixture.T0, "agent.exe")], true)).Accepted!);
        }
        if (scoped) { Scope(); }
        var handler = LocalApi.Handler(service, control, new FreshCaller(kind), credentials: credentials);
        var hello = Assert.IsType<HelloResult>(await handler(channel, Ops.Hello, JsonSerializer.SerializeToElement(new { changes = true })));
        Assert.Equal(offered, hello.Capabilities.Contains(SessionWindows.Capability));
        Assert.Equal(offered, hello.Capabilities.Contains(SessionInput.Capability));
        Assert.Equal(offered, hello.Capabilities.Contains(SessionHeadless.Capability));
        if (scoped) { credentials.RevokeSession(Id, "fixture"); } else { Scope(); }
        clock.Advance(service.HelloCheck);
        // A change is sent only when an offer is withdrawn; a never-offered scoped pipe sees nothing change.
        Assert.Equal(offered, local ? stream.Length > 0 : other.Sent > 0);
        hello = Assert.IsType<HelloResult>(await handler(channel, Ops.Hello, default));
        // A revoked pipe stays credentialed, so it is never offered the person's capabilities again.
        Assert.DoesNotContain(SessionWindows.Capability, hello.Capabilities);
        Assert.DoesNotContain(SessionInput.Capability, hello.Capabilities);
        Assert.DoesNotContain(SessionHeadless.Capability, hello.Capabilities);
    }

    [Theory, InlineData(SessionWindows.Show), InlineData(SessionInput.Clear), InlineData(SessionHeadless.Op), InlineData(SessionQueueActions.Op)]
    public async Task Remote_show_and_clear_are_refused_when_person_pins_are_disabled(string op)
    {
        using var fixture = new Fixture();
        using var key = P256KeyPair.Generate();
        using var policy = new RemoteAuthorization(false, new TrustedPeerStore(fixture.Root, key.Public, () => "account"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => policy.Handler(null!)(null!, op, Body()));
        Assert.Contains("current person pin", error.Message);
    }

    sealed class FreshCaller(CallerKind kind) : ICallerGuard
    {
        public bool Fresh { get; private set; }
        public Caller Classify(IProtocolChannel channel, bool fresh = false) { Fresh = fresh; return new(kind, "fixture"); }
    }

    sealed class Channel : IProtocolChannel
    {
        public int Sent { get; private set; }
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult((long)++Sent);
    }
}
