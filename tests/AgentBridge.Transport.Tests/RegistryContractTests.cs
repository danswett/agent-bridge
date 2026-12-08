using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryContractTests
{
    static JsonObject Record(int count = 1) => new()
    {
        ["v"] = 1, ["machine"] = "machine", ["epoch"] = "0123456789abcdef", ["seq"] = 1,
        ["at"] = "2026-11-17T20:00:00Z", ["truncated"] = false,
        ["sessions"] = new JsonArray(Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.ToString("x16"), ["node"] = "agent_bridge_" + i.ToString("x16"),
            ["state"] = "working", ["since"] = "2026-11-17T19:00:00Z",
        }).ToArray()),
    };

    static string? Check(JsonObject record) =>
        RosterFields.Check(JsonSerializer.SerializeToElement(record), "machine", out _, out _, out _);

    [Theory]
    [InlineData("model", "\"gpt-6.1-sol\"", null)]
    [InlineData("model", "\"opus[1m]\"", null)]
    [InlineData("model", "null", "bad-record")]
    [InlineData("model", "\"\"", "bad-record")]
    [InlineData("model", "42", "bad-record")]
    [InlineData("model", "\"private prompt text\"", "bad-record")]
    [InlineData("model", "\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":200000,\"usedTokens\":50000,\"percent\":25,\"coverage\":\"complete\"}", null)]
    [InlineData("contextUse", "{\"windowTokens\":9223372036854775807,\"usedTokens\":0,\"percent\":0,\"coverage\":\"partial\"}", null)]
    [InlineData("contextUse", "{\"windowTokens\":0,\"usedTokens\":0,\"percent\":0,\"coverage\":\"unknown\"}", null)]
    [InlineData("contextUse", "null", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":-1,\"usedTokens\":0,\"percent\":0,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":-1,\"percent\":0,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":9223372036854775808,\"usedTokens\":0,\"percent\":0,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0.5,\"percent\":50,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":101,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":-1,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":1e309,\"coverage\":\"complete\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":0,\"coverage\":\"guessed\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":0}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":0,\"coverage\":\"complete\",\"prompt\":\"private\"}", "bad-record")]
    [InlineData("contextUse", "{\"windowTokens\":1,\"usedTokens\":0,\"percent\":0,\"percent\":0,\"coverage\":\"complete\"}", "bad-record")]
    public void Model_and_context_vectors_accept_only_bounded_known_shapes(string field, string raw, string? error)
    {
        var record = Record();
        var json = JsonSerializer.Serialize(record).Replace("\"state\":\"working\"", $"\"{field}\":{raw},\"state\":\"working\"", StringComparison.Ordinal);
        Assert.Equal(error, RosterFields.Check(JsonSerializer.Deserialize<JsonElement>(json), "machine", out _, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-11-17T18:00:00Z")]
    [InlineData("2024-02-29T23:59:59Z")]
    public void Legacy_sessions_and_optional_UTC_whole_second_process_starts_are_accepted(string? startedAt)
    {
        var record = Record();
        if (startedAt is not null) { record["sessions"]![0]!["startedAt"] = startedAt; }
        Assert.Null(Check(record));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"2026-11-17T18:00:00+00:00\"")]
    [InlineData("\"2026-11-17T18:00:00.001Z\"")]
    [InlineData("\"2026-11-17T18:00:00z\"")]
    [InlineData("\"2026-02-29T18:00:00Z\"")]
    [InlineData("\"2026-11-17\"")]
    public void Process_starts_refuse_null_wrong_types_offsets_fractions_and_noncalendar_values(string raw)
    {
        var record = Record();
        record["sessions"]![0]!["startedAt"] = JsonNode.Parse(raw);
        Assert.Equal("bad-record", Check(record));
    }

    [Theory]
    [InlineData(59, 64)]
    [InlineData(64, 65)]
    [InlineData(0, 1)]
    public void Truncated_totals_count_all_usable_sessions_even_below_the_count_cap(int published, int total)
    {
        var record = Record(published);
        record["truncated"] = true;
        record["total"] = total;
        Assert.Null(Check(record));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, true)]
    [InlineData(1, 2, false)]
    public void Totals_must_exceed_the_published_count_and_only_describe_truncated_records(int published, int total, bool truncated)
    {
        var record = Record(published);
        record["truncated"] = truncated;
        record["total"] = total;
        Assert.Equal("bad-record", Check(record));
    }

    static string? CheckClaim(JsonNode? claim, bool present = true)
    {
        var record = Record();
        if (present) { record["sessions"]![0]!["claim"] = claim; }
        return Check(record);
    }

    [Theory]
    [InlineData("agent-bridge#5073|builder")]
    [InlineData("agent-bridge#4567|reviewer|923ad868|gpt")]
    public void A_fleet_grammar_claim_key_is_accepted(string claim) => Assert.Null(CheckClaim(claim));

    [Fact]
    public void A_claimed_row_can_await_an_answer()
    {
        var record = Record();
        record["sessions"]![0]!["state"] = "awaitingAnswer";
        record["sessions"]![0]!["claim"] = "agent-bridge#5073|builder";
        Assert.Null(Check(record));
    }

    [Fact]
    public void A_row_without_a_claim_or_with_the_longest_claim_is_accepted()
    {
        Assert.Null(CheckClaim(null, present: false));
        Assert.Null(CheckClaim(new string('k', AgentBridge.Protocol.LaunchClaims.MaxLength)));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("{\"key\":\"agent-bridge#1|builder\"}")]
    [InlineData("\"agent-bridge#1|builder \"")]
    [InlineData("\"agent-bridge#1|builder\\nprompt\"")]
    [InlineData("\"agent-bridge#1|caf\\u00e9\"")]
    public void A_malformed_claim_refuses_the_whole_record(string raw) =>
        Assert.Equal("bad-record", CheckClaim(JsonNode.Parse(raw)));

    [Fact]
    public void An_oversized_claim_refuses_the_whole_record() =>
        Assert.Equal("bad-record", CheckClaim(new string('k', AgentBridge.Protocol.LaunchClaims.MaxLength + 1)));

    [Fact]
    public void A_claim_with_a_lone_surrogate_refuses_the_record_rather_than_throwing()
    {
        var raw = Record().ToJsonString().Replace("\"id\":", "\"claim\":\"\\uD800\",\"id\":", StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("bad-record", RosterFields.Check(doc.RootElement, "machine", out _, out _, out _));
    }

    static JsonElement LongestRows(char fill)
    {
        var record = Record();
        record["truncated"] = true; record["total"] = 65; record["sig"] = new string('s', 256);
        var sessions = record["sessions"]!.AsArray();
        sessions.Clear();
        for (var i = 0; i < RosterFields.MaxSessions; i++)
        {
            sessions.Add(new JsonObject
            {
                ["id"] = i.ToString("x16"), ["node"] = "agent_bridge_" + i.ToString("x16"), ["name"] = new string(fill, RosterFields.MaxNameLength),
                ["state"] = "working", ["since"] = DateTimeOffset.UtcNow.ToString("o"), ["sessionId"] = Guid.NewGuid().ToString(),
                ["sessionRole"] = "one-shot", ["displayRole"] = "reviewer", ["claim"] = new string(fill, AgentBridge.Protocol.LaunchClaims.MaxLength),
            });
        }
        return JsonSerializer.SerializeToElement(record);
    }

    // A representative fixture, not a guarantee: '~' goes on the wire as one byte.
    [Fact]
    public void A_representative_sixty_four_row_record_with_the_longest_claims_names_and_roles_fits_the_record_cap()
    {
        var json = LongestRows('~');
        Assert.Null(new SessionRegistry(TimeProvider.System).Put("acct", "machine", json));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json.GetRawText()) <= RosterFields.MaxRecordBytes);
    }

    // The cap counts the JSON as sent: the default encoder sends '<' as \u003C, six bytes, so the same shape no longer fits.
    [Fact]
    public void Escaped_characters_count_against_the_record_cap_so_the_longest_escaped_rows_are_too_large()
    {
        var json = LongestRows('<');
        Assert.Contains("\\u003C", json.GetRawText(), StringComparison.Ordinal);
        Assert.Null(RosterFields.Check(json, "machine", out _, out _, out _));
        Assert.Equal("too-large", new SessionRegistry(TimeProvider.System).Put("acct", "machine", json));
    }
}
