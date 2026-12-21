using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryShardEnvelopeTests
{
    const string At = "2026-12-10T18:00:00Z";
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse(At));
    SessionRegistry? store;
    SessionRegistry registry => store ??= new(clock);

    static JsonObject Page(long seq = 1, int page = 0, int pages = 1, long revision = 9007199254740993, int bytes = 0)
    {
        var view = new JsonObject
        {
            ["scope"] = "scope-a", ["generation"] = "stream-a", ["revision"] = revision, ["complete"] = true,
            ["page"] = new JsonObject { ["snapshot"] = "snapshot-a", ["index"] = page, ["complete"] = true,
                ["next"] = page + 1 < pages ? $"page-{page + 1}" : null },
        };
        // One group split over the pages: its parts join into valid JSON ([1,1,...,1]), padded with whitespace to `bytes`.
        var chunk = pages == 1 ? """{"value":"x"}""" : page == 0 ? "[1" : page + 1 < pages ? ",1" : ",1]";
        var data = Encoding.UTF8.GetBytes(bytes > 0 ? chunk.PadRight(bytes) : chunk);
        return new JsonObject
        {
            ["v"] = 1, ["machine"] = "m", ["epoch"] = "0123456789abcdef", ["seq"] = seq, ["at"] = At,
            ["truncated"] = false, ["page"] = page, ["pages"] = pages, ["view"] = view, ["groups"] = 1,
            ["manifest"] = new JsonArray(new JsonObject { ["group"] = "group-a", ["part"] = page, ["parts"] = pages,
                ["bytes"] = data.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(data)) }),
            ["shards"] = new JsonArray(new JsonObject { ["view"] = view.DeepClone(), ["group"] = "group-a",
                ["part"] = page, ["data"] = Convert.ToBase64String(data) }),
            // Relay admission checks signature framing, not device-roster authority.
            ["sig"] = Codec.Base64Url(P256.Der(1, 1)),
        };
    }

    string? Put(JsonObject record, string account = "a") =>
        registry.Put(account, "m", JsonSerializer.SerializeToElement(record));

    static void Set(JsonObject record, string path, string json)
    {
        var keys = path.Split('.');
        JsonNode node = record;
        foreach (var key in keys[..^1]) { node = node is JsonArray array ? array[int.Parse(key)]! : node[key]!; }
        node[keys[^1]] = JsonNode.Parse(json);
    }

    [Fact]
    public void Signed_shard_pages_keep_lossless_revisions_and_commit_only_as_one_account_scoped_set()
    {
        Assert.Null(Put(Page(page: 0, pages: 2)));
        Assert.Null(Put(Page(page: 1, pages: 2), "b"));
        Assert.Empty(registry.Read("a"));
        Assert.Empty(registry.Read("b"));
        Assert.Null(Put(Page(page: 1, pages: 2)));
        var held = registry.Read("a");
        Assert.Equal(2, held.Count);
        Assert.All(held, r => Assert.Equal(9007199254740993, JsonDocument.Parse(r.Json).RootElement
            .GetProperty("view").GetProperty("revision").GetInt64()));
        Assert.Empty(registry.Read("b"));
    }

    [Theory]
    [InlineData("view.scope", "\"other\"")]
    [InlineData("view.generation", "\"other\"")]
    [InlineData("view.revision", "9007199254740994")]
    [InlineData("view.complete", "false")]
    [InlineData("view.page.snapshot", "\"other\"")]
    [InlineData("groups", "2")]
    public void A_page_cannot_join_a_set_with_a_different_signed_fence(string path, string value)
    {
        Assert.Null(Put(Page(page: 0, pages: 2)));
        var next = Page(page: 1, pages: 2);
        Set(next, path, value);
        if (path == "view.complete") { next["truncated"] = true; }
        next["shards"]![0]!["view"] = next["view"]!.DeepClone();
        Assert.Equal("conflict", Put(next));
        Assert.Empty(registry.Read("a"));
        Assert.Null(Put(Page(page: 1, pages: 2)));
    }

    [Fact]
    public void Rising_transport_sequences_cannot_replay_or_roll_back_a_signed_view_revision()
    {
        Assert.Null(Put(Page(revision: long.MaxValue)));
        Assert.Equal("stale", Put(Page(seq: 2, revision: long.MaxValue)));
        Assert.Equal("stale", Put(Page(seq: 3, revision: 1)));
        var newer = Page(seq: 4, revision: 0);
        newer["view"]!["generation"] = "stream-b";
        newer["shards"]![0]!["view"] = newer["view"]!.DeepClone();
        Assert.Null(Put(newer));
    }

    [Theory]
    [InlineData("sig", "null")]
    [InlineData("sig", "\"abc\"")]
    [InlineData("sig", "\"MAYCAQECAQE=\"")]
    [InlineData("view.extra", "true")]
    [InlineData("view.scope", "\"../private\"")]
    [InlineData("view.revision", "-1")]
    [InlineData("view.revision", "9223372036854775808")]
    [InlineData("view.revision", "1.5")]
    [InlineData("view.complete", "null")]
    [InlineData("view.complete", "false")]
    [InlineData("view.page.index", "1")]
    [InlineData("view.page.complete", "false")]
    [InlineData("view.page.next", "\"unexpected\"")]
    [InlineData("view.page.extra", "true")]
    [InlineData("groups", "-1")]
    [InlineData("groups", "0")]
    [InlineData("manifest.0.extra", "true")]
    [InlineData("manifest.0.part", "-1")]
    [InlineData("manifest.0.parts", "0")]
    [InlineData("manifest.0.parts", "2147483648")]
    [InlineData("manifest.0.bytes", "8193")]
    [InlineData("manifest.0.bytes", "0")]
    [InlineData("manifest.0.bytes", "12")]
    [InlineData("manifest.0.sha256", "\"bad\"")]
    [InlineData("shards.0.extra", "true")]
    [InlineData("shards.0.part", "1")]
    [InlineData("shards.0.group", "\"other\"")]
    [InlineData("shards.0.data", "\"eA== \"")]
    [InlineData("shards.0.data", "\"eB==\"")]
    [InlineData("shards.0.data", "\"eyJ2YWx1ZSI6IngifR==\"")]
    [InlineData("shards.0.data", "\"eyJ2YWx1ZSI6IngifQ== \"")]
    [InlineData("shards.0.data", "\"fyJ2YWx1ZSI6IngifQ==\"")]
    [InlineData("shards.0.data", "\"eA==\"")]
    [InlineData("shards.0.view.scope", "\"other\"")]
    [InlineData("shards.0.view.revision", "9007199254740993.0")]
    [InlineData("shards.0.view.page.index", "0e0")]
    [InlineData("sessions", "[]")]
    [InlineData("manifest", "[]")]
    [InlineData("shards", "[]")]
    [InlineData("view", "null")]
    public void Malformed_or_unlisted_envelope_fields_never_enter_staging(string path, string value)
    {
        var page = Page();
        Set(page, path, value);
        if (path.StartsWith("view.", StringComparison.Ordinal)) { page["shards"]![0]!["view"] = page["view"]!.DeepClone(); }
        Assert.Equal("bad-record", Put(page));
        Assert.Null(Put(Page()));
    }

    [Fact]
    public void Empty_and_incomplete_views_are_explicit_and_never_legacy_successes()
    {
        var empty = Page();
        empty["groups"] = 0; empty["manifest"] = new JsonArray(); empty["shards"] = new JsonArray();
        Assert.Null(Put(empty));
        var partial = Page(seq: 2, revision: 9007199254740994);
        partial["view"]!["complete"] = false; partial["truncated"] = true;
        partial["shards"]![0]!["view"] = partial["view"]!.DeepClone();
        Assert.Null(Put(partial));
        Assert.True(JsonDocument.Parse(Assert.Single(registry.Read("a")).Json).RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Shard_envelopes_keep_the_sixteen_KiB_signed_record_budget()
    {
        var page = Page();
        var json = page.ToJsonString();
        using var oversized = JsonDocument.Parse(json.Insert(1, new string(' ', 16 * 1024)));
        Assert.Equal("too-large", registry.Put("a", "m", oversized.RootElement));
        Assert.Null(Put(Page()));
    }

    [Fact]
    public void Pages_refuse_a_fifth_descriptor_or_duplicate_part()
    {
        var page = Page();
        page["groups"] = 5;
        var manifest = page["manifest"]!.AsArray(); var shards = page["shards"]!.AsArray();
        for (var i = 1; i < 5; i++)
        {
            manifest.Add(manifest[0]!.DeepClone()); shards.Add(shards[0]!.DeepClone());
            manifest[i]!["group"] = $"group-{i}"; shards[i]!["group"] = $"group-{i}";
        }
        Assert.Equal("bad-record", Put(page));
        manifest.RemoveAt(4); shards.RemoveAt(4); page["groups"] = 4;
        Assert.Null(Put(page));
        var duplicate = Page(seq: 2, revision: 9007199254740994);
        duplicate["manifest"]!.AsArray().Add(duplicate["manifest"]![0]!.DeepClone());
        duplicate["shards"]!.AsArray().Add(duplicate["shards"]![0]!.DeepClone());
        Assert.Equal("bad-record", Put(duplicate));
    }

    [Fact]
    public void Duplicates_missing_members_and_forged_machine_bindings_are_refused()
    {
        var json = Page().ToJsonString();
        foreach (var bad in new[] { json.Replace("\"groups\":1", "\"groups\":1,\"groups\":1", StringComparison.Ordinal),
            json.Replace("\"scope\":\"scope-a\"", "\"scope\":\"scope-a\",\"scope\":\"scope-a\"", StringComparison.Ordinal),
            json.Replace("\"groups\":1,", "", StringComparison.Ordinal),
            json.Replace("\"machine\":\"m\"", "\"machine\":\"other\"", StringComparison.Ordinal) })
        { Assert.Equal("bad-record", registry.Put("a", "m", JsonDocument.Parse(bad).RootElement)); }
        Assert.Null(Put(Page()));
        var replay = Page(seq: 2);
        replay.Remove("view"); replay.Remove("groups"); replay.Remove("manifest"); replay.Remove("shards");
        replay["sessions"] = new JsonArray();
        Assert.Equal("stale", Put(replay));
    }

    [Fact]
    public void Pending_and_erased_views_keep_their_ordering_watermark()
    {
        Assert.Null(Put(Page(page: 0, pages: 2, revision: 10)));
        Assert.Equal("stale", Put(Page(seq: 2, revision: 9)));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty(registry.Read("a"));
        Assert.Equal("stale", Put(Page(seq: 3, revision: 10)));
        Assert.Null(Put(Page(seq: 4, revision: 11)));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.False(Assert.Single(registry.Read("a")).Fresh);
        Assert.Equal("stale", Put(Page(seq: 5, revision: 11)));
    }

    [Fact]
    public void Shard_sets_past_the_legacy_page_count_stage_incrementally_and_commit_whole()
    {
        Assert.Null(Put(Page(page: 0, pages: int.MaxValue)));
        Assert.Empty(registry.Read("a"));
        for (var page = 0; page < 40; page++) { Assert.Null(Put(Page(seq: 2, page: page, pages: 40, revision: 9007199254740994))); }
        Assert.Equal(40, registry.Read("a").Count);
        var legacy = Page(seq: 3, pages: 40, revision: 9007199254740995);
        legacy.Remove("view"); legacy.Remove("groups"); legacy.Remove("manifest"); legacy.Remove("shards");
        legacy["sessions"] = new JsonArray();
        Assert.Equal("too-large", Put(legacy));
    }

    [Fact]
    public void A_set_over_the_machine_byte_cap_is_refused_with_backpressure_and_never_trimmed_or_shown()
    {
        Assert.Null(Put(Page()));
        const int pages = 1000;
        var charged = 0L;
        string? refused = null;
        for (var page = 0; page < pages && refused is null; page++)
        {
            var next = Page(seq: 2, page: page, pages: pages, revision: 9007199254740994, bytes: 8192);
            var size = Encoding.UTF8.GetByteCount(JsonSerializer.SerializeToElement(next).GetRawText());
            if ((refused = Put(next)) is null) { charged += size; }
            else { Assert.True(charged + size > RosterFields.MaxMachineBytes); }
        }
        Assert.Equal("backpressure", refused);
        Assert.True(charged <= RosterFields.MaxMachineBytes);
        // The committed revision stays whole and visible; the arriving set is neither trimmed to fit nor shown.
        Assert.Equal(9007199254740993, JsonDocument.Parse(Assert.Single(registry.Read("a")).Json).RootElement
            .GetProperty("view").GetProperty("revision").GetInt64());
        Assert.Equal("backpressure", Put(Page(seq: 2, page: pages - 1, pages: pages, revision: 9007199254740994, bytes: 8192)));
        // Another account's machine of the same id keeps its own budget.
        for (var page = 0; page < 2; page++) { Assert.Null(Put(Page(seq: 2, page: page, pages: 2, revision: 9007199254740994, bytes: 8192), "b")); }
        Assert.Equal(2, registry.Read("b").Count);
        Assert.Null(Put(Page(seq: 3, revision: 9007199254740995)));
        Assert.Single(registry.Read("a"));
    }

    [Fact]
    public void Public_working_counts_are_unavailable_until_they_can_assemble_shards()
    {
        Assert.Null(Put(Page()));
        var metric = PublicFleetStats.Reduce(registry.Read("a"), clock.GetUtcNow());
        Assert.Equal(PublicFleetStats.Unavailable, metric.State);
        Assert.Null(metric.ByRole.Builders);
    }

    [Fact]
    public void Recovery_can_confirm_the_same_view_but_cannot_roll_it_back()
    {
        Assert.Null(Put(Page(revision: 10)));
        var recovered = new SessionRegistry(clock);
        Assert.Equal(1, recovered.Rehydrate(registry.Snapshot().Select(r => (r.Account, r.Machine, r.Json, (DateTimeOffset?)r.ReceivedAt))));
        Assert.True(recovered.IsStale("a", "m"));
        Assert.Equal("stale", recovered.Put("a", "m", JsonSerializer.SerializeToElement(Page(seq: 2, revision: 9))));
        Assert.Null(recovered.Put("a", "m", JsonSerializer.SerializeToElement(Page(seq: 2, revision: 10))));
        Assert.False(recovered.IsStale("a", "m"));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_shard_page_without_a_companion_refuses_subscribers_and_reads_offline_to_other_readers()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        await using var watcher = await relay.ConnectAsync(token, "watcher", "app");
        watcher.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot is not null, "baseline before the shard");
        var page = Page(); page["machine"] = host.Id;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(page));
        await watcher.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RegistryStreamProtocol.UpdateNeeded, watcher.Relay.CloseReason);
        // A read never fails whole (registryShardsV1): without a companion the machine reads offline, never a page.
        await using var reader = await relay.ConnectAsync(token, "reader", "app");
        var row = Assert.Single(await reader.Relay.RegistryGetAsync(), f => f.TryGetProperty("machine", out var m) && m.GetString() == host.Id);
        Assert.False(row.GetProperty("online").GetBoolean());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("record").ValueKind);
    }

    // registryShardsV1: the host's signed legacy companion, put just before its shard set at the same revision.
    static JsonObject CompanionOf(JsonObject page, string? machine = null)
    {
        var companion = new JsonObject
        {
            ["v"] = 1, ["machine"] = machine ?? "m", ["epoch"] = page["epoch"]!.DeepClone(), ["seq"] = page["seq"]!.DeepClone(), ["at"] = page["at"]!.DeepClone(),
            ["truncated"] = true, ["sessions"] = new JsonArray(), ["sig"] = Codec.Base64Url(P256.Der(1, 1)),
        };
        return companion;
    }

    [Fact]
    public void A_companion_pairs_with_its_shard_set_and_is_never_shown_alone_over_a_held_view()
    {
        // First revision: nothing held, so the companion commits as an ordinary record, then its set replaces and keeps it.
        Assert.Null(Put(CompanionOf(Page(seq: 1))));
        Assert.Null(Put(Page(seq: 1, page: 0, pages: 2, revision: 10)));
        Assert.Null(Put(Page(seq: 1, page: 1, pages: 2, revision: 10)));
        Assert.Equal(2, registry.Read("a").Count);
        Assert.Equal(JsonSerializer.Serialize(CompanionOf(Page(seq: 1))), registry.Legacy("a", "m"));
        // A held view: the next companion is staged, the held set stays visible and keeps its own companion until the next set.
        Assert.Null(Put(CompanionOf(Page(seq: 2))));
        Assert.Equal(2, registry.Read("a").Count);
        Assert.Equal(JsonSerializer.Serialize(CompanionOf(Page(seq: 1))), registry.Legacy("a", "m"));
        Assert.Null(Put(Page(seq: 2, revision: 11)));
        Assert.Single(registry.Read("a"));
        Assert.Equal(JsonSerializer.Serialize(CompanionOf(Page(seq: 2))), registry.Legacy("a", "m"));
        // A companion alone never replaces a held view; a whole legacy record or a non-truncated one is still stale.
        Assert.Null(Put(CompanionOf(Page(seq: 3))));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(Put(CompanionOf(Page(seq: 4))));
        Assert.Contains("view", Assert.Single(registry.Read("a")).Json);
        var whole = CompanionOf(Page(seq: 5)); whole["truncated"] = false;
        Assert.Equal("stale", Put(whole));
        // A staged companion is for its own revision only, and never for an older one.
        Assert.Equal("stale", Put(CompanionOf(Page(seq: 3))));
        Assert.Null(Put(Page(seq: 6, revision: 12)));
        Assert.Null(registry.Legacy("a", "m"));
    }

    // Review (self, gpt): a staged companion keeps a displaced set's view watermark, and an expired record never pairs.
    [Fact]
    public void A_companion_keeps_the_pending_view_watermark_and_an_expired_record_never_pairs()
    {
        Assert.Null(Put(Page(seq: 1, revision: 10)));
        Assert.Null(Put(Page(seq: 2, page: 0, pages: 2, revision: 20)));
        Assert.Null(Put(CompanionOf(Page(seq: 3))));
        Assert.Equal("stale", Put(Page(seq: 3, revision: 11)));
        Assert.Contains("\"revision\":10", Assert.Single(registry.Read("a")).Json);

        store = new(clock);
        Assert.Null(Put(CompanionOf(Page(seq: 1))));
        // No read or sweep in between: an expired record never pairs, even before it is erased.
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("stale", Put(Page(seq: 1, revision: 10)));
        Assert.Null(Put(Page(seq: 2, revision: 10)));
        Assert.Null(registry.Legacy("a", "m"));
    }

    // Review (self, gpt): an interrupted first shard set never blocks the host's next companion-first publication.
    [Fact]
    public void An_interrupted_first_shard_set_does_not_block_the_next_publication()
    {
        Assert.Null(Put(CompanionOf(Page(seq: 1))));
        Assert.Null(Put(Page(seq: 1, page: 0, pages: 2, revision: 10)));
        Assert.Null(Put(CompanionOf(Page(seq: 2))));
        Assert.Equal("stale", Put(Page(seq: 2, revision: 9)));
        Assert.Null(Put(CompanionOf(Page(seq: 3))));
        Assert.Null(Put(Page(seq: 3, revision: 11)));
        Assert.Equal(JsonSerializer.Serialize(CompanionOf(Page(seq: 3))), registry.Legacy("a", "m"));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(Put(Page(seq: 4, page: 0, pages: 2, revision: 12)));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(Put(CompanionOf(Page(seq: 5))));
        Assert.Null(Put(Page(seq: 5, revision: 13)));
        Assert.Equal(JsonSerializer.Serialize(CompanionOf(Page(seq: 5))), registry.Legacy("a", "m"));
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_old_reader_still_sees_every_machine_when_one_publishes_shards_with_a_companion()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var sharded = await relay.ConnectAsync(token, "sharded", "host");
        await using var plain = await relay.ConnectAsync(token, "plain", "host");
        await using var old = await relay.ConnectAsync(token, "old", "app");
        old.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => old.Relay.RegistrySnapshot is not null, "baseline");
        Assert.Contains(RegistryStreamProtocol.ShardsCapability, sharded.Relay.Capabilities);
        var legacy = CompanionOf(Page(seq: 1), plain.Id); legacy["truncated"] = false;
        await plain.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(legacy));
        var page = Page(seq: 1); page["machine"] = sharded.Id;
        await sharded.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(CompanionOf(page, sharded.Id)));
        await sharded.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(page));
        page = Page(seq: 2, revision: 9007199254740994); page["machine"] = sharded.Id;
        await sharded.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(CompanionOf(page, sharded.Id)));
        await sharded.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(page));
        // The old subscriber keeps its stream (the companion on each shard revision), and an old read lists both machines.
        await Wait.UntilAsync(() => old.Relay.RegistrySnapshot is { } s && s.Frames.Any(f => f.GetProperty("machine").GetString() == sharded.Id && f.GetProperty("record").ValueKind == JsonValueKind.Object
            && f.GetProperty("record").GetProperty("seq").GetInt64() == 2), "the second companion streamed");
        Assert.False(old.Relay.Completion.IsCompleted);
        await using var reader = await relay.ConnectAsync(token, "reader", "app");
        var read = (await reader.Relay.RegistryGetAsync()).Where(f => f.TryGetProperty("machine", out _)).ToList();
        Assert.Equal(new[] { plain.Id, sharded.Id }.Order(StringComparer.Ordinal), read.Select(f => f.GetProperty("machine").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(read, f => Assert.True(f.GetProperty("online").GetBoolean()));
        var companion = Assert.Single(read, f => f.GetProperty("machine").GetString() == sharded.Id).GetProperty("record");
        Assert.True(companion.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, companion.GetProperty("seq").GetInt64());
        Assert.False(companion.TryGetProperty("view", out _));
    }
    // Cut 4 (#6128): one group's parts, hashed and placed as the page's only shard.
    static JsonObject WithGroup(JsonObject page, string data, string group = "group-a", int? part = null, int? parts = null)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        return WithGroupBytes(page, bytes, group, part, parts);
    }

    static JsonObject WithGroupBytes(JsonObject page, byte[] bytes, string group = "group-a", int? part = null, int? parts = null)
    {
        var descriptor = page["manifest"]![0]!; var shard = page["shards"]![0]!;
        descriptor["group"] = group; shard["group"] = group;
        if (part is { } p) { descriptor["part"] = p; shard["part"] = p; }
        if (parts is { } n) { descriptor["parts"] = n; }
        descriptor["bytes"] = bytes.Length; descriptor["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        shard["data"] = Convert.ToBase64String(bytes);
        return page;
    }

    [Fact]
    public void A_shard_set_commits_only_with_full_part_and_group_coverage()
    {
        // A part repeated on a later page, a part never sent, and joined bytes that are not one JSON value each refuse at
        // the last page; nothing commits and the arriving set is dropped, so the same revision can be sent whole again.
        Assert.Null(Put(WithGroup(Page(page: 0, pages: 2), "[1", part: 0, parts: 2)));
        Assert.Equal("bad-record", Put(WithGroup(Page(page: 1, pages: 2), ",1]", part: 0, parts: 2)));
        Assert.Empty(registry.Read("a"));
        Assert.Null(Put(WithGroup(Page(page: 0, pages: 2), "[1", part: 0, parts: 3)));
        Assert.Equal("bad-record", Put(WithGroup(Page(page: 1, pages: 2), ",1]", part: 1, parts: 3)));
        Assert.Null(Put(Page(page: 0, pages: 2)));
        Assert.Equal("bad-record", Put(WithGroup(Page(page: 1, pages: 2), ",1", part: 1, parts: 2)));
        Assert.Empty(registry.Read("a"));
        Assert.Null(Put(Page(page: 0, pages: 2)));
        Assert.Null(Put(Page(page: 1, pages: 2)));
        Assert.Equal(2, registry.Read("a").Count);
    }

    [Fact]
    public void A_code_point_may_cross_pages_but_the_joined_group_must_be_strict_utf8()
    {
        var text = Encoding.UTF8.GetBytes("\"\u00e9\"");
        Assert.Null(Put(WithGroupBytes(Page(page: 0, pages: 2), text[..2], part: 0, parts: 2)));
        Assert.Null(Put(WithGroupBytes(Page(page: 1, pages: 2), text[2..], part: 1, parts: 2)));
        Assert.Equal(2, registry.Read("a").Count);
        Assert.Null(Put(WithGroupBytes(Page(seq: 2, page: 0, pages: 2, revision: 9007199254740994), text[..2], part: 0, parts: 2)));
        Assert.Equal("bad-record", Put(WithGroupBytes(Page(seq: 2, page: 1, pages: 2, revision: 9007199254740994), [0xff, (byte)'"'], part: 1, parts: 2)));
        Assert.Equal(9007199254740993, JsonDocument.Parse(registry.Read("a")[0].Json).RootElement.GetProperty("view").GetProperty("revision").GetInt64());
    }

    [Theory]
    [InlineData(true, "bad-record")]
    [InlineData(false, null)]
    public void A_complete_view_must_carry_every_declared_group(bool complete, string? expected)
    {
        var page = Page();
        page["groups"] = 2;
        page["view"]!["complete"] = complete; page["truncated"] = !complete;
        page["shards"]![0]!["view"] = page["view"]!.DeepClone();
        Assert.Equal(expected, Put(page));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Shard_aware_readers_stream_a_set_on_contiguous_revisions_and_read_it_whole_after_reconnecting()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        await using var watcher = await relay.ConnectAsync(token, "watcher", "app", registryShards: true);
        await using var legacy = await relay.ConnectAsync(token, "legacy", "app");
        var frames = new List<JsonElement>();
        watcher.Relay.Unhandled += f => { lock (frames) { frames.Add(f.Clone()); } };
        watcher.Relay.StartRegistryStream();
        legacy.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot is not null && legacy.Relay.RegistrySnapshot is not null, "baselines before the set");

        for (var page = 0; page < 3; page++) { var p = Page(page: page, pages: 3); p["machine"] = host.Id; await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(p)); }
        await Wait.UntilAsync(() => { lock (frames) { return frames.Count(f => f.GetProperty("t").GetString() == "registry-changed") == 3; } }, "three page frames");
        var changed = frames.Where(f => f.GetProperty("t").GetString() == "registry-changed").ToArray();
        // One frame per page, in page order, on consecutive stream revisions, all of one signed view revision.
        Assert.Equal([0, 1, 2], changed.Select(f => f.GetProperty("record").GetProperty("page").GetInt32()));
        Assert.Equal([1L, 1L], changed.Zip(changed.Skip(1), (a, b) => b.GetProperty("revision").GetInt64() - a.GetProperty("revision").GetInt64()));
        Assert.Single(changed.Select(f => f.GetProperty("record").GetProperty("view").GetProperty("revision").GetInt64()).Distinct());
        Assert.Null(watcher.Relay.RegistryStreamError);
        // A reader that does not assemble shards is refused, never shown a page.
        await legacy.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RegistryStreamProtocol.UpdateNeeded, legacy.Relay.CloseReason);

        // Disconnect and reconnect: the baseline read is the whole committed set, at or past the last streamed revision.
        await using var again = await relay.ConnectAsync(token, "watcher-again", "app", registryShards: true);
        var read = await again.Relay.RegistryGetAsync();
        Assert.Equal([0, 1, 2], read.Where(f => f.GetProperty("machine").GetString() == host.Id).Select(f => f.GetProperty("record").GetProperty("page").GetInt32()));
        Assert.All(read, f => Assert.True(f.GetProperty("revision").GetInt64() >= changed[^1].GetProperty("revision").GetInt64()));
    }
    // Cut 4 (#6128): a reader that misses a stream revision between shard pages resyncs from a baseline, never assembles across the gap.
    [Fact]
    public void A_gap_between_shard_page_frames_asks_the_reader_to_resync()
    {
        var cache = new RelayRegistryCache();
        var resyncs = 0;
        cache.ResyncNeeded += () => resyncs++;
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(),
            [JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 4, known = Array.Empty<object>() })]));
        JsonElement Frame(int page, long revision) => JsonSerializer.SerializeToElement(new
        { t = "registry-changed", machine = "m", online = true, record = Page(page: page, pages: 3), generation = "aaaaaaaaaaaaaaaa", revision });
        cache.ApplyChanged(Frame(0, 5));
        cache.ApplyChanged(Frame(1, 6));
        Assert.Equal(0, resyncs);
        cache.ApplyChanged(Frame(2, 8));
        Assert.Equal(1, resyncs);
        Assert.Null(cache.Snapshot);
    }
    // A refused record of any JSON shape is answered bad-record; the host keeps its socket and its committed set.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_non_object_record_is_refused_without_dropping_the_host()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        var page = Page(); page["machine"] = host.Id;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(page));
        foreach (var json in new[] { "null", "[]", "7" })
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => host.Relay.RegistryPutAsync(JsonDocument.Parse(json).RootElement));
            Assert.Contains("bad-record", error.Message);
        }
        await using var reader = await relay.ConnectAsync(token, "reader", "app", registryShards: true);
        Assert.Single(await reader.Relay.RegistryGetAsync(), f => f.GetProperty("machine").GetString() == host.Id);
    }
}