using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class PublicFleetStatsTests
{
    const string Account = "private-account", Machine = "private-machine";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T00:00:40Z");

    static JsonObject Session(int n, string? role = "builder", string state = "working") => new()
    {
        ["id"] = $"00000000{n:x4}0000", ["node"] = $"agent_bridge_00000000{n:x4}0000",
        ["sessionId"] = $"00000000-{n:x4}-0000-0000-000000000000", ["name"] = "secret-session-name",
        ["state"] = state, ["since"] = Now.ToString("o"), ["displayRole"] = role,
    };

    static JsonObject Record(int count, string role = "builder", long seq = 1, bool truncated = false) => new()
    {
        ["v"] = 1, ["machine"] = Machine, ["epoch"] = "0123456789abcdef", ["seq"] = seq,
        ["at"] = Now.AddSeconds(seq).ToString("o"), ["truncated"] = truncated,
        ["sessions"] = new JsonArray(Enumerable.Range(1, count).Select(n => (JsonNode)Session(n, role)).ToArray()),
    };

    static void Put(SessionRegistry registry, JsonObject record, string account = Account)
    {
        Assert.Null(registry.Put(account, record["machine"]!.GetValue<string>(), JsonSerializer.SerializeToElement(record)));
    }

    static PublicWorkingMetric Reduce(JsonObject record)
    {
        var registry = new SessionRegistry(new FakeTimeProvider(Now));
        Put(registry, record);
        return PublicFleetStats.Reduce(registry.Read(Account), Now);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    public void Counts_are_exact_including_zero(int n)
    {
        var result = Reduce(Record(n));
        Assert.Equal(n, result.ByRole.Builders);
        Assert.Equal(0, result.ByRole.Reviewers);
        Assert.Equal(0, result.ByRole.Leads);
        Assert.Equal("available", result.State);
    }

    [Fact]
    public void Only_explicit_working_roles_count_with_no_name_or_sessionRole_inference()
    {
        var rec = Record(5, "reviewer");
        var sessions = rec["sessions"]!.AsArray();
        foreach (var s in Enumerable.Range(6, 5).Select(n => Session(n, "lead"))) { sessions.Add(s); }
        foreach (var s in Enumerable.Range(11, 5).Select(n => Session(n, "helper"))) { sessions.Add(s); }
        foreach (var s in Enumerable.Range(16, 5).Select(n => Session(n, "builder", "waiting"))) { sessions.Add(s); }
        foreach (var n in Enumerable.Range(21, 5))
        {
            var missing = Session(n, state: "waiting"); missing.Remove("displayRole");
            missing["name"] = "builder lead reviewer"; missing["sessionRole"] = "lead";
            sessions.Add(missing);
        }
        var result = Reduce(rec);
        Assert.Equal(new PublicRoleCounts(0, 5, 5), result.ByRole);
        Assert.Equal("available", result.State);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(3, null)]
    [InlineData(0, "lead")]
    [InlineData(3, "one-shot")]
    public void A_working_session_without_a_display_role_is_unattributed_and_never_blanks_the_counts(int known, string? sessionRole)
    {
        var rec = Record(known);
        var missing = Session(known + 1);
        missing.Remove("displayRole");
        missing["name"] = "SG Builder secret-session-name";
        if (sessionRole is not null) { missing["sessionRole"] = sessionRole; }
        rec["sessions"]!.AsArray().Add(missing);

        var result = Reduce(rec);

        // Counted in no role: neither its name nor its sessionRole is a fallback.
        Assert.Equal("available", result.State);
        Assert.Equal(new PublicRoleCounts(known, 0, 0), result.ByRole);
    }

    [Theory]
    [InlineData("waiting")]
    [InlineData("idle")]
    [InlineData("ending")]
    public void A_nonworking_session_without_a_display_role_does_not_hide_known_counts(string state)
    {
        var rec = Record(2);
        var missing = Session(3, state: state);
        missing.Remove("displayRole");
        rec["sessions"]!.AsArray().Add(missing);

        var result = Reduce(rec);

        Assert.Equal(new PublicRoleCounts(2, 0, 0), result.ByRole);
        Assert.Equal("available", result.State);
    }

    [Fact]
    public void Full_session_identity_is_deduplicated_per_machine_and_account()
    {
        var registry = new SessionRegistry(new FakeTimeProvider(Now));
        var rec = Record(5);
        foreach (var s in rec["sessions"]!.AsArray().ToArray()) { rec["sessions"]!.AsArray().Add(s!.DeepClone()); }
        Put(registry, rec);
        Put(registry, Record(30, "reviewer"), "other-account");
        Assert.Equal(new PublicRoleCounts(5, 0, 0), PublicFleetStats.Reduce(registry.Read(Account), Now).ByRole);
        rec["machine"] = "second-private-machine";
        Put(registry, rec);
        Assert.Equal(10, PublicFleetStats.Reduce(registry.Read(Account), Now).ByRole.Builders);
    }

    [Fact]
    public void Short_id_collisions_do_not_merge_distinct_full_sessions()
    {
        var rec = Record(4);
        var fifth = rec["sessions"]![0]!.DeepClone();
        fifth["sessionId"] = "00000000-0001-0000-0001-000000000001";
        rec["sessions"]!.AsArray().Add(fifth);
        Assert.Equal(5, Reduce(rec).ByRole.Builders);
    }

    [Fact]
    public void Superseded_revisions_and_stale_machines_never_contribute()
    {
        var clock = new FakeTimeProvider(Now);
        var registry = new SessionRegistry(clock);
        Put(registry, Record(30, seq: 2));
        Assert.Equal("stale", registry.Put(Account, Machine, JsonSerializer.SerializeToElement(Record(40))));
        Put(registry, Record(5, seq: 3));
        Assert.Equal(5, PublicFleetStats.Reduce(registry.Read(Account), Now).ByRole.Builders);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(PublicFleetStats.Missing(), PublicFleetStats.Reduce(registry.Read(Account), clock.GetUtcNow()));
        var fresh = Record(5, "lead"); fresh["machine"] = "fresh-machine";
        Put(registry, fresh);
        Assert.Equal(new PublicRoleCounts(0, 0, 5), PublicFleetStats.Reduce(registry.Read(Account), clock.GetUtcNow()).ByRole);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Any_truncated_record_makes_the_whole_metric_unavailable_even_when_stale(bool stale)
    {
        var clock = new FakeTimeProvider(Now);
        var registry = new SessionRegistry(clock);
        Put(registry, Record(5, truncated: true));
        if (stale) { clock.Advance(TimeSpan.FromSeconds(61)); }
        var other = Record(10); other["machine"] = "fresh-machine";
        Put(registry, other);
        Assert.Equal(PublicFleetStats.Missing(), PublicFleetStats.Reduce(registry.Read(Account), clock.GetUtcNow()));
    }

    [Fact]
    public void Missing_or_ambiguous_full_identity_fails_closed_without_using_the_short_id()
    {
        var rec = Record(5);
        rec["sessions"]![0]!.AsObject().Remove("sessionId");
        Assert.Equal(PublicFleetStats.Missing(), Reduce(rec));
        rec = Record(5);
        var conflict = rec["sessions"]![0]!.DeepClone(); conflict["displayRole"] = "lead";
        rec["sessions"]!.AsArray().Add(conflict);
        Assert.Equal(PublicFleetStats.Missing(), Reduce(rec));
    }

    [Fact]
    public void Canonical_session_identity_bound_to_a_different_node_fails_closed()
    {
        var rec = Record(5);
        rec["sessions"]![0]!["sessionId"] = "00000000-ffff-0000-0000-000000000000";
        Assert.Equal(PublicFleetStats.Missing(), Reduce(rec));
    }

    [Fact]
    public void Fresh_snapshot_keeps_the_oldest_source_watermark_and_its_five_minute_expiry()
    {
        var clock = new FakeTimeProvider(Now);
        var registry = new SessionRegistry(clock);
        Assert.Equal(PublicFleetStats.Missing(), PublicFleetStats.Reduce(registry.Read(Account), Now));
        Put(registry, Record(5));
        clock.Advance(TimeSpan.FromSeconds(25));
        var other = Record(5, "lead"); other["machine"] = "second-machine"; Put(registry, other);
        var result = PublicFleetStats.Reduce(registry.Read(Account), clock.GetUtcNow());
        Assert.Equal("2026-12-03T00:00:40Z", result.AsOf);
        Assert.Equal("2026-12-03T00:05:40Z", result.ExpiresAt);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(result, PublicFleetStats.Reduce(registry.Read(Account), clock.GetUtcNow()));
    }

    [Fact]
    public void Wire_contract_contains_only_allowlisted_cells_and_cost_is_always_unavailable()
    {
        var bytes = PublicFleetStats.Serialize(Reduce(Record(5)));
        Assert.True(bytes.Length <= 2048);
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var secret in new[] { Account, Machine, "secret-session-name", "agent_bridge_", "00000000-", "sessionId" })
        { Assert.DoesNotContain(secret, text); }
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        Assert.Equal(["schema", "working", "costPerMergeToday"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        var working = root.GetProperty("working");
        Assert.Equal(30, working.GetProperty("bucketSeconds").GetInt32());
        Assert.Equal(["bucketSeconds", "asOf", "expiresAt", "state", "byRole"], working.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["builders", "reviewers", "leads"], working.GetProperty("byRole").EnumerateObject().Select(p => p.Name));
        var cost = root.GetProperty("costPerMergeToday");
        Assert.Equal(["bucketSeconds", "asOf", "expiresAt", "day", "timeZone", "unit", "state", "byRole"], cost.EnumerateObject().Select(p => p.Name));
        Assert.Equal("unavailable", cost.GetProperty("state").GetString());
        Assert.Equal(300, cost.GetProperty("bucketSeconds").GetInt32());
        Assert.Equal("America/Los_Angeles", cost.GetProperty("timeZone").GetString());
        foreach (var key in new[] { "asOf", "expiresAt", "day", "unit" }) { Assert.Equal(JsonValueKind.Null, cost.GetProperty(key).ValueKind); }
        Assert.All(cost.GetProperty("byRole").EnumerateObject(), p => Assert.Equal(JsonValueKind.Null, p.Value.ValueKind));
    }
}
