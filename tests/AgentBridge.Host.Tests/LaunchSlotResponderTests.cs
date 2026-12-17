using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Codec = AgentBridge.Roster.Codec;

// #5551 S3 row 2 (docs/design/native-launcher-remote-slot.md): the source host answers a target's signed start-slot challenge only
// for a launch it forwarded, from memory, after rechecking the original credential and caller process. Fake-only.
public sealed class LaunchSlotResponderTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-slot-responder-").FullName;
    readonly ECDsa sourceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), targetKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
    readonly byte[] targetStatic = RandomNumberGenerator.GetBytes(32);
    readonly Mode mode = new();
    bool alive = true, gone;
    GrantProcessObservation observation = new(GrantProcessStatus.Live, new(100, Started));
    static readonly DateTimeOffset Started = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
    Action? duringSign;
    readonly List<string> logs = [];
    string Target => Wire.DeviceId(targetStatic);

    public void Dispose() { sourceKey.Dispose(); targetKey.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public async Task A_forwarded_launch_with_a_live_caller_gets_one_signed_live_answer_and_a_replay_is_refused()
    {
        var (responder, _, challenge, input) = await ForwardedAsync();
        var answer = Answer(responder, challenge);
        Assert.Equal("live", answer.Result);
        Assert.Equal(input.Request, answer.Challenge.Binding.RequestId);
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => responder.Answer(Channel(), Data(Challenge(challenge)))).Message);
    }

    // Eng ruling (option C): the binding lives in memory only, so a source restart between the forward and the challenge refuses.
    [Fact]
    public async Task A_source_restart_between_the_forward_and_the_challenge_refuses_and_signs_nothing()
    {
        var (_, credentials, challenge, _) = await ForwardedAsync();
        var signs = 0;
        var restarted = new LaunchSlotResponder(credentials, mode, () => { signs++; return Signer(sourceKey); }, clock, _ => observation);
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => restarted.Answer(Channel(), Data(Challenge(challenge)))).Message);
        Assert.Equal(0, signs);
    }

    // A caller whose process cannot be observed when it forwards, or whose PID now holds a process started since the sender verified
    // the caller alive (a successor), is not remembered: the challenge refuses and nothing is signed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_unobserved_or_replaced_at_the_forward_is_not_remembered_and_its_challenge_refuses(bool replaced)
    {
        observation = replaced ? new(GrantProcessStatus.Live, new(100, clock.GetUtcNow())) : new(GrantProcessStatus.Unknown);
        var (responder, _, challenge, _) = await ForwardedAsync();
        observation = new(GrantProcessStatus.Live, new(100, replaced ? clock.GetUtcNow() : Started));
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => responder.Answer(Channel(), Data(Challenge(challenge)))).Message);
    }

    [Theory]
    [InlineData("ended", "caller-ended")]
    [InlineData("unknown", "unavailable")]
    [InlineData("revoked", "policy")]
    [InlineData("kill", "kill-switch")]
    [InlineData("pid-reused", "unavailable")]
    [InlineData("unobserved", "unavailable")]
    public async Task A_changed_caller_or_kill_gate_is_answered_with_its_fixed_code(string change, string result)
    {
        var (responder, credentials, challenge, _) = await ForwardedAsync();
        if (change is "ended" or "unknown") { (alive, gone) = (false, change == "ended"); }
        if (change == "revoked") { credentials.Revoke(challenge.Binding.Subject.Session, "fixture"); }
        if (change == "kill") { mode.On = false; }
        // A process now at that PID other than the one seen at the forward (even within the one-second incarnation slack) is not the caller.
        if (change == "pid-reused") { observation = new(GrantProcessStatus.Live, new(100, Started.AddMilliseconds(500))); }
        if (change == "unobserved") { observation = new(GrantProcessStatus.Unknown); }
        Assert.Equal(result, Answer(responder, challenge).Result);
        var why = change switch { "unknown" => "caller-unconfirmed", "pid-reused" or "unobserved" => "caller-process-unobserved", _ => null };
        Assert.Equal(why is null ? [] : [$"fleet launch {challenge.Binding.RequestId.ToString("N")[..8]}: slot revalidation answers unavailable (cause={why})"], logs);
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("revoked")]
    public async Task A_kill_or_revocation_while_the_key_is_opened_signs_no_answer(string change)
    {
        var (responder, credentials, challenge, _) = await ForwardedAsync();
        duringSign = () => { if (change == "kill") { mode.On = false; } else { credentials.Revoke(challenge.Binding.Subject.Session, "fixture"); } };
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => responder.Answer(Channel(), Data(Challenge(challenge)))).Message);
    }

    [Theory]
    [InlineData("peer", "untrusted-peer")]
    [InlineData("binding", "challenge-target")]
    [InlineData("expired", "challenge-lifetime")]
    [InlineData("key", "challenge-signature")]
    public async Task A_challenge_from_another_peer_or_for_another_binding_or_late_or_misigned_is_refused(string wrong, string cause)
    {
        var (responder, _, challenge, _) = await ForwardedAsync();
        var channel = Channel();
        if (wrong == "peer") { channel = channel with { PeerId = new('c', 32) }; }
        if (wrong == "binding") { challenge = challenge with { Binding = challenge.Binding with { BindingSha256 = new('A', 43) } }; }
        if (wrong == "expired") { clock.Advance(TimeSpan.FromSeconds(10)); }
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signed = LaunchSlotRevalidation.SealChallenge(challenge, new EcdsaEnvelopeSigner(wrong == "key" ? other : targetKey));
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => responder.Answer(channel, Data(signed))).Message);
        // The wire carries only the fixed code; this host's log names the check.
        Assert.EndsWith($"refused unavailable (cause={cause})", Assert.Single(logs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_full_replay_cache_refuses_rather_than_forgetting_a_live_nonce()
    {
        var (responder, _, challenge, _) = await ForwardedAsync();
        for (var i = 0; i < LaunchSlotResponder.MaxNonces; i++)
        { Answer(responder, challenge with { AttemptId = Guid.NewGuid(), Nonce = LaunchSlotRevalidation.NewNonce() }); }
        Assert.Equal(Unavailable, Assert.Throws<InvalidOperationException>(() => responder.Answer(Channel(), Data(Challenge(challenge)))).Message);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("live", Answer(responder, challenge with { IssuedAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddSeconds(5) }).Result);
    }

    const string Unavailable = LaunchSlotResponder.Unavailable;

    // Sends one remote launch through the real sender, which remembers its binding, and returns the target's matching challenge.
    async Task<(LaunchSlotResponder, AgentCredentials, LaunchSlotChallenge, FleetLaunchInput)> ForwardedAsync()
    {
        var credentials = new AgentCredentials(folder, "machine", rootAlive: (_, _) => alive, rootGone: (_, _) => gone);
        var started = Started;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, started, AgentProtocol.ScopeReadReplyLaunch);
        var caller = credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "fixture")], true)).Accepted!;
        var responder = new LaunchSlotResponder(credentials, mode, () => { duringSign?.Invoke(); return Signer(sourceKey); }, clock, _ => observation)
        { Log = logs.Add };
        var link = new Link(Target);
        var sender = new FleetRemoteLaunchSender(link, credentials, mode, () => Signer(sourceKey), clock) { SlotResponder = responder };
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "Fixture", "App", "claude", Target: Target, Permissions: "ask", Prompt: "fixture");
        Assert.Equal(LaunchOutcome.Started, (await sender.SendAsync(caller, input, CancellationToken.None)).Result.Outcome);
        var now = clock.GetUtcNow();
        var binding = new LaunchSlotBinding("123", link.Self, Target, input.Request,
            FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)), Guid.Empty,
            new("123", link.Self, caller.Session, caller.Id, caller.RootPid, caller.RootStartUtc));
        return (responder, credentials, new(binding, 0, Guid.NewGuid(), LaunchSlotRevalidation.NewNonce(), now, now.AddSeconds(10)), input);
    }

    LaunchSlotSigned Challenge(LaunchSlotChallenge c) => LaunchSlotRevalidation.SealChallenge(c, new EcdsaEnvelopeSigner(targetKey));

    // As the target: seal the challenge, then verify the source's answer against it, signed by the source host's key.
    LaunchSlotAnswer Answer(LaunchSlotResponder responder, LaunchSlotChallenge pending)
    {
        var reply = responder.Answer(Channel(), Data(Challenge(pending)));
        var answer = reply.GetProperty("answer");
        Assert.True(Codec.TryBase64Url(reply.GetProperty("signPoint").GetString()!, out var point));
        Assert.Equal(Point(sourceKey), point);
        return LaunchSlotRevalidation.VerifyAnswer(new(answer.GetProperty("body").GetString()!, answer.GetProperty("signature").GetString()!),
            point, pending, clock.GetUtcNow());
    }

    JsonElement Data(LaunchSlotSigned signed) => JsonSerializer.SerializeToElement(new
    { challenge = new { body = signed.Body, signature = signed.Signature }, signPoint = Codec.Base64Url(Point(targetKey)) });

    LiteChannel Channel() => new(Target, "host", targetStatic, new('b', 32), "123", true);
    static byte[] Point(ECDsa key) { var q = key.ExportParameters(false).Q; return [4, .. q.X!, .. q.Y!]; }
    static (IEnvelopeSigner, byte[])? Signer(ECDsa key) => (new EcdsaEnvelopeSigner(key), Point(key));

    sealed class Link(string target) : IFleetLaunchLink
    {
        public string Self => new('b', 32);
        public string Account => "123";
        public IReadOnlyList<PresenceEntry> Presence => [new(target, "Fixture", "host", DateTimeOffset.UtcNow)];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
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
