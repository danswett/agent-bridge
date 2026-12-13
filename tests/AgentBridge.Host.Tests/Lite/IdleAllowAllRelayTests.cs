using System.Security.Cryptography;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class IdleAllowAllRelayTests
{
    const string Target = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    [WindowsTheory("relay delivery uses Windows process attribution")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task An_allow_all_lite_offer_drains_at_idle_despite_the_unproven_forced_ask_gate(bool initiallyBusy, bool background) =>
        CheckDelivery(initiallyBusy, background);

    [WindowsFact("relay delivery uses Windows process attribution")]
    public Task A_new_allow_all_message_drains_at_idle_after_an_older_unconfirmed_handoff_without_replaying_it() =>
        CheckDelivery(false, false, priorUnconfirmed: true);

    // O1 (amendment c): the relay offering a capsule the lane already drained, under the same request id, is answered from the lane's
    // record (delivered) and never queued or typed again; the id was consumed when the receiver acknowledged it.
    [WindowsFact("relay delivery uses Windows process attribution")]
    public async Task A_replay_of_a_drained_relay_capsule_is_answered_from_the_record_and_never_typed_again()
    {
        await using var h = new Harness(initiallyBusy: false, background: false);
        await h.Source.RefreshAsync();
        var settings = new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, LaneDelivery = true };
        using var lane = new LaneComposition(() => settings, () => true, h.Gate, h.Replier,
            LaneScreens.Create(h.Source, h, h.Clock, h.Log.Add), h.Folder, h.Log.Add, h.Clock,
            open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            recovery: LiteComposition.RecoveryFence(h.Source, _ => () => false, () => "acct", () => true));
        await using var pump = new DeliveryDispatchPump(lane, h.Source, h.Log.Add);
        var handoff = new LaneCompositionRelayHandoff(lane);
        var request = Guid.NewGuid();
        var sender = new DeliverySender("agent:SENDER/sender");
        RelayLaneMessage Pulled() => new(request, Target, sender, "relayed once", () => true,
            Durable: new(request, Target, Target, sender, "relayed once", "acct", h.Source.ProcessOf(Target)!, h.Clock.GetUtcNow()));

        Assert.Equal(DeliveryOfferState.Queued, handoff.Offer(Pulled()).State);
        await pump.WhenIdleAsync();
        Assert.Equal(DeliveryOfferState.Delivered, lane.Status(request, Target, sender)!.State);

        Assert.Equal(DeliveryOfferState.Delivered, handoff.Offer(Pulled()).State);
        pump.Wake(Target);
        await pump.WhenIdleAsync();
        Assert.Single(h.Typed);
        Assert.False(lane.HasPending(Target));
    }

    static async Task CheckDelivery(bool initiallyBusy, bool background, bool priorUnconfirmed = false)
    {
        await using var h = new Harness(initiallyBusy, background);
        await h.Source.RefreshAsync();
        var settings = new AgentMessagingSettings
        {
            Remote = AgentMessagingSettings.OwnAccount,
            LaneDelivery = true,
            AllowAllLaunchedTargets = true,
        };
        var launches = new LiteLaunchLog(h.Source.ProcessOf);
        launches.Launched(Target, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        var fence = LiteComposition.TargetFence(launches, () => settings, () => true);
        using var lane = new LaneComposition(() => settings, () => true, h.Gate, h.Replier,
            LaneScreens.Create(h.Source, h, h.Clock, h.Log.Add), h.Folder, h.Log.Add, h.Clock,
            open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            recovery: LiteComposition.RecoveryFence(h.Source, fence, () => "acct"));
        await using var pump = new DeliveryDispatchPump(lane, h.Source, h.Log.Add);
        var deliver = new LiteDeliver(
            [new ForcedAskGate(launches), new AllowlistedAllTargetsGate(launches, () => settings)],
            h.Source, h.Replier, h, h.Log.Add, h.Clock, fence, () => "acct") { Composition = lane };
        var old = Guid.NewGuid();
        var oldEnvelope = Envelope(old, "older handoff");
        if (priorUnconfirmed)
        {
            h.RecordPrompt = false;
            await deliver.DeliverAsync(oldEnvelope, "older handoff", default);
            await pump.WhenIdleAsync();
            Assert.Equal(DeliveryOfferState.Unconfirmed, lane.Status(old, Target, new("SENDER/sender"))!.State);
            Assert.Single(h.Typed);
            Assert.False(lane.Uncertain);
            h.RecordPrompt = true;
        }
        var request = Guid.NewGuid();
        const string text = "one safe-point message";
        var envelope = Envelope(request, text);

        var offered = await deliver.DeliverAsync(envelope, text, default);
        Assert.Equal(LiteKind.Queued, offered.Outcome);
        await pump.WhenIdleAsync();
        if (initiallyBusy)
        {
            Assert.Empty(h.Typed);
            Assert.Contains(h.Log, line => line.Contains("reason=busy", StringComparison.Ordinal));
            await h.EndTurn();
            pump.Wake(Target);
            await pump.WhenIdleAsync();
        }

        Assert.Equal(SessionStatus.Idle, h.Source.Get(Target)!.Status);
        Assert.Contains(h.Log, line => line.Contains("ForcedAskGate: refused: forcedAskUnproven", StringComparison.Ordinal));
        Assert.Contains(h.Log, line => line.Contains("AllowlistedAllTargetsGate: allowed", StringComparison.Ordinal));
        if (priorUnconfirmed)
        {
            Assert.Equal(DeliveryOfferState.Unconfirmed, lane.Status(old, Target, new("SENDER/sender"))!.State);
            Assert.Equal(LiteKind.Unconfirmed, (await deliver.DeliverAsync(oldEnvelope, "older handoff", default)).Outcome);
        }
        Assert.Equal(DeliveryOfferState.Delivered, lane.Status(request, Target, new("SENDER/sender"))!.State);
        Assert.Equal(priorUnconfirmed ? 2 : 1, h.Typed.Count);
        Assert.Contains(text, h.Typed[^1]);
        Assert.DoesNotContain("older handoff", h.Typed[^1]);
        Assert.False(lane.HasPending(Target));
        Assert.True((await deliver.DeliverAsync(envelope, text, default)).Typed);
        await pump.WhenIdleAsync();
        Assert.Equal(priorUnconfirmed ? 2 : 1, h.Typed.Count);
    }

    static VerifiedEnvelope Envelope(Guid request, string text)
    {
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new(new EnvelopeBody(request.ToString("D"), "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sender", "inst", "cred", "copilot", "launcher"),
            new AgentChain("root", 0, null, 0, 1, []), new AgentProvenance(null, default, null),
            "message", new AgentTarget("acct", "HOST", Target, null), hash, 0, 0), []);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }

    internal sealed class Harness : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard, IAsyncDisposable
    {
        readonly Fixture fixture = new();
        readonly string transcript;
        readonly bool background;
        bool busy;
        string composer = "";
        public readonly SessionSource Source;
        public readonly ReplyService Replier;
        public readonly DeliveryGate Gate = new();
        public readonly List<string> Log = [], Typed = [];
        public bool RecordPrompt = true;
        public TimeProvider Clock => fixture.Time;
        public string Folder => fixture.Root;

        public Harness(bool initiallyBusy, bool background)
        {
            busy = initiallyBusy;
            this.background = background;
            transcript = fixture.CopilotSession(Target, 100);
            Fixture.Append(transcript, Copilot.User("start", 1), Copilot.TurnStart(2));
            if (background) Fixture.Append(transcript, Copilot.SubagentStarted("task", "helper", 3));
            if (!busy) Fixture.Append(transcript, Copilot.TurnEnd(4));
            fixture.Processes.Run(AgentKind.Copilot, 100);
            Source = fixture.Source();
            Replier = new ReplyService(Gate, Source, fixture.Processes, this, this, this, new ReplyOptions
            {
                CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
                ConfirmTimeout = TimeSpan.FromSeconds(1), PollInterval = TimeSpan.FromMilliseconds(10),
            }, Log.Add);
        }

        public async Task EndTurn()
        {
            busy = false;
            Fixture.Append(transcript, Copilot.TurnEnd(5));
            await Source.RefreshAsync();
        }

        string[] Rows()
        {
            const int columns = 92;
            var lines = composer.Length == 0 ? new[] { "" } : Enumerable.Range(0, (composer.Length + columns - 1) / columns)
                .Select(i => composer.Substring(i * columns, Math.Min(columns, composer.Length - i * columns)));
            string[] rows =
            [
                "\u257B" + new string('\u2584', 95), .. lines.Select(line => "\u2503 " + line),
                "\u2579" + new string('\u2580', 95),
                busy ? "Working ctrl+c interrupt" : background ? "Interactive \u00B7 ctrl+c stop agents" :
                    composer.Length == 0 ? "Interactive \u00B7 / commands \u00B7 ? help" : "Interactive \u00B7 @ files \u00B7 # issues",
            ];
            return rows.Length <= 30 ? [.. rows, .. Enumerable.Repeat("", 30 - rows.Length)] : rows[^30..];
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken ct = default) =>
            Task.FromResult(new ConsoleScreen(Rows(), null));

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken ct = default)
        {
            Assert.False(busy);
            foreach (var send in plan.Sends)
            {
                Assert.Null(plan.Proceed?.Invoke());
                var rows = Rows();
                Assert.All(send.Expect ?? [], row => Assert.Equal(row.Text.TrimEnd(' '), rows[row.Row].TrimEnd(' ')));
                Assert.All(send.Checks ?? [], check => Assert.True(check.Passes(rows)));
                Assert.NotEqual(SubmitKey.Queue, send.Submit);
                composer += send.Text;
                if (send.Enter)
                {
                    var words = composer;
                    Typed.Add(words);
                    if (RecordPrompt) Fixture.Append(transcript, Copilot.User(words, 10));
                    composer = "";
                }
            }
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, ""));
        }

        public string? Active() => null;
        public string? Refuse(int processId) => null;
        public async ValueTask DisposeAsync()
        {
            await Source.DisposeAsync();
            fixture.Dispose();
        }
    }
}
