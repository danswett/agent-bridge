using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;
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
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.HostCli)]
    [InlineData(CallerKind.Other)]
    public async Task A_claimed_local_caller_cannot_show_a_window_over_another_transport(CallerKind kind)
    {
        var callers = new FreshCaller(kind);
        var handler = LocalApi.Handler(null!, null!, callers);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Channel(), SessionWindows.Show, Body()));
        Assert.Contains("for the person in the app", error.Message);
        Assert.True(callers.Fresh);
    }

    [Fact]
    public async Task Remote_show_is_refused_when_person_pins_are_disabled()
    {
        using var fixture = new Fixture();
        using var key = P256KeyPair.Generate();
        using var policy = new RemoteAuthorization(false, new TrustedPeerStore(fixture.Root, key.Public, () => "account"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => policy.Handler(null!)(null!, SessionWindows.Show, Body()));
        Assert.Contains("current person pin", error.Message);
    }

    sealed class FreshCaller(CallerKind kind) : ICallerGuard
    {
        public bool Fresh { get; private set; }
        public Caller Classify(IProtocolChannel channel, bool fresh = false) { Fresh = fresh; return new(kind, "fixture"); }
    }

    sealed class Channel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
