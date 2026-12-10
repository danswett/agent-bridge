using System.Text.Json;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RelayRegistryCacheTests
{
    const string Generation = "0123456789abcdef";
    static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    static JsonElement Envelope(string fields, long revision = 10, string generation = Generation, string type = "registry") =>
        Json($$"""{"t":"{{type}}","generation":"{{generation}}","revision":{{revision}},{{fields[1..^1]}}}""");
    static JsonElement Part(string machine = "M", int part = 1, int of = 1) =>
        Envelope($$$"""{"machine":"{{{machine}}}","part":{{{part}}},"of":{{{of}}},"online":true,"record":{"sessions":[]}}""");
    static JsonElement End(long revision = 10, string generation = Generation) =>
        Envelope("""{"known":[{"machine":"M","name":"box","online":false,"lastSeen":"2026-11-30T00:00:00Z"},{"machine":"K","online":false}]}""", revision, generation);
    static JsonElement Delta(long revision = 11, string fields = """{"machine":"M","online":true,"record":{"sessions":[]}}""", string generation = Generation) =>
        Envelope(fields, revision, generation, "registry-changed");
    static RelayRegistryCache Current()
    {
        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Part(), End()]));
        return cache;
    }

    [Fact]
    public void Recovery_staleness_survives_baseline_metadata_and_clears_on_host_confirmation()
    {
        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Envelope("""{"machine":"M","part":1,"of":1,"online":true,"stale":true,"record":{"sessions":[]}}"""), End()]));
        Assert.True(cache.Snapshot!.Frames.Single(f => f.GetProperty("machine").GetString() == "M").GetProperty("stale").GetBoolean());
        cache.ApplyChanged(Delta());
        Assert.False(cache.Snapshot!.Frames.Single(f => f.GetProperty("machine").GetString() == "M").TryGetProperty("stale", out _));
    }

    [Fact]
    public void Baseline_merges_metadata_and_publishes_only_complete_unique_machines()
    {
        var cache = Current();
        var rows = cache.Snapshot!.Frames;
        Assert.Equal(2, rows.Length);
        var m = Assert.Single(rows.Where(f => f.GetProperty("machine").GetString() == "M"));
        Assert.True(m.GetProperty("online").GetBoolean());
        Assert.Equal("box", m.GetProperty("name").GetString());
        Assert.Equal("2026-11-30T00:00:00Z", m.GetProperty("lastSeen").GetString());
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Envelope("""{"known":[]}""")]));
        Assert.Empty(cache.Snapshot!.Frames);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("of")]
    [InlineData("watermark")]
    [InlineData("terminal")]
    [InlineData("generation")]
    [InlineData("shape")]
    [InlineData("empty")]
    [InlineData("unfinished")]
    [InlineData("machine")]
    [InlineData("revision")]
    public void Malformed_or_partial_baselines_fail_closed_once(string fault)
    {
        var frames = fault switch
        {
            "missing" => new[] { Part(of: 2), End() },
            "duplicate" => [Part(of: 2), Part("N", of: 2), End()],
            "of" => [Part(of: 2), Part("N", 2, 3), End()],
            "watermark" => [Part(), End(11)],
            "terminal" => [End(), End()],
            "generation" => [Part(), End(generation: "ABCDEF0123456789")],
            "empty" => [],
            "unfinished" => [Part()],
            "machine" => [Part(of: 2), Part(part: 2, of: 2), End()],
            "revision" => [End(-1)],
            _ => [Envelope("""{"known":{}}""")],
        };
        var cache = new RelayRegistryCache();
        var signals = 0;
        cache.ResyncNeeded += () => { Assert.Null(cache.Snapshot); signals++; };
        var lease = cache.BeginBaseline();
        Assert.False(cache.CompleteBaseline(lease, frames));
        Assert.False(cache.CompleteBaseline(lease, [End()]));
        cache.ApplyChanged(Delta());
        Assert.Equal(1, signals);
    }

    [Fact]
    public void Buffered_deltas_discard_covered_revisions_and_publish_newer_revisions_in_order()
    {
        var cache = new RelayRegistryCache();
        var lease = cache.BeginBaseline();
        cache.ApplyChanged(Delta(9));
        cache.ApplyChanged(Delta(10));
        cache.ApplyChanged(Delta(11, """{"machine":"M","removed":true}"""));
        cache.ApplyChanged(Delta(12, """{"machine":"N","online":true,"record":{}}"""));
        Assert.Null(cache.Snapshot);
        Assert.True(cache.CompleteBaseline(lease, [Part(), End()]));
        Assert.Equal(12, cache.Snapshot!.Revision);
        Assert.Equal(new[] { "K", "N" }, cache.Snapshot.Frames.Select(f => f.GetProperty("machine").GetString()).Order().ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Gaps_and_generation_changes_invalidate_live_or_bootstrapping_views(bool pending, bool generationChange)
    {
        var cache = Current();
        var signals = 0;
        cache.ResyncNeeded += () => signals++;
        var lease = pending ? cache.BeginBaseline() : 0;
        cache.ApplyChanged(Delta(generationChange ? 11 : 12, generation: generationChange ? "fedcba9876543210" : Generation));
        if (pending) { Assert.False(cache.CompleteBaseline(lease, [Part(), End()])); }
        Assert.Null(cache.Snapshot);
        cache.ApplyChanged(Delta(13));
        Assert.Equal(1, signals);
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [End()]));
    }

    [Fact]
    public void Old_events_do_not_roll_back_and_offline_removal_preserve_metadata_not_liveness()
    {
        var cache = Current();
        var old = cache.Snapshot!;
        cache.ApplyChanged(Delta(10, """{"machine":"M","removed":true}"""));
        Assert.Same(old, cache.Snapshot);
        cache.ApplyChanged(Delta(11, """{"machine":"M","online":false,"record":null}"""));
        var offline = Assert.Single(cache.Snapshot!.Frames.Where(f => f.GetProperty("machine").GetString() == "M"));
        Assert.False(offline.GetProperty("online").GetBoolean());
        Assert.Equal("box", offline.GetProperty("name").GetString());
        Assert.True(old.Frames.First(f => f.GetProperty("machine").GetString() == "M").GetProperty("online").GetBoolean());
        cache.ApplyChanged(Delta(12, """{"machine":"M","removed":true}"""));
        cache.ApplyChanged(Delta(13, """{"machine":"K","removed":true}"""));
        Assert.Empty(cache.Snapshot!.Frames);
    }

    [Fact]
    public void Replaced_leases_and_disconnect_cannot_resurrect_rows()
    {
        var cache = new RelayRegistryCache();
        var first = cache.BeginBaseline();
        var next = cache.BeginBaseline();
        Assert.NotEqual(first, next);
        Assert.False(cache.CompleteBaseline(first, [End()]));
        Assert.True(cache.CompleteBaseline(next, [End()]));
        var signals = 0;
        cache.ResyncNeeded += () => signals++;
        var cancelled = cache.BeginBaseline();
        cache.Invalidate();
        cache.ApplyChanged(Delta());
        Assert.False(cache.CompleteBaseline(cancelled, [End()]));
        Assert.Null(cache.Snapshot);
        Assert.Equal(0, signals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bootstrap_buffer_overflow_fails_closed_by_count_and_UTF8_bytes(bool bytes)
    {
        var cache = new RelayRegistryCache();
        var signals = 0;
        cache.ResyncNeeded += () => signals++;
        var lease = cache.BeginBaseline();
        var changes = bytes ? new[] { Delta(fields: """{"machine":"M","online":true,"record":{},"extra":""" + "\"" + new string('\u00e9', 1_100_000) + "\"}") }
            : Enumerable.Range(1, 257).Select(i => Delta(i)).ToArray();
        foreach (var change in changes) { cache.ApplyChanged(change); }
        Assert.Equal(1, signals);
        Assert.False(cache.CompleteBaseline(lease, [End()]));
        Assert.Null(cache.Snapshot);
    }

    [Fact]
    public void Retained_baseline_and_buffered_and_live_deltas_own_their_JSON_storage()
    {
        var cache = new RelayRegistryCache();
        var lease = cache.BeginBaseline();
        using (var doc = JsonDocument.Parse(Delta().GetRawText())) { cache.ApplyChanged(doc.RootElement); }
        using (var doc = JsonDocument.Parse(End().GetRawText())) { Assert.True(cache.CompleteBaseline(lease, [doc.RootElement])); }
        Assert.Equal("box", cache.Snapshot!.Frames.First(f => f.GetProperty("machine").GetString() == "M").GetProperty("name").GetString());
        using (var doc = JsonDocument.Parse(Delta(12).GetRawText())) { cache.ApplyChanged(doc.RootElement); }
        Assert.Equal(JsonValueKind.Object, cache.Snapshot!.Frames.First(f => f.GetProperty("machine").GetString() == "M").GetProperty("record").ValueKind);
        cache.ApplyChanged(Delta(13, """{"machine":"\ud800","online":true,"record":{}}"""));
        Assert.Null(cache.Snapshot);
    }
}
