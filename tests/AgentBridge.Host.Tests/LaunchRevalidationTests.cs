using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5551 S3b-1: the source host's answer to a slot revalidation challenge, and the target's client check (docs/design/native-launcher.md 4.1).
public sealed class LaunchRevalidationTests : IDisposable
{
    const string Account = "acct";
    static readonly byte[] TargetKey = [7, 7, 7];
    static readonly string Target = Wire.DeviceId(TargetKey);
    static readonly string Source = Wire.DeviceId([9, 9, 9]);
    static readonly DateTimeOffset Started = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "revalidate-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    readonly Kill mode = new();
    readonly AgentCredentials store;
    readonly AgentCredential caller;
    readonly LaunchRevalidation source;
    bool alive = true, gone;

    public LaunchRevalidationTests()
    {
        store = new AgentCredentials(root, Source, time, rootAlive: (_, _) => alive, rootGone: (_, _) => gone);
        var token = store.Mint("s1", "launch1", 100, Started, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        caller = store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!;
        source = new LaunchRevalidation(store, () => Account, Source, mode, time);
    }
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Kill : ILiteMode { public bool On { get; set; } = true; public long KillEpoch => 0; public void TurnOff(string why) { } public void RaiseEpoch(long epoch) { } }

    static LiteChannel From(byte[]? key = null) => new(Wire.DeviceId(key ?? TargetKey), "host", key ?? TargetKey, Source, Account, true);
    GrantSubject Subject(string? session = null, string? credential = null) =>
        new(Account, Source, session ?? caller.Session, credential ?? caller.Id, new(caller.RootPid, caller.RootStartUtc));
    LaunchRevalidationChallenge Challenge(GrantSubject? subject = null, Guid? grant = null) =>
        LaunchRevalidation.Challenge(Guid.NewGuid(), new string('A', 64), Target, grant ?? Guid.Empty, 0, subject ?? Subject(), time.GetUtcNow());
    string Answer(LaunchRevalidationChallenge c, LiteChannel? from = null) =>
        source.Answer(from ?? From(), JsonSerializer.SerializeToElement(c, LaunchRevalidation.Json)).GetProperty("outcome").GetString()!;

    [Fact]
    public void The_original_live_permitted_credential_answers_ok_and_echoes_the_binding()
    {
        var c = Challenge();
        var answer = source.Answer(From(), JsonSerializer.SerializeToElement(c, LaunchRevalidation.Json));
        Assert.Equal("ok", LaunchRevalidation.Check(c, answer, time.GetUtcNow()));
        Assert.Equal((1, c.Nonce, c.RequestId), (answer.GetProperty("v").GetInt32(), answer.GetProperty("nonce").GetString(), answer.GetProperty("requestId").GetGuid()));
    }

    [Fact]
    public void An_ended_caller_is_caller_ended_and_a_revoked_or_successor_credential_or_a_killed_source_is_policy()
    {
        Assert.Equal("policy", Answer(Challenge(Subject(credential: "successor"))));
        mode.On = false;
        Assert.Equal("policy", Answer(Challenge()));
        mode.On = true;
        store.RevokeSession("s1", "revoked by a person");
        Assert.Equal("policy", Answer(Challenge()));
        alive = false;
        Assert.Equal("unavailable", Answer(Challenge()));
        gone = true;
        Assert.Equal("caller-ended", Answer(Challenge()));
    }

    [Fact]
    public void A_replayed_expired_misaddressed_or_wrong_subject_challenge_is_unavailable()
    {
        var c = Challenge();
        Assert.Equal("ok", Answer(c));
        Assert.Equal("unavailable", Answer(c));
        var stale = Challenge();
        time.Advance(LaunchRevalidation.Life + TimeSpan.FromSeconds(1));
        Assert.Equal("unavailable", Answer(stale));
        Assert.Equal("unavailable", Answer(Challenge() with { ExpiresAt = time.GetUtcNow().AddMinutes(10) }));
        Assert.Equal("unavailable", Answer(Challenge(), From([1])));
        Assert.Equal("unavailable", Answer(Challenge(Subject(session: "s2"))));
        Assert.Equal("unavailable", Answer(Challenge(Subject() with { SourceHost = Target })));
        Assert.Equal("unavailable", Answer(Challenge(Subject() with { Account = "other" })));
        Assert.Throws<InvalidOperationException>(() => source.Answer(From() with { InPresence = false }, JsonSerializer.SerializeToElement(Challenge(), LaunchRevalidation.Json)));
        Assert.Throws<ArgumentException>(() => source.Answer(From(), JsonSerializer.SerializeToElement(new { v = 2 })));
    }

    [Fact]
    public void The_client_accepts_only_an_answer_bound_to_its_own_challenge_before_expiry()
    {
        var c = Challenge();
        JsonElement Reply(LaunchRevalidationAnswer a) => JsonSerializer.SerializeToElement(a, LaunchRevalidation.Json);
        var good = new LaunchRevalidationAnswer(1, c.RequestId, c.Binding, c.Target, c.Grant, c.Generation, c.Subject, c.Nonce, "caller-ended");
        var now = time.GetUtcNow();
        Assert.Equal("caller-ended", LaunchRevalidation.Check(c, Reply(good), now));
        Assert.Equal("unavailable", LaunchRevalidation.Check(c, Reply(good), c.ExpiresAt));
        foreach (var bad in new[] { good with { V = 2 }, good with { Nonce = new string('0', 32) }, good with { RequestId = Guid.NewGuid() },
            good with { Binding = new string('B', 64) }, good with { Target = Source }, good with { Grant = Guid.NewGuid() }, good with { Generation = 3 },
            good with { Subject = c.Subject with { Pid = 101 } }, good with { Outcome = "maybe" } })
        { Assert.Equal("unavailable", LaunchRevalidation.Check(c, Reply(bad), now)); }
        Assert.Equal("unavailable", LaunchRevalidation.Check(c, JsonSerializer.SerializeToElement(new { v = 1, outcome = "ok" }), now));
    }

    [Fact]
    public async Task The_client_asks_the_bound_source_over_the_link_and_any_failure_is_unavailable()
    {
        string? asked = null;
        var link = new Link(Target, (peer, op, request) =>
        {
            asked = $"{peer} {op}";
            return Task.FromResult(source.Answer(From(), request));
        });
        Assert.Equal("ok", await LaunchRevalidation.AskAsync(link, Challenge(), time, CancellationToken.None));
        Assert.Equal($"{Source} {LaunchRevalidation.Op}", asked);
        (alive, gone) = (false, true);
        Assert.Equal("caller-ended", await LaunchRevalidation.AskAsync(link, Challenge(), time, CancellationToken.None));
        var failing = new Link(Target, (_, _, _) => throw new LitePeerOfflineException("gone"));
        Assert.Equal("unavailable", await LaunchRevalidation.AskAsync(failing, Challenge(), time, CancellationToken.None));
        Assert.Equal("unavailable", await LaunchRevalidation.AskAsync(new Link(Source, link.Serve), Challenge(), time, CancellationToken.None));
    }

    sealed class Link(string self, Func<string, string, JsonElement, Task<JsonElement>> serve) : IFleetLaunchLink
    {
        public Func<string, string, JsonElement, Task<JsonElement>> Serve => serve;
        public string Self => self;
        public string Account => LaunchRevalidationTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct) => serve(peerId, op, request);
    }
}
