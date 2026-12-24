using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// HOLD plan B1b: the stuck flag's sender (docs/design/doorbell-mailbox-delivery.md, "The stuck flag across hosts").
public sealed class MailboxFlagSenderTests
{
    const string S = "11111111-2222-4333-8444-555555555555", Chief = "66666666-7777-4888-8999-aaaaaaaaaaaa";
    static readonly MailboxStuck Hold = new("reader-unproven", 2, new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.FromHours(-8)));

    sealed class Seats : IRoleSeatClient
    {
        public int Reads; public SeatHolder Holder = new(null, RoleSeatId.For("chief"), Chief, 3); public bool Throw;
        public Task<SeatClaim> ClaimAsync(string r, string c, string s, string a, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> EndAsync(string r, string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatHolder> ReadAsync(string r, CancellationToken ct = default) { Reads++; return Throw ? throw new IOException() : Task.FromResult(Holder); }
    }

    sealed class Link : IFleetLaunchLink
    {
        public readonly List<(string Peer, string Account, string Op, string Data)> Sent = [];
        public string Answer = """{"applied":true,"code":"applied"}"""; public bool Throw;
        public Func<CancellationToken, Task<JsonElement>>? Respond;
        public string Self => "host-a";
        public string Account => "account";
        public IReadOnlyList<AgentBridge.Transport.PresenceEntry> Presence => [];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Sent.Add((peerId, account, op, request.GetRawText()));
            return Throw ? throw new IOException() : Respond?.Invoke(ct) ?? Task.FromResult(JsonDocument.Parse(Answer).RootElement);
        }
    }

    sealed class Roster(params FleetMachine[] machines) : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>(machines);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot("account", machines));
    }

    readonly Seats seats = new();
    readonly Link link = new();
    readonly List<(string Chief, string Text)> offered = [];
    readonly List<string> logged = [];
    bool on = true, live = true;
    string? role = "chief", host = "host-b";

    // The registry as fleet.find reads it: the Chief's one live row on `at`, its host present (online) or not.
    static Roster Registry(string at, bool online) => new(new FleetMachine(at, online,
        [new FleetSession("agent_bridge_6666666677774888", "chief", "idle", Hold.Since, SessionId: Chief)], HasRegistryRecord: true) { MessagingTrust = LiteFleetRoster.Trust });

    Action<string, string>? offer;

    async Task<string> Flag(IScopedFleetRoster? registry = null, CancellationToken ct = default)
    {
        Func<string, CancellationToken, Task<string?>> hostOf = registry is null ? (_, _) => Task.FromResult(host) : (id, ct) => FleetList.HostOfAsync(registry, id, null, ct);
        await new MailboxFlagSender(() => on, () => role, seats, hostOf, link, offer ?? ((c, t) => offered.Add((c, t))), c => live && c == Chief, logged.Add)
        { WatchEvery = TimeSpan.FromMilliseconds(10) }.FlagAsync(S, Hold, ct).WaitAsync(TimeSpan.FromSeconds(10));
        var line = Assert.Single(logged);
        Assert.EndsWith($" session={S}", line);
        return line["mailbox stuck: ".Length..^$" session={S}".Length];
    }

    [Fact]
    public async Task Nothing_is_read_or_sent_while_the_switch_is_off_or_with_no_chief_role()
    {
        on = false;
        Assert.Equal("flag to the Chief not offered (off)", await Flag());
        (on, role) = (true, null); logged.Clear();
        Assert.Equal("flag to the Chief not offered (no-chief-role)", await Flag());
        Assert.Equal(0, seats.Reads);
        Assert.Empty(link.Sent); Assert.Empty(offered);
    }

    [Theory]
    [InlineData("no-holder", "no-holder")]
    [InlineData("seat-error", "unavailable")]
    [InlineData("seat-throws", "unavailable")]
    [InlineData("no-host", "not-present")]
    [InlineData("host-absent", "not-present")]
    [InlineData("local-not-live", "not-present")]
    public async Task A_flag_with_no_reachable_holder_is_logged_not_offered(string why, string code)
    {
        IScopedFleetRoster? registry = null;
        switch (why)
        {
            case "no-holder": seats.Holder = seats.Holder with { HolderSessionId = null, Epoch = 0 }; break;
            case "seat-error": seats.Holder = seats.Holder with { Error = "unavailable" }; break;
            case "seat-throws": seats.Throw = true; break;
            case "no-host": host = null; break;
            case "host-absent": registry = Registry("host-b", online: false); break;
            default: host = "host-a"; live = false; break;
        }
        Assert.Equal($"flag to the Chief not offered ({code})", await Flag(registry));
        Assert.Empty(link.Sent); Assert.Empty(offered);
    }

    // A person-started Chief that claimed its seat is found by the seat and the registry, never by who launched it.
    [Fact]
    public async Task A_holder_on_this_host_found_by_its_claimed_seat_gets_the_local_item()
    {
        Assert.Equal("flag offered to the Chief here", await Flag(Registry("host-a", online: true)));
        Assert.Equal((Chief, DeliveryLaneScheduler.StuckText(S, Hold.Reason, Hold.Held, Hold.Since)), Assert.Single(offered));
        Assert.Empty(link.Sent);
    }

    [Fact]
    public async Task A_holder_elsewhere_gets_agent_mailbox_flag_on_its_registry_host()
    {
        Assert.Equal("flag offered to the Chief on host host-b", await Flag(Registry("host-b", online: true)));
        var (peer, account, op, data) = Assert.Single(link.Sent);
        Assert.Equal(("host-b", "account", "agent.mailbox.flag"), (peer, account, op));
        Assert.Equal($$"""{"v":1,"session":"{{S}}","reason":"reader-unproven","held":2,"since":"2026-12-13T10:00:00+00:00","chief":"{{Chief}}","roleId":"{{RoleSeatId.For("chief")}}","epoch":3}""", data);
        Assert.Empty(offered);
    }

    [Theory]
    [InlineData("""{"applied":false,"code":"not-holder"}""", "flag to the Chief refused (not-holder)")]
    [InlineData(null, "flag to the Chief failed (IOException)")]
    [InlineData("""{"applied":false,"code":"applied"}""", "flag to the Chief refused (unreadable)")]
    [InlineData("""{"code":"applied"}""", "flag to the Chief refused (unreadable)")]
    public async Task A_refused_or_failed_peer_send_is_logged_with_its_code(string? answer, string expected)
    {
        if (answer is null) { link.Throw = true; } else { link.Answer = answer; }
        Assert.Equal(expected, await Flag());
        Assert.Single(link.Sent);
    }

    // #7438 review (HtC): the link's open ignores the token, so the try's own limit bounds the wait.
    [Fact]
    public async Task A_peer_that_never_answers_ends_at_the_limit_not_after_it()
    {
        link.Respond = _ => new TaskCompletionSource<JsonElement>().Task;
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.Equal("flag to the Chief failed (TaskCanceledException)", await Flag(ct: limit.Token));
    }

    // #7438 review (Htt): a switch turned off while the peer handshake is under way cancels the send, as a launch's watch does.
    [Fact]
    public async Task A_switch_turned_off_during_the_handshake_cancels_the_send()
    {
        var sent = false;
        link.Respond = async ct => { on = false; await Task.Delay(TimeSpan.FromSeconds(5), ct); sent = true; return default; };
        Assert.Equal("flag to the Chief cancelled (off)", await Flag());
        Assert.False(sent);
    }

    // #7438 review (HgF): a local lane's refusal is logged by its code, not as a bare InvalidOperationException.
    [Fact]
    public async Task A_local_lane_refusal_is_logged_with_its_code()
    {
        host = "host-a";
        offer = (_, _) => throw new MailboxFlagRefusedException("targetEnded");
        Assert.Equal("flag to the Chief refused (targetEnded)", await Flag());
        Assert.Empty(link.Sent);
    }
}
