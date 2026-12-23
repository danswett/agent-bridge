using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #6127 (roster cut 3): a host's page set is admitted per (account, machine) and is visible only whole, at one revision.
public sealed class RegistryPageSetTests
{
    const string At = "2026-12-09T09:00:00Z";
    readonly SessionRegistry registry = new(new FakeTimeProvider(DateTimeOffset.Parse(At)));

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse(At);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static JsonElement Page(int seq, int page, int pages, int rows = 1, string at = At, string machine = "m", int first = 0, bool paged = true, string epoch = "0123456789abcdef")
    {
        var record = new JsonObject { ["v"] = 1, ["machine"] = machine, ["epoch"] = epoch, ["seq"] = seq, ["at"] = at, ["truncated"] = false,
            ["sessions"] = new JsonArray([.. Enumerable.Range(first, rows).Select(i => (JsonNode)new JsonObject
                { ["id"] = i.ToString("x16"), ["node"] = "agent_bridge_" + i.ToString("x16"), ["state"] = "idle", ["since"] = at })]) };
        if (paged) { record["page"] = page; record["pages"] = pages; }
        return JsonSerializer.SerializeToElement(record);
    }

    int[] Seqs(string account = "a") => [.. registry.Read(account).Select(r => JsonDocument.Parse(r.Json).RootElement.GetProperty("seq").GetInt32())];

    [Fact]
    public void Pages_of_one_revision_become_visible_together_only_when_the_set_is_complete()
    {
        Assert.Null(registry.Put("a", "m", Page(4, 0, 1)));
        Assert.Null(registry.Put("a", "m", Page(5, 0, 3), out var committed));
        Assert.Null(registry.Put("a", "m", Page(5, 2, 3), out var still));
        Assert.Equal((0, 0), (committed, still));
        Assert.Equal([4], Seqs());
        Assert.Null(registry.Put("a", "m", Page(5, 1, 3), out committed));
        Assert.Equal(3, committed);
        Assert.Equal([5, 5, 5], Seqs());
    }

    [Fact]
    public void A_newer_revision_replaces_an_incomplete_set_and_a_page_of_the_older_revision_never_joins()
    {
        Assert.Null(registry.Put("a", "m", Page(5, 0, 2)));
        Assert.Null(registry.Put("a", "m", Page(6, 0, 2)));
        Assert.Equal("stale", registry.Put("a", "m", Page(5, 1, 2)));
        Assert.Empty(Seqs());
        Assert.Null(registry.Put("a", "m", Page(6, 1, 2)));
        Assert.Equal([6, 6], Seqs());
        Assert.Equal("stale", registry.Put("a", "m", Page(6, 0, 2)));

        Assert.Null(registry.Put("a", "m", Page(7, 0, 2)));
        Assert.Null(registry.Put("a", "m", Page(8, 0, 0, paged: false), out var committed));
        Assert.Equal(1, committed);
        Assert.Equal("stale", registry.Put("a", "m", Page(7, 1, 2)));
        Assert.Equal([8], Seqs());
    }

    [Fact]
    public void Pages_that_disagree_with_their_revisions_set_are_refused_as_conflicts()
    {
        Assert.Null(registry.Put("a", "m", Page(5, 0, 2)));
        Assert.Equal("conflict", registry.Put("a", "m", Page(5, 1, 3)));
        Assert.Equal("conflict", registry.Put("a", "m", Page(5, 1, 2, at: "2026-12-09T09:00:01Z")));
        Assert.Equal("conflict", registry.Put("a", "m", Page(5, 0, 2, rows: 2)));
        Assert.Equal("conflict", registry.Put("a", "m", Page(5, 0, 0, paged: false)));
        Assert.Empty(Seqs());
        Assert.Null(registry.Put("a", "m", Page(5, 0, 2)));
        Assert.Null(registry.Put("a", "m", Page(5, 1, 2), out var committed));
        Assert.Equal(2, committed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Whole_records_older_than_a_staged_revision_are_stale(bool paged, bool newEpoch)
    {
        Assert.Null(registry.Put("a", "m", Page(4, 0, 1)));
        Assert.Null(registry.Put("a", "m", Page(6, 0, 2, at: "2026-12-09T09:00:02Z")));
        Assert.Equal("stale", registry.Put("a", "m", Page(5, 0, 1, at: "2026-12-09T09:00:01Z",
            paged: paged, epoch: newEpoch ? "fedcba9876543210" : "0123456789abcdef"), out var committed));
        Assert.Equal(0, committed);
        Assert.Equal([4], Seqs());
        Assert.Null(registry.Put("a", "m", Page(6, 1, 2, at: "2026-12-09T09:00:02Z")));
        Assert.Equal([6, 6], Seqs());
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("sweep", false)]
    [InlineData("sweep", true)]
    [InlineData("mark", false)]
    [InlineData("mark", true)]
    [InlineData("put", false)]
    [InlineData("put", true)]
    public void Expired_partial_payloads_are_erased_without_losing_the_staged_watermark(string trigger, bool hasCommitted)
    {
        var clock = new Clock();
        var store = new SessionRegistry(clock);
        var staged = (IDictionary)typeof(SessionRegistry).GetField("staged", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        string?[] Retained()
        {
            var entry = Assert.Single(staged.Values.Cast<object>());
            return [.. ((IDictionary)entry.GetType().GetProperty("Pages")!.GetValue(entry)!).Values.Cast<string?>()];
        }
        if (hasCommitted) { Assert.Null(store.Put("a", "m", Page(4, 0, 1))); }
        Assert.Null(store.Put("a", "m", Page(6, 0, 2)));
        clock.Now += TimeSpan.FromSeconds(60);
        store.Read("a");
        Assert.NotNull(Retained()[0]);
        Assert.Null(store.Put("a", "m", Page(6, 0, 2)));
        clock.Now += TimeSpan.FromSeconds(1);
        if (trigger == "read") { store.Read("a"); }
        else if (trigger == "sweep") { store.Expired(); }
        else if (trigger == "mark") { Assert.Equal(hasCommitted, store.MarkExpired("a", "m")); }
        else { Assert.Equal("stale", store.Put("a", "m", Page(6, 1, 2))); }
        Assert.All(Retained(), payload => Assert.Null(payload));
        clock.Now = DateTimeOffset.Parse(At);
        Assert.Equal("stale", store.Put("a", "m", Page(6, 1, 2)));
        Assert.Equal("stale", store.Put("a", "m", Page(5, 0, 1)));
        Assert.Null(store.Put("a", "m", Page(7, 0, 2)));
        Assert.Null(store.Put("a", "m", Page(7, 1, 2), out var committed));
        Assert.Equal(2, committed);
    }

    [Fact]
    public void More_than_sixty_four_rows_per_machine_are_admitted_in_one_record_or_across_pages()
    {
        Assert.Null(registry.Put("a", "m", Page(1, 0, 0, rows: 65, paged: false)));
        Assert.Null(registry.Put("a", "m", Page(2, 0, 2, rows: 64)));
        Assert.Null(registry.Put("a", "m", Page(2, 1, 2, rows: 64, first: 64)));
        var ids = registry.Read("a").SelectMany(r => JsonDocument.Parse(r.Json).RootElement.GetProperty("sessions").EnumerateArray())
            .Select(s => s.GetProperty("id").GetString()).Distinct();
        Assert.Equal(128, ids.Count());
    }

    [Theory]
    [InlineData("""{"page":0}""", "bad-record")]
    [InlineData("""{"pages":2}""", "bad-record")]
    [InlineData("""{"page":2,"pages":2}""", "bad-record")]
    [InlineData("""{"page":-1,"pages":2}""", "bad-record")]
    [InlineData("""{"page":0,"pages":0}""", "bad-record")]
    [InlineData("""{"page":0,"pages":"2"}""", "bad-record")]
    [InlineData("""{"page":0,"pages":33}""", "too-large")]
    public void Page_members_must_come_together_in_range_and_within_the_set_bound(string members, string error)
    {
        var record = JsonNode.Parse(Page(1, 0, 0, paged: false).GetRawText())!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(members)!.AsObject()) { record[key] = value?.DeepClone(); }
        Assert.Equal(error, registry.Put("a", "m", JsonSerializer.SerializeToElement(record)));
        Assert.Empty(Seqs());
    }

    [Fact]
    public void Accounts_never_complete_each_others_page_sets_and_a_dropped_machine_loses_its_partial_set()
    {
        Assert.Null(registry.Put("a", "m", Page(5, 0, 2)));
        Assert.Null(registry.Put("b", "m", Page(5, 1, 2), out var committed));
        Assert.Equal(0, committed);
        Assert.Empty(Seqs("a"));
        Assert.Empty(Seqs("b"));
        Assert.Null(registry.Put("a", "m", Page(5, 1, 2)));
        Assert.Equal([5, 5], Seqs("a"));
        Assert.Empty(Seqs("b"));

        registry.Drop("b", "m");
        Assert.Null(registry.Put("b", "m", Page(5, 0, 2), out committed));
        Assert.Equal(0, committed);
        Assert.Empty(Seqs("b"));
    }

    [Fact]
    public void Multi_page_reads_are_refused_before_any_payload_is_serialized()
    {
        var frames = typeof(RelayHub).GetMethod("RegistryFrames", BindingFlags.Static | BindingFlags.NonPublic)!;
        List<Dictionary<string, object?>> parts = [
            new() { ["machine"] = "m", ["record"] = (Action)(() => throw new InvalidOperationException("must not serialize")) },
            new() { ["machine"] = "m" }];
        Assert.Null(frames.Invoke(null, [parts, ("generation", 1L), RosterFields.MaxFrameBytes, false, false]));
        parts[0]["record"] = "page";
        // #6394: a reader that assembles sets gets one frame per page.
        Assert.Equal(2, Assert.IsType<List<byte[]>>(frames.Invoke(null, [parts, ("generation", 1L), RosterFields.MaxFrameBytes, true, false])).Count);
        parts.RemoveAt(1);
        parts[0]["record"] = "kept";
        var bytes = Assert.Single(Assert.IsType<List<byte[]>>(frames.Invoke(null, [parts, ("generation", 1L), RosterFields.MaxFrameBytes, false, false])));
        using var record = JsonDocument.Parse(bytes);
        Assert.Equal("kept", record.RootElement.GetProperty("record").GetString());
        Assert.Equal(1, record.RootElement.GetProperty("part").GetInt32());
        Assert.Equal(1, record.RootElement.GetProperty("of").GetInt32());
        Assert.Equal("generation", record.RootElement.GetProperty("generation").GetString());
        Assert.Equal(1, record.RootElement.GetProperty("revision").GetInt64());
        Assert.Null(frames.Invoke(null, [parts, ("generation", 1L), bytes.Length - 1, false, false]));
    }

    static JsonElement Companion(int seq, int rows = 1, bool truncated = true, string at = At)
    {
        var record = JsonNode.Parse(Page(seq, 0, 0, rows: rows, at: at, paged: false).GetRawText())!.AsObject();
        record["truncated"] = truncated;
        if (truncated) { record["total"] = rows + 100; }
        return JsonSerializer.SerializeToElement(record);
    }

    // #6394 dual view: one truncated whole record of an arriving set's revision is its legacy companion, committed with it.
    [Fact]
    public void A_sets_legacy_companion_is_kept_beside_it_and_anything_else_at_its_revision_conflicts()
    {
        Assert.Null(registry.Put("a", "m", Page(5, 0, 2)));
        Assert.Equal("conflict", registry.Put("a", "m", Companion(5, truncated: false)));
        Assert.Equal("conflict", registry.Put("a", "m", Companion(5, at: "2026-12-09T09:00:01Z")));
        var oversized = Companion(5, rows: 200);
        Assert.InRange(Encoding.UTF8.GetByteCount(oversized.GetRawText()), RegistryStreamProtocol.LegacyMaxRecordBytes + 1, RosterFields.MaxRecordBytes);
        Assert.Equal("conflict", registry.Put("a", "m", oversized));
        Assert.Null(registry.Put("a", "m", Companion(5), out var committed));
        Assert.Equal(0, committed);
        Assert.Null(registry.Put("a", "m", Companion(5)));
        Assert.Equal("conflict", registry.Put("a", "m", Companion(5, rows: 2)));
        Assert.Empty(Seqs());
        Assert.Null(registry.Legacy("a", "m"));
        Assert.Null(registry.Put("a", "m", Page(5, 1, 2), out committed));
        Assert.Equal(2, committed);
        Assert.Equal([5, 5], Seqs());
        Assert.Equal(Companion(5).GetRawText(), registry.Legacy("a", "m"));
        Assert.Equal("stale", registry.Put("a", "m", Companion(5)));
        Assert.Null(registry.Put("a", "m", Page(6, 0, 1)));
        Assert.Null(registry.Legacy("a", "m"));
    }

    [Fact]
    public void Expiry_erases_a_companion_payload_like_its_pages()
    {
        var clock = new Clock();
        var store = new SessionRegistry(clock);
        object? Kept(string field) => Assert.Single(((IDictionary)typeof(SessionRegistry).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(store)!).Values.Cast<object>()) is var entry ? entry.GetType().GetProperty("Legacy")!.GetValue(entry) : null;
        Assert.Null(store.Put("a", "m", Page(5, 0, 2)));
        Assert.Null(store.Put("a", "m", Companion(5)));
        Assert.Null(store.Put("a", "m", Page(5, 1, 2)));
        Assert.Null(store.Put("a", "m", Page(6, 0, 2, at: "2026-12-09T09:00:01Z")));
        Assert.Null(store.Put("a", "m", Companion(6, at: "2026-12-09T09:00:01Z")));
        Assert.NotNull(Kept("held"));
        Assert.NotNull(Kept("staged"));
        clock.Now += TimeSpan.FromSeconds(61);
        store.Read("a");
        Assert.Null(Kept("held"));
        Assert.Null(Kept("staged"));
    }

    // #6394: a page-aware read past the reader's budget reads paged machines as their companion, in id order, never failing.
    [Fact]
    public void A_page_aware_read_past_the_reader_budget_degrades_paged_machines_to_their_companion_in_id_order()
    {
        var fit = typeof(RelayHub).GetMethod("FitRead", BindingFlags.Static | BindingFlags.NonPublic)!;
        List<byte[]> Read(List<Dictionary<string, object?>> parts, Dictionary<string, string> legacy) =>
            Assert.IsType<List<byte[]>>(fit.Invoke(null, [parts, legacy, ("generation", 1L), RosterFields.MaxFrameBytes, 64, false, new HashSet<string> { "name" }]));
        static string Of(byte[] frame) => JsonDocument.Parse(frame).RootElement.GetProperty("machine").GetString()!;
        var companion = Companion(1).GetRawText();
        List<Dictionary<string, object?>> Set(string machine, int pages, int bytes) => [.. Enumerable.Range(0, pages).Select(p =>
            new Dictionary<string, object?> { ["machine"] = machine, ["record"] = new string('r', bytes) })];

        // Frame count: 2 x 150 pages pass 256 frames; the first machine by id degrades, the other keeps its set.
        var frames = Read([.. Set("m2", 150, 10), .. Set("m1", 150, 10)], new() { ["m1"] = companion, ["m2"] = companion });
        Assert.Equal(151, frames.Count);
        Assert.Single(frames, f => Of(f) == "m1");
        Assert.Equal(companion, JsonDocument.Parse(frames.Single(f => Of(f) == "m1")).RootElement.GetProperty("record").GetRawText());
        // #8996: a companion carrying a group the reader did not advertise degrades to its signed base.
        var full = RegistryMetadataProjectionTests.Signed("m1", 1).ToJsonString();
        frames = Read([.. Set("m2", 150, 10), .. Set("m1", 150, 10)], new() { ["m1"] = full, ["m2"] = full });
        Assert.Equal(RosterMetadataSignature.Base(JsonDocument.Parse(full).RootElement).GetRawText(),
            JsonDocument.Parse(frames.Single(f => Of(f) == "m1")).RootElement.GetProperty("record").GetRawText());

        // Bytes: 3 x 30 pages of 95,000 bytes pass 8 MiB; degrading one machine fits, and a machine without a companion keeps its set.
        frames = Read([.. Set("c", 30, 95_000), .. Set("b", 30, 95_000), .. Set("a", 30, 95_000)], new() { ["b"] = companion, ["c"] = companion });
        Assert.Equal(61, frames.Count);
        Assert.Equal(30, frames.Count(f => Of(f) == "a"));
        Assert.Single(frames, f => Of(f) == "b");
        Assert.InRange(frames.Sum(f => (long)f.Length) + 64, 1, RegistryStreamProtocol.MaxReadBytes);
        Assert.All(frames.Select((f, i) => JsonDocument.Parse(f).RootElement.GetProperty("part").GetInt32() - i), d => Assert.Equal(1, d));

        // Within budget nothing changes.
        Assert.Equal(4, Read([.. Set("m", 4, 10)], new() { ["m"] = companion }).Count);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_relay_advertises_page_sets_and_streams_and_reads_them_whole_to_assembling_readers()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        Assert.Contains(RegistryStreamProtocol.PagesCapability, host.Relay.Capabilities);
        Assert.Contains(RegistryStreamProtocol.DualViewCapability, host.Relay.Capabilities);
        await using var watcher = await relay.ConnectAsync(token, "watcher", "app");
        watcher.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot is not null, "baseline before the set");

        await host.Relay.RegistryPutAsync(Page(1, 0, 2, machine: host.Id));
        await host.Relay.RegistryPutAsync(Page(1, 1, 2, machine: host.Id, first: 1));
        // #6394: the reader advertises registry.pages, so it assembles the set rather than being refused.
        await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot?.Frames.FirstOrDefault(f => f.GetProperty("machine").GetString() == host.Id)
            is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("record", out var r) && r.ValueKind == JsonValueKind.Object && r.GetProperty("sessions").GetArrayLength() == 2, "assembled set");
        Assert.Null(watcher.Relay.RegistryStreamError);

        await using var reader = await relay.ConnectAsync(token, "reader", "app");
        Assert.Equal([0, 1], (await reader.Relay.RegistryGetAsync()).Select(f => f.GetProperty("record").GetProperty("page").GetInt32()));
    }
}
