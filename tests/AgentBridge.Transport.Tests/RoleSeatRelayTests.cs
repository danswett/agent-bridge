using System.Reflection;
using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentBridge.Transport.Tests;

// roleSeatsV1 on the relay socket (#5764 step 2): off unless configured, then advertised and served through the durable seat
// store, with a host acting only for a session its own held registry record carries.
public sealed class RoleSeatRelayTests
{
    const string Seat = "11111111-1111-4111-8111-111111111111";
    const string Hosted = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Other = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    static readonly MethodInfo Send = typeof(RelayClient).GetMethod("SendTextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    static async Task<JsonElement> SeatAsync(RelayClient client, object message, string type = "seat-result")
    {
        var id = JsonSerializer.SerializeToElement(message).GetProperty("id").GetInt64();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(JsonElement f)
        {
            if (f.TryGetProperty("t", out var t) && t.GetString() == type && f.GetProperty("id").GetInt64() == id) { reply.TrySetResult(f); }
        }
        client.Unhandled += On;
        try
        {
            await (Task)Send.Invoke(client, [message, CancellationToken.None, null])!;
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { client.Unhandled -= On; }
    }

    static string? Error(JsonElement reply) => reply.GetProperty("error").GetString();

    static Task<TestRelay> Start(bool seats, RoleSeatTestTable? table = null) => TestRelay.StartAsync(o =>
    {
        o.TokenKey = Convert.ToBase64String(new byte[32]);
        if (seats) { o.RoleSeats.Enabled = true; o.RoleSeats.Table = table ?? new RoleSeatTestTable(); }
    });

    static Task Append(Device from, string entry) => from.Relay.SendRawAsync(System.Text.Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { t = "roster-append", id = 1, entries = new[] { entry } })), System.Net.WebSockets.WebSocketMessageType.Text);

    static async Task<int> HolderEpochAsync(Device reader) =>
        (await SeatAsync(reader.Relay, new { t = "seat-read", id = 9, roleId = Seat })).GetProperty("seat").GetProperty("holderEpoch").GetInt32();

    // A rostered phone G and host H; the phone opens the seat and the host claims it for a session its record carries.
    static async Task<(World W, Device Phone, Device Host)> ClaimedAsync(TestRelay relay, bool enforce)
    {
        var w = new World { AccountId = "1" };
        w.Genesis();
        w.Add("addH", "G", "H", "G", kind: "host");
        await relay.App.Services.GetRequiredService<DeviceRoster>().AppendAsync("1", [w.Entry("G").Canonical(), w.Entry("addH").Canonical()]);
        var token = relay.TokenFor(1, "octo");
        var phone = await relay.ConnectAsync(token, "phone-g", "phone", KeyOf("G"));
        if (enforce) { Assert.True(await phone.Relay.EnforceRosterAsync()); }
        var host = await relay.ConnectAsync(token, "host-h", "host", KeyOf("H"));
        Assert.Null(Error(await SeatAsync(phone.Relay, new { t = "seat-open", id = 1, roleId = Seat, roleClass = "builder" })));
        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Hosted, name = "lane", state = "idle", since = now } },
        }));
        Assert.Null(Error(await SeatAsync(host.Relay, new { t = "seat-claim", id = 2, roleId = Seat, epoch = 0, holderSessionId = Hosted, activationId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc" })));
        return (w, phone, host);
    }

    // A revocation that fails is retried by the next persisted append, even a duplicate of the removal.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_failed_seat_revocation_is_reconciled_by_the_next_append()
    {
        var table = new RoleSeatTestTable();
        await using var relay = await Start(seats: true, table);
        var (w, phone, host) = await ClaimedAsync(relay, enforce: true);
        var failed = 0;
        table.BeforeSubmit = () => Interlocked.CompareExchange(ref failed, 1, 0) == 0 ? throw new TimeoutException() : Task.CompletedTask;
        w.Remove("rmH", "G", "addH", "addH");
        await Append(phone, w.Entry("rmH").Canonical());
        await host.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Volatile.Read(ref failed) == 1, "the failed revocation");
        Assert.Equal(1, await HolderEpochAsync(phone));
        await Append(phone, w.Entry("rmH").Canonical());
        await Wait.UntilAsync(() => HolderEpochAsync(phone).GetAwaiter().GetResult() == 2, "the reconciled revocation");
    }

    // A host removed while the account was still in observe loses its seat when enforce begins.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Entering_enforce_vacates_seats_of_hosts_already_removed()
    {
        await using var relay = await Start(seats: true);
        var (w, phone, _) = await ClaimedAsync(relay, enforce: false);
        w.Remove("rmH", "G", "addH", "addH");
        await relay.App.Services.GetRequiredService<DeviceRoster>().AppendAsync("1", [w.Entry("rmH").Canonical()]);
        Assert.Equal(1, await HolderEpochAsync(phone));
        Assert.True(await phone.Relay.EnforceRosterAsync());
        await Wait.UntilAsync(() => HolderEpochAsync(phone).GetAwaiter().GetResult() == 2, "the revocation when enforce begins");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Seats_are_off_and_unadvertised_unless_configured()
    {
        await using var relay = await Start(seats: false);
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        Assert.DoesNotContain(RoleSeatIngress.RelayCapability, host.Relay.Capabilities);
    }

    // roleSendV1 needs both seats and messages: a sender may name a role only to a relay that admits it.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Role_send_is_advertised_only_with_seats_and_messages(bool seats, bool messages, bool advertised)
    {
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            if (seats) { o.RoleSeats.Enabled = true; o.RoleSeats.Table = new RoleSeatTestTable(); }
            if (messages) { o.Messages.Enabled = true; o.Messages.Store = new MemoryRosterStore(); MessagePolicy.Set(o.Messages); }
        });
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        Assert.Equal(advertised, host.Relay.Capabilities.Contains(RelayMessageIngress.RoleSendCapability));
    }

    [Fact]
    public void Enabled_seats_need_a_token_key_and_a_table()
    {
        var keyless = Assert.Throws<InvalidOperationException>(() => new RoleSeatBackend(new RelayOptions { RoleSeats = { Enabled = true, Table = new RoleSeatTestTable() } }));
        Assert.Contains("TokenKey", keyless.Message);
        var tableless = Assert.Throws<InvalidOperationException>(() => new RoleSeatBackend(new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), RoleSeats = { Enabled = true } }));
        Assert.Contains("TableEndpoint", tableless.Message);
        Assert.Null(new RoleSeatBackend(new RelayOptions()).Store);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_person_opens_and_a_host_claims_for_a_session_its_own_record_carries()
    {
        await using var relay = await Start(seats: true);
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await using var phone = await relay.ConnectAsync(token, "phone", "pwa");
        Assert.Contains(RoleSeatIngress.RelayCapability, host.Relay.Capabilities);
        Assert.Null(Error(await SeatAsync(phone.Relay, new { t = "seat-open", id = 1, roleId = Seat, roleClass = "builder" })));

        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Hosted, name = "lane", state = "idle", since = now } },
        }));
        object Claim(int id, string session) => new { t = "seat-claim", id, roleId = Seat, epoch = 0, holderSessionId = session, activationId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc" };
        Assert.Equal("not-allowed", Error(await SeatAsync(host.Relay, Claim(2, Other))));
        Assert.Equal("not-allowed", Error(await SeatAsync(phone.Relay, Claim(3, Hosted))));
        Assert.Null(Error(await SeatAsync(host.Relay, Claim(4, Hosted))));

        var read = await SeatAsync(phone.Relay, new { t = "seat-read", id = 5, roleId = Seat });
        var seat = read.GetProperty("seat");
        Assert.Equal(("active", 1), (seat.GetProperty("binding").GetProperty("state").GetString(), seat.GetProperty("holderEpoch").GetInt32()));
        Assert.DoesNotContain(host.Id, read.GetRawText());
    }

    // #9925: the launch index has its own per-socket cap. With two index reads held in flight a third is refused at once,
    // while a seat renewal on the same socket still commits.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Launch_index_requests_have_their_own_cap_and_never_crowd_out_a_seat_renewal()
    {
        var table = new RoleSeatTestTable();
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.RoleSeats.Enabled = true; o.RoleSeats.Table = table; o.RoleSeats.LaunchIndex = true;
        });
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await using var phone = await relay.ConnectAsync(token, "phone", "pwa");
        Assert.Contains(LaunchIndexIngress.RelayCapability, host.Relay.Capabilities);
        Assert.Null(Error(await SeatAsync(phone.Relay, new { t = "seat-open", id = 1, roleId = Seat, roleClass = "builder" })));
        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Hosted, name = "lane", state = "idle", since = now } },
        }));
        const string Activation = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        Assert.Null(Error(await SeatAsync(host.Relay, new { t = "seat-claim", id = 2, roleId = Seat, epoch = 0, holderSessionId = Hosted, activationId = Activation })));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        table.BeforePrefixQuery = async prefix =>
        {
            if (prefix != "L~") { return; }
            Interlocked.Increment(ref held);
            await gate.Task;
        };
        Task<JsonElement> Index(int id) => SeatAsync(host.Relay, new { t = "launch-index-get", id, machine = "0123456789abcdef0123456789abcdef",
            requestId = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", principal = "agent:builder-1" }, "launch-index-result");
        var first = Index(10);
        var second = Index(11);
        await Wait.UntilAsync(() => Volatile.Read(ref held) == 2, "two launch-index reads held in flight");

        Assert.Equal("unavailable", Error(await Index(12)));
        Assert.Null(Error(await SeatAsync(host.Relay, new { t = "seat-renew", id = 13, roleId = Seat, epoch = 1, holderSessionId = Hosted, activationId = Activation })));

        gate.SetResult();
        Assert.Equal((null, null), (Error(await first), Error(await second)));
    }

    // A connecting device whose key is the roster fixture's own (as RosterEnforceTests).
    static P256KeyPair KeyOf(string device)
    {
        var k = World.Keys(device).Dh;
        var d = k.D.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (d.Length < 32) { d = [.. new byte[32 - d.Length], .. d]; }
        return P256KeyPair.FromParameters(d, k.Public[1..33], k.Public[33..65]);
    }

    // In enforce, a host's key naming a person kind is refused person operations; and removing a host from the device roster,
    // even while it is disconnected, takes its seats out of routing at once (pending until the lease expires) and advances F ("Host revoked") rather than leaving the binding
    // to lapse (the test table's store clock is fixed, so only the revocation can vacate it here).
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_cannot_act_as_a_person_and_its_removal_unroutes_its_seats_at_once()
    {
        var w = new World { AccountId = "1" };
        w.Genesis();
        w.Add("addH", "G", "H", "G", kind: "host");
        await using var relay = await Start(seats: true);
        var roster = relay.App.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync("1", [w.Entry("G").Canonical(), w.Entry("addH").Canonical()]);
        var token = relay.TokenFor(1, "octo");
        await using var phone = await relay.ConnectAsync(token, "phone-g", "phone", KeyOf("G"));
        Assert.True(await phone.Relay.EnforceRosterAsync());
        await using var host = await relay.ConnectAsync(token, "host-h", "host", KeyOf("H"));
        Assert.Null(Error(await SeatAsync(phone.Relay, new { t = "seat-open", id = 1, roleId = Seat, roleClass = "builder" })));
        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Hosted, name = "lane", state = "idle", since = now } },
        }));
        Assert.Null(Error(await SeatAsync(host.Relay, new { t = "seat-claim", id = 2, roleId = Seat, epoch = 0, holderSessionId = Hosted, activationId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc" })));

        // The host's own key, naming a person kind, replaces its socket and is refused a person operation.
        await using (var spoof = await relay.ConnectAsync(token, "host-h", "pwa", KeyOf("H")))
        {
            Assert.Equal("not-allowed", Error(await SeatAsync(spoof.Relay, new { t = "seat-unkill", id = 6 })));
        }
        await host.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        w.Remove("rmH", "G", "addH", "addH");
        await phone.Relay.SendRawAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "roster-append", id = 1, entries = new[] { w.Entry("rmH").Canonical() } })),
            System.Net.WebSockets.WebSocketMessageType.Text);
        JsonElement seat = default;
        await Wait.UntilAsync(() => (seat = SeatAsync(phone.Relay, new { t = "seat-read", id = 3, roleId = Seat }).GetAwaiter().GetResult().GetProperty("seat"))
            .GetProperty("holderEpoch").GetInt32() == 2, "the revocation's epoch advance");
        Assert.Equal("quiescing", seat.GetProperty("binding").GetProperty("state").GetString());
    }
}