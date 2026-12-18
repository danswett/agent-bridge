using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// HOLD plan B1a: agent.mailbox.flag's receiver (docs/design/doorbell-mailbox-delivery.md, "The stuck flag across hosts").
public sealed class MailboxFlagReceiverTests
{
    const string S = "11111111-2222-4333-8444-555555555555", Chief = "66666666-7777-4888-8999-aaaaaaaaaaaa", Since = "2026-12-13T10:00:00+00:00";
    static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly LiteChannel Peer = new(AgentBridge.Transport.Wire.DeviceId(Key), "host", Key, "self", "account", true);
    static readonly string RoleId = RoleSeatId.For("chief");

    sealed class Seats : IRoleSeatClient
    {
        public int Reads; public SeatHolder Holder = new(null, RoleId, Chief, 3); public bool Throw; public TaskCompletionSource<SeatHolder>? Pending;
        public Task<SeatClaim> ClaimAsync(string r, string c, string s, string a, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> EndAsync(string r, string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatHolder> ReadAsync(string r, CancellationToken ct = default) { Reads++; return Throw ? throw new IOException() : Pending?.Task ?? Task.FromResult(Holder); }
    }

    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-14T10:00:00Z"));
    readonly Seats seats = new();
    readonly List<(string Chief, string Text)> offered = [];
    bool on = true, listedOk = true, liveOk = true, offerThrows;
    string? role = "chief";
    int listedReads;
    readonly MailboxFlagReceiver receiver;

    public MailboxFlagReceiverTests() => receiver = new(() => on, () => role, seats,
        (m, s, _) => { listedReads++; return Task.FromResult(m == Peer.PeerId && s == S && listedOk); }, c => liveOk,
        (c, t) => { if (offerThrows) { throw new InvalidOperationException(); } offered.Add((c, t)); }, clock);

    static string Body(string session = S, string reason = "\"reader-unproven\"", string held = "2", string since = "\"" + Since + "\"",
        string epoch = "3", string extra = "", string v = "1") =>
        $"{{\"v\":{v},\"session\":\"{session}\",\"reason\":{reason},\"held\":{held},\"since\":{since},\"chief\":\"{Chief}\",\"roleId\":\"{RoleId}\",\"epoch\":{epoch}{extra}}}";

    async Task<string> Send(string body, LiteChannel? from = null)
    {
        var answer = JsonSerializer.SerializeToElement(await receiver.ReceiveAsync(from ?? Peer, JsonDocument.Parse(body).RootElement, default));
        Assert.Equal(answer.GetProperty("code").GetString() == "applied", answer.GetProperty("applied").GetBoolean());
        return answer.GetProperty("code").GetString()!;
    }

    [Fact]
    public async Task A_checked_flag_is_offered_to_the_Chief_naming_the_sending_machine_id()
    {
        Assert.Equal("applied", await Send(Body()));
        var (chief, text) = Assert.Single(offered);
        Assert.Equal(Chief, chief);
        Assert.Equal($"agent-bridge-host: mailbox stuck: session {S} on host {Peer.PeerId} reason reader-unproven, 2 held since 2026-12-13T10:00:00.0000000+00:00. " +
            "Nothing is typed; it is probed again every 10 minutes.", text);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task Not_an_object_or_missing_fields_is_malformed(string body) => Assert.Equal("malformed", await Send(body));

    public static TheoryData<string> Bad => [
        Body(extra: ",\"name\":\"host-b\""), Body(extra: ",\"v\":1"), Body(v: "2"), Body(session: "abc"), Body(reason: "\"other\""), Body(reason: "1"),
        Body(held: "0"), Body(held: "10001"), Body(held: "\"2\""), Body(epoch: "0"), Body(since: "\"2026-12-13T02:00:00-08:00\""),
        Body(since: "\"2026-12-14T10:06:00+00:00\""), Body(since: "\"yesterday\""), Body().Replace("\"roleId\"", "\"RoleId\""),
        Body().Replace(RoleId, "chief"), Body().Replace(Chief, "host-b")];

    [Theory]
    [MemberData(nameof(Bad))]
    public async Task Anything_but_exactly_the_v1_fields_is_malformed_before_any_read(string body)
    {
        Assert.Equal("malformed", await Send(body));
        Assert.Equal((0, 0), (seats.Reads, listedReads));
        Assert.Empty(offered);
    }

    [Fact]
    public async Task An_old_since_is_a_long_hold_and_still_applies() =>
        Assert.Equal("applied", await Send(Body(since: "\"2026-01-01T00:00:00+00:00\"")));

    [Fact]
    public async Task Off_and_untrusted_are_refused_first()
    {
        Assert.Equal("untrusted", await Send(Body(), Peer with { InPresence = false }));
        Assert.Equal("untrusted", await Send(Body(), Peer with { PeerKind = "device" }));
        on = false;
        Assert.Equal("off", await Send(Body()));
        Assert.Equal((0, 0), (seats.Reads, listedReads));
    }

    [Fact]
    public async Task Caps_hold_before_any_read_and_the_pair_is_admitted_again_after_FlagEvery()
    {
        listedOk = false;
        Assert.Equal("not-yours", await Send(Body()));
        Assert.Equal("limited", await Send(Body()));
        Assert.Equal((0, 1), (seats.Reads, listedReads));
        clock.Advance(DeliveryLaneScheduler.FlagEvery);
        listedOk = true;
        Assert.Equal("applied", await Send(Body()));
    }

    [Fact]
    public async Task One_machine_is_capped_per_hour_across_sessions()
    {
        for (var i = 0; i < MailboxFlagReceiver.PerMachinePerHour; i++)
        {
            Assert.Equal("not-yours", await Send(Body(session: $"11111111-2222-4333-8444-{i:000000000000}")));
        }
        Assert.Equal("limited", await Send(Body(session: "11111111-2222-4333-8444-999999999999")));
        Assert.Equal(MailboxFlagReceiver.PerMachinePerHour, listedReads);
    }

    [Fact]
    public async Task A_host_whose_Chief_role_differs_or_is_unset_is_not_the_chief()
    {
        role = "quality";
        Assert.Equal("not-chief", await Send(Body()));
        role = null;
        clock.Advance(DeliveryLaneScheduler.FlagEvery);
        Assert.Equal("not-chief", await Send(Body()));
        Assert.Equal((0, 0), (seats.Reads, listedReads));
    }

    [Theory]
    [InlineData("other")]
    [InlineData("epoch")]
    [InlineData("dead")]
    public async Task A_Chief_that_moved_seat_or_ended_is_not_the_holder(string how)
    {
        if (how == "other") { seats.Holder = seats.Holder with { HolderSessionId = S }; }
        if (how == "epoch") { seats.Holder = seats.Holder with { Epoch = 4 }; }
        liveOk = how != "dead";
        Assert.Equal("not-holder", await Send(Body()));
        Assert.Empty(offered);
    }

    [Fact]
    public async Task Seat_errors_registry_failures_and_a_failed_offer_are_unavailable()
    {
        seats.Holder = seats.Holder with { Error = "unreachable" };
        Assert.Equal("unavailable", await Send(Body()));
        seats.Holder = seats.Holder with { Error = null };
        seats.Throw = true;
        clock.Advance(DeliveryLaneScheduler.FlagEvery);
        Assert.Equal("unavailable", await Send(Body()));
        seats.Throw = false;
        offerThrows = true;
        clock.Advance(DeliveryLaneScheduler.FlagEvery);
        Assert.Equal("unavailable", await Send(Body()));
    }

    [Fact]
    public async Task An_undecodable_name_or_value_is_malformed_not_a_fault()
    {
        Assert.Equal("malformed", await Send("{\"\\uD800\":1}"));
        Assert.Equal("malformed", await Send(Body(reason: "\"\\uD800\"")));
        Assert.Equal("malformed", await Send(Body(since: "\"\\uD800\"")));
        Assert.Equal((0, 0), (seats.Reads, listedReads));
    }

    [Fact]
    public async Task An_off_that_lands_during_the_seat_read_wins()
    {
        seats.Pending = new();
        var answer = Send(Body());
        on = false;
        seats.Pending.SetResult(seats.Holder);
        Assert.Equal("off", await answer);
        Assert.Empty(offered);
    }

    [Fact]
    public async Task Machine_ids_are_tracked_up_to_a_bound_and_new_ones_wait_until_one_ages_out()
    {
        static LiteChannel Machine(int i) { var key = Enumerable.Range(i, 32).Select(b => (byte)b).ToArray(); return Peer with { PeerId = AgentBridge.Transport.Wire.DeviceId(key), PeerStatic = key }; }
        for (var i = 0; i < MailboxFlagReceiver.MaxMachines; i++) { Assert.Equal("not-yours", await Send(Body(), Machine(i + 2))); }
        Assert.Equal("limited", await Send(Body(), Machine(200)));
        Assert.Equal("not-yours", await Send(Body(session: "11111111-2222-4333-8444-000000000001"), Machine(2)));
        Assert.Equal(MailboxFlagReceiver.MaxMachines + 1, listedReads);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("not-yours", await Send(Body(), Machine(200)));
    }
}