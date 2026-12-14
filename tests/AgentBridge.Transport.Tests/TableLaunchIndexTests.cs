using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The launch-request index, L1 (roster-launch-request-index.md; Eng grant Dec 13): rows under the account fence, keyed exactly by
// (caller scope key, machine, request ID), opened only by the relay and updated only at their revision, expiring 15 minutes after
// their durable outcome time.
public sealed class TableLaunchIndexTests
{
    const string Account = "account-a", Machine = "0123456789abcdef0123456789abcdef", Other = "fedcba9876543210fedcba9876543210", Caller = "00112233445566778899aabbccddeeff";
    const string Request = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Source = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", Second = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
    const string Session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", Activation = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    static readonly string Scope = new('1', 64), OtherScope = new('2', 64);
    readonly RoleSeatTestTable table = new();
    readonly TableRoleSeatStore store;

    public TableLaunchIndexTests() => store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));

    static TableRoleSeatStore.LaunchUpdate Started(string? source = null) => new("started", Session, Activation, "ask", true, source);

    [Fact]
    public async Task An_opened_request_is_found_by_its_exact_key_only_and_updated_only_at_its_revision()
    {
        Assert.Equal("no-row", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started())).Error);
        var opened = await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Equal(("starting", 1L, "relay"), (opened.Row!.Outcome, opened.Row.Revision, opened.Row.Source));
        Assert.Equal(opened.Row.ChangedAt + TableRoleSeatStore.LaunchHorizon, opened.Row.ExpiresAt);

        // Another scope or machine is a different key: it answers exactly as a key nobody opened.
        var none = await store.GetLaunchAsync(Account, Scope, Machine, Second);
        foreach (var other in new[] { await store.GetLaunchAsync(Account, OtherScope, Machine, Request), await store.GetLaunchAsync(Account, Scope, Other, Request) })
        { Assert.Equal((none.Error, none.Answer, none.Row, none.Generation), (other.Error, other.Answer, other.Row, other.Generation)); }
        Assert.Equal("none", none.Answer);
        Assert.Equal("no-row", (await store.UpdateLaunchAsync(Account, OtherScope, Machine, Request, 1, Started())).Error);

        Assert.Equal("stale", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, Started())).Error);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started())).Error);
        var found = await store.GetLaunchAsync(Account, Scope, Machine, Request);
        Assert.Equal(("found", "started", true, Activation, "host"), (found.Answer, found.Row!.Outcome, found.Row.Registered, found.Row.ActivationId, found.Row.Source));
        // A terminal outcome never changes, and the open never reopens it.
        Assert.Equal("conflict", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, new("failed"))).Error);
        Assert.Equal("exists", (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Error);
        // Registered needs both execution IDs; a request ID that is not a canonical UUID is a bad request, not a miss.
        Assert.Equal("bad-request", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, new("started", Session, null, "ask", true))).Error);
        Assert.Equal("bad-request", (await store.GetLaunchAsync(Account, Scope, Machine, Request.ToUpperInvariant())).Error);
    }

    // The result horizon: 15 minutes from the durable outcome time. A same-outcome observation never extends it; once seen expired
    // it stays expired even if the store's clock steps back.
    [Fact]
    public async Task A_result_expires_15_minutes_after_its_outcome_and_an_observation_never_extends_it()
    {
        await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        table.Now += TimeSpan.FromMinutes(10);
        var observed = await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, new("unconfirmed"));
        var expires = observed.Row!.ExpiresAt;
        table.Now += TimeSpan.FromMinutes(5);
        var again = await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, new("unconfirmed"));
        Assert.Equal((expires, observed.Row.ChangedAt), (again.Row!.ExpiresAt, again.Row.ChangedAt));
        table.Now = expires;
        Assert.Equal("expired", (await store.GetLaunchAsync(Account, Scope, Machine, Request)).Answer);
        Assert.Equal("expired", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 3, new("started", Session, Activation, "ask", true))).Error);
        table.Now -= TimeSpan.FromMinutes(1);
        Assert.Equal("expired", (await store.GetLaunchAsync(Account, Scope, Machine, Request)).Answer);        // An expired row is never reopened or overwritten: reusing its request ID is not recovery.
        Assert.Equal("exists", (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Error);
    }

    // One opener device cannot fill the account: its unexpired opens are capped, while another device can still open.
    [Fact]
    public async Task An_opener_device_is_capped_and_another_device_still_opens()
    {
        for (var i = 0; i < TableRoleSeatStore.MaxOpensPerDevice; i++)
        { Assert.Null((await store.OpenLaunchAsync(Account, Scope, Machine, $"aaaaaaaa-aaaa-4aaa-8aaa-{i:x12}", Caller)).Error); }
        Assert.Equal("too-many", (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Error);
        Assert.Null((await store.OpenLaunchAsync(Account, OtherScope, Machine, Request, Other)).Error);
        table.Now += TableRoleSeatStore.LaunchHorizon;
        Assert.Null((await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Error);
    }

    // Aliases are their own namespace: one verified association resolves, two are ambiguous, and a row never changes its source.
    [Fact]
    public async Task A_verified_alias_resolves_one_request_and_two_are_ambiguous()
    {
        Assert.Equal("none", (await store.GetLaunchAliasAsync(Account, Scope, Machine, Source)).Answer);
        await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started(Source))).Error);
        var alias = await store.GetLaunchAliasAsync(Account, Scope, Machine, Source);
        Assert.Equal(("found", Request), (alias.Answer, alias.Row!.RequestId));
        Assert.Equal("none", (await store.GetLaunchAsync(Account, Scope, Machine, Source)).Answer); // never an implicit fallback
        Assert.Equal("none", (await store.GetLaunchAliasAsync(Account, OtherScope, Machine, Source)).Answer);
        Assert.Equal("conflict", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, Started(Second))).Error);

        await store.OpenLaunchAsync(Account, Scope, Machine, Second, Caller);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Second, 1, Started(Source))).Error);
        var two = await store.GetLaunchAliasAsync(Account, Scope, Machine, Source);
        Assert.Equal(("ambiguous", (TableRoleSeatStore.LaunchRow?)null), (two.Answer, two.Row));
        Assert.Equal(2, two.Associations!.Count);
    }

    // A starting row may be re-observed as starting, never sent back to it; a stored row breaking a write rule (registered without
    // both execution IDs) fails closed as unavailable, never as found.
    // Review (gpt, d0a4d4db): a delayed put keeps the journal's outcome time, so the result horizon never moves with receipt; a
    // time from the future is store time, and one before the row's last outcome is that outcome's.
    [Fact]
    public async Task A_delayed_outcome_keeps_its_journal_time_within_the_rows_bounds()
    {
        var opened = (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Row!;
        table.Now += TimeSpan.FromMinutes(10);
        var late = await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, new("unconfirmed", ChangedAt: opened.ChangedAt.AddMinutes(1)));
        Assert.Equal(opened.ChangedAt.AddMinutes(1) + TableRoleSeatStore.LaunchHorizon, late.Row!.ExpiresAt);
        var future = await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, Started() with { ChangedAt = table.Now.AddHours(1) });
        Assert.Equal(table.Now, future.Row!.ChangedAt);
        await store.OpenLaunchAsync(Account, Scope, Machine, Second, Caller);
        var early = await store.UpdateLaunchAsync(Account, Scope, Machine, Second, 1, new("failed", ChangedAt: DateTimeOffset.UnixEpoch));
        Assert.Equal(table.Now, early.Row!.ChangedAt); // the open's own time
    }

    // Review (sonnet, fd573a85): the open's idempotence, both caps and pruning each have a test that fails without them.
    [Fact]
    public async Task A_second_open_of_a_still_open_row_answers_it_again()
    {
        var first = await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        var again = await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Equal((null, "found", 1L, first.Row!.ChangedAt), (again.Error, again.Answer, again.Row!.Revision, again.Row.ChangedAt));
    }

    [Fact]
    public async Task The_account_cap_holds_across_opener_devices()
    {
        static string Device(int d) => $"{d:x32}";
        for (var i = 0; i < TableRoleSeatStore.MaxLaunchRows; i++)
        { Assert.Null((await store.OpenLaunchAsync(Account, Scope, Machine, $"aaaaaaaa-aaaa-4aaa-8aaa-{i:x12}", Device(i / TableRoleSeatStore.MaxOpensPerDevice + 1))).Error); }
        Assert.Equal("too-many", (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Device(99))).Error);
    }

    [Fact]
    public async Task A_source_takes_a_bounded_number_of_aliases()
    {
        for (var i = 0; i <= TableRoleSeatStore.MaxAliases; i++)
        {
            var request = $"aaaaaaaa-aaaa-4aaa-8aaa-{i:x12}";
            await store.OpenLaunchAsync(Account, Scope, Machine, request, Caller);
            var put = await store.UpdateLaunchAsync(Account, Scope, Machine, request, 1, Started(Source));
            Assert.Equal(i < TableRoleSeatStore.MaxAliases ? null : "too-many", put.Error);
        }
        Assert.Equal(TableRoleSeatStore.MaxAliases, (await store.GetLaunchAliasAsync(Account, Scope, Machine, Source)).Associations!.Count);
    }

    // A row expired for another horizon is deleted by a later write, with its alias rows; the key then opens afresh.
    [Fact]
    public async Task Long_expired_rows_and_their_aliases_are_pruned_by_a_later_write()
    {
        await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started(Source))).Error);
        int Rows(string prefix) => table.Rows.Keys.Count(k => k.Row.StartsWith(prefix, StringComparison.Ordinal));
        Assert.Equal((1, 1), (Rows("L~"), Rows("A~")));
        table.Now += TableRoleSeatStore.LaunchHorizon * 2;
        Assert.Null((await store.OpenLaunchAsync(Account, Scope, Machine, Second, Caller)).Error);
        Assert.Equal((1, 0), (Rows("L~"), Rows("A~")));
        Assert.Equal("found", (await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller)).Answer);
    }

    [Fact]
    public async Task Nothing_returns_to_starting_and_a_stored_row_that_breaks_a_rule_is_unavailable()
    {
        await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, new("starting"))).Error);
        Assert.Null((await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 2, new("unconfirmed"))).Error);
        Assert.Equal("conflict", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 3, new("starting"))).Error);
        var row = table.Rows.Single(r => r.Key.Row.StartsWith("L~", StringComparison.Ordinal)).Value;
        row["registered"] = true;
        Assert.Equal("unavailable", (await store.GetLaunchAsync(Account, Scope, Machine, Request)).Error);
    }

    // Kill and admission fence every write (Eng condition): nothing is opened or updated while killed or for a refused caller.
    [Fact]
    public async Task Kill_and_a_refused_admission_fence_opens_and_updates()
    {
        await store.OpenLaunchAsync(Account, Scope, Machine, Request, Caller);
        Assert.Equal("not-allowed", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started(), _ => Task.FromResult(false))).Error);
        Assert.Equal("not-allowed", (await store.OpenLaunchAsync(Account, Scope, Machine, Second, Caller, _ => Task.FromResult(false))).Error);
        Assert.Null((await store.KillAsync(Account, "host-a", 1)).Error);
        Assert.Equal("killed", (await store.UpdateLaunchAsync(Account, Scope, Machine, Request, 1, Started())).Error);
        Assert.Equal("killed", (await store.OpenLaunchAsync(Account, Scope, Machine, Second, Caller)).Error);
        Assert.Equal(("starting", 1L), ((await store.GetLaunchAsync(Account, Scope, Machine, Request)).Row!.Outcome, (await store.GetLaunchAsync(Account, Scope, Machine, Request)).Row!.Revision));
        Assert.Equal("none", (await store.GetLaunchAsync(Account, Scope, Machine, Second)).Answer);
    }
}
