using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryRoleMetadataTests
{
    public const string Metadata = """{"o":[[1,"2026-12-01T20:00:00Z","launcher-claim","untrusted","known"]],"displayRole":[0,{"role":"reviewer","roleId":"12345678-1234-4234-8234-123456789abc"}]}""";
    public static JsonElement Record(string metadata = Metadata) => JsonDocument.Parse(
        $$"""{"v":1,"machine":"machine","epoch":"0123456789abcdef","seq":1,"at":"2026-12-01T20:00:00Z","truncated":false,"sessions":[{"id":"0123456789abcdef","node":"agent_bridge_0123456789abcdef","state":"idle","since":"2026-12-01T20:00:00Z","metadata":{{metadata}}}]}""").RootElement.Clone();

    [Theory]
    [InlineData("reviewer")]
    [InlineData("builder")]
    [InlineData("lead")]
    [InlineData("helper")]
    [InlineData("manual")]
    public void Role_metadata_is_retained_losslessly_and_never_crosses_accounts(string role)
    {
        var record = Record(Metadata.Replace("reviewer", role));
        var registry = new SessionRegistry(TimeProvider.System);
        Assert.Null(registry.Put("account-a", "machine", record));
        Assert.Equal(record.GetRawText(), Assert.Single(registry.Read("account-a")).Json);
        Assert.Empty(registry.Read("account-b"));
    }

    [Theory]
    [InlineData("reviewer", "administrator")]
    [InlineData("\"role\":\"reviewer\"", "\"role\":42")]
    [InlineData("\"role\":\"reviewer\"", "\"role\":null")]
    [InlineData("\"role\":\"reviewer\"", "\"role\":\"reviewerxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"")]
    [InlineData("\"role\":\"reviewer\"", "\"role\":\"reviewer\",\"role\":\"lead\"")]
    [InlineData("\"role\":\"reviewer\"", "\"role\":\"reviewer\",\"holder\":true")]
    [InlineData("\"displayRole\":[", "\"queue\":[")]
    [InlineData("\"o\":[", "\"extra\":{},\"o\":[")]
    [InlineData("\"o\":[", "\"o\":[],\"o\":[")]
    [InlineData("\"displayRole\":[", "\"displayRole\":null,\"displayRole\":[")]
    [InlineData("\"roleId\":\"12345678-1234-4234-8234-123456789abc\"", "\"roleId\":42")]
    [InlineData("\"roleId\":\"12345678-1234-4234-8234-123456789abc\"", "\"roleId\":null")]
    [InlineData("\"roleId\":", "\"roleId\":null,\"other\":")]
    [InlineData("12345678-1234-4234-8234-123456789abc", "12345678-1234-1234-8234-123456789abc")]
    [InlineData("12345678-1234-4234-8234-123456789abc", "12345678-1234-4234-7234-123456789abc")]
    [InlineData("12345678-1234-4234-8234-123456789abc", "12345678-1234-4234-8234-123456789ABC")]
    [InlineData("\"untrusted\"", "\"verified\"")]
    [InlineData("\"launcher-claim\"", "\"service-verified\"")]
    [InlineData("\"known\"", "\"partial\"")]
    [InlineData("\"known\"", "\"unknown\"")]
    [InlineData("[[1,", "[[1e0,")]
    [InlineData("[[1,", "[[-1,")]
    [InlineData("[[1,", "[[1.0,")]
    [InlineData("[[1,", "[[\"1\",")]
    [InlineData("[[1,", "[[9007199254740992,")]
    [InlineData("2026-12-01T20:00:00Z", "2026-02-29T20:00:00Z")]
    [InlineData("2026-12-01T20:00:00Z", "2026-12-01T20:00:00+00:00")]
    [InlineData("[0,", "[1,")]
    [InlineData("[0,", "[0.0,")]
    [InlineData("\"known\"]", "\"known\",0]")]
    public void Malformed_or_unadmitted_metadata_refuses_the_whole_record(string before, string after) =>
        Assert.Equal("bad-record", RosterFields.Check(Record(Metadata.Replace(before, after)), "machine", out _, out _, out _));

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("42")]
    [InlineData("""{"o":[[1,"2026-12-01T20:00:00Z","launcher-claim","untrusted","unknown"]],"displayRole":[0,null]}""")]
    public void Metadata_requires_a_complete_typed_group_or_an_explicit_unknown(string raw) =>
        Assert.Equal(raw.Contains("unknown") ? null : "bad-record", RosterFields.Check(Record(raw), "machine", out _, out _, out _));

    [Fact]
    public void The_metadata_boundary_accepts_the_canonical_key_but_refuses_escaped_key_budget_bypasses()
    {
        var metadata = Metadata.Insert(1, new string(' ', 1012 - System.Text.Encoding.UTF8.GetByteCount(Metadata)));
        var canonical = Record(metadata);
        Assert.Null(RosterFields.Check(canonical, "machine", out _, out _, out _));
        using var escaped = JsonDocument.Parse(canonical.GetRawText().Replace("\"metadata\":", "\"\\u006d\\u0065\\u0074\\u0061\\u0064\\u0061\\u0074\\u0061\":"));
        Assert.Equal("bad-record", RosterFields.Check(escaped.RootElement, "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record(metadata.Insert(1, " ")), "machine", out _, out _, out _));
    }

    [Fact]
    public void Oversize_metadata_is_refused_without_trimming_any_field()
    {
        Assert.Equal("bad-record", RosterFields.Check(Record(Metadata.Insert(1, new string(' ', 1024))), "machine", out _, out _, out _));
        var registry = new SessionRegistry(TimeProvider.System);
        Assert.Equal("too-large", registry.Put("account-a", "machine", Record(Metadata.Insert(1, new string(' ', RosterFields.MaxRecordBytes)))));
    }
}
