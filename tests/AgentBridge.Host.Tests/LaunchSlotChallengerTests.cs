using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5551 S3 row 3b: the target's start-slot challenge to the bound source, end to end against the source responder (row 2). Fake-only.
public sealed class LaunchSlotChallengerTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-slot-challenger-").FullName;
    readonly ECDsa sourceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), targetKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
    readonly byte[] targetStatic = RandomNumberGenerator.GetBytes(32);
    readonly Mode sourceMode = new(), targetMode = new();
    readonly List<string> logs = [];
    static readonly DateTimeOffset Started = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
    const string Source = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    string Target => Wire.DeviceId(targetStatic);

    public void Dispose() { sourceKey.Dispose(); targetKey.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public async Task A_live_source_answers_and_the_launch_may_start()
    {
        var (challenger, fleet, link) = await ForwardedAsync();
        var proof = await challenger.ProveAsync(fleet, () => null, CancellationToken.None);
        Assert.Null(proof.Refusal);
        Assert.Null(proof.StillFresh!());
        Assert.Equal(1, link.Asked);
        // The window passing before the start is this host's own wait: an ungranted launch still starts (owner, Dec 14).
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(proof.StillFresh!());
        targetMode.On = false;
        Assert.Equal("kill-switch", proof.StillFresh!());
    }

    // On `live`, the target's own checks run before the window closes; one that refuses is the answer.
    [Fact]
    public async Task A_live_answer_still_runs_the_targets_own_final_checks()
    {
        var (challenger, fleet, _) = await ForwardedAsync();
        Assert.Equal("grant-revoked", (await challenger.ProveAsync(fleet, () => "grant-revoked", CancellationToken.None)).Refusal);
    }

    // The source's own answer refuses with its fixed code. Evidence that cannot be had or verified is logged with its cause, and an
    // ungranted (Phase 1) launch starts without it (owner, Dec 14: never refused for the hosts' own bookkeeping).
    [Theory]
    [InlineData("revoked", "policy", null)]
    [InlineData("source-kill", "kill-switch", null)]
    [InlineData("restarted", null, "no-answer:InvalidOperationException")]
    [InlineData("other-binding", null, "no-answer:InvalidOperationException")]
    [InlineData("late", null, "late")]
    [InlineData("other-key", null, "answer-signature")]
    [InlineData("no-reply", null, "no-answer:LitePeerOfflineException")]
    public async Task Only_the_sources_own_answer_refuses_an_ungranted_launch(string change, string? result, string? cause)
    {
        var (challenger, fleet, link) = await ForwardedAsync();
        if (change == "revoked") { link.Credentials.Revoke(fleet.Subject.Session, "fixture"); }
        if (change == "source-kill") { sourceMode.On = false; }
        if (change == "restarted") { link.Responder = new LaunchSlotResponder(link.Credentials, sourceMode, () => Signer(sourceKey), clock, Live); }
        if (change == "other-binding") { fleet = fleet with { Input = fleet.Input with { Prompt = "changed" } }; }
        if (change == "late") { link.During = () => clock.Advance(TimeSpan.FromSeconds(10)); }
        if (change == "other-key") { link.SignWith = ECDsa.Create(ECCurve.NamedCurves.nistP256); }
        if (change == "no-reply") { link.Fail = true; }
        var proof = await challenger.ProveAsync(fleet, () => null, CancellationToken.None);
        Assert.Equal(result, proof.Refusal);
        Assert.Equal(cause is null ? [] : [$"fleet launch {fleet.Input.Request.ToString("N")[..8]}: slot proof unavailable (cause={cause}); ungranted launch admitted without it"], logs);
        if (cause is null) { return; }
        Assert.Null(proof.StillFresh!());
        targetMode.On = false;
        Assert.Equal("kill-switch", proof.StillFresh!());
    }

    // Admitted without the proof, the target's own final checks still run; and a grant's launch still needs the proof.
    [Fact]
    public async Task An_unproven_launch_still_meets_the_targets_checks_and_a_grants_is_refused()
    {
        var (challenger, fleet, link) = await ForwardedAsync();
        link.Fail = true;
        Assert.Equal("grant-revoked", (await challenger.ProveAsync(fleet, () => "grant-revoked", CancellationToken.None)).Refusal);
        Assert.Equal("unavailable", (await challenger.ProveAsync(fleet, () => null, new CancellationToken(true))).Refusal);
        var granted = fleet with { Input = fleet.Input with { Grant = Guid.NewGuid() } };
        Assert.Equal("unavailable", (await challenger.ProveAsync(granted, () => null, CancellationToken.None)).Refusal);
        Assert.Contains(logs, l => l.EndsWith("); refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_targets_kill_gate_off_refuses_before_anything_is_sent()
    {
        var (challenger, fleet, link) = await ForwardedAsync();
        targetMode.On = false;
        Assert.Equal("kill-switch", (await challenger.ProveAsync(fleet, () => null, CancellationToken.None)).Refusal);
        Assert.Equal(0, link.Asked);
    }

    static GrantProcessObservation Live(int pid) => new(GrantProcessStatus.Live, new(pid, Started));

    // Owner, Dec 12: the host turns revalidation on, so every remote launch's slot asks its source.
    [Fact]
    public void The_host_wires_the_remote_route_to_challenge_its_source()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"grantPipe\.RemoteSlotProof = new AgentBridge\.Host\.Lite\.LaunchSlotChallenger\(liteLink, liteMode, hostSigner\) \{ Log = Log \}\.ProveAsync;"));
    }

    // The source forwards one remote launch through the real sender, which remembers it for its responder; the target holds the
    // same launch as the remote receiver admits it.
    async Task<(LaunchSlotChallenger, FleetLaunchContext, Link)> ForwardedAsync()
    {
        var credentials = new AgentCredentials(folder, "machine");
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, Started, AgentProtocol.ScopeReadReplyLaunch);
        var caller = credentials.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "fixture")], true)).Accepted!;
        var link = new Link(this, credentials) { Responder = new LaunchSlotResponder(credentials, sourceMode, () => Signer(sourceKey), clock, Live) };
        var sender = new FleetRemoteLaunchSender(link.AsSource(), credentials, sourceMode, () => Signer(sourceKey), clock) { SlotResponder = link.Responder };
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "Fixture", "App", "claude", Target: Target, Permissions: "ask", Prompt: "fixture");
        Assert.Equal(LaunchOutcome.Started, (await sender.SendAsync(caller, input, CancellationToken.None)).Result.Outcome);
        var subject = new GrantSubject("123", Source, caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc));
        return (new LaunchSlotChallenger(link, targetMode, () => Signer(targetKey), clock) { Log = logs.Add }, new(input, subject, "binding"), link);
    }

    static byte[] Point(ECDsa key) { var q = key.ExportParameters(false).Q; return [4, .. q.X!, .. q.Y!]; }
    static (IEnvelopeSigner, byte[])? Signer(ECDsa key) => (new EcdsaEnvelopeSigner(key), Point(key));

    // The target's link to the source, and (AsSource) the source's link used only to forward the launch.
    sealed class Link(LaunchSlotChallengerTests t, AgentCredentials credentials) : IFleetLaunchLink
    {
        public AgentCredentials Credentials = credentials;
        public LaunchSlotResponder Responder = null!;
        public int Asked;
        public bool Fail;
        public Action? During;
        public ECDsa? SignWith;
        public string Self => t.Target;
        public string Account => "123";
        public IReadOnlyList<PresenceEntry> Presence => [new(Source, "Source", "host", DateTimeOffset.UtcNow)];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Assert.Equal((Source, "123", LaunchSlotRevalidation.PeerOperation), (peerId, account, op));
            Asked++;
            if (Fail) { throw new LitePeerOfflineException("fixture"); }
            var reply = Responder.Answer(new LiteChannel(t.Target, "host", t.targetStatic, Source, "123", true), request);
            During?.Invoke();
            if (SignWith is not { } other) { return Task.FromResult(reply); }
            // The answer as signed, but presented with another key's point: it must not verify.
            return Task.FromResult(JsonSerializer.SerializeToElement(new { answer = JsonSerializer.Deserialize<JsonElement>(reply.GetProperty("answer").GetRawText()),
                signPoint = AgentBridge.Roster.Codec.Base64Url(Point(other)) }));
        }

        public IFleetLaunchLink AsSource() => new SourceLink(t.Target);
    }

    sealed class SourceLink(string target) : IFleetLaunchLink
    {
        public string Self => Source;
        public string Account => "123";
        public IReadOnlyList<PresenceEntry> Presence => [new(target, "Target", "host", DateTimeOffset.UtcNow)];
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
