using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Tests;

public sealed class LiteNeverAnswersPromptTests
{
    const string Target = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    const string Request = "22222222-2222-2222-2222-222222222222";

    [Theory]
    [InlineData(LaunchProtocol.Ask, "occupied", LiteCodes.ComposerNotEmpty)]
    [InlineData(LaunchProtocol.AllowAll, "occupied", LiteCodes.ComposerNotEmpty)]
    [InlineData(LaunchProtocol.Ask, "question", LiteCodes.Busy)]
    [InlineData(LaunchProtocol.AllowAll, "question", LiteCodes.Busy)]
    [InlineData(LaunchProtocol.Ask, "trust", LiteCodes.ComposerNotEmpty)]
    [InlineData(LaunchProtocol.AllowAll, "trust", LiteCodes.ComposerNotEmpty)]
    [InlineData(LaunchProtocol.Ask, "empty", null)]
    [InlineData(LaunchProtocol.AllowAll, "empty", null)]
    public async Task Authenticated_relay_delivery_matches_local_screen_safety_without_answering_prompts(
        string mode, string screen, string? code)
    {
        Fixture Make()
        {
            var f = new Fixture(mode);
            if (screen == "occupied") { f.Draft(); }
            if (screen == "question")
            {
                f.Question = new Question
                {
                    Id = "approval", Kind = QuestionKind.Approval, Message = "Run it?",
                    AskedAt = DateTimeOffset.UnixEpoch
                };
            }
            // Discovery and an old empty composer can both miss a newly rendered trust dialog.
            if (screen == "trust") { f.Rows = [.. f.Rows, .. Dialog(true)]; }
            return f;
        }

        var local = Make();
        var relay = Make();
        var before = relay.Rows.ToArray();
        var expected = new LiteDelivery(code is null, code);
        var direct = await Send(local, "yes");
        var ack = await Receive(relay, "yes");

        Assert.Equal(expected, direct);
        Assert.Equal((expected.Typed ? "delivered" : "refused", expected.Code, Request, 7L),
            (ack.Status, ack.Code, ack.Request, ack.KillEpoch));
        foreach (var f in new[] { local, relay })
        {
            if (code is null)
            {
                Assert.True(Assert.Single(f.Replies).RequireIdle);
                var send = Assert.Single(Assert.Single(f.Plans).Sends);
                Assert.EndsWith("] yes", send.Text);
            }
            else
            {
                Assert.Empty(f.Replies);
                Assert.Empty(f.Plans);
                Assert.Equal(before, f.Rows);
            }
            Assert.Equal(screen == "question" ? 0 : 1, f.ScreenReads);
        }
    }

    static async Task<LiteAck> Receive(Fixture f, string text)
    {
        const string account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string self = "22222222222222222222222222222222";
        byte[] peerStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
        var peer = Wire.DeviceId(peerStatic);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        byte[] point = [0x04, .. q.X!, .. q.Y!];
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var sender = new LiteSender(account, peer, Codec.Base64Url(SHA256.HashData(peerStatic)),
            "agent-a1", Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), "copilot", "agent-bridge");
        var envelope = LiteProfile.Seal(sender, new LiteTarget(self, Target, Codec.Base64Url(new byte[12])),
            Request, Encoding.UTF8.GetBytes(text), clock.GetUtcNow().ToUnixTimeSeconds(), new EcdsaEnvelopeSigner(key));
        var data = JsonSerializer.SerializeToElement(new
        {
            envelope = Codec.Base64Url(envelope), text, killEpoch = 0, signPoint = Codec.Base64Url(point)
        });
        var receiver = new LiteReceiver(new Mode(), Delivery(f), clock);
        return await receiver.ReceiveAsync(new LiteChannel(peer, "host", peerStatic, self, account, true), data, default);
    }

    sealed class Mode : ILiteMode
    {
        public bool On => true;
        public long KillEpoch => 7;
        public void TurnOff(string why) => throw new InvalidOperationException("unexpected mode change");
        public void RaiseEpoch(long epoch) => throw new InvalidOperationException("unexpected epoch change");
    }

    static string[] Dialog(bool trust) => trust
        ? ["Confirm folder trust", "C:\\fixture", "Do you trust the files in this folder?",
            "\u276F 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"]
        : ["Run command", "dotnet build", "Do you want to run this command?",
            "\u276F 1. Yes", "  2. Yes, and don't ask again for `dotnet` in this directory",
            "  3. No, and tell Copilot what to do differently (Esc to stop)"];

    public static IEnumerable<object[]> PromptMessages()
    {
        foreach (var mode in new[] { LaunchProtocol.Ask, LaunchProtocol.AllowAll })
        foreach (var trust in new[] { false, true })
        foreach (var staleComposer in new[] { false, true })
        foreach (var text in new[] { "please review the change", "y", "1", "yes", "\r", "Enter", "Allow" })
            yield return [mode, trust, staleComposer, text];
    }

    [Theory]
    [MemberData(nameof(PromptMessages))]
    public async Task Relayed_text_never_answers_a_console_prompt_even_with_an_empty_stale_composer(
        string mode, bool trust, bool staleComposer, string text)
    {
        var f = new Fixture(mode);
        f.Rows = [.. staleComposer ? f.Rows : [], .. Dialog(trust),
            " \u2191\u2193 to navigate \u00B7 Enter to select \u00B7 Esc to cancel"];
        var before = f.Rows.ToArray();
        // Discovery deliberately has no Question: only the injector's screen reveals the prompt.
        Assert.Equal(new LiteDelivery(false, LiteCodes.ComposerNotEmpty), await Send(f, text));
        Assert.Empty(f.Replies);
        Assert.Empty(f.Plans);
        Assert.Equal(before, f.Rows);
        Assert.Equal(1, f.ScreenReads);
    }

    [Theory]
    [InlineData(LaunchProtocol.Ask)]
    [InlineData(LaunchProtocol.AllowAll)]
    public async Task A_nonempty_composer_keeps_its_refusal_code_and_its_draft(string mode)
    {
        var f = new Fixture(mode);
        f.Draft();
        var before = f.Rows.ToArray();
        Assert.Equal(new LiteDelivery(false, LiteCodes.ComposerNotEmpty), await Send(f, "yes"));
        Assert.Empty(f.Replies);
        Assert.Empty(f.Plans);
        Assert.Equal(before, f.Rows);
    }

    [Theory]
    [InlineData(LaunchProtocol.Ask, SessionStatus.Working)]
    [InlineData(LaunchProtocol.Ask, SessionStatus.Waiting)]
    [InlineData(LaunchProtocol.AllowAll, SessionStatus.Working)]
    [InlineData(LaunchProtocol.AllowAll, SessionStatus.Waiting)]
    public async Task A_busy_target_keeps_the_busy_code_without_reading_or_typing(string mode, SessionStatus status)
    {
        var f = new Fixture(mode) { Status = status };
        Assert.Equal(new LiteDelivery(false, LiteCodes.Busy), await Send(f, "1"));
        Assert.Empty(f.Replies);
        Assert.Empty(f.Plans);
        Assert.Equal(0, f.ScreenReads);
    }

    [Theory]
    [InlineData(LaunchProtocol.Ask)]
    [InlineData(LaunchProtocol.AllowAll)]
    public async Task An_idle_empty_composer_without_a_dialog_still_receives_the_framed_message(string mode)
    {
        var f = new Fixture(mode);
        Assert.Equal(new LiteDelivery(true, null), await Send(f, "yes"));
        Assert.True(Assert.Single(f.Replies).RequireIdle);
        var send = Assert.Single(Assert.Single(f.Plans).Sends);
        Assert.Contains("not typed by your user", send.Text);
        Assert.EndsWith("] yes", send.Text);
    }

    static Task<LiteDelivery> Send(Fixture f, string text)
    {
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var body = new EnvelopeBody(Request, "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sender-session", "inst", "cred", "copilot", "launcher"),
            new AgentChain("root", 0, null, 0, 1, []), new AgentProvenance(null, default, null),
            "message", new AgentTarget("acct", "HOST", Target, null), hash, 0, 0);
        return Delivery(f).DeliverAsync(new VerifiedEnvelope(body, []), text, default);
    }

    static LiteDeliver Delivery(Fixture f) => new([new AlwaysAllowGate()], f, f, f, _ => { });

    sealed class AlwaysAllowGate : IReplyTargetGate
    {
        public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession) =>
            Task.FromResult(GateDecision.Allow());
    }

    sealed class Fixture(string mode) : ISessionSource, ISessionReplier, IConsoleInjector
    {
        public string[] Rows =
        [
            "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503",
            "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
            $" \u2190 open sidebar \u00B7 Interactive \u00B7 {(mode == LaunchProtocol.Ask ? "Ask permission" : "Allow All")} \u00B7 / commands \u00B7 ? help"
        ];
        // With words in it Copilot's footer lists "@ files" in place of the commands (1.0.128, seen live).
        public void Draft() { Rows[1] = "\u2503 unfinished draft"; Rows[3] = Rows[3].Replace("/ commands \u00B7 ? help", "@ files \u00B7 # issues", StringComparison.Ordinal); }
        public SessionStatus Status = SessionStatus.Idle;
        public Question? Question;
        public int ScreenReads;
        public List<ReplyRequest> Replies { get; } = [];
        public List<KeyPlan> Plans { get; } = [];
        public Session? Get(string id) => id == Target ? new Session
        {
            Id = Target, Agent = AgentKind.Copilot, ProcessId = 42, Status = Status,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch,
            Activity = new Activity(), Question = Question
        } : null;
        public long Revision => 0;
        public DiscoveryHeld? Held => null;
        public SessionList List(string? cursor = null) => new([Get(Target)!], 0);
        public IReadOnlyList<Session> Snapshot() => [Get(Target)!];
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public bool Available => true;
        public async Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null,
            CancellationToken ct = default, DeliveryWatch? watch = null)
        {
            // No downstream refusal can hide a regression in LiteDeliver's screen guard.
            Replies.Add(request);
            await InjectAsync(42, new KeyPlan([new KeySend(Assert.IsType<string>(request.Text), true, 0, 0)]), ct);
            return new ReplyResult(AnswerOutcome.Delivered, "fixture");
        }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken ct = default)
        {
            Plans.Add(plan);
            Rows = ["fixture received injected text"];
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, ""));
        }
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken ct = default)
        {
            ScreenReads++;
            return Task.FromResult(new ConsoleScreen(Rows, null));
        }
    }
}
