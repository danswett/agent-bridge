using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageTargetKeyBindingTests
{
    static readonly string Host = World.Keys("H").Dh.Device, Sender = World.Keys("G").Dh.Device;
    readonly RosterVerifier before = Roster("H");
    readonly MemoryRosterStore keyStore = new(), queueStore = new();
    readonly CountingStore queueReads;
    readonly Trusted trusted;
    readonly RelayMessageTargetResolverTests.FakeRoster sessions = new(new RelayMessageTargetEntry("7", Host, "s1"));

    public RelayMessageTargetKeyBindingTests() => (trusted, queueReads) = (new(before), new(queueStore));

    // The account's trusted roster listing host H (same DH, so same host id) with `hostSign`'s signing key.
    static RosterVerifier Roster(string hostSign)
    {
        var world = new World { AccountId = "7" };
        world.Genesis(); world.AddHostV2("H", "G", "H", "G", hostSignOf: hostSign);
        var body = JsonNode.Parse(world["H"].Body)!;
        body["device"]!["hostSignProof"] = Codec.Base64Url(World.Keys(hostSign).Sign.Sign(
            HostKey.Binding("7", RosterFixture.Generation, World.Keys("H").Dh.Public)));
        var host = world["H"] with { Body = RosterFixture.Bytes(body) };
        var roster = new RosterVerifier("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
        Assert.All(roster.Offer([world.Entry("G"), Entry.Parse(Encoding.UTF8.GetBytes(host.Wire))]),
            result => Assert.Equal(Verdict.Accepted, result.Verdict));
        return roster;
    }

    static RelayTargetKey Record(long version, string signer)
    {
        var record = new RelayTargetKey("7", RosterFixture.Generation, Host, version, World.Keys("H").Dh.Public.ToArray(), []);
        return record with { Signature = World.Keys(signer).Sign.Sign(RelayTargetKeyStore.SigningBytes(record)) };
    }

    RelayTargetKeyStore Keys() => new(keyStore, NullLogger<RelayTargetKeyStore>.Instance);

    RelayMessageTargetResolver Resolver() =>
        new(sessions, NullLogger<RelayMessageTargetResolver>.Instance, keys: Keys(), trusted: trusted);

    Task<RelayMessageTargetResolution> Resolve(long keyVersion) => Resolver().ResolveAsync("7", null, Host, "s1", keyVersion);

    async Task<JsonElement> Put(Guid request, object? keyVersion)
    {
        var peer = new Peer(Sender);
        var put = new Dictionary<string, object?>
        {
            ["t"] = "message-put", ["request"] = request, ["host"] = Host, ["session"] = "s1",
            ["principal"] = "principal", ["capsule"] = "AQID"
        };
        if (keyVersion is not null) { put["keyVersion"] = keyVersion; }
        await new RelayMessageHandlers(new RelayMessageQueue(queueReads, NullLogger<RelayMessageQueue>.Instance), peer,
            NullLogger<RelayMessageHandlers>.Instance, targets: Resolver()).HandleAsync(JsonSerializer.SerializeToElement(put));
        return Assert.Single(peer.Replies);
    }

    static (string? State, string? Error) Outcome(JsonElement reply) =>
        (reply.GetProperty("state").GetString(), reply.GetProperty("error").GetString());

    [Fact]
    public async Task A_roster_change_rotating_the_host_key_refuses_the_old_binding_typed_and_queues_the_new_binding()
    {
        await Keys().PublishAsync("7", Host, before, Record(1, "H"));
        var accepted = Guid.NewGuid();
        Assert.Equal(("queued", null), Outcome(await Put(accepted, 1L)));

        // The trusted roster now lists H with a rotated hostSign: the record signed by its old key never binds.
        trusted.Current = Roster("K");
        var stale = await Resolve(1);
        Assert.Equal((null, RelayMessageTargetProblem.KeyUnavailable, "key-unavailable"), (stale.Host, stale.Problem, stale.Code));
        Assert.Equal((null, "key-unavailable"), Outcome(await Put(Guid.NewGuid(), 1L)));

        // H re-signs its key under the rotated hostSign at a new version. The store keeps refusing to publish
        // over a record the current roster cannot verify, so it is replaced in storage as an operator would.
        var name = Assert.Single(keyStore.Names);
        Assert.NotNull(await keyStore.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(Record(2, "K")),
            (await keyStore.ReadAsync(name, default))!.ETag, default));
        var old = await Resolve(1);
        Assert.Equal((null, RelayMessageTargetProblem.KeyChanged, "key-changed", null), (old.Host, old.Problem, old.Code, old.KeyVersion));
        Assert.Equal((null, "key-changed"), Outcome(await Put(Guid.NewGuid(), 1L)));
        var bound = await Resolve(2);
        Assert.Equal((Host, "s1", RelayMessageTargetProblem.None, 2L), (bound.Host, bound.Session, bound.Problem, bound.KeyVersion));
        Assert.Equal(("queued", null), Outcome(await Put(Guid.NewGuid(), 2L)));

        // Under the old roster the new record fails its signature, so a rollback never binds it either.
        trusted.Current = before;
        Assert.Equal(RelayMessageTargetProblem.KeyUnavailable, (await Resolve(2)).Problem);
        // An accepted request is never refused or resealed by a later rotation: its retry keeps its receipt.
        Assert.Equal(("queued", null), Outcome(await Put(accepted, 1L)));
    }

    [Fact]
    public async Task A_host_the_trusted_roster_no_longer_approves_refuses_its_binding_as_key_unavailable()
    {
        await Keys().PublishAsync("7", Host, before, Record(1, "H"));
        trusted.Current = new RosterVerifier("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
        var resolved = await Resolve(1);
        Assert.Equal((null, RelayMessageTargetProblem.KeyUnavailable, "key-unavailable"),
            (resolved.Host, resolved.Problem, resolved.Code));
        trusted.Current = before;
        var restored = await Resolve(1);
        Assert.Equal((RelayMessageTargetProblem.None, 1L), (restored.Problem, restored.KeyVersion));
    }

    [Fact]
    public async Task An_unpublished_key_or_unreadable_trusted_roster_never_resolves_a_bound_target()
    {
        Assert.Equal(RelayMessageTargetProblem.KeyUnavailable, (await Resolve(1)).Problem);
        await Keys().PublishAsync("7", Host, before, Record(1, "H"));
        trusted.Current = null;
        Assert.Equal(RelayMessageTargetProblem.Unavailable, (await Resolve(1)).Problem);
        trusted.Current = before; trusted.Fail = new IOException();
        Assert.Equal(RelayMessageTargetProblem.Unavailable, (await Resolve(1)).Problem);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData("1")]
    [InlineData(1.5)]
    public async Task A_bound_put_that_does_not_pin_a_positive_key_version_is_refused_before_any_read(object? keyVersion)
    {
        await Keys().PublishAsync("7", Host, before, Record(1, "H"));
        Assert.Equal((null, "bad-request"), Outcome(await Put(Guid.NewGuid(), keyVersion)));
        // An omitted pin must refuse before the retry-receipt lookup too, so the queue store is never read.
        Assert.Equal((0, 0, 0), (sessions.Reads, trusted.Reads, queueReads.Reads));
        Assert.Empty(queueStore.Names);
    }

    [Fact]
    public void Keys_bind_only_with_their_trusted_roster()
    {
        var log = NullLogger<RelayMessageTargetResolver>.Instance;
        Assert.Throws<ArgumentException>(() => new RelayMessageTargetResolver(sessions, log, keys: Keys()));
        Assert.Throws<ArgumentException>(() => new RelayMessageTargetResolver(sessions, log, trusted: trusted));
    }

    sealed class Trusted(RosterVerifier roster) : IRelayMessageRoster
    {
        public RosterVerifier? Current = roster;
        public Exception? Fail;
        public int Reads;
        public Task<RosterVerifier?> CurrentAsync(string account, CancellationToken ct)
        {
            Reads++;
            return Fail is null ? Task.FromResult(Current) : Task.FromException<RosterVerifier?>(Fail);
        }
    }

    sealed class CountingStore(IRosterStore inner) : IRosterStore
    {
        public int Reads;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        { Interlocked.Increment(ref Reads); return inner.ReadAsync(name, ct); }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => inner.DeleteAsync(name, etag, ct);
    }

    sealed class Peer(string device) : IRelayMessagePeer
    {
        public string Account => "7";
        public string Device => device;
        public string Kind => "host";
        public CancellationToken Disconnected => CancellationToken.None;
        public readonly List<JsonElement> Replies = [];
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(object control, CancellationToken ct)
        { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }
}
