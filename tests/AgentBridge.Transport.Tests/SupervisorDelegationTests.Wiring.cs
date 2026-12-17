using System.Text.Json;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

// docs/design/inbox-supervisor-delegation.md §6 2b, relay side: closing connections under a passed epoch or an
// expired delegation, and acknowledging an epoch only after those closes.
public partial class SupervisorDelegationTests
{
    readonly SupervisorConnections connections = new();

    sealed class Peer(string device, string kind = "host") : IRelayMessagePeer
    {
        public string Account => "7";
        public string Device => device;
        public string Kind => kind;
        public readonly CancellationTokenSource Lifetime = new();
        public CancellationToken Disconnected => Lifetime.Token;
        public readonly List<JsonElement> Replies = [];
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(object control, CancellationToken ct) { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }

    sealed class Trusted(RosterVerifier roster) : IRelayMessageRoster
    {
        public Task<RosterVerifier?> CurrentAsync(string account, CancellationToken ct) => Task.FromResult<RosterVerifier?>(roster);
    }

    // The host's epoch notice on its own socket; returns the relay's reply.
    // The durable write commits, then the host's socket drops before the relay can reply.
    sealed class DropsAfterWrite(IRosterStore inner, CancellationTokenSource socket) : IRosterStore
    {
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            var written = await inner.WriteAsync(name, body, etag, ct);
            socket.Cancel();
            return written;
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => inner.DeleteAsync(name, etag, ct);
    }

    async Task<JsonElement> SendNotice(SupervisorEpochNotice notice, Peer? peer = null, string? extra = null)
    {
        peer ??= new Peer(Host);
        var handler = new RelaySupervisorEpochs(Epochs(), connections, new Trusted(roster), peer,
            NullLogger<RelaySupervisorEpochs>.Instance);
        var json = $$"""{"t":"supervisor-epoch","request":"{{Guid.NewGuid():D}}","generation":"{{notice.Generation}}","lease":{{notice.Lease}},"signature":"{{Convert.ToBase64String(notice.Signature)}}"{{extra}}}""";
        await handler.HandleAsync(JsonDocument.Parse(json).RootElement);
        return Assert.Single(peer.Replies);
    }

    static (long? Lease, string? Error) Ack(JsonElement reply) => (
        reply.GetProperty("lease").ValueKind == JsonValueKind.Number ? reply.GetProperty("lease").GetInt64() : null,
        reply.GetProperty("error").GetString());

    Task<SupervisorConnections.Held> Admit(SupervisorDelegation record, Action? close = null) =>
        connections.AdmitAsync(Epochs(), "7", roster, record, challenge, Proof(record, challenge), Now, close ?? (() => { }));

    [Fact]
    public async Task An_epoch_notice_closes_the_predecessor_which_cannot_reconnect_and_a_replayed_lower_notice_changes_nothing()
    {
        Assert.Equal((3L, (string?)null), Ack(await SendNotice(Notice(3))));
        var closed = 0;
        var predecessor = await Admit(Delegation(lease: 3), () => closed++);
        Assert.True(connections.Current(predecessor));

        Assert.Equal((4L, (string?)null), Ack(await SendNotice(Notice(4))));
        Assert.Equal((1, false), (closed, connections.Current(predecessor)));
        Code("stale-lease", () => Admit(Delegation(lease: 3)).GetAwaiter().GetResult());

        var successor = await Admit(Delegation(lease: 4));
        Assert.Equal((4L, (string?)null), Ack(await SendNotice(Notice(3)))); // replayed: the acknowledgement stays at 4
        Assert.Equal(4L, await Epochs().CurrentAsync("7", Host));
        Assert.Equal((true, 1), (connections.Current(successor), closed));

        Assert.Equal((5L, (string?)null), Ack(await SendNotice(Notice(5)))); // revoke: raised with no successor delegated
        Assert.False(connections.Current(successor));
    }

    [Fact]
    public async Task An_epoch_raised_on_this_relay_after_the_durable_read_still_refuses_admission()
    {
        await SendNotice(Notice(3));
        await connections.RaisedAsync("7", Host, 4); // a raise that lands between the admission's store read and its registration
        Code("stale-lease", () => Admit(Delegation(lease: 3)).GetAwaiter().GetResult());
        await connections.RaisedAsync("7", Host, 2); // never lowered
        Code("stale-lease", () => Admit(Delegation(lease: 3)).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task A_refused_notice_raises_nothing_and_closes_nothing()
    {
        await SendNotice(Notice(3));
        var held = await Admit(Delegation(lease: 3));
        Assert.Equal(((long?)null, "signature"), Ack(await SendNotice(Notice(4, signer: "G"))));
        Assert.Equal(((long?)null, "not-approved"), Ack(await SendNotice(Notice(4), new Peer(Host, kind: "phone"))));
        Assert.Equal(((long?)null, "bad-request"), Ack(await SendNotice(Notice(4), extra: ",\"host\":\"x\"")));
        // Account and host come only from the authenticated peer: another device's socket cannot speak for this host.
        Assert.Equal(((long?)null, "device-unapproved"), Ack(await SendNotice(Notice(4), new Peer(world.Id("G")))));
        Assert.Equal((3L, true), (await Epochs().CurrentAsync("7", Host), connections.Current(held)));
    }

    [Fact]
    public async Task A_raise_that_committed_still_closes_the_predecessor_when_the_host_socket_drops_before_the_reply()
    {
        await SendNotice(Notice(3));
        var closed = 0;
        var predecessor = await Admit(Delegation(lease: 3), () => closed++);
        var peer = new Peer(Host);
        var handler = new RelaySupervisorEpochs(new(new DropsAfterWrite(storage, peer.Lifetime), NullLogger<SupervisorEpochStore>.Instance),
            connections, new Trusted(roster), peer, NullLogger<RelaySupervisorEpochs>.Instance);
        var notice = Notice(4);
        var json = $$"""{"t":"supervisor-epoch","request":"{{Guid.NewGuid():D}}","generation":"{{notice.Generation}}","lease":4,"signature":"{{Convert.ToBase64String(notice.Signature)}}"}""";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(JsonDocument.Parse(json).RootElement));
        Assert.Equal((4L, 1, false, 0), (await Epochs().CurrentAsync("7", Host), closed, connections.Current(predecessor), peer.Replies.Count));
    }

    [Fact]
    public async Task An_admitted_connection_is_closed_at_its_delegation_expiry_without_renewal()
    {
        var clock = new Clock(Now);
        var expiring = new SupervisorConnections(clock);
        await SendNotice(Notice(3));
        var record = Delegation(lease: 3, notAfter: Now.AddMinutes(10).ToUnixTimeSeconds());
        var closed = 0;
        var held = await expiring.AdmitAsync(Epochs(), "7", roster, record, challenge, Proof(record, challenge), Now, () => closed++);
        Assert.True(expiring.Current(held));
        clock.Now = Now.AddMinutes(10);
        Assert.Equal((false, 1), (expiring.Current(held), closed));
        Assert.Equal((false, 1), (expiring.Current(held), closed)); // closed once
    }

    [Fact]
    public async Task A_concurrent_raise_completes_only_after_the_predecessor_close_another_raise_started()
    {
        await SendNotice(Notice(3));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await Admit(Delegation(lease: 3), () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
        var first = Task.Run(() => connections.RaisedAsync("7", Host, 4));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = connections.RaisedAsync("7", Host, 4); // the replay finds nothing left to close
        Assert.False(second.IsCompleted);
        release.Set();
        await first; await second;
    }

    [Fact]
    public async Task A_raise_waits_for_an_expiry_close_and_a_failed_close_withholds_the_acknowledgement_without_blocking_later_raises()
    {
        var clock = new Clock(Now);
        var expiring = new SupervisorConnections(clock);
        await SendNotice(Notice(3));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var record = Delegation(lease: 3, notAfter: Now.AddMinutes(10).ToUnixTimeSeconds());
        var held = await expiring.AdmitAsync(Epochs(), "7", roster, record, challenge, Proof(record, challenge), Now,
            () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
        clock.Now = Now.AddMinutes(10);
        var expiry = Task.Run(() => expiring.Current(held));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var raise = expiring.RaisedAsync("7", Host, 4);
        Assert.False(raise.IsCompleted); // the expiring predecessor is still closing
        release.Set();
        Assert.False(await expiry); await raise;


        var other = new SupervisorConnections(new Clock(Now));
        var failing = await other.AdmitAsync(Epochs(), "7", roster, record, challenge, Proof(record, challenge), Now,
            () => throw new InvalidOperationException("close failed"));
        Assert.Throws<InvalidOperationException>(() => { _ = other.RaisedAsync("7", Host, 5); }); // so no acknowledgement
        Assert.False(other.Current(failing));
        await other.RaisedAsync("7", Host, 6).WaitAsync(TimeSpan.FromSeconds(10)); // and the barrier does not block the retry
    }
    [Fact]
    public void A_malformed_supervisor_key_is_refused_before_any_curve_arithmetic()
    {
        var record = Delegation() with { Supervisor = [] };
        Code("possession", () => SupervisorDelegationVerifier.VerifyPossession(record, challenge, Proof(Delegation(), challenge)));
        Code("possession", () => Admit(record).GetAwaiter().GetResult());
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
