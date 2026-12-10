using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// #5897: own-account lookups (the read a host fleet launch makes first) between two hosts of one account, with a fake link.
public sealed partial class FleetFindTests
{
    const string AccountA = "acct-0000aaaa", AccountB = "acct-1111bbbb";

    async Task<string> Refusal(FleetList op, bool find) => (await Assert.ThrowsAsync<InvalidOperationException>(() => find
        ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
        : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { })))).Message;

    FleetList OwnAccount(LiteFleetRoster own) => new(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
    { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

    static void NamesBothRedacted(string message)
    {
        Assert.Contains("refused: notSameAccount:", message);
        Assert.Contains("account ...aaaa", message);
        Assert.Contains("account ...bbbb", message);
        Assert.DoesNotContain(AccountA, message);
        Assert.DoesNotContain(AccountB, message);
        Assert.Contains("agent-bridge sign-in", message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_same_account_relay_reconnect_during_lookup_reads_again_from_the_new_connection(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA) { Reading = () => { if (++reads == 1) { link.Connection = new(); } } };
        var op = OwnAccount(LiteRoster(frames, new LiteKill(root), link, () => AccountA));
        if (find) { Assert.Equal("found", (await Find(op, new { sessionId = Node })).GetProperty("result").GetString()); }
        else
        {
            var list = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { include = "content" })), Web);
            Assert.Equal("own-account", Assert.Single(list.GetProperty("sessions").EnumerateArray()).GetProperty("trust").GetString());
        }
        Assert.Equal(2, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_reconnect_that_lands_on_another_account_refuses_naming_both_accounts_and_reads_nothing_from_it(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA) { Reading = () => { reads++; link.Account = AccountB; link.Connection = new(); } };
        NamesBothRedacted(await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), link, () => AccountA)), find));
        Assert.Equal(1, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_retry_whose_identity_and_connection_both_moved_to_another_account_refuses_against_the_first_account(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var who = AccountA;
        var (armed, reads) = (false, 0);
        string? Identity()
        {
            var seen = who;
            if (armed) { armed = false; who = AccountB; link.Account = AccountB; link.Connection = new(); }
            return seen;
        }
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA) { Reading = () => { reads++; link.Connection = new(); armed = true; } };
        NamesBothRedacted(await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), link, Identity)), find));
        Assert.Equal(1, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_retry_whose_connection_moved_to_another_account_while_signed_in_to_the_first_refuses_naming_both(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA)
        {
            Reading = () => { if (++reads == 2) { link.Account = AccountB; } link.Connection = new(); },
        };
        var message = await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), link, () => AccountA)), find);
        NamesBothRedacted(message);
        Assert.DoesNotContain(LiteFleetRoster.NotConnected, message);
        Assert.Equal(2, reads);
    }

    [Theory, InlineData(AccountA), InlineData(AccountB), InlineData(null)]
    public async Task A_replacement_gap_retains_the_first_account_before_lookup_backoff(string? nextAccount)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        string? who = AccountA;
        var (connected, samples, reads, delays) = (true, 0, 0, 0);
        var link = new LiteLink { Account = AccountA };
        link.CheckingConnection = () => { connected = false; link.Connection = new(); link.CheckingConnection = null; };
        string? Identity()
        {
            var seen = who;
            if (++samples == 1) { who = nextAccount; }
            return seen;
        }
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), nextAccount ?? AccountA) { Reading = () => reads++ };
        var own = new LiteFleetRoster(() => connected ? link.Capture(frames) : null, new LiteKill(root), Identity, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LogLookup = _ => { }, LookupRetryDelay = (_, _) =>
            { delays++; connected = true; link.Account = nextAccount ?? AccountA; return Task.CompletedTask; },
        };
        if (nextAccount == AccountA)
        { Assert.Equal("found", (await Find(op, new { sessionId = Node })).GetProperty("result").GetString()); }
        else
        {
            var message = await Refusal(op, find: true);
            if (nextAccount is not null) { NamesBothRedacted(message); }
            else { Assert.Contains("refused: notSameAccount:", message); Assert.Contains("(not signed in)", message); }
        }
        Assert.Equal(nextAccount == AccountA ? 1 : 0, reads);
        Assert.Equal(nextAccount == AccountA ? 1 : 0, delays);
    }

    [Fact]
    public async Task An_initial_reconnect_gap_pins_the_signed_in_account_before_the_first_connection_arrives()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (who, reads, delays) = (AccountA, 0, 0);
        var connected = false;
        var link = new LiteLink { Account = AccountA };
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountB) { Reading = () => reads++ };
        var own = new LiteFleetRoster(() => connected ? link.Capture(frames) : null, new LiteKill(root), () => who, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LogLookup = _ => { }, LookupRetryDelay = (_, _) =>
            { delays++; who = link.Account = AccountB; connected = true; return Task.CompletedTask; },
        };
        NamesBothRedacted(await Refusal(op, find: true));
        Assert.Equal(1, delays);
        Assert.Equal(0, reads);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Signed_in_lookup_retries_initial_and_mid_backoff_reconnect_gaps(bool ioFirst)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (connected, reads, delays) = (ioFirst, 0, 0);
        var link = new LiteLink { Account = AccountA };
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA)
        { Reading = () => { if (++reads == 1 && ioFirst) { throw new IOException("blip"); } } };
        var own = new LiteFleetRoster(() => connected ? link.Capture(frames) : null, new LiteKill(root), () => AccountA, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LogLookup = _ => { }, LookupRetryDelay = (_, _) =>
            { delays++; connected = !ioFirst || delays > 1; return Task.CompletedTask; },
        };
        Assert.Equal("found", (await Find(op, new { sessionId = Node })).GetProperty("result").GetString());
        Assert.Equal(ioFirst ? 2 : 1, reads);
        Assert.Equal(ioFirst ? 2 : 1, delays);
    }

    [Theory, InlineData("sign-out"), InlineData("kill"), InlineData("unsupported"), InlineData("revoke")]
    public async Task Reconnect_backoff_does_not_retry_permanent_authority_or_capability_refusals(string fence)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (connected, reads, delays) = (false, 0, 0);
        string? who = AccountA;
        var mode = new LiteKill(root);
        var link = new LiteLink { Account = AccountA };
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA)
        { Reading = () => { reads++; throw new InvalidOperationException("refused: local fleet registry unavailable: unsupported"); } };
        var own = new LiteFleetRoster(() => connected ? link.Capture(frames) : null, mode, () => who, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LogLookup = _ => { }, LookupRetryDelay = (_, _) =>
            {
                delays++;
                if (fence == "sign-out") { who = null; }
                else if (fence == "kill") { mode.Kill(); }
                else if (fence == "revoke") { store.RevokeSession("sess-1", "test"); }
                else { connected = true; }
                return Task.CompletedTask;
            },
        };
        var message = await Refusal(op, find: true);
        Assert.Contains(fence switch
        {
            "sign-out" => "notSameAccount", "kill" => "off:",
            "revoke" => "credential is no longer live", _ => "unsupported",
        }, message);
        Assert.Equal(1, delays);
        Assert.Equal(fence == "unsupported" ? 1 : 0, reads);
    }

    [Fact]
    public async Task An_unsupported_registry_lookup_keeps_its_deployment_hint_without_retrying()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reader = new RelayFleetRoster();
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { AccountId = AccountA, RegistrySnapshot = null, RegistryStreamError = "unsupported" });
        var delays = 0;
        var op = new FleetList(store, reader, audit: new AgentAuditLog(root))
        {
            LogLookup = _ => { },
            LookupRetryDelay = (_, _) => { delays++; return Task.CompletedTask; },
        };
        var message = await Refusal(op, find: true);
        Assert.Equal(0, delays);
        Assert.Equal("refused: local fleet registry unavailable: unsupported: relay does not advertise registryStreamV1; "
            + "deploy a compatible relay before activating host fleet reads", message);
    }

    [Fact]
    public async Task A_lookup_retry_after_backoff_that_finds_another_account_refuses_naming_both()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var (who, reads) = (AccountA, 0);
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountB) { Reading = () => { if (++reads == 1) { throw new IOException("blip"); } } };
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: LiteRoster(frames, new LiteKill(root), link, () => who))
        { LogLookup = _ => { }, LookupRetryDelay = (_, _) => { who = link.Account = AccountB; link.Connection = new(); return Task.CompletedTask; } };
        var message = await Refusal(op, find: true);
        NamesBothRedacted(message);
        Assert.Contains("reconnected", message);
        Assert.Equal(1, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_sign_in_change_after_the_read_refuses_naming_both_before_the_registry_completion_guard(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var who = AccountA;
        var gate = new object();
        // Like the production registry snapshot: its own completion guard refuses a changed account before building, with no accounts named.
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA)
        {
            Completion = build => { lock (gate) { return who == AccountA ? build() : throw new InvalidOperationException("refused: the host account changed during lookup"); } },
        };
        var own = LiteRoster(frames, new LiteKill(root), new LiteLink { Account = AccountA }, () => who, gate);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: new AfterReadRoster(own, () => who = AccountB));
        NamesBothRedacted(await Refusal(op, find));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_host_signed_in_to_another_account_than_its_connection_refuses_naming_both_and_the_sign_in_fix(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA) { Reading = () => reads++ };
        NamesBothRedacted(await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), new LiteLink { Account = AccountA }, () => AccountB)), find));
        Assert.Equal(0, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_registry_answer_for_another_account_refuses_naming_both(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountB);
        NamesBothRedacted(await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), new LiteLink { Account = AccountA }, () => AccountA)), find));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_missing_account_claim_still_fails_closed_as_notSameAccount(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA) { Reading = () => reads++ };
        var message = await Refusal(OwnAccount(LiteRoster(frames, new LiteKill(root), new LiteLink { Account = AccountA }, () => null)), find);
        Assert.Contains("refused: notSameAccount:", message);
        Assert.Contains("(not signed in)", message);
        Assert.Equal(0, reads);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task No_relay_connection_exhausts_signed_in_lookup_retries_but_listing_still_reports_notConnected(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var message = await Refusal(OwnAccount(new LiteFleetRoster(() => null, new LiteKill(root), () => AccountA, new())), find);
        Assert.Contains(find ? "refused: lookupUnavailable" : "refused: notConnected:", message);
        Assert.DoesNotContain("notSameAccount", message);
        if (!find)
        {
            Assert.Contains("account ...aaaa", message);
            Assert.Contains("agent-bridge whoami", message);
        }
    }
}
