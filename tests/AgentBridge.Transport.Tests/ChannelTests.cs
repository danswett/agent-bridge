using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentBridge.Transport.Tests;

// End-to-end channels through the relay, and what a device does about peers and relays
// that misbehave.
[Trait("Category", "Network")]
public class ChannelTests
{
    const string Marker = "AGENT-BRIDGE-PLAINTEXT-MARKER";

    sealed class ChannelTestRelay(TestRelay relay) : IAsyncDisposable
    {
        readonly ConcurrentDictionary<SecureChannel, RelayClientChannel> channels = new();
        readonly List<Device> devices = [];
        int disposed;

        public Uri Url => relay.Url;
        public ConcurrentQueue<byte[]> Taps => relay.Taps;
        public ConcurrentQueue<string> Logs => relay.Logs;
        public Func<string, string, (string, string)?>? Route { set => relay.Route = value; }

        public static async Task<ChannelTestRelay> StartAsync(Action<AgentBridge.Relay.RelayOptions>? configure = null) =>
            new(await TestRelay.StartAsync(configure));

        public string TokenFor(long id, string login) => relay.TokenFor(id, login);
        public Task<SignInResult> SignInAsync(GitHubUser user) => relay.SignInAsync(user);

        public async Task<Device> ConnectAsync(string token, string name, string kind)
        {
            var device = await relay.ConnectAsync(token, name, kind);
            devices.Add(device);
            device.Hub.Accepted += ch => Track(device.Hub, ch);
            return device;
        }

        void Track(ChannelHub hub, SecureChannel channel) =>
            channels.TryAdd(channel, new RelayClientChannel(hub, channel));

        public SecureChannel? PeerEnd(Device opener, SecureChannel opened) =>
            channels.Keys.FirstOrDefault(c => c.Id == opened.Id && c.PeerId == opener.Id);

        public async Task<SecureChannel> OpenAsync(Device device, string peerId, TimeSpan? timeout = null, EarlyRequest? early = null)
        {
            var channel = await device.Hub.OpenAsync(peerId, timeout, early);
            Track(device.Hub, channel);
            // The opener is ready before its peer accepts (XX's last message, IK's reply), so a
            // test tearing down at once would leave the peer's end to relay shutdown.
            if (devices.Any(d => d.Id == peerId))
            {
                await Wait.UntilAsync(() => channel.Closed.IsCompleted
                    || channels.Keys.Any(c => c.Id == channel.Id && c.PeerId == device.Id),
                    "the peer to accept the channel");
            }
            return channel;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            try
            {
                foreach (var channel in channels.Values) { await channel.DisposeAsync(); }
            }
            finally
            {
                await relay.DisposeAsync();
                // Relay completion closes unfinished handshakes on a separate continuation.
                await Wait.UntilAsync(() => devices.All(d => d.Relay.Completion.IsCompleted && d.Hub.ChannelCount == 0),
                    "the test's channels to finish closing");
            }
        }
    }

    [Fact]
    public async Task A_test_lifetime_closes_both_channel_ends_before_disconnecting_its_devices()
    {
        var (relay, host, app) = await PairAsync();
        await using var lifetime = relay;
        var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var channel = await relay.OpenAsync(app, host.Id);
        var other = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await relay.DisposeAsync();

        Assert.True(channel.Closed.IsCompletedSuccessfully);
        Assert.True(other.Closed.IsCompletedSuccessfully);
        Assert.Contains(channel.CloseReason!.Message, new[] { "closed", "peer closed the channel" });
        Assert.Contains(other.CloseReason!.Message, new[] { "closed", "peer closed the channel" });
        Assert.Equal(0, host.Hub.ChannelCount);
        Assert.Equal(0, app.Hub.ChannelCount);
        Assert.True(host.Relay.Completion.IsCompletedSuccessfully);
        Assert.True(app.Relay.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_test_lifetime_torn_down_as_soon_as_open_returns_still_closes_the_peers_end_itself()
    {
        var (relay, host, app) = await PairAsync();
        await using var lifetime = relay;
        var admissions = 0;
        // The opener is ready once it has sent its last handshake message; holding up the host's
        // admission of it makes the host accept the channel only after OpenAsync could return.
        host.Hub.PeerAllowed = _ =>
        {
            if (Interlocked.Increment(ref admissions) == 1) { Thread.Sleep(500); }
            return true;
        };

        var opened = await relay.OpenAsync(app, host.Id);
        var atHost = relay.PeerEnd(app, opened);
        Assert.NotNull(atHost);
        await relay.DisposeAsync();

        Assert.Contains(atHost.CloseReason!.Message, new[] { "closed", "peer closed the channel" });
        Assert.Equal(0, host.Hub.ChannelCount);
        Assert.True(host.Relay.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_test_lifetime_drains_unfinished_handshakes_as_well_as_open_channels()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "host", "host");
        var (opener, replies) = await HalfOpenerAsync(relay, host);
        await using var connection = opener;
        await SendMsg1Async(opener, host.Id);
        await Wait.UntilAsync(() => replies.Count == 1, "the unfinished handshake to be admitted");
        Assert.Equal(1, host.Hub.ChannelCount);

        await relay.DisposeAsync();

        Assert.Equal(0, host.Hub.ChannelCount);
        Assert.True(host.Relay.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_private_event_refused_at_encryption_spends_no_nonce_or_event_sequence()
    {
        var (relay, host, app) = await PairAsync();
        await using var lifetime = relay;
        var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var phone = await relay.OpenAsync(app, host.Id);
        var sender = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sender.SendPrivateEventAsync("private", new { marker = "synthetic" }, () => false));
        Assert.True(sender.IsOpen && phone.IsOpen);
        Assert.Equal(1, await sender.SendPrivateEventAsync("private", new { marker = "allowed" }, () => true));
        // A regular request proves both sides still agree on their Noise nonce.
        host.Hub.Handler = (_, _, _) => Task.FromResult<object?>(new { alive = true });
        var reply = await phone.RequestAsync("fixture", new { });
        Assert.True(reply.GetProperty("ok").GetBoolean());
    }

    static async Task<(ChannelTestRelay Relay, Device Host, Device App)> PairAsync(Action<AgentBridge.Relay.RelayOptions>? configure = null)
    {
        var relay = await ChannelTestRelay.StartAsync(configure);
        try
        {
            var token = relay.TokenFor(1, "octo");
            var host = await relay.ConnectAsync(token, "host-a", "host");
            var app = await relay.ConnectAsync(token, "app-b", "app");
            await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
            return (relay, host, app);
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task A_channel_authenticates_both_ends_each_key_hashing_to_the_id_it_was_reached_at()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var accepted = new TaskCompletionSource<SecureChannel>();
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);

        var ch = await relay.OpenAsync(app, host.Id);
        var other = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(host.Id, Wire.DeviceId(ch.PeerStatic!));
        Assert.Equal(app.Id, Wire.DeviceId(other.PeerStatic!));
        Assert.Equal(("host-a", "host"), (ch.PeerName, ch.PeerKind));
        Assert.Equal(("app-b", "app"), (other.PeerName, other.PeerKind));
        Assert.Equal(ch.HandshakeHash, other.HandshakeHash);
        Assert.True(ch.IsOpen && other.IsOpen);
    }

    // Round trips between the opener and the host until the first request is answered, from the
    // frames the relay forwarded: each run of frames one way is a flight, and two flights a round
    // trip. The relay's own admission (relay hello, proof) comes before and is not counted here.
    static int RoundTrips(IEnumerable<string> senders)
    {
        var flights = 0;
        string? last = null;
        foreach (var from in senders)
        {
            if (from != last) { flights++; }
            last = from;
        }
        return (flights + 1) / 2;
    }

    static KnownResponders ExpectIk(ChannelHub hub)
    {
        // These tests require IK, not the production five-second fallback deadline.
        hub.IkPatience = TimeSpan.FromSeconds(30);
        return hub.KnownPeers = new KnownResponders();
    }

    // #603: a client reconnecting (the PWA reopened, the app after sleep) opened every channel
    // with XX, then asked hello: two round trips before anything. To a host it has opened a
    // channel with before, IK carries the hello and its answer in one.
    [Fact]
    public async Task A_host_known_from_an_earlier_channel_is_opened_with_IK_and_answers_the_first_request_in_one_round_trip()
    {
        var senders = new ConcurrentQueue<string>();
        var (relay, host, app) = await PairAsync(o =>
        {
            var tap = o.Tap;
            o.Tap = (from, to, payload) => { tap?.Invoke(from, to, payload); senders.Enqueue(from); };
        });
        await using var _ = relay;
        host.Hub.EarlyOps = ["ping"];
        ExpectIk(app.Hub);

        async Task<(int RoundTrips, SecureChannel Channel)> FirstAnswerAsync()
        {
            senders.Clear();
            var ch = await relay.OpenAsync(app, host.Id, early: new EarlyRequest("ping"));
            var reply = await ch.RequestAsync("ping");
            Assert.True(reply.GetProperty("ok").GetBoolean(), reply.GetRawText());
            Assert.True(reply.GetProperty("result").GetProperty("at").GetInt64() > 0);
            // Shaped as any response is, answered in the handshake or not.
            Assert.Equal(1, reply.GetProperty("re").GetInt64());
            var trips = RoundTrips([.. senders]);
            await app.Hub.CloseAsync(ch);
            return (trips, ch);
        }

        var cold = await FirstAnswerAsync();
        var warm = await FirstAnswerAsync();

        Assert.IsType<XXHandshake>(cold.Channel.Handshake);
        Assert.Equal(2, cold.RoundTrips);
        Assert.IsType<IKHandshake>(warm.Channel.Handshake);
        Assert.Equal(1, warm.RoundTrips);
        Assert.Equal(host.Id, Wire.DeviceId(warm.Channel.PeerStatic!));
        Assert.Equal(("host-a", "host"), (warm.Channel.PeerName, warm.Channel.PeerKind));
    }

    [Fact]
    public async Task An_IK_only_test_waits_for_a_slow_early_answer_instead_of_falling_back_to_XX()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        host.Hub.EarlyOps = ["ping"];
        ExpectIk(app.Hub);
        await app.Hub.CloseAsync(await relay.OpenAsync(app, host.Id));
        host.Hub.Handler = async (ch, op, data) =>
        {
            if (!ch.IsOpen) { await Task.Delay(TimeSpan.FromSeconds(6)); }
            return await TestRelay.Demo(op, data);
        };

        var ch = await relay.OpenAsync(app, host.Id, early: new EarlyRequest("ping"));
        var reply = await ch.RequestAsync("ping");

        Assert.IsType<IKHandshake>(ch.Handshake);
        Assert.True(reply.GetProperty("ok").GetBoolean(), reply.GetRawText());
        Assert.True(reply.GetProperty("result").GetProperty("at").GetInt64() > 0);
    }

    [Fact]
    public async Task An_opener_whose_IK_goes_unanswered_opens_with_XX_instead_and_forgets_the_key()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        app.Hub.KnownPeers = new KnownResponders();
        app.Hub.IkPatience = TimeSpan.FromMilliseconds(500);
        await app.Hub.CloseAsync(await relay.OpenAsync(app, host.Id));
        Assert.NotNull(app.Hub.KnownPeers.Find(host.Id));
        // As an older host, put back: it ignores IK's first message.
        host.Hub.AcceptsIk = false;

        var ch = await relay.OpenAsync(app, host.Id, TimeSpan.FromSeconds(10));

        Assert.IsType<XXHandshake>(ch.Handshake);
        Assert.True((await ch.RequestAsync("ping")).GetProperty("ok").GetBoolean());
        Assert.Null(app.Hub.KnownPeers.Find(host.Id));
    }

    // IK's first message is encrypted only to the host's static key, and a relay can replay it:
    // what it asks is run from it only where the host said so (EarlyOps), whatever an opener claims.
    [Fact]
    public async Task A_first_request_the_host_does_not_take_early_is_run_only_once_the_channel_is_open()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        host.Hub.EarlyOps = ["ping"];
        var echoed = new ConcurrentQueue<bool>();
        host.Hub.Handler = (ch, op, data) =>
        {
            if (op == "echo") { echoed.Enqueue(ch.IsOpen); }
            return TestRelay.Demo(op, data);
        };
        var known = ExpectIk(app.Hub);
        await app.Hub.CloseAsync(await relay.OpenAsync(app, host.Id));
        known.Learn(host.Id, host.Key.Public, ["echo"]);

        var ch = await relay.OpenAsync(app, host.Id, early: new EarlyRequest("echo", new { text = "once" }));
        var reply = await ch.RequestAsync("echo", new { text = "once" });

        Assert.IsType<IKHandshake>(ch.Handshake);
        Assert.Equal("once", reply.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(new[] { true }, echoed);
    }

    [Fact]
    public async Task A_request_crosses_the_relay_end_to_end_and_the_relay_sees_and_logs_only_ciphertext()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        // Signed in through the device flow, so the relay has handled every credential there is.
        var account = await relay.SignInAsync(new GitHubUser(1, "octo"));
        var host = await relay.ConnectAsync(account.Token, "host-a", "host");
        var app = await relay.ConnectAsync(account.Token, "app-b", "app");
        await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        var ch = await relay.OpenAsync(app, host.Id);
        relay.Taps.Clear();
        var text = $"{Marker} café – 世界 ✓";

        var reply = await ch.RequestAsync("echo", new { text });

        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.Equal(text, reply.GetProperty("result").GetProperty("text").GetString());
        Assert.True(relay.Taps.Count >= 2, $"{relay.Taps.Count} frames tapped");
        var markerBytes = Encoding.UTF8.GetBytes(Marker);
        Assert.DoesNotContain(relay.Taps, p => p.AsSpan().IndexOf(markerBytes) >= 0);
        var logs = string.Join("\n", relay.Logs);
        Assert.DoesNotContain(Marker, logs);
        Assert.DoesNotContain(account.Token, logs);
        Assert.DoesNotContain("gho_", logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revalidation_waits_until_handshake_admission_has_finished(bool outbound)
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var admitting = new TaskCompletionSource<(SecureChannel Channel, bool HasStatic, bool IsOpen, int Checks)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        host.Hub.PeerAllowed = channel =>
        {
            if (Interlocked.Increment(ref checks) == 1)
            {
                var hasStatic = channel.PeerStatic is not null;
                var isOpen = channel.IsOpen;
                // Revalidate with admission on-stack, without blocking a worker needed to release it.
                host.Hub.RevalidatePeers();
                admitting.TrySetResult((channel, hasStatic, isOpen, Volatile.Read(ref checks)));
            }
            return true;
        };
        var opening = outbound
            ? relay.OpenAsync(host, app.Id, TimeSpan.FromSeconds(10))
            : relay.OpenAsync(app, host.Id, TimeSpan.FromSeconds(10));
        var admission = await admitting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(admission.HasStatic);
        Assert.False(admission.IsOpen);
        Assert.Equal(1, admission.Checks);
        await opening;
        await Wait.UntilAsync(() => admission.Channel.IsOpen, "handshake admission to finish");
        host.Hub.RevalidatePeers();
        Assert.Equal(2, Volatile.Read(ref checks));
    }

    [Fact]
    public async Task A_60000_byte_message_crosses_the_relay()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var ch = await relay.OpenAsync(app, host.Id);
        var big = new string('x', 60_000);

        var reply = await ch.RequestAsync("echo", new { big });

        Assert.Equal(big, reply.GetProperty("result").GetProperty("big").GetString());
    }

    [Fact]
    public async Task Progress_a_handler_gives_reaches_the_callers_listener_in_order_ahead_of_the_response_and_never_completes_the_call()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var go = new TaskCompletionSource();
        host.Hub.Handler = async (_, _, _) =>
        {
            var served = ServedRequest.Current!;
            served.Progress(new { stage = "received" });
            await go.Task;
            served.Progress(new { stage = "typed" });
            return new { done = true };
        };
        var ch = await relay.OpenAsync(app, host.Id);
        var heard = new List<string>();
        void Hear(JsonElement p) { lock (heard) { heard.Add(p.GetProperty("stage").GetString()!); } }

        var call = ch.RequestAsync("work", new { }, progress: Hear);
        // Without a listener, the same frames are passed over and the call waits for its response.
        var unheard = ch.RequestAsync("work", new { });
        await Wait.UntilAsync(() => { lock (heard) { return heard.Count == 1; } }, "the first progress frame");
        await Task.Delay(200);
        Assert.False(call.IsCompleted);
        Assert.False(unheard.IsCompleted);

        go.SetResult();
        Assert.True((await call).GetProperty("result").GetProperty("done").GetBoolean());
        Assert.True((await unheard).GetProperty("ok").GetBoolean());
        Assert.Equal(["received", "typed"], heard);
    }

    [Fact]
    public async Task A_progress_frame_that_comes_after_its_response_reaches_no_listener()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        host.Hub.Handler = (_, _, _) =>
        {
            var served = ServedRequest.Current!;
            var id = served.Id;
            served.Progress(new { stage = "received" });
            // A peer breaking the rule this host keeps: progress after the response, then an event
            // to say it has been sent.
            return Task.FromResult<object?>(new ChannelReply(new { done = true }, async c =>
            {
                await ((SecureChannel)c).SendJsonAsync(new { re = id, progress = new { stage = "late" } });
                await c.SendEventAsync("after");
            }));
        };
        var ch = await relay.OpenAsync(app, host.Id);
        var heard = new List<string>();

        var response = await ch.RequestAsync("work", new { }, progress: p => { lock (heard) { heard.Add(p.GetProperty("stage").GetString()!); } });
        var after = await ch.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(response.GetProperty("result").GetProperty("done").GetBoolean());
        Assert.Equal("after", after.Name);
        lock (heard) { Assert.Equal(["received"], heard); }
    }
    [Fact]
    public async Task Progress_given_once_the_response_is_on_its_way_is_dropped_so_nothing_follows_a_response()
    {
        var frames = new List<string>();
        var served = new ServedRequest(7, o => JsonSerializer.SerializeToUtf8Bytes(o), b =>
        {
            lock (frames) { frames.Add(Encoding.UTF8.GetString(b)); }
            return Task.CompletedTask;
        });
        var responded = new List<bool>();
        served.OnResponded(responded.Add);

        served.Progress(new { stage = "received" });
        await served.CloseAsync();
        served.Progress(new { stage = "typed" });
        served.Responded(true);
        served.Progress(new { stage = "typed" });

        Assert.Equal(["""{"re":7,"progress":{"stage":"received"}}"""], frames);
        Assert.Equal([true], responded);
    }

    [Fact]
    public async Task A_response_too_large_for_one_Noise_message_comes_back_as_an_error_and_the_channel_keeps_working()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        host.Hub.Handler = (_, op, data) => op == "huge" ? Task.FromResult<object?>(new { text = new string('y', 70_000) }) : TestRelay.Demo(op, data);
        var ch = await relay.OpenAsync(app, host.Id);

        var huge = await ch.RequestAsync("huge");
        var after = await ch.RequestAsync("echo", new { n = 1 });

        Assert.False(huge.GetProperty("ok").GetBoolean());
        Assert.StartsWith("response too large", huge.GetProperty("error").GetString());
        Assert.Equal(1, after.GetProperty("result").GetProperty("n").GetInt32());
        Assert.Null(host.Relay.CloseStatus);
        await Assert.ThrowsAsync<MessageTooLargeException>(() => ch.RequestAsync("echo", new { text = new string('z', 70_000) }));
        Assert.True(ch.IsOpen);
    }

    [Fact]
    public async Task A_relay_that_redirects_a_channel_to_another_device_is_detected()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var decoy = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "host-d", "host");
        await app.Relay.WaitForPeerAsync(p => p.Id == decoy.Id, TimeSpan.FromSeconds(10));
        string a = host.Id, b = app.Id, d = decoy.Id;
        // Frames from the app to host-a go to host-d instead, and host-d's answers are
        // relabelled as coming from host-a.
        relay.Route = (f, t) => f == b && t == a ? (b, d) : f == d && t == b ? (a, b) : null;

        // The prologue binds both routing ids, so the handshake fails authentication; a
        // relay that also forged the prologue would meet the key-to-id check instead.
        await Assert.ThrowsAnyAsync<CryptographicException>(() => relay.OpenAsync(app, a, TimeSpan.FromSeconds(10)));
    }

    // A valid first handshake message on a fresh channel, never followed up.
    static async Task<ulong> SendMsg1Async(Device from, string to)
    {
        var id = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
        var hs = new XXHandshake(true, from.Key, []);
        var header = new byte[Wire.ChannelHeader];
        header[0] = (byte)ChannelKind.Msg1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(1), id);
        await from.Relay.SendAsync(to, [.. header, .. hs.WriteMessage([])]);
        return id;
    }

    static async Task SendGarbageMsg3Async(Device from, string to, ulong id)
    {
        var header = new byte[Wire.ChannelHeader];
        header[0] = (byte)ChannelKind.Msg3;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(1), id);
        await from.Relay.SendAsync(to, [.. header, .. new byte[100]]);
    }

    // A raw device: no hub, just the Msg2 replies it is sent, by channel id.
    static async Task<(Device Device, System.Collections.Concurrent.ConcurrentBag<ulong> Msg2)> HalfOpenerAsync(ChannelTestRelay relay, Device target)
    {
        var k = P256KeyPair.Generate();
        var r = await RelayClient.ConnectAsync(relay.Url, relay.TokenFor(1, "octo"), k, "half-open", "test");
        var replies = new System.Collections.Concurrent.ConcurrentBag<ulong>();
        r.OnData = (_, payload) =>
        {
            if (payload[0] == (byte)ChannelKind.Msg2) { replies.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(1, 8))); }
            return Task.CompletedTask;
        };
        await r.WaitForPeerAsync(p => p.Id == target.Id, TimeSpan.FromSeconds(10));
        return (new Device(k, r, null!), replies);
    }

    [Fact]
    public async Task A_host_with_a_full_channel_table_ignores_further_handshakes()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "bounded-host", "host");
        host.Hub.MaxChannels = 4;
        var (attacker, msg2) = await HalfOpenerAsync(relay, host);
        await using var _ = attacker;
        var rejected = new TaskCompletionSource<Exception>();
        host.Hub.Rejected += (_, e) => rejected.TrySetResult(e);

        var ids = new List<ulong>();
        for (int i = 0; i < 10; i++) { ids.Add(await SendMsg1Async(attacker, host.Id)); }
        await Wait.UntilAsync(() => msg2.Count == 4, "four handshakes to be answered");
        // Frames from one sender are handled in order, so once this one has been, so have
        // all ten before it. It fails authentication and ends the first channel.
        await SendGarbageMsg3Async(attacker, host.Id, ids[0]);
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ids.Take(4).Order(), msg2.Order());
        Assert.Equal(3, host.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_host_lets_unfinished_handshakes_expire_to_make_room()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "bounded-host", "host");
        host.Hub.MaxChannels = 4;
        var (attacker, msg2) = await HalfOpenerAsync(relay, host);
        await using var _ = attacker;
        for (int i = 0; i < 4; i++) { await SendMsg1Async(attacker, host.Id); }
        await Wait.UntilAsync(() => msg2.Count == 4, "the table to fill");
        var filled = Environment.TickCount64;

        host.Hub.HandshakeTimeout = TimeSpan.FromMilliseconds(50);
        // The clock the hub reads ticks every 15.6 ms on Windows: wait for it, not a guess.
        await Wait.UntilAsync(() => Environment.TickCount64 - filled > 100, "the handshakes to be older than the timeout");
        // Expiry is checked when a handshake arrives, so this one makes room for itself.
        var late = await SendMsg1Async(attacker, host.Id);
        await Wait.UntilAsync(() => msg2.Contains(late), "the new handshake to be admitted");

        Assert.Equal(1, host.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_host_drops_a_peers_channels_when_the_peer_leaves_and_tells_whoever_is_waiting_on_them()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "host", "host");
        host.Hub.PresenceGrace = TimeSpan.Zero;
        var accepted = new TaskCompletionSource<SecureChannel>();
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var peer = await relay.ConnectAsync(token, "short-lived", "app");
        await peer.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        await relay.OpenAsync(peer, host.Id);
        var atHost = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var opened = Environment.TickCount64;
        // With no grace, a channel is still spared within the clock tick it was made in
        // (15.6 ms on Windows), so let one pass.
        await Wait.UntilAsync(() => Environment.TickCount64 - opened > 20, "the clock to move past the channel's creation");

        await peer.DisposeAsync();

        await atHost.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, host.Hub.ChannelCount);
        Assert.IsType<IOException>(atHost.CloseReason);
        await Assert.ThrowsAsync<IOException>(() => atHost.SendEventAsync("session.upsert", new { }));
    }

    [Fact]
    public async Task An_authenticated_but_malformed_frame_reaches_a_client_waiting_on_the_channel_as_a_lost_connection()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "host", "host");
        var never = new TaskCompletionSource<object?>();
        host.Hub.Handler = (_, _, _) => never.Task;
        var accepted = new TaskCompletionSource<SecureChannel>();
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var app = await relay.ConnectAsync(token, "app", "app");
        await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        await using var client = new RelayClientChannel(app.Hub, await relay.OpenAsync(app, host.Id));
        var atHost = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pending = client.RequestAsync("sessions.answer", new { }, TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => atHost.IsOpen, "the request to be on its way");

        // An event without seq: it decrypts, and the channel cannot take it in.
        await atHost.SendJsonAsync(new { ev = "session.upsert", data = new { } });

        var lost = await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<KeyNotFoundException>(lost.InnerException);
        Assert.False(client.IsOpen);
        never.TrySetResult(null);
    }

    [Fact]
    public async Task A_channel_whose_peer_leaves_within_the_presence_grace_still_ends_once_the_grace_has_passed()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "host", "host");
        host.Hub.PresenceGrace = TimeSpan.FromSeconds(1);
        var accepted = new TaskCompletionSource<SecureChannel>();
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var peer = await relay.ConnectAsync(token, "quick", "app");
        await peer.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        await relay.OpenAsync(peer, host.Id);
        var atHost = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Gone well inside the grace, and presence never changes again.
        await peer.DisposeAsync();
        await Wait.UntilAsync(() => host.Relay.Presence.All(p => p.Id != peer.Id), "presence to drop the peer");
        Assert.True(atHost.IsOpen);

        await atHost.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, host.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_channel_ends_when_the_relay_says_its_peer_cannot_be_reached()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "host", "host");
        // Presence alone would never end it: only the relay's undeliverable notice can.
        host.Hub.PresenceGrace = TimeSpan.FromHours(1);
        var accepted = new TaskCompletionSource<SecureChannel>();
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        var peer = await relay.ConnectAsync(token, "gone", "app");
        await peer.Relay.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        await relay.OpenAsync(peer, host.Id);
        var atHost = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await peer.DisposeAsync();
        await Wait.UntilAsync(() => host.Relay.Presence.All(p => p.Id != peer.Id), "presence to drop the peer");

        // The frame leaves (the host cannot know yet); the relay answers undeliverable.
        await atHost.SendEventAsync("session.upsert", new { });

        await atHost.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, host.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_channels_requests_fail_at_once_when_its_relay_connection_ends()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var never = new TaskCompletionSource<object?>();
        host.Hub.Handler = (_, _, _) => never.Task;
        var ch = await relay.OpenAsync(app, host.Id);
        var waiting = ch.RequestAsync("hang", timeout: TimeSpan.FromMinutes(5));

        await app.Relay.DisposeAsync();

        await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(ch.IsOpen);
        Assert.Equal(0, app.Hub.ChannelCount);
    }

    // #7826: a host whose own socket failed reconnects at once, and its new connection replaces the old in the relay's slot, so
    // it never leaves presence. The app's channel was with the old connection: ended, so a subscription is opened again, and a
    // new channel reaches the new connection.
    [Fact]
    public async Task A_peer_that_reconnects_into_its_own_slot_ends_the_channels_open_with_its_old_connection()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var ch = await relay.OpenAsync(app, host.Id);
        Assert.True((await ch.RequestAsync("ping")).GetProperty("ok").GetBoolean());
        var before = app.Relay.Presence.Single(p => p.Id == host.Id).Since;

        await using var again = await RelayClient.ConnectAsync(relay.Url, relay.TokenFor(1, "octo"), host.Key, "host-a", "host");
        var hub = new ChannelHub(again, host.Key, "host-a", "host") { Handler = (_, op, data) => TestRelay.Demo(op, data) };

        await ch.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("peer reconnected", ch.CloseReason?.Message);
        Assert.NotEqual(before, app.Relay.Presence.Single(p => p.Id == host.Id).Since);
        var fresh = await app.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
        Assert.True((await fresh.RequestAsync("ping")).GetProperty("ok").GetBoolean());
    }

    // #7826: an opening the old connection took (its handshake frames come from it, if at all) ends at the replacement too, so the
    // opener tries again now rather than at its timeout.
    [Fact]
    public async Task An_opening_in_its_handshake_with_the_old_connection_ends_when_the_peer_reconnects()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        using var hostKey = P256KeyPair.Generate();
        // Connected with no hub: it takes the first message and never answers it.
        var old = await RelayClient.ConnectAsync(relay.Url, token, hostKey, "host-a", "host");
        var app = await relay.ConnectAsync(token, "app-b", "app");
        await app.Relay.WaitForPeerAsync(p => p.Id == old.DeviceId, TimeSpan.FromSeconds(10));
        var opening = app.Hub.OpenAsync(old.DeviceId, TimeSpan.FromSeconds(60));
        await Wait.UntilAsync(() => old.QueuedFrames > 0, "the first handshake message to reach the old connection");

        await using var again = await RelayClient.ConnectAsync(relay.Url, token, hostKey, "host-a", "host");

        var ended = await Assert.ThrowsAnyAsync<Exception>(() => opening.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("peer reconnected", ended.ToString());
        await old.DisposeAsync();
    }

    // #7826: an opening an old connection sent, answered once a hub that never made it holds the connection (an old opening
    // that presence overtook, answered to the new connection): told Close, so the answering side ends the channel, not keeps it.
    [Fact]
    public async Task A_handshake_answer_for_a_channel_the_opener_never_made_is_closed_back_and_ends_there()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "host-a", "host");
        using var key = P256KeyPair.Generate();
        await using var raw = await RelayClient.ConnectAsync(relay.Url, token, key, "app-b", "app");
        await raw.WaitForPeerAsync(p => p.Id == host.Id, TimeSpan.FromSeconds(10));
        var header = new byte[Wire.ChannelHeader];
        header[0] = (byte)ChannelKind.Msg1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(1), 77);
        await raw.SendAsync(host.Id, [.. header, .. new XXHandshake(true, key, []).WriteMessage([])]);
        await Wait.UntilAsync(() => raw.QueuedFrames > 0, "the host's answer to wait at the connection");
        Assert.Equal(1, host.Hub.ChannelCount);

        _ = new ChannelHub(raw, key, "app-b", "app");

        await Wait.UntilAsync(() => host.Hub.ChannelCount == 0, "the host to end the channel it was told was never made");
    }

    // #7826: a frame on a channel the peer no longer holds is answered with Close, so a request on it fails now rather than at
    // its timeout (here five minutes), with no change in presence to say so.
    [Fact]
    public async Task A_frame_on_a_channel_the_peer_no_longer_holds_is_answered_with_close_and_fails_at_once()
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var ch = await relay.OpenAsync(app, host.Id);
        var atHost = relay.PeerEnd(app, ch)!;
        host.Hub.Forget(atHost, new IOException("dropped"));

        await Assert.ThrowsAsync<IOException>(() => ch.RequestAsync("ping", timeout: TimeSpan.FromMinutes(5)).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("peer closed the channel", ch.CloseReason?.Message);
        Assert.Equal(0, app.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_channel_opened_while_the_target_is_still_attaching_its_handler_is_not_lost()
    {
        await using var relay = await ChannelTestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        using var lateKey = P256KeyPair.Generate();
        // Connected, but with no hub yet: the window between ConnectAsync and attaching one.
        await using var late = await RelayClient.ConnectAsync(relay.Url, token, lateKey, "late-host", "host");
        var caller = await relay.ConnectAsync(token, "early-caller", "app");
        await caller.Relay.WaitForPeerAsync(p => p.Id == late.DeviceId, TimeSpan.FromSeconds(10));

        var open = relay.OpenAsync(caller, late.DeviceId, TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => late.QueuedFrames > 0, "the first handshake message to be queued");
        var responder = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Queued handshakes can run during construction, before an Accepted listener is attached.
        var lateHub = new ChannelHub(late, lateKey, "late-host", "host", ch =>
        {
            responder.TrySetResult(ch);
            return true;
        }) { Handler = (_, op, data) => TestRelay.Demo(op, data) };
        var ch = await open;
        await using var channel = new RelayClientChannel(caller.Hub, ch);
        var atHost = await responder.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var responderChannel = new RelayClientChannel(lateHub, atHost);
        var reply = await ch.RequestAsync("ping");

        Assert.True(reply.GetProperty("ok").GetBoolean());
        await responderChannel.DisposeAsync();
        await channel.DisposeAsync();
        Assert.Equal("closed", atHost.CloseReason?.Message);
        Assert.Equal(0, lateHub.ChannelCount);
    }

    [Fact]
    public async Task A_relay_that_sends_an_oversized_frame_ends_the_connection_cleanly_so_the_device_reconnects()
    {
        // A hostile relay: admits the device without checking anything, then sends one frame
        // over the size limit.
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        await using var hostile = b.Build();
        hostile.UseWebSockets();
        hostile.Map("/v1/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var hello = JsonDocument.Parse((await Wire.ReceiveAsync(ws, Wire.MaxControl, default))!.Value.Data).RootElement;
            using var eph = P256KeyPair.Generate();
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "challenge", eph = Wire.Hex(eph.Public), nonce = Wire.Hex(new byte[32]), account = "1" }), WebSocketMessageType.Text, true, default);
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
            var device = Wire.DeviceId(Wire.Unhex(hello.GetProperty("pub").GetString()!));
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "ready", device, account = "1", login = "x" }), WebSocketMessageType.Text, true, default);
            try
            {
                await ws.SendAsync(new byte[Wire.MaxFrame + 1], WebSocketMessageType.Binary, true, default);
                await Wire.ReceiveAsync(ws, Wire.MaxFrame, default);
            }
            catch (WebSocketException) { }
        });
        await hostile.StartAsync();
        await using var victim = await RelayClient.ConnectAsync(new Uri(hostile.Urls.First()), "t", P256KeyPair.Generate(), "victim", "host");

        // Ends normally: a fault here would have taken the host process down.
        await victim.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(victim.Completion.IsCompletedSuccessfully);
    }

    // #4134 (#2558): an action the host accepted (a Stop, a Restart, a Leave) runs whether or not its response reached the peer: here the channel is
    // closed before the response is sent, so the send fails, and the action still runs and the failure is logged. A follow-up that is not an
    // action (RunsIfUnsent left false) needs its response on the wire first and does not run.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_action_the_host_accepted_runs_though_its_response_could_not_be_sent_and_a_plain_follow_up_does_not(bool action)
    {
        var (relay, host, app) = await PairAsync();
        await using var _ = relay;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new List<string>();
        host.Hub.Log = m => { lock (log) { log.Add(m); } if (m.Contains("could not be sent", StringComparison.Ordinal)) { served.TrySetResult(); } };
        host.Hub.Handler = (c, _, _) =>
        {
            c.Fail(new IOException("the channel was closed before the response"));
            return Task.FromResult<object?>(new ChannelReply(new { stopping = true }, _ => { ran.TrySetResult(); return Task.CompletedTask; }, RunsIfUnsent: action));
        };
        var ch = await relay.OpenAsync(app, host.Id);
        try { await ch.RequestAsync("host.stop"); } catch (Exception) { }

        await served.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (action) { await ran.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        else { Assert.False(ran.Task.IsCompleted, "a follow-up ran for a response that was never sent"); }
        lock (log) { Assert.Contains(log, l => l.Contains(action ? "its action runs anyway" : "nothing follows it", StringComparison.Ordinal)); }
    }
}
