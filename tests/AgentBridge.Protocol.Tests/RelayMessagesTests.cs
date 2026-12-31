using System.Text;
using AgentBridge.Protocol;
using Xunit;

public class RelayMessagesTests
{
    static readonly RelayMessageCorrelation Expected = new("12345", new string('a', 32),
        Guid.Parse("12345678-1234-1234-1234-123456789abc"), "agent_bridge_0123456789abcdef");

    static string Result(string state = "\"queued\"", string error = "null", string? reason = null) =>
        $$"""{"t":"message-result","host":"{{Expected.Host}}","request":"{{Expected.Request:D}}","state":{{state}},"error":{{error}}{{(reason is null ? "" : ",\"reason\":" + reason)}}}""";

    static RelayMessageReceipt Read(string json, RelayMessageCorrelation? expected = null) =>
        RelayMessages.Read(Encoding.UTF8.GetBytes(json), expected ?? Expected);

    [Fact]
    public void Delivery_receipts_keep_the_complete_binding_and_distinct_custody_states()
    {
        Assert.Equal(new RelayMessageQueued(Expected), Read(Result()));
        Assert.Equal(new RelayMessageAtHost(Expected), Read(Result("\"delivered-to-host\"")));
        Assert.Equal(new RelayMessageAtSession(Expected), Read(Result("\"delivered-to-session\"")));
        Assert.Equal(new RelayMessageFailed(Expected, "expired"), Read(Result("\"failed\"", reason: "\"expired\"")));
    }

    // S9 (O3): uncertain is exactly true on host custody, late is delivered or uncertain on expiry; out of place it is unreadable.
    [Theory]
    [InlineData("\"failed\"", ",\"reason\":\"expired\",\"late\":\"delivered\"", "delivered", false)]
    [InlineData("\"delivered-to-session\"", ",\"uncertain\":true", null, true)]
    [InlineData("\"delivered-to-host\"", ",\"uncertain\":true", null, true)]
    [InlineData("\"queued\"", ",\"uncertain\":true", "-", false)]
    [InlineData("\"delivered-to-host\"", ",\"uncertain\":false", "-", false)]
    [InlineData("\"delivered-to-host\"", ",\"uncertain\":\"true\"", "-", false)]
    [InlineData("\"delivered-to-host\"", ",\"late\":\"delivered\"", "-", false)]
    [InlineData("\"failed\"", ",\"reason\":\"refused\",\"late\":\"delivered\"", "-", false)]
    [InlineData("\"failed\"", ",\"reason\":\"expired\",\"late\":\"typed\"", "-", false)]
    [InlineData("\"failed\"", ",\"reason\":\"expired\",\"late\":null", "-", false)]
    [InlineData("\"queued\"", ",\"late\":null", "-", false)]
    public void Uncertain_and_late_are_read_only_where_they_belong(string state, string fields, string? late, bool uncertain)
    {
        var json = Result(state)[..^1] + fields + "}";
        if (late == "-") { Assert.Throws<RelayMessageException>(() => Read(json)); return; }
        Assert.Equal((late, uncertain), (Read(json).Late, Read(json).Uncertain));
    }

    [Fact]
    public void Unknown_retention_expiry_and_storage_failure_never_claim_delivery_or_each_other()
    {
        Assert.Equal(new RelayMessageUnknown(Expected, null), Read(Result("null")));
        Assert.Equal(new RelayMessageUnknown(Expected, "unknown"), Read(Result("\"unknown\"")));
        Assert.Equal(new RelayMessageUnknown(Expected, "future-state"), Read(Result("\"future-state\"")));
        Assert.Equal(new RelayMessageExpiredRetention(Expected), Read(Result("\"expired-retention\"")));
        Assert.Equal(new RelayMessageUnavailable(Expected), Read(Result("null", "\"unavailable\"")));
        Assert.Equal(new RelayMessageRefused(Expected, "unsupported"), Read(Result("null", "\"unsupported\"")));
    }

    [Theory]
    [InlineData("t", "\"message-deliver\"")]
    [InlineData("t", "null")]
    [InlineData("host", "null")]
    [InlineData("host", "\"bad-host\"")]
    [InlineData("host", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("host", "\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"")]
    [InlineData("request", "null")]
    [InlineData("request", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("request", "\"12345678123412341234123456789abc\"")]
    [InlineData("request", "\"12345678-1234-1234-1234-123456789ABC\"")]
    [InlineData("request", "\"22345678-1234-1234-1234-123456789abc\"")]
    [InlineData("state", "true")]
    [InlineData("state", "\"\"")]
    [InlineData("state", "\"\\uD800\"")]
    [InlineData("error", "false")]
    [InlineData("reason", "\"expired\"")]
    public void Invalid_or_mismatched_fields_are_explicitly_refused(string field, string value)
    {
        var original = field switch
        {
            "t" => "\"message-result\"", "host" => $"\"{Expected.Host}\"",
            "request" => $"\"{Expected.Request:D}\"", "state" => "\"queued\"", _ => "null"
        };
        var json = field == "reason" ? Result()[..^1] + ",\"reason\":" + value + "}" :
            Result().Replace($"\"{field}\":{original}", $"\"{field}\":{value}");
        Assert.Throws<RelayMessageException>(() => Read(json));
    }

    [Theory]
    [InlineData("t")]
    [InlineData("host")]
    [InlineData("request")]
    [InlineData("state")]
    public void Missing_correlation_or_discriminator_is_not_a_receipt(string field)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Result())!.AsObject();
        json.Remove(field);
        Assert.Throws<RelayMessageException>(() => Read(json.ToJsonString()));
    }

    [Theory]
    [InlineData("\"t\":\"message-result\"")]
    [InlineData("\"host\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [InlineData("\"request\":\"12345678-1234-1234-1234-123456789abc\"")]
    [InlineData("\"state\":\"queued\"")]
    [InlineData("\"error\":null")]
    [InlineData("\"extra\":true")]
    [InlineData("\"\\u0074\":\"message-result\"")]
    public void Duplicate_and_unknown_properties_are_refused_even_when_the_values_match(string extra)
    {
        Assert.Throws<RelayMessageException>(() => Read(Result()[..^1] + "," + extra + "}"));
    }

    [Fact]
    public void A_failure_needs_a_reason_and_cannot_coexist_with_a_delivery_claim()
    {
        Assert.Throws<RelayMessageException>(() => Read(Result("\"failed\"")));
        Assert.Throws<RelayMessageException>(() => Read(Result("\"failed\"", reason: "null")));
        Assert.Throws<RelayMessageException>(() => Read(Result("\"failed\"", reason: "\"\"")));
        Assert.Throws<RelayMessageException>(() => Read(Result(error: "\"unavailable\"")));
        Assert.Throws<RelayMessageException>(() => Read(Result("null", "\"unavailable\"", "\"expired\"")));
        Assert.Equal(new RelayMessageFailed(Expected, "target-ended"),
            Read(Result("\"failed\"", reason: "\"target-ended\"")));
    }

    [Fact]
    public void Malformed_oversized_or_non_utf8_input_is_refused_before_exposing_a_receipt()
    {
        foreach (var json in new[] { "", "null", "[]", Result()[..^1], Result() + "{}", Result()[..^1] + ",}",
            "/*comment*/" + Result(), Result() + new string(' ', RelayMessages.MaxBytes) })
        {
            Assert.Throws<RelayMessageException>(() => Read(json));
        }
        var valid = Encoding.UTF8.GetBytes(Result());
        byte[] invalid = [.. valid, 0xff];
        Assert.Throws<RelayMessageException>(() => RelayMessages.Read(invalid, Expected));
        var padded = Result() + new string(' ', RelayMessages.MaxBytes - valid.Length);
        Assert.IsType<RelayMessageQueued>(Read(padded));
    }

    [Fact]
    public void The_account_and_session_come_from_the_bound_operation_not_untrusted_reply_fields()
    {
        var other = Expected with { Account = "54321", Session = "agent_bridge_fedcba9876543210" };
        Assert.Equal(new RelayMessageQueued(other), Read(Result(), other));
        foreach (var bad in new[] { Expected with { Account = "" }, Expected with { Account = "0123" },
            Expected with { Account = "abc" }, Expected with { Account = new string('1', 21) },
            Expected with { Host = "bad" }, Expected with { Request = Guid.Empty },
            Expected with { Session = "" }, Expected with { Session = "bad session" },
            Expected with { Session = new string('a', 257) } })
        {
            Assert.Throws<RelayMessageException>(() => Read(Result(), bad));
        }
        Assert.Throws<RelayMessageException>(() => Read(Result()[..^1] + ",\"account\":\"54321\"}"));
        Assert.Throws<RelayMessageException>(() => Read(Result()[..^1] + ",\"session\":\"other\"}"));
    }
}
