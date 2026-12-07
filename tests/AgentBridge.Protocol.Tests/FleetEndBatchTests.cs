using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetEndBatchTests
{
    const string Session = "12345678-1234-4234-8234-123456789abc";
    const string Short = "1234567812344234";

    static string Request(params string[] sessions) =>
        JsonSerializer.Serialize(new { sessions }, ProtocolJson.Options);

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public void A_batch_preserves_every_target_in_order_at_both_allowed_bounds(int count)
    {
        var sessions = Enumerable.Range(1, count).Select(i => i.ToString("x16")).ToArray();
        var json = Request(sessions);
        var request = JsonSerializer.Deserialize<FleetEndBatchRequest>(json, ProtocolJson.Options)!;
        Assert.Equal(sessions, request.Sessions);
        Assert.Equal(json, JsonSerializer.Serialize(request, ProtocolJson.Options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public void Empty_and_oversized_batches_refuse_with_a_size_reason(int count)
    {
        var sessions = Enumerable.Range(1, count).Select(i => i.ToString("x16")).ToArray();
        Assert.Contains("1 to 200", Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchRequest>(Request(sessions), ProtocolJson.Options)).Message);
    }

    [Theory]
    [InlineData(Session, Session)]
    [InlineData(Short, Short)]
    [InlineData(Session, Short)]
    [InlineData(Short, Session)]
    public void Repeated_targets_and_full_short_aliases_cannot_be_ended_twice(string first, string second)
    {
        Assert.Contains("duplicate", Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchRequest>(Request(first, second), ProtocolJson.Options)).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-session")]
    [InlineData("123456781234423A")]
    [InlineData("12345678-1234-4234-8234-123456789ABC")]
    [InlineData(" 1234567812344234")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("0000000000000000")]
    public void Invalid_and_empty_identities_are_not_batch_targets(string session) =>
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchRequest>(Request(session), ProtocolJson.Options));

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"sessions":null}""")]
    [InlineData("""{"sessions":"1234567812344234"}""")]
    [InlineData("""{"sessions":[null]}""")]
    [InlineData("""{"sessions":[42]}""")]
    [InlineData("""{"sessions":["1234567812344234"],"sessions":["2234567812344234"]}""")]
    [InlineData("""{"Sessions":["1234567812344234"]}""")]
    [InlineData("""{"sessions":["1234567812344234"],"confirm":"token"}""")]
    [InlineData("""{"sessions":["1234567812344234"],"force":true}""")]
    public void A_strict_request_cannot_smuggle_unknown_fields_or_confirmation_authority(string json) =>
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchRequest>(json, ProtocolJson.Options));

    [Fact]
    public void A_parsed_target_snapshot_cannot_be_replaced_by_later_caller_edits()
    {
        var sessions = new[] { Session };
        var request = FleetEndBatchRequest.Create(sessions);
        sessions[0] = "not-a-session";
        Assert.Equal(Session, Assert.Single(request.Sessions));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)request.Sessions)[0] = Short);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public void A_factory_validates_snapshot_size_when_the_caller_collection_changes(int snapshotCount) =>
        Assert.Contains("1 to 200", Assert.Throws<JsonException>(() =>
            FleetEndBatchRequest.Create(new ChangingSessions(snapshotCount))).Message);

    sealed class ChangingSessions(int snapshotCount) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => (index + 1).ToString("x16");
        public IEnumerator<string> GetEnumerator() => Enumerable.Range(1, snapshotCount)
            .Select(i => i.ToString("x16")).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData("ended", null)]
    [InlineData("already-ended", null)]
    [InlineData("refused", "busy")]
    [InlineData("refused", "person-required")]
    [InlineData("refused", "scope")]
    [InlineData("unproved", null)]
    public void Each_closed_result_round_trips_with_its_exact_target_and_refusal_code(string outcome, string? reason)
    {
        var result = FleetEndBatchResult.Create(Session, outcome, reason);
        var json = JsonSerializer.Serialize(result, ProtocolJson.Options);
        var read = JsonSerializer.Deserialize<FleetEndBatchResult>(json, ProtocolJson.Options)!;
        Assert.Equal((Session, outcome, reason), (read.Session, read.Outcome, read.Reason));
        Assert.Equal(json, JsonSerializer.Serialize(read, ProtocolJson.Options));
    }

    [Theory]
    [InlineData("accepted", null)]
    [InlineData("unconfirmed", null)]
    [InlineData("failed", null)]
    [InlineData("Ended", null)]
    [InlineData("refused", null)]
    [InlineData("refused", "")]
    [InlineData("refused", "busy working")]
    [InlineData("refused", "busy\n")]
    [InlineData("refused", "-busy")]
    [InlineData("refused", "busy--working")]
    [InlineData("refused", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("ended", "busy")]
    [InlineData("already-ended", "busy")]
    [InlineData("unproved", "busy")]
    public void Unknown_success_shapes_and_inconsistent_refusals_never_become_results(string outcome, string? reason)
    {
        Assert.Throws<JsonException>(() => FleetEndBatchResult.Create(Session, outcome, reason));
        var json = JsonSerializer.Serialize(new { session = Session, outcome, reason });
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchResult>(json, ProtocolJson.Options));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"session":"1234567812344234","outcome":0}""")]
    [InlineData("""{"session":"1234567812344234","outcome":"ended","outcome":"unproved"}""")]
    [InlineData("""{"session":"1234567812344234","outcome":"refused","reason":"busy","reason":"scope"}""")]
    [InlineData("""{"session":"1234567812344234","outcome":"ended","forced":true}""")]
    [InlineData("""{"session":"not-a-session","outcome":"ended"}""")]
    public void Malformed_or_ambiguous_receipts_are_rejected_instead_of_claiming_an_end(string json) =>
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<FleetEndBatchResult>(json, ProtocolJson.Options));

    [Fact]
    public void A_mixed_response_keeps_refusal_and_uncertainty_separate_from_proven_ends()
    {
        var results = new[]
        {
            FleetEndBatchResult.Create("1111111111111111", "ended"),
            FleetEndBatchResult.Create("2222222222222222", "already-ended"),
            FleetEndBatchResult.Create("3333333333333333", "refused", "busy"),
            FleetEndBatchResult.Create("4444444444444444", "refused", "person-required"),
            FleetEndBatchResult.Create("5555555555555555", "unproved"),
        };
        var json = JsonSerializer.Serialize(results, ProtocolJson.Options);
        var read = JsonSerializer.Deserialize<FleetEndBatchResult[]>(json, ProtocolJson.Options)!;
        Assert.Equal(results.Select(r => (r.Session, r.Outcome, r.Reason)),
            read.Select(r => (r.Session, r.Outcome, r.Reason)));
    }
}
