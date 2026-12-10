using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryFieldsVectorTests
{
    sealed class OffsetClock(TimeProvider inner) : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Offset;
    }

    static JsonObject Vectors() => JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "testdata", "registry-fields.json")))!.AsObject();

    static object? RetainedJson(SessionRegistry registry)
    {
        var held = (IDictionary)typeof(SessionRegistry).GetField("held", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;
        var retained = Assert.Single(held.Values.Cast<object>());
        return Assert.Single((string[])retained.GetType().GetProperty("Pages")!.GetValue(retained)!);
    }

    static JsonObject Record(JsonObject vectors, JsonObject? changes = null)
    {
        var record = vectors["record"]!.DeepClone().AsObject();
        if (changes?["record"] is JsonObject fields)
        {
            foreach (var field in fields) { record[field.Key] = field.Value?.DeepClone(); }
        }
        if (changes?["session"] is JsonObject session)
        {
            foreach (var field in session) { record["sessions"]![0]![field.Key] = field.Value?.DeepClone(); }
        }
        return record;
    }

    [Fact]
    public void Shared_fields_accept_optional_whole_second_starts_and_count_relative_totals()
    {
        var vectors = Vectors();
        foreach (var item in vectors["validation"]!.AsArray())
        {
            var test = item!.AsObject();
            var error = RosterFields.Check(JsonSerializer.SerializeToElement(Record(vectors, test)),
                vectors["machine"]!.GetValue<string>(), out _, out _, out _);
            Assert.True(error == test["error"]?.GetValue<string>(), test["name"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Shared_lifetimes_replace_omitted_sessions_clear_empty_lists_and_drop_disconnected_hosts()
    {
        var vectors = Vectors();
        foreach (var item in vectors["lifetime"]!.AsArray())
        {
            var test = item!.AsObject();
            var clock = new FakeTimeProvider(DateTimeOffset.Parse(vectors["now"]!.GetValue<string>()));
            var registry = new SessionRegistry(clock);
            var machine = vectors["machine"]!.GetValue<string>();
            Assert.Null(registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(Record(vectors))));
            var replacement = Record(vectors);
            replacement["seq"] = 2;
            replacement["sessions"] = test["sessions"]!.DeepClone();
            Assert.Null(registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(replacement)));
            using var read = JsonDocument.Parse(Assert.Single(registry.Read("fixture-account")).Json);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(test["sessions"]),
                read.RootElement.GetProperty("sessions")));
            Assert.True(registry.Drop("fixture-account", machine));
            Assert.Empty(registry.Read("fixture-account"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_expiry_erases_session_payloads_but_keeps_last_seen_and_replay_watermarks(bool sweepFirst)
    {
        var vectors = Vectors();
        var start = DateTimeOffset.Parse(vectors["now"]!.GetValue<string>());
        foreach (var item in vectors["expiry"]!.AsArray())
        {
            var test = item!.AsObject();
            var clock = new FakeTimeProvider(start);
            var time = new OffsetClock(clock);
            var registry = new SessionRegistry(time);
            var machine = vectors["machine"]!.GetValue<string>();
            var record = Record(vectors, test);
            Assert.Null(registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(record)));
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.True(Assert.Single(registry.Read("fixture-account")).Fresh);
            clock.Advance(TimeSpan.FromSeconds(test["seconds"]!.GetValue<int>() - 60));
            if (sweepFirst)
            {
                Assert.True(registry.MarkExpired("fixture-account", machine));
                Assert.Equal(test["reads"]!.ToJsonString(), RetainedJson(registry));
            }
            var row = Assert.Single(registry.Read("fixture-account"));
            Assert.Equal(start, row.LastSeen);
            Assert.False(row.Fresh);
            Assert.Equal(test["reads"]!.ToJsonString(), row.Json);
            Assert.Equal(row.Json, RetainedJson(registry));
            Assert.Equal(row, Assert.Single(registry.Read("fixture-account")));
            Assert.Equal("stale", registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(record)));
            Assert.Equal(!sweepFirst, registry.MarkExpired("fixture-account", machine));
            time.Offset = -TimeSpan.FromSeconds(test["seconds"]!.GetValue<int>());
            Assert.False(Assert.Single(registry.Read("fixture-account")).Fresh);
            record["seq"] = 2;
            Assert.Null(registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(record)));
            Assert.True(Assert.Single(registry.Read("fixture-account")).Fresh);
            Assert.Empty(registry.Read("other-fixture-account"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_expiry_announces_erased_records_once_after_clock_rollback(bool enumerateFirst)
    {
        var vectors = Vectors();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse(vectors["now"]!.GetValue<string>()));
        var time = new OffsetClock(clock);
        var machine = vectors["machine"]!.GetValue<string>();
        foreach (var item in vectors["expiry"]!.AsArray())
        {
            var test = item!.AsObject();
            var registry = new SessionRegistry(time);
            Assert.Null(registry.Put("fixture-account", machine, JsonSerializer.SerializeToElement(Record(vectors, test))));
            time.Offset = TimeSpan.FromSeconds(test["seconds"]!.GetValue<int>());
            Assert.False(Assert.Single(registry.Read("fixture-account")).Fresh);
            time.Offset = TimeSpan.Zero;
            Assert.False(Assert.Single(registry.Read("fixture-account")).Fresh);
            if (enumerateFirst) { Assert.Equal(("fixture-account", machine), Assert.Single(registry.Expired())); }
            Assert.True(registry.MarkExpired("fixture-account", machine));
            Assert.False(registry.MarkExpired("fixture-account", machine));
            Assert.Empty(registry.Expired());
        }
    }

    [Fact]
    public void Shared_offline_streams_keep_roster_metadata_and_reject_replayed_payloads()
    {
        var vectors = Vectors();
        var stream = vectors["stream"]!.AsObject();
        var cache = new RelayRegistryCache();
        var terminal = new JsonObject
        {
            ["t"] = "registry", ["generation"] = stream["generation"]!.DeepClone(),
            ["revision"] = stream["revision"]!.DeepClone(), ["known"] = stream["known"]!.DeepClone(),
        };
        var frame = new JsonObject
        {
            ["t"] = "registry", ["generation"] = stream["generation"]!.DeepClone(),
            ["revision"] = stream["revision"]!.DeepClone(), ["machine"] = vectors["machine"]!.DeepClone(),
            ["online"] = true, ["record"] = Record(vectors), ["part"] = 1, ["of"] = 1,
        };
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(),
            [JsonSerializer.SerializeToElement(frame), JsonSerializer.SerializeToElement(terminal)]));
        frame.Remove("part"); frame.Remove("of");
        frame["t"] = "registry-changed"; frame["revision"] = 11;
        frame["online"] = false; frame["record"] = null;
        cache.ApplyChanged(JsonSerializer.SerializeToElement(frame));
        var offline = Assert.Single(cache.Snapshot!.Frames);
        Assert.Equal("Fixture host", offline.GetProperty("name").GetString());
        Assert.Equal(stream["known"]![0]!["lastSeen"]!.GetValue<string>(), offline.GetProperty("lastSeen").GetString());
        Assert.Equal(JsonValueKind.Null, offline.GetProperty("record").ValueKind);
        frame["revision"] = 10; frame["online"] = true; frame["record"] = Record(vectors);
        cache.ApplyChanged(JsonSerializer.SerializeToElement(frame));
        Assert.Equal(11, cache.Snapshot.Revision);
        Assert.Equal(offline, Assert.Single(cache.Snapshot.Frames));
        cache.Invalidate();
        Assert.Null(cache.Snapshot);
    }
}
