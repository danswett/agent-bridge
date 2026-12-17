using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;
using Xunit;

public class TransientErrorTests
{
    // #1843: four sessions on 2026-11-10 stopped on these exact data fields.
    const string EmptyResponse = """{"errorType":"query","message":"No response was returned. Send your message again to retry."}""";

    [Fact]
    public void The_recorded_empty_response_is_eligible_for_host_retry()
    {
        using var record = JsonDocument.Parse(EmptyResponse);

        Assert.True(CopilotTurnErrors.CanRetry(record.RootElement));
        Assert.True(CopilotTurnErrors.EndsTurn(record.RootElement));
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("quota")]
    [InlineData("policy")]
    [InlineData("model_call")]
    [InlineData("hook")]
    [InlineData("execution")]
    [InlineData("network")]
    [InlineData("unknown")]
    [InlineData("")]
    public void Empty_response_words_do_not_make_other_error_types_retryable(string type)
    {
        var data = JsonNode.Parse(EmptyResponse)!;
        data["errorType"] = type;

        Assert.False(CopilotTurnErrors.CanRetry(JsonSerializer.SerializeToElement(data)));
    }

    [Theory]
    [InlineData("statusCode", "401")]
    [InlineData("statusCode", "403")]
    [InlineData("statusCode", "429")]
    [InlineData("statusCode", "\"401\"")]
    [InlineData("statusCode", "{}")]
    [InlineData("remediation", "\"sign_in\"")]
    [InlineData("remediation", "\"unknown\"")]
    [InlineData("remediation", "42")]
    [InlineData("code", "\"insufficient_quota\"")]
    [InlineData("code", "{}")]
    [InlineData("status", "402")]
    [InlineData("retryable", "false")]
    [InlineData("retryable", "true")]
    [InlineData("error", "\"unknown\"")]
    [InlineData("retryAfter", "30")]
    [InlineData("futureError", "\"synthetic_secret\"")]
    [InlineData("futureError", "null")]
    public void Structured_status_or_remediation_blocks_even_the_known_empty_response(string field, string value)
    {
        var data = JsonNode.Parse(EmptyResponse)!;
        data[field] = JsonNode.Parse(value);

        Assert.False(CopilotTurnErrors.CanRetry(JsonSerializer.SerializeToElement(data)));
    }

    [Theory]
    [InlineData("session event delivery failed: session host did not acknowledge the session.background_tasks_changed event within 120s")]
    [InlineData("No response was returned. Sign in again.")]
    [InlineData("Prefix: No response was returned. Send your message again to retry.")]
    [InlineData("No response was returned. Send your message again to retry. Quota exceeded.")]
    [InlineData("fetch failed")]
    [InlineData("ETIMEDOUT")]
    public void Unknown_messages_and_the_unrecoverable_host_wedge_are_not_retryable(string message)
    {
        Assert.False(CopilotTurnErrors.CanRetry(JsonSerializer.SerializeToElement(new { errorType = "query", message })));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"errorType":"query"}""")]
    [InlineData("""{"message":"No response was returned. Send your message again to retry."}""")]
    [InlineData("""{"errorType":3,"message":{}}""")]
    public void Missing_or_reshaped_error_fields_fail_closed(string json)
    {
        using var record = JsonDocument.Parse(json);

        Assert.False(CopilotTurnErrors.CanRetry(record.RootElement));
    }

    [Theory]
    [InlineData("errorType", "\"authorization\"")]
    [InlineData("message", "\"synthetic_secret\"")]
    [InlineData("statusCode", "402")]
    public void Duplicate_fields_cannot_hide_a_contradictory_failure(string field, string value)
    {
        var existing = field == "statusCode" ? EmptyResponse[..^1] + ",\"statusCode\":null}" : EmptyResponse;
        using var record = JsonDocument.Parse($"{{\"{field}\":{value},{existing[1..]}");
        Assert.False(CopilotTurnErrors.CanRetry(record.RootElement));
    }

    [Theory]
    [InlineData("""{"errorType":"authorization"}""", AgentFailureCause.Auth)]
    [InlineData("""{"statusCode":401}""", AgentFailureCause.Auth)]
    [InlineData("""{"statusCode":403}""", AgentFailureCause.Auth)]
    [InlineData("""{"statusCode":402,"remediation":"sign_in"}""", AgentFailureCause.Auth)]
    [InlineData("""{"statusCode":402}""", AgentFailureCause.Quota)]
    [InlineData("""{"statusCode":429,"code":"insufficient_quota"}""", AgentFailureCause.Unknown)]
    [InlineData("""{"statusCode":503,"retryable":true}""", AgentFailureCause.Unknown)]
    [InlineData("""{"errorType":"query","message":"ECONNRESET"}""", AgentFailureCause.Unknown)]
    [InlineData("""{"errorType":"query","message":"context window exceeded"}""", AgentFailureCause.Unknown)]
    [InlineData("""{"errorType":"query","message":"session event delivery failed: session host did not complete the event"}""", AgentFailureCause.HostWedge)]
    public void Every_non_captured_failure_is_critical_and_has_only_a_closed_cause(string data, AgentFailureCause cause)
    {
        var failure = CopilotTurnErrors.Classify(JsonSerializer.Deserialize<JsonElement>(data));
        Assert.Equal(cause, failure.Cause);
        Assert.Equal(AgentFailureDisposition.Critical, failure.Disposition);
        Assert.DoesNotContain("message", JsonSerializer.Serialize(failure, ProtocolJson.Options));
    }

    [Fact]
    public void Only_main_turn_ending_errors_become_identified_host_observations()
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UnixEpoch;
        var record = JsonSerializer.SerializeToNode(new { id, timestamp = at, type = "session.error", data = JsonSerializer.Deserialize<JsonElement>(EmptyResponse) })!;
        var observation = CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record))!;
        Assert.True(observation.Identified);
        Assert.Equal(id, observation.Event);
        Assert.Equal(at, observation.At);
        Assert.Equal(AgentFailureDisposition.Transient, observation.Failure.Disposition);
        record["agentId"] = "delegate";
        Assert.Null(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record)));
        record.AsObject().Remove("agentId");
        record["data"]!["errorType"] = "model_call";
        Assert.Null(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record)));
        record["data"]!["errorType"] = "hook";
        Assert.Null(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record)));
        record["data"]!["errorType"] = "query";
        record["id"] = "not-a-stable-id";
        Assert.False(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record))!.Identified);
        record["id"] = Guid.Empty;
        Assert.False(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record))!.Identified);
        record["id"] = id;
        record.AsObject().Remove("timestamp");
        Assert.False(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record))!.Identified);
        record["timestamp"] = "not-a-time";
        Assert.False(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record))!.Identified);
        record["type"] = "assistant.message";
        Assert.Null(CopilotTurnErrors.Observe(JsonSerializer.SerializeToElement(record)));
    }

    [Theory]
    [InlineData("12:00")]
    [InlineData("12:00:00Z")]
    [InlineData("2026-01-01")]
    [InlineData("2026-01-01T12:00:00")]
    [InlineData("01/02/2026 12:00:00 +00:00")]
    [InlineData("2026-01-01T00:00:00.Z")]
    [InlineData("2026-01-01T00:00:00.+01:00")]
    public void Incomplete_event_timestamps_cannot_identify_a_failure(string timestamp)
    {
        var record = JsonSerializer.SerializeToElement(new { id = Guid.NewGuid(), timestamp, type = "session.error", data = JsonSerializer.Deserialize<JsonElement>(EmptyResponse) });
        var failure = CopilotTurnErrors.Observe(record)!;
        Assert.False(failure.Identified);
        Assert.Null(failure.At);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z", 0)]
    [InlineData("2026-01-01T00:00:00.1234567Z", 1234567)]
    [InlineData("2025-12-31T16:00:00-08:00", 0)]
    [InlineData("2026-01-01T01:00:00.1234567+01:00", 1234567)]
    public void Complete_event_timestamps_keep_their_instant_without_local_defaults(string timestamp, int ticks)
    {
        var record = JsonSerializer.SerializeToElement(new { id = Guid.NewGuid(), timestamp, type = "session.error", data = JsonSerializer.Deserialize<JsonElement>(EmptyResponse) });
        var failure = CopilotTurnErrors.Observe(record)!;
        Assert.True(failure.Identified);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(ticks), failure.At);
        Assert.Equal(TimeSpan.Zero, failure.At!.Value.Offset);
    }

    [Fact]
    public void Ambiguous_envelope_identity_is_not_an_admissible_failure()
    {
        var id = Guid.NewGuid();
        using var record = JsonDocument.Parse($$"""{"id":"{{Guid.NewGuid()}}","id":"{{id}}","type":"session.error","timestamp":"2026-01-01T00:00:00Z","data":{{EmptyResponse}}}""");
        var failure = CopilotTurnErrors.Observe(record.RootElement)!;
        Assert.False(failure.Identified);
        Assert.Equal(AgentFailureDisposition.Critical, failure.Failure.Disposition);
    }

    [Fact]
    public void Unknown_failure_and_recovery_metadata_cannot_claim_transient_or_running()
    {
        var attention = JsonSerializer.Deserialize<Attention>("""{"kind":"error","since":"2026-01-01T00:00:00Z","failure":{"cause":"new-private-cause","disposition":"transient"},"autoRecovery":{"state":"new-running-state","attempt":0}}""", ProtocolJson.Options)!;
        Assert.Equal(AgentFailureDisposition.Critical, attention.Failure!.Disposition);
        Assert.Equal(AgentFailureCause.Unknown, attention.Failure.Cause);
        Assert.Equal(AutoRecoveryState.Stopped, attention.AutoRecovery!.State);
        var safe = JsonSerializer.Serialize(attention, ProtocolJson.Options);
        Assert.DoesNotContain("new-private-cause", safe);
        Assert.DoesNotContain("new-running-state", safe);
        Assert.Null(JsonSerializer.Deserialize<Attention>("""{"kind":"error","since":"2026-01-01T00:00:00Z"}""", ProtocolJson.Options)!.AutoRecovery);
    }
}
