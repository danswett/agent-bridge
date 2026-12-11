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
    { LookupRetryDelay = (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, LogLookup = _ => { } };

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

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_lookup_retry_after_backoff_that_finds_another_account_refuses_naming_both(bool initiallyDisconnected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var (who, reads) = (AccountA, 0);
        var connected = !initiallyDisconnected;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountB) { Reading = () => { if (++reads == 1) { throw new IOException("blip"); } } };
        var own = new LiteFleetRoster(() => connected ? link.Capture(frames) : null, new LiteKill(root), () => who, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        { LogLookup = _ => { }, LookupRetryDelay = (_, _) => { connected = true; who = link.Account = AccountB; link.Connection = new(); return Task.CompletedTask; } };
        var message = await Refusal(op, find: true);
        NamesBothRedacted(message);
        Assert.Contains("reconnected", message);
        Assert.Equal(initiallyDisconnected ? 0 : 1, reads);
    }

    [Theory, InlineData("initial"), InlineData("io-retry"), InlineData("replacement"), InlineData("last-attempt")]
    public async Task A_signed_in_connection_gap_recovers_at_each_read_boundary(string gapAt)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink { Account = AccountA };
        var afterIo = gapAt == "io-retry";
        var (gap, captures, reads) = (gapAt is "initial" or "last-attempt", 0, 0);
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), AccountA)
        {
            Reading = () =>
            {
                if (++reads == 1 && afterIo) { throw new IOException("blip"); }
                if (gapAt == "replacement" && reads <= 2) { link.Connection = new(); gap = reads == 2; }
            },
        };
        var own = new LiteFleetRoster(() => { captures++; return gap ? null : link.Capture(frames); }, new LiteKill(root), () => AccountA, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LogLookup = lines.Add,
            LookupRetryDelay = (delay, ct) => { ct.ThrowIfCancellationRequested(); delays.Add(delay); gap = gapAt == "last-attempt" ? delays.Count < 3 : afterIo && delays.Count == 1; return Task.CompletedTask; },
        };
        Assert.Equal("found", (await Find(op, new { sessionId = Node })).GetProperty("result").GetString());
        Assert.Equal(gapAt is "replacement" or "last-attempt" ? 4 : afterIo ? 3 : 2, captures);
        Assert.Equal(gapAt == "replacement" ? 3 : afterIo ? 2 : 1, reads);
        Assert.Equal((gapAt == "last-attempt" ? new[] { 1, 2, 4 } : afterIo ? [1, 2] : [1]).Select(s => TimeSpan.FromSeconds(s)), delays);
        Assert.Equal(["fleet.find outcome=found"], lines);
    }

    // Only the reconnect gap itself is worth waiting out: a sign-out, kill, revocation or unsupported relay seen after a
    // backoff ends the lookup at once, and a sign-out reads as no connection, never as another account.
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
            LogLookup = _ => { },
            LookupRetryDelay = (_, _) =>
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
        Assert.StartsWith(fence switch
        {
            "sign-out" => "refused: notConnected:",
            "kill" => "refused: off:",
            "revoke" => "refused: the credential is no longer live",
            _ => "refused: local fleet registry unavailable: unsupported",
        }, message);
        if (fence == "sign-out") { Assert.Contains("(not signed in)", message); }
        Assert.Equal(1, delays);
        Assert.Equal(fence == "unsupported" ? 1 : 0, reads);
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

    [Theory, InlineData(true, true), InlineData(true, false), InlineData(false, true), InlineData(false, false)]
    public async Task No_relay_connection_retries_only_signed_in_id_lookups_never_as_another_account(bool find, bool signedIn)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (captures, delays) = (0, new List<TimeSpan>());
        var own = new LiteFleetRoster(() => { captures++; return null; }, new LiteKill(root), () => signedIn ? AccountA : null, new());
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        {
            LookupRetryDelay = (delay, ct) => { ct.ThrowIfCancellationRequested(); delays.Add(delay); return Task.CompletedTask; },
            LogLookup = _ => { },
        };
        var message = await Refusal(op, find);
        Assert.Equal(find && signedIn ? 4 : 1, captures);
        Assert.Equal((find && signedIn ? new[] { 1, 2, 4 } : []).Select(s => TimeSpan.FromSeconds(s)), delays);
        if (find && signedIn) { Assert.Equal("refused: lookupUnavailable", message); return; }
        Assert.Contains("refused: notConnected:", message);
        Assert.DoesNotContain("notSameAccount", message);
        Assert.Contains(signedIn ? "account ...aaaa" : "(not signed in)", message);
        Assert.Contains("agent-bridge whoami", message);
    }
}
