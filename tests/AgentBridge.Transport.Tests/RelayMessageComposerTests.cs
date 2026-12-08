using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageComposerTests
{
    readonly World world = new() { AccountId = "7" };
    readonly RosterVerifier roster = new("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
    readonly Store store = new();
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.Zero));
    readonly RelayTargetKeyStore keys;
    readonly RelayMessageComposer composer;
    readonly DurableMessageBinding binding;
    static readonly byte[] Body = "private message"u8.ToArray();

    public RelayMessageComposerTests()
    {
        world.Genesis(); world.AddHostV2("H", "G", "H", "G");
        var host = world["H"]; var body = JsonNode.Parse(host.Body)!;
        body["device"]!["hostSignProof"] = Codec.Base64Url(World.Keys("H").Sign.Sign(
            HostKey.Binding("7", roster.Generation, World.Keys("H").Dh.Public)));
        host = host with { Body = RosterFixture.Bytes(body) };
        Assert.All(roster.Offer([world.Entry("G"), Entry.Parse(Encoding.UTF8.GetBytes(host.Wire))]),
            result => Assert.Equal(Verdict.Accepted, result.Verdict));
        keys = new(store, NullLogger<RelayTargetKeyStore>.Instance);
        composer = new(keys, clock);
        binding = new("7", world.Id("G"), "agent:sender", world.Id("H"), "session", "instance", Guid.NewGuid());
    }

    Task<RelayTargetKey> Publish(long version = 2)
    {
        var record = new RelayTargetKey("7", roster.Generation, binding.TargetHost, version, World.Keys("H").Dh.Public, []);
        return keys.PublishAsync("7", binding.TargetHost, roster,
            record with { Signature = World.Keys("H").Sign.Sign(RelayTargetKeyStore.SigningBytes(record)) });
    }

    Task<RelayComposedMessage> Compose(long? version = null, RelayComposedMessage? original = null) =>
        composer.ComposeAsync("7", binding.TargetHost, roster, binding, Body, version, original);
    static async Task Refuses(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<CapsuleException>(operation)).Code);

    [Fact]
    public async Task Composition_seals_to_the_exact_host_and_records_the_resolved_version()
    {
        await Publish();
        var result = await Compose();
        Assert.Equal(binding, result.Binding);
        Assert.Equal(2, result.KeyVersion);
        Assert.Equal(clock.GetUtcNow(), result.ComposedAt);
        var key = World.Keys("H").Dh;
        using var target = P256KeyPair.FromParameters(TestKey.Bytes(key.D), key.Public[1..33], key.Public[33..]);
        Assert.Equal(Body, DurableMessageCapsule.Open(result.Capsule, binding, target));
        var copy = result.Capsule; copy[0] ^= 1;
        Assert.Equal(Body, DurableMessageCapsule.Open(result.Capsule, binding, target));
        Assert.Throws<CapsuleException>(() => DurableMessageCapsule.Open(result.Capsule,
            binding with { TargetSession = "another-session" }, target));
    }

    [Fact]
    public async Task The_largest_plaintext_seals_to_a_full_sized_capsule()
    {
        await Publish();
        var body = new byte[DurableMessageCapsule.MaxPlaintextBytes];
        var result = await composer.ComposeAsync("7", binding.TargetHost, roster, binding, body);
        Assert.Equal(DurableMessageCapsule.MaxBytes, result.Capsule.Length);
        var key = World.Keys("H").Dh;
        using var target = P256KeyPair.FromParameters(TestKey.Bytes(key.D), key.Public[1..33], key.Public[33..]);
        Assert.Equal(body, DurableMessageCapsule.Open(result.Capsule, binding, target));
    }

    [Theory]
    [InlineData("available")]
    [InlineData("missing")]
    [InlineData("unavailable")]
    public async Task One_byte_over_the_plaintext_limit_refuses_before_key_lookup(string kind)
    {
        if (kind != "missing") { await Publish(); }
        store.Fail = kind == "unavailable";
        var reads = store.Reads;
        await Refuses("size", () => composer.ComposeAsync("7", binding.TargetHost, roster, binding,
            new byte[DurableMessageCapsule.MaxPlaintextBytes + 1]));
        Assert.Equal(reads, store.Reads);
    }

    [Fact]
    public async Task One_byte_over_the_plaintext_limit_refuses_before_original_retry_handling()
    {
        await Publish();
        var original = await Compose();
        store.Fail = true; var reads = store.Reads;
        await Refuses("size", () => composer.ComposeAsync("7", binding.TargetHost, roster, binding,
            new byte[DurableMessageCapsule.MaxPlaintextBytes + 1], original: original));
        Assert.Equal(reads, store.Reads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale-version")]
    [InlineData("stale-generation")]
    [InlineData("unverified")]
    [InlineData("colliding-signer")]
    [InlineData("unavailable")]
    public async Task Unusable_keys_refuse_visibly_without_an_unsealed_or_cached_fallback(string kind)
    {
        if (kind != "missing") { await Publish(); }
        if (kind is "stale-generation" or "unverified")
        {
            var name = Assert.Single(store.Inner.Names);
            var stored = (await store.Inner.ReadAsync(name, default))!;
            var record = JsonSerializer.Deserialize<RelayTargetKey>(stored.Body)!;
            record = kind == "unverified" ? record with { Signature = [] } :
                record with { Generation = new string('a', 32) };
            await store.Inner.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(record), stored.ETag, default);
        }
        if (kind == "colliding-signer")
        {
            world.Add("P", "G", "P", "G", signWith: "H");
            Assert.Equal(Verdict.Accepted, Assert.Single(roster.Offer([world.Entry("P")])).Verdict);
            Assert.True(roster.SignerKeyCollides(roster.Serving[binding.TargetHost]));
        }
        store.Fail = kind == "unavailable";
        await Refuses("key-unavailable", () => Compose(kind == "stale-version" ? 1 : null));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("host")]
    public async Task A_verified_record_for_one_account_and_host_never_supplies_another(string field)
    {
        await Publish();
        var account = field == "account" ? "8" : "7";
        var host = field == "host" ? world.Id("G") : binding.TargetHost;
        await Refuses("key-unavailable", () => composer.ComposeAsync(account, host, roster,
            binding with { Account = account, TargetHost = host }, Body));
        await Refuses("binding", () => composer.ComposeAsync(account, host, roster, binding, Body));
    }

    [Fact]
    public async Task A_fresh_composition_rechecks_the_store_instead_of_using_a_prior_key()
    {
        await Publish();
        var first = await Compose();
        await Publish(3);
        await Refuses("key-unavailable", () => composer.ComposeAsync("7", binding.TargetHost, roster,
            binding with { Request = Guid.NewGuid() }, Body, first.KeyVersion));
        var next = await composer.ComposeAsync("7", binding.TargetHost, roster,
            binding with { Request = Guid.NewGuid() }, Body);
        Assert.Equal(3, next.KeyVersion);
        store.Fail = true;
        await Refuses("key-unavailable", () => Compose());
    }

    [Fact]
    public async Task Retrying_an_accepted_composition_keeps_its_original_capsule_despite_key_changes()
    {
        await Publish();
        var first = await Compose(); var bytes = first.Capsule;
        await Publish(3);
        store.Fail = true; var reads = store.Reads;
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Same(first, await Compose(original: first));
        Assert.Equal(bytes, first.Capsule);
        Assert.Equal(2, first.KeyVersion);
        Assert.Equal(reads, store.Reads);
        await Refuses("key-unavailable", () => Compose(3, first));
        await Refuses("binding", () => composer.ComposeAsync("7", binding.TargetHost, roster, binding,
            "changed body"u8.ToArray(), original: first));
        await Refuses("binding", () => composer.ComposeAsync("7", binding.TargetHost, roster,
            binding with { Request = Guid.NewGuid() }, Body, original: first));
    }

    [Fact]
    public async Task Cancellation_never_returns_a_new_or_retained_composition()
    {
        await Publish();
        var first = await Compose();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => composer.ComposeAsync(
            "7", binding.TargetHost, roster, binding, Body, original: first, ct: cts.Token));
    }

    [Fact]
    public async Task Cancellation_while_reading_retry_input_never_returns_the_retained_composition()
    {
        await Publish();
        var first = await Compose();
        var capsule = first.Capsule;
        var reads = store.Reads;
        using var cts = new CancellationTokenSource();
        using var memory = new CallbackMemory(Body, cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => composer.ComposeAsync(
            "7", binding.TargetHost, roster, binding, memory.Input, original: first, ct: cts.Token));

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(reads, store.Reads);
        Assert.Same(first, await Compose(original: first));
        Assert.Equal(capsule, first.Capsule);
        Assert.Equal(reads, store.Reads);
    }

    sealed class CallbackMemory(byte[] bytes, Action onRead) : MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> Input => CreateMemory(bytes.Length);
        public override Span<byte> GetSpan() { onRead(); return bytes; }
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail;
        public int Reads;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            Reads++;
            if (Fail) { throw new IOException("fake key store unavailable"); }
            return Inner.ReadAsync(name, ct);
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
