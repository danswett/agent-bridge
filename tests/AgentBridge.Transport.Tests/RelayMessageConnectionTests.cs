using System.Net.WebSockets;
using System.Text.Json;
using Xunit;

namespace AgentBridge.Transport.Tests;

// X0 of docs/design/relay-store-and-forward-slices.md (#5657): one authenticated relay connection
// carries this device's sender (message-put) and host (subscribe, ack, deliver) traffic, and none before.
public sealed class RelayMessageConnectionTests
{
    const string Account = "7", Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Target = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    sealed class Socket(string account = Account, string device = Device) : IRelayMessageSocket
    {
        public string AccountId => account; public string DeviceId => device;
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => Ended.Task;
        public List<JsonElement> Sent { get; } = [];
        public bool Disposed { get; private set; }
        public Func<CancellationToken, Task>? OnSend { get; set; }
        public event Action<JsonElement>? MessageControl;
        public Task SendMessageControlAsync(object control, CancellationToken ct) { Sent.Add(JsonSerializer.SerializeToElement(control)); return OnSend?.Invoke(ct) ?? Task.CompletedTask; }
        public void Raise(object control) => MessageControl?.Invoke(JsonSerializer.SerializeToElement(control));
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    static object Deliver(Guid request, string host = Device, byte[]? capsule = null, string session = "s", string principal = "p") => new
    {
        t = "message-deliver", request, host, session, senderHost = Target, principal,
        capsule = Convert.ToBase64String(capsule ?? [1, 2, 3]), acceptedAt = 1_800_000_000L,
    };

    static Func<Task>[] Sends(RelayMessageConnection c) =>
    [
        () => c.PutAsync(Guid.NewGuid(), Target, "s", "p", [1]),
        () => c.SubscribeAsync(),
        () => c.AckAsync(Guid.NewGuid(), "s"),
    ];

    static async Task AssertCarriesNothing(RelayMessageConnection connection, RelayMessageClose reason, Socket? socket = null)
    {
        Assert.Equal(reason, connection.Closed);
        var delivered = new List<RelayMessageDelivery>(); connection.Delivered += delivered.Add;
        foreach (var send in Sends(connection)) { Assert.Equal(reason, (await Assert.ThrowsAsync<RelayMessageClosedException>(send)).Reason); }
        socket?.Raise(Deliver(Guid.NewGuid()));
        Assert.Empty(delivered);
        if (socket is not null) { Assert.Empty(socket.Sent); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_connection_that_fails_authentication_carries_neither_sender_nor_host_frames_and_closes_with_a_typed_reason()
    {
        await using var relay = await TestRelay.StartAsync();
        using var key = P256KeyPair.Generate();
        await using var connection = new RelayMessageConnection("1", Wire.DeviceId(key.Public),
            async ct => await RelayClient.ConnectAsync(relay.Url, relay.TokenFor(1, "octo") + "x", key, "host", "host", ct));
        Assert.Equal(RelayMessageClose.AuthenticationFailed, await connection.ConnectAsync());
        await AssertCarriesNothing(connection, RelayMessageClose.AuthenticationFailed);
    }

    [Theory]
    [InlineData(CloseCodes.AuthFailed, nameof(RelayMessageClose.AuthenticationFailed))]
    [InlineData(CloseCodes.ProofFailed, nameof(RelayMessageClose.AuthenticationFailed))]
    [InlineData(CloseCodes.Removed, nameof(RelayMessageClose.Refused))]
    public async Task A_refused_sign_in_is_closed_with_its_typed_reason_unless_the_connection_was_disposed_first(int code, string expected)
    {
        var reason = Enum.Parse<RelayMessageClose>(expected);
        await using var connection = new RelayMessageConnection(Account, Device,
            _ => throw new RelayRefusedException((WebSocketCloseStatus)code, "refused"));
        Assert.Equal(reason, await connection.ConnectAsync());
        await AssertCarriesNothing(connection, reason);
        var signIn = new TaskCompletionSource<IRelayMessageSocket>(); var late = new RelayMessageConnection(Account, Device, _ => signIn.Task);
        var connecting = late.ConnectAsync(); await late.DisposeAsync(); signIn.SetException(new RelayRefusedException((WebSocketCloseStatus)code, "refused"));
        Assert.Equal(RelayMessageClose.Disposed, await connecting); await AssertCarriesNothing(late, RelayMessageClose.Disposed);
    }

    [Theory]
    [InlineData("8", Device, nameof(RelayMessageClose.AccountMismatch))]
    [InlineData(Account, Target, nameof(RelayMessageClose.DeviceMismatch))]
    public async Task A_socket_authenticated_as_another_account_or_device_is_closed_unused(string account, string device, string expected)
    {
        var reason = Enum.Parse<RelayMessageClose>(expected);
        var socket = new Socket(account, device);
        await using var connection = new RelayMessageConnection(Account, Device, _ => Task.FromResult<IRelayMessageSocket>(socket));
        Assert.Equal(reason, await connection.ConnectAsync());
        Assert.True(socket.Disposed);
        await AssertCarriesNothing(connection, reason, socket);
    }

    [Fact]
    public async Task Nothing_is_carried_before_connecting_or_after_disposal()
    {
        var socket = new Socket();
        var connection = new RelayMessageConnection(Account, Device, _ => Task.FromResult<IRelayMessageSocket>(socket));
        await AssertCarriesNothing(connection, RelayMessageClose.Disconnected);
        Assert.Equal(RelayMessageClose.None, await connection.ConnectAsync());
        await connection.DisposeAsync();
        Assert.True(socket.Disposed);
        Assert.Equal(RelayMessageClose.Disposed, await connection.ConnectAsync());
        await AssertCarriesNothing(connection, RelayMessageClose.Disposed, socket);
    }

    [Fact]
    public async Task One_authenticated_connection_carries_sender_and_host_traffic_correlated_per_request()
    {
        var socket = new Socket(); var connects = 0;
        await using var connection = new RelayMessageConnection(Account, Device, _ => { connects++; return Task.FromResult<IRelayMessageSocket>(socket); });
        Assert.Equal(RelayMessageClose.None, await connection.ConnectAsync());
        var delivered = new List<RelayMessageDelivery>(); connection.Delivered += delivered.Add;
        var request = Guid.NewGuid();
        var put = connection.PutAsync(request, Target.ToUpperInvariant(), "s", "p", [9, 8]);
        socket.Raise(new { t = "message-result", host = Target, request = Guid.NewGuid(), state = "queued" });
        socket.Raise(new { t = "message-result", host = Device, request, state = "queued" });
        Assert.False(put.IsCompleted);
        socket.Raise(new { t = "message-result", host = Target, request, state = "queued", reason = (string?)null });
        Assert.Equal(new RelayMessageResult(request, Target, "queued", null, null), await put);
        var sent = Assert.Single(socket.Sent);
        Assert.Equal("message-put", sent.GetProperty("t").GetString());
        Assert.Equal(Target, sent.GetProperty("host").GetString());
        Assert.Equal("CQg=", sent.GetProperty("capsule").GetString());
        var subscribe = connection.SubscribeAsync();
        socket.Raise(new { t = "message-result", host = (string?)null, request = Guid.Empty, state = (string?)null });
        Assert.Null((await subscribe).Error);
        var offered = Guid.NewGuid();
        socket.Raise(Deliver(offered));
        socket.Raise(Deliver(Guid.NewGuid(), host: Target));
        Assert.Equal(offered, Assert.Single(delivered).Request);
        Assert.Equal([1, 2, 3], delivered[0].Capsule);
        var ack = connection.AckAsync(offered, "s");
        socket.Raise(new { t = "message-result", host = Device, request = offered, state = "delivered-to-host" });
        Assert.Equal("delivered-to-host", (await ack).State);
        Assert.Equal(["message-put", "message-subscribe", "message-ack"], socket.Sent.Select(s => s.GetProperty("t").GetString()));
        Assert.Equal(Device, socket.Sent[2].GetProperty("host").GetString());
        Assert.Equal(1, connects);
    }

    [Fact]
    public async Task Frames_are_bounded_both_ways()
    {
        var socket = new Socket();
        await using var connection = new RelayMessageConnection(Account, Device, _ => Task.FromResult<IRelayMessageSocket>(socket));
        await connection.ConnectAsync();
        var delivered = new List<RelayMessageDelivery>(); connection.Delivered += delivered.Add;
        var big = new byte[DurableMessageCapsule.MaxBytes + 1];
        await Assert.ThrowsAsync<ArgumentException>(() => connection.PutAsync(Guid.NewGuid(), Target, "s", "p", big));
        await Assert.ThrowsAsync<ArgumentException>(() => connection.PutAsync(Guid.NewGuid(), "not-a-device", "s", "p", [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => connection.PutAsync(Guid.NewGuid(), Target, new string('s', 257), "p", [1]));
        Assert.Empty(socket.Sent);
        socket.Raise(Deliver(Guid.NewGuid(), capsule: big));
        socket.Raise(new { t = "message-deliver", request = Guid.NewGuid(), host = Device, session = "s", senderHost = Target, principal = "p", capsule = "%%", acceptedAt = 1_800_000_000L });
        // O1: without the relay's acceptance time a delivery cannot be judged fresh, so it is not raised (it stays queued at the relay).
        socket.Raise(new { t = "message-deliver", request = Guid.NewGuid(), host = Device, session = "s", senderHost = Target, principal = "p", capsule = "AQID" });
        socket.Raise(new { t = "message-deliver", request = Guid.NewGuid(), host = Device, session = "s", senderHost = Target, principal = "p", capsule = "AQID", acceptedAt = "1800000000" });
        foreach (var (s, p) in new[] { (" ", "p"), ("s", "\t"), (new string('s', 257), "p"), ("s", new string('p', 257)) }) { socket.Raise(Deliver(Guid.NewGuid(), session: s, principal: p)); }
        Assert.Empty(delivered);
    }

    [Fact]
    public async Task A_send_cut_short_or_left_blocked_by_a_lost_or_disposed_socket_fails_with_its_typed_reason_but_caller_cancellation_stays_cancellation()
    {
        var sending = new TaskCompletionSource(); var socket = new Socket { OnSend = ct => ct.CanBeCanceled ? Task.Delay(Timeout.Infinite, ct) : sending.Task };
        var connection = new RelayMessageConnection(Account, Device, _ => Task.FromResult<IRelayMessageSocket>(socket)); await connection.ConnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.SubscribeAsync(new CancellationToken(true)));
        var put = connection.PutAsync(Guid.NewGuid(), Target, "s", "p", [1]);
        sending.SetException(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        Assert.Equal(RelayMessageClose.Disconnected, (await Assert.ThrowsAsync<RelayMessageClosedException>(() => put)).Reason);
        Assert.True(socket.Disposed);
        sending = new(); await connection.ConnectAsync();
        put = connection.PutAsync(Guid.NewGuid(), Target, "s", "p", [1]);
        await connection.DisposeAsync(); // The blocked send is never completed or faulted: closing alone must fail the request.
        Assert.Equal(RelayMessageClose.Disposed, (await Assert.ThrowsAsync<RelayMessageClosedException>(() => put.WaitAsync(TimeSpan.FromSeconds(10)))).Reason);
    }

    [Fact]
    public async Task A_lost_socket_fails_waiting_requests_and_a_reconnect_starts_with_no_binding()
    {
        var sockets = new Queue<Socket>([new Socket(), new Socket()]);
        var opened = new List<Socket>();
        await using var connection = new RelayMessageConnection(Account, Device, _ => { var s = sockets.Dequeue(); opened.Add(s); return Task.FromResult<IRelayMessageSocket>(s); });
        await connection.ConnectAsync();
        var delivered = new List<RelayMessageDelivery>(); connection.Delivered += delivered.Add;
        var put = connection.PutAsync(Guid.NewGuid(), Target, "s", "p", [1]);
        opened[0].Ended.SetResult();
        Assert.Equal(RelayMessageClose.Disconnected, (await Assert.ThrowsAsync<RelayMessageClosedException>(() => put)).Reason);
        Assert.Equal(RelayMessageClose.Disconnected, connection.Closed);
        Assert.True(opened[0].Disposed);
        Assert.Equal(RelayMessageClose.None, await connection.ConnectAsync());
        opened[0].Raise(Deliver(Guid.NewGuid()));
        Assert.Empty(delivered);
        var subscribe = connection.SubscribeAsync();
        Assert.Equal("message-subscribe", Assert.Single(opened[1].Sent).GetProperty("t").GetString());
        opened[1].Raise(new { t = "message-result", request = Guid.Empty, state = (string?)null });
        await subscribe;
    }

    [Fact]
    public async Task Overlapping_connects_leave_one_binding_and_close_the_superseded_socket()
    {
        var first = new Socket(); var second = new Socket();
        var slow = new TaskCompletionSource<IRelayMessageSocket>(); var calls = 0;
        await using var connection = new RelayMessageConnection(Account, Device,
            _ => ++calls == 1 ? slow.Task : Task.FromResult<IRelayMessageSocket>(second));
        var a = connection.ConnectAsync();
        var b = connection.ConnectAsync();
        slow.SetResult(first);
        Assert.Equal([RelayMessageClose.None, RelayMessageClose.None], await Task.WhenAll(a, b));
        Assert.True(first.Disposed);
        Assert.False(second.Disposed);
        _ = connection.SubscribeAsync();
        Assert.Empty(first.Sent);
        Assert.Single(second.Sent);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_client_carries_message_controls_and_their_results_on_its_own_socket()
    {
        await using var relay = await TestRelay.StartAsync();
        using var key = P256KeyPair.Generate();
        await using var connection = new RelayMessageConnection("1", Wire.DeviceId(key.Public),
            async ct => await RelayClient.ConnectAsync(relay.Url, relay.TokenFor(1, "octo"), key, "host", "host", ct));
        Assert.Equal(RelayMessageClose.None, await connection.ConnectAsync());
        var request = Guid.NewGuid();
        // A full capsule whose base64 is all '+' must still fit one relay frame.
        var capsule = Enumerable.Range(0, DurableMessageCapsule.MaxBytes).Select(i => (byte)((i % 3) switch { 0 => 0xFB, 1 => 0xEF, _ => 0xBE })).ToArray();
        var result = await connection.PutAsync(request, Target, "s", "p", capsule).WaitAsync(TimeSpan.FromSeconds(10));
        // The relay's store-and-forward ingress is off by default: refused, but correlated to this request.
        Assert.Equal(new RelayMessageResult(request, Target, null, "unsupported", null), result);
    }
}
