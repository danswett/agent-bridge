using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageKeysTests
{
    readonly World world = new() { AccountId = "7" };
    readonly RosterVerifier roster = new("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
    readonly MemoryRosterStore store = new();
    readonly Trusted trusted;
    string Host => world.Id("H");
    string Sender => world.Id("G");

    public RelayMessageKeysTests()
    {
        world.Genesis(); world.AddHostV2("H", "G", "H", "G");
        var body = JsonNode.Parse(world["H"].Body)!;
        body["device"]!["hostSignProof"] = Codec.Base64Url(World.Keys("H").Sign.Sign(
            HostKey.Binding("7", RosterFixture.Generation, World.Keys("H").Dh.Public)));
        var host = world["H"] with { Body = RosterFixture.Bytes(body) };
        Assert.All(roster.Offer([world.Entry("G"), Entry.Parse(Encoding.UTF8.GetBytes(host.Wire))]),
            result => Assert.Equal(Verdict.Accepted, result.Verdict));
        trusted = new(roster);
    }

    RelayMessageKeys Keys(Peer peer, IRosterStore? storage = null, TimeProvider? clock = null) =>
        new(new RelayTargetKeyStore(storage ?? store, NullLogger<RelayTargetKeyStore>.Instance), trusted, peer,
            NullLogger<RelayMessageKeys>.Instance, clock);

    Dictionary<string, object?> Publish(long version = 1, string signer = "H")
    {
        var record = new RelayTargetKey("7", RosterFixture.Generation, Host, version,
            World.Keys("H").Dh.Public.ToArray(), []);
        return new()
        {
            ["t"] = "message-key-publish", ["request"] = Guid.NewGuid().ToString("D"),
            ["generation"] = RosterFixture.Generation, ["keyVersion"] = version,
            ["publicKey"] = Convert.ToBase64String(record.PublicKey),
            ["signature"] = Convert.ToBase64String(World.Keys(signer).Sign.Sign(RelayTargetKeyStore.SigningBytes(record))),
        };
    }

    Dictionary<string, object?> Resolve(string? host = null, long? version = null)
    {
        var control = new Dictionary<string, object?>
        { ["t"] = "message-key-resolve", ["request"] = Guid.NewGuid().ToString("D"), ["host"] = host ?? Host };
        if (version is { } v) { control["keyVersion"] = v; }
        return control;
    }

    static async Task<JsonElement> Send(RelayMessageKeys keys, Peer peer, Dictionary<string, object?> control)
    {
        await keys.HandleAsync(JsonSerializer.SerializeToElement(control));
        var reply = Assert.Single(peer.Replies); peer.Replies.Clear();
        Assert.Equal("message-key-result", reply.GetProperty("t").GetString());
        if (control.TryGetValue("request", out var request) && Guid.TryParseExact(request as string, "D", out var id))
        { Assert.Equal(id, reply.GetProperty("request").GetGuid()); }
        return reply;
    }

    static string? Error(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    [Fact]
    public async Task A_host_publishes_its_own_key_and_an_offline_target_still_resolves_the_signed_record()
    {
        var host = new Peer(Host);
        var published = await Send(Keys(host), host, Publish());
        Assert.Null(Error(published));
        Assert.Equal(Host, published.GetProperty("host").GetString());
        host.Lifetime.Cancel();

        var sender = new Peer(Sender);
        var resolved = await Send(Keys(sender), sender, Resolve(version: 1));
        Assert.Null(Error(resolved));
        var record = new RelayTargetKey(resolved.GetProperty("account").GetString()!,
            resolved.GetProperty("generation").GetString()!, resolved.GetProperty("host").GetString()!,
            resolved.GetProperty("keyVersion").GetInt64(), resolved.GetProperty("publicKey").GetBytesFromBase64(),
            resolved.GetProperty("signature").GetBytesFromBase64());
        Assert.Equal(("7", RosterFixture.Generation, Host, 1L), (record.Account, record.Generation, record.Host, record.KeyVersion));
        Assert.Equal(World.Keys("H").Dh.Public, record.PublicKey);
        Assert.True(P256.Verify(World.Keys("H").Sign.Public, RelayTargetKeyStore.SigningBytes(record), record.Signature));
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task Unavailable_changed_and_unapproved_keys_are_distinct_refusals_and_rotation_is_never_silent()
    {
        var host = new Peer(Host); var sender = new Peer(Sender);
        Assert.Equal("key-unavailable", Error(await Send(Keys(sender), sender, Resolve())));
        Assert.Null(Error(await Send(Keys(host), host, Publish(1))));
        Assert.Null(Error(await Send(Keys(host), host, Publish(2))));
        Assert.Equal("key-changed", Error(await Send(Keys(sender), sender, Resolve(version: 1))));
        Assert.Equal(2, (await Send(Keys(sender), sender, Resolve(version: 2))).GetProperty("keyVersion").GetInt64());
        Assert.Equal("version-rollback", Error(await Send(Keys(host), host, Publish(1))));
        Assert.Equal("device-unapproved", Error(await Send(Keys(sender), sender, Resolve(world.Id("absent")))));
        Assert.Equal(2, store.Writes);
    }

    [Theory]
    [InlineData("publish", "account")]
    [InlineData("publish", "host")]
    [InlineData("publish", "principal")]
    [InlineData("resolve", "account")]
    [InlineData("resolve", "generation")]
    public async Task A_payload_cannot_name_the_account_or_publishing_host(string kind, string field)
    {
        var peer = new Peer(kind == "publish" ? Host : Sender);
        var control = kind == "publish" ? Publish() : Resolve();
        control[field] = field == "account" ? "7" : field == "host" ? Host : RosterFixture.Generation;
        Assert.Equal("bad-request", Error(await Send(Keys(peer), peer, control)));
        Assert.Equal(0, trusted.Reads);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task A_host_cannot_publish_another_hosts_key_under_its_own_address()
    {
        var sender = new Peer(Sender);
        Assert.Equal("device-unapproved", Error(await Send(Keys(sender), sender, Publish())));
        var host = new Peer(Host);
        Assert.Equal("signature", Error(await Send(Keys(host), host, Publish(signer: "G"))));
        var stale = Publish(); stale["generation"] = new string('a', 32);
        Assert.Equal("generation-mismatch", Error(await Send(Keys(host), host, stale)));
        Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData("app", true)]
    [InlineData("host", false)]
    public async Task Only_an_approved_host_socket_reaches_the_roster_or_storage(string kind, bool approved)
    {
        foreach (var control in new[] { Publish(), Resolve() })
        {
            var peer = new Peer(Host) { Kind = kind, Approved = approved };
            Assert.Equal("not-approved", Error(await Send(Keys(peer), peer, control)));
        }
        Assert.Equal(0, trusted.Reads);
        Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("request")]
    [InlineData("version-zero")]
    [InlineData("version-text")]
    [InlineData("key-oversize")]
    [InlineData("key-base64")]
    [InlineData("host-upper")]
    [InlineData("missing")]
    public async Task Malformed_controls_are_bad_requests_without_a_roster_read(string fault)
    {
        var host = new Peer(Host);
        var control = fault == "host-upper" ? Resolve(Host.ToUpperInvariant()) : Publish();
        switch (fault)
        {
            case "type": control["t"] = "message-key-rotate"; break;
            case "request": control["request"] = "not-a-guid"; break;
            case "version-zero": control["keyVersion"] = 0; break;
            case "version-text": control["keyVersion"] = "1"; break;
            case "key-oversize": control["publicKey"] = new string('A', 92); break;
            case "key-base64": control["signature"] = "!!"; break;
            case "missing": control.Remove("signature"); break;
        }
        Assert.Equal("bad-request", Error(await Send(Keys(host), host, control)));
        Assert.Equal(0, trusted.Reads);
    }

    [Fact]
    public async Task Duplicate_fields_are_refused_rather_than_resolved_last_wins()
    {
        var host = new Peer(Host);
        var json = JsonSerializer.Serialize(Publish());
        json = json[..^1] + ",\"keyVersion\":2}";
        await Keys(host).HandleAsync(JsonDocument.Parse(json).RootElement);
        Assert.Equal("bad-request", Error(Assert.Single(host.Replies)));
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task A_missing_or_failed_trusted_roster_is_unavailable_never_unapproved()
    {
        var sender = new Peer(Sender);
        trusted.Current = null;
        Assert.Equal("unavailable", Error(await Send(Keys(sender), sender, Resolve())));
        foreach (var failure in new Exception[] { new IOException("x"), new JsonException("x"), new RosterFormatException("x", "y") })
        {
            trusted.Fail = failure;
            Assert.Equal("unavailable", Error(await Send(Keys(sender), sender, Resolve())));
        }
        trusted.Fail = null; trusted.Current = roster;
        var unreadable = new Peer(Sender) { ApprovalFailure = new IOException("x") };
        Assert.Equal("unavailable", Error(await Send(Keys(unreadable), unreadable, Resolve())));
        var failing = new FailingStore();
        Assert.Equal("unavailable", Error(await Send(Keys(sender, failing), sender, Resolve())));
    }

    [Fact]
    public async Task A_pending_roster_read_ends_at_its_deadline_as_unavailable()
    {
        var clock = new FakeTimeProvider(); var sender = new Peer(Sender);
        var pending = new TaskCompletionSource<RosterVerifier?>();
        trusted.Pending = pending.Task;
        var operation = Keys(sender, clock: clock).HandleAsync(JsonSerializer.SerializeToElement(Resolve()));
        clock.Advance(TimeSpan.FromSeconds(5));
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("unavailable", Error(Assert.Single(sender.Replies)));
        pending.SetResult(roster);
    }

    [Fact]
    public async Task A_pending_approval_read_ends_at_its_deadline_as_unavailable()
    {
        var clock = new FakeTimeProvider(); var pending = new TaskCompletionSource<bool>();
        var sender = new Peer(Sender) { PendingApproval = pending.Task };
        var operation = Keys(sender, clock: clock).HandleAsync(JsonSerializer.SerializeToElement(Resolve()));
        clock.Advance(TimeSpan.FromSeconds(5));
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("unavailable", Error(Assert.Single(sender.Replies)));
        Assert.Equal(0, trusted.Reads);
    }

    [Fact]
    public async Task A_roster_result_that_arrives_after_its_deadline_is_unavailable()
    {
        var clock = new FakeTimeProvider(); var sender = new Peer(Sender);
        trusted.OnRead = () => clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("unavailable", Error(await Send(Keys(sender, clock: clock), sender, Resolve())));
    }

    [Fact]
    public async Task A_refusal_is_never_sent_after_cancellation()
    {
        var host = new Peer(Host); host.Lifetime.Cancel();
        var control = Publish(); control["t"] = "message-key-rotate";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Keys(host).HandleAsync(JsonSerializer.SerializeToElement(control)));
        Assert.Empty(host.Replies);
    }

    [Fact]
    public async Task A_pending_reply_send_ends_at_cancellation_and_a_late_send_is_not_success()
    {
        var control = Publish(); control["t"] = "message-key-rotate";
        var pending = new TaskCompletionSource();
        var stalled = new Peer(Host) { PendingSend = pending.Task };
        var operation = Keys(stalled).HandleAsync(JsonSerializer.SerializeToElement(control));
        Assert.Single(stalled.Replies);
        stalled.Lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        pending.SetResult();

        var late = new Peer(Host);
        late.OnSend = late.Lifetime.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Keys(late).HandleAsync(JsonSerializer.SerializeToElement(control)));
    }

    sealed class Peer(string device) : IRelayMessagePeer
    {
        public string Account => "7";
        public string Device => device;
        public string Kind { get; init; } = "host";
        public bool Approved { get; init; } = true;
        public readonly CancellationTokenSource Lifetime = new();
        public CancellationToken Disconnected => Lifetime.Token;
        public readonly List<JsonElement> Replies = [];
        public Exception? ApprovalFailure { get; init; }
        public Task<bool>? PendingApproval { get; init; }
        public Task<bool> ApprovedAsync(CancellationToken ct) => ApprovalFailure is null
            ? PendingApproval ?? Task.FromResult(Approved) : Task.FromException<bool>(ApprovalFailure);
        public Task? PendingSend { get; init; }
        public Action? OnSend;
        public Task SendAsync(object control, CancellationToken ct)
        {
            Replies.Add(JsonSerializer.SerializeToElement(control)); OnSend?.Invoke();
            return PendingSend ?? Task.CompletedTask;
        }
    }

    sealed class Trusted(RosterVerifier roster) : IRelayMessageRoster
    {
        public RosterVerifier? Current = roster;
        public Task<RosterVerifier?>? Pending;
        public Exception? Fail;
        public Action? OnRead;
        public int Reads;
        public Task<RosterVerifier?> CurrentAsync(string account, CancellationToken ct)
        {
            Reads++; OnRead?.Invoke();
            Assert.Equal("7", account);
            return Fail is null ? Pending ?? Task.FromResult(Current) : Task.FromException<RosterVerifier?>(Fail);
        }
    }

    sealed class FailingStore : IRosterStore
    {
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => throw new IOException();
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => throw new IOException();
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
