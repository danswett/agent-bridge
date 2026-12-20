using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class TypedDeliveryResumedReplyTargetTests
{
    const string Original = "11111111-1111-4111-8111-111111111111";
    const string Resumed = "22222222-2222-4222-8222-222222222222";

    [Theory]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, true, true, false, true)]
    public async Task An_in_process_resume_keeps_only_its_authenticated_launch_and_current_grant(
        bool launched, bool listed, bool restart, bool reused, bool replacement)
    {
        using var fixture = new Fixture();
        using var key = P256KeyPair.Generate();
        var started = Fixture.T0.AddMinutes(-10);
        var original = fixture.CopilotSession(Original, 100, lockWrite: started);
        Fixture.Append(original, Copilot.User("first", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        File.SetLastWriteTimeUtc(original, Fixture.T0.UtcDateTime);
        fixture.Processes.Run(AgentKind.Copilot, 100, $"copilot --session-id {Original}", started);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var profile = Directory.CreateDirectory(Path.Combine(fixture.Root, "profile")).FullName;
        var launches = new LiteLaunchLog(source.ProcessOf, profile, key);
        if (launched) { launches.Launched(Original, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll }); }
        var settings = new AgentMessagingSettings
        {
            Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true,
            AllowAllLaunchedTargets = !listed, AllowAllTargets = listed, AllowAllTargetSessions = [Original]
        };
        var oldFence = LiteComposition.TargetFence(launches, () => settings, () => true)(Original);

        var transcript = fixture.CopilotSession(Resumed, 100, lockWrite: Fixture.T0.AddSeconds(5));
        Fixture.Append(transcript, Copilot.User("second", 4), Copilot.TurnStart(5), Copilot.TurnEnd(6));
        File.SetLastWriteTimeUtc(transcript, Fixture.T0.AddSeconds(10).UtcDateTime);
        if (reused) { fixture.Processes.Run(AgentKind.Copilot, 100, $"copilot --session-id {Original}", started.AddTicks(1)); }
        await source.RefreshAsync();
        Assert.Equal(Resumed, Assert.Single(source.Snapshot()).Id);
        Assert.False(oldFence());
        if (replacement)
        {
            launches = new LiteLaunchLog(source.ProcessOf, profile, key);
            fixture.CopilotSession(Original, 101, lockWrite: Fixture.T0.AddSeconds(15));
            fixture.Processes.Run(AgentKind.Copilot, 101, $"copilot --session-id {Original}", Fixture.T0.AddSeconds(15));
            await source.RefreshAsync();
            Assert.Equal(100, source.ProcessOf(Resumed)!.Id);
            Assert.Equal(101, source.ProcessOf(Original)!.Id);
            Assert.Null(launches.PermissionsOf(Original));
            launches.Launched(Original, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.Ask });
        }
        if (restart) { launches = new LiteLaunchLog(source.ProcessOf, profile, key); }

        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Copilot, transcript, ComposerFault.None);
        var trace = new List<string>();
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = true,
                ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
                SubmitAfter = TimeSpan.FromMilliseconds(200), Time = clock }, trace.Add);
        var modeOn = true;
        var fence = LiteComposition.TargetFence(launches, () => settings, () => modeOn);
        using var lane = new LaneComposition(() => settings, () => modeOn, gate, replier,
            LaneScreens.Create(source, console, clock, trace.Add), profile, trace.Add, clock,
            open: () => new DeliveryJournal(new byte[32], _ => { }, trace.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, trace.Add));
        await using var pump = new DeliveryDispatchPump(lane, source, trace.Add);
        var deliver = new LiteDeliver([new ForcedAskGate(launches), new AllowlistedAllTargetsGate(launches, () => settings)],
            source, replier, console, trace.Add, fixture.Time, fence, () => "acct") { Composition = lane };
        const string text = "hello after resume";
        var envelope = new VerifiedEnvelope(new EnvelopeBody(Guid.NewGuid().ToString("D"), "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"),
            new AgentChain("root", 0, null, 0, 1, []), new AgentProvenance(null, default, null), "message",
            new AgentTarget("acct", "HOST", Resumed, null), EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(text)), 0, 0), []);

        var result = await deliver.DeliverAsync(envelope, text, default);
        await pump.WhenIdleAsync();
        var allowed = launched && !reused;
        if (!allowed)
        {
            Assert.Equal(new LiteDelivery(false, "notReplyTarget"), result);
            Assert.Empty(console.Recorded); Assert.Empty(console.HostTyped); return;
        }
        Assert.Equal(LiteKind.Pending, result.Outcome);
        var delivered = await ((ILiteReplayQuery)deliver).QueryAsync(envelope, text, default);
        Assert.True(delivered.Typed && delivered.Outcome == LiteKind.Delivered, $"{delivered}: {string.Join("; ", trace)}");
        Assert.True(console.Recorded.Count == 1 && console.Recorded[0].Contains(text), string.Join("; ", trace));
        var resumedFence = fence(Resumed);
        Assert.True(resumedFence());
        Assert.Equal(LaunchProtocol.AllowAll, new LiteLaunchLog(source.ProcessOf, profile, key).PermissionsOf(Resumed));
        modeOn = false;
        Assert.False(resumedFence());
        modeOn = true;
        var enabled = settings;
        settings = enabled with { Remote = AgentMessagingSettings.Off };
        Assert.False(resumedFence());
        settings = enabled with { AllowAllLaunchedTargets = false, AllowAllTargets = false };
        Assert.False(resumedFence());
        settings = enabled with { AllowAllLaunchedTargets = false, AllowAllTargetSessions = [] };
        Assert.False(resumedFence());
    }
}
