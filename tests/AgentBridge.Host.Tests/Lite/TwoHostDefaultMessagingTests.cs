using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// #5886 (Epic #5879): two hosts of one account, each with only the config a fresh install seeds. An agent on a sends to a session b
// launched; b's real receiver, lane and launch fence type it once. Flipping any default off stops that. Fakes only: no relay, no real session.
public sealed class TwoHostDefaultMessagingTests : IDisposable
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Target = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Text = "hello from a";
    static readonly byte[] AStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)], BStatic = [.. Enumerable.Range(2, 32).Select(i => (byte)i)];
    static readonly string A = Wire.DeviceId(AStatic), B = Wire.DeviceId(BStatic);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly string root = Path.Combine(Path.GetTempPath(), "abtwohost-" + Guid.NewGuid().ToString("N")[..8]);
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly Chan hello = new();

    public TwoHostDefaultMessagingTests()
    {
        foreach (var host in new[] { "a", "b" })
        {
            Directory.CreateDirectory(Folder(host));
            Assert.True(FreshInstallConfig.SeedIfFresh(Folder(host)));
        }
    }

    public void Dispose() { key.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }

    string Folder(string name) => Path.Combine(root, name);

    [WindowsFact("lane delivery uses Windows process attribution")]
    public async Task With_only_the_fresh_install_defaults_a_send_to_a_launched_session_on_the_other_host_is_typed_once()
    {
        var (reply, typed, duplicate) = await SendOnce();
        Assert.Equal("queued", reply.Outcome);
        Assert.Contains(Text, Assert.Single(typed));
        Assert.Equal("delivered", duplicate.Status);
    }

    // Each default the path needs, turned off on the host that reads it. None may still be queued on b's lane; refusals type nothing.
    [WindowsTheory("lane delivery uses Windows process attribution")]
    [InlineData("a", "agentMessaging.scope", "off", "off", "off")]
    [InlineData("b", "agentMessaging.scope", "off", "refused", "off")]
    [InlineData("b", "agentMessaging.allowAllLaunchedTargets", "false", "refused", "notReplyTarget")]
    [InlineData("b", "agentMessaging.laneDelivery", "false", null, null)]
    public async Task Flipping_any_default_off_changes_the_outcome(string host, string setting, string value, string? refusal, string? code)
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", setting, value], Folder(host), TextWriter.Null, TextWriter.Null));
        var (reply, typed, _) = await SendOnce();
        Assert.NotEqual("queued", reply.Outcome);
        // Lane off falls back to legacy typing, which this harness's fixed screen does not model; it only must not queue.
        if (refusal is null) { return; }
        Assert.Equal((refusal, code), (reply.Outcome, reply.Code));
        Assert.Empty(typed);
    }

    // a's real verb, credentials and sender; b's real kill switch, receiver, delivery, lane and launch log over a fake session.
    async Task<(LiteSendReply Reply, IReadOnlyList<string> Typed, LiteAck Duplicate)> SendOnce()
    {
        await using var h = new IdleAllowAllRelayTests.Harness(false, false);
        await h.Source.RefreshAsync();
        var settings = () => HostSettings.CurrentAgentMessaging(Folder("b"));
        var bKill = new LiteKill(Folder("b"));
        var launches = new LiteLaunchLog(h.Source.ProcessOf);
        launches.Launched(Target, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        var fence = LiteComposition.TargetFence(launches, settings, () => bKill.On);
        using var lane = new LaneComposition(settings, () => bKill.On, h.Gate, h.Replier,
            LaneScreens.Create(h.Source, h, h.Clock, h.Log.Add), h.Folder, h.Log.Add, h.Clock,
            open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            recovery: LiteComposition.RecoveryFence(h.Source, fence, () => Account));
        await using var pump = new DeliveryDispatchPump(lane, h.Source, h.Log.Add);
        var deliver = new LiteDeliver([new ForcedAskGate(launches), new AllowlistedAllTargetsGate(launches, settings)],
            h.Source, h.Replier, h, h.Log.Add, h.Clock, fence, () => Account) { Composition = lane };
        var toB = new ToB(new LiteReceiver(bKill, deliver));

        var store = new AgentCredentials(Folder("a"), A);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        store.Accept(hello, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        var q = key.ExportParameters(false).Q;
        var sender = new AgentLiteSender(new LiteKill(Folder("a")), new Relay(toB), store.IsLive,
            () => (new EcdsaEnvelopeSigner(key), [0x04, .. q.X!, .. q.Y!]), AStatic);
        var reply = Assert.IsType<LiteSendReply>(await LiteAgentSend.HandleAsync(store, sender, hello,
            JsonSerializer.SerializeToElement(new { machine = B, session = HaContract.NodeId(Target), text = Text }), windows: true,
            appendAttempt: new AgentAuditLog(Folder("a")).Append));
        await pump.WhenIdleAsync();
        // The same request arriving twice (a relay retry) is answered from the first attempt and typed nothing more.
        var duplicate = toB.Last is { } again ? await toB.DeliverAsync(null!, again, default) : new LiteAck("none", null, "", 0);
        await pump.WhenIdleAsync();
        return (reply, [.. h.Typed], duplicate);
    }

    sealed class Relay(ICrossMachineDelivery delivery) : ILiteLink
    {
        public string Self => A;
        public string Account => TwoHostDefaultMessagingTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [new PresenceEntry(B, "node-b", "host", DateTimeOffset.UnixEpoch)];
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) =>
            SamePersonSend.SendAsync(new LiteChannel(B, "host", BStatic, A, Account, true), account, request, delivery, ct);
    }

    // b's view of a on the same account; the seam a real relay channel fills.
    sealed class ToB(LiteReceiver b) : ICrossMachineDelivery
    {
        public object? Last;
        public Task<LiteAck> DeliverAsync(LiteChannel peer, object request, CancellationToken ct)
        {
            Last = request;
            return b.ReceiveAsync(new LiteChannel(A, "host", AStatic, B, Account, true), JsonSerializer.SerializeToElement(request), ct);
        }
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } }
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } }
    }
}
