using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryRoleMetadataTests
{
    public const string Metadata = """{"o":[[1,"2026-12-01T20:00:00Z","launcher-claim","untrusted","known"]],"displayRole":[0,{"role":"reviewer","roleId":"12345678-1234-4234-8234-123456789abc"}]}""";
    public static JsonElement Record(string metadata = Metadata, string? name = null) => JsonDocument.Parse(
        $$"""{"v":1,"machine":"machine","epoch":"0123456789abcdef","seq":1,"at":"2026-12-01T20:00:00Z","truncated":false,"sessions":[{"id":"0123456789abcdef","node":"agent_bridge_0123456789abcdef",{{(name is null ? "" : $"\"name\":\"{name}\",")}}"state":"idle","since":"2026-12-01T20:00:00Z","metadata":{{metadata}}}]}""").RootElement.Clone();

    const string At = "2026-12-01T20:00:00Z";
    const string Life = """{"class":"builder-assignment","policyRef":"policy_1","protected":false,"keepAlive":true,"endWhenIdle":false}""";
    const string Shared = $$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","known"],[3,"{{At}}","person-claim","untrusted","known"]],"displayRole":[0,{"role":"builder"}],"lifecycle":[0,{{Life}}],"name":[1,{"source":"person"}]}""";

    // R2 groups land dark (roster-r2-transport.md): fixtures run the validator with every group, as the relay will once it advertises them.
    static string? Direct(string metadata, bool named = true)
    {
        using var doc = JsonDocument.Parse(metadata);
        try { RosterRoleMetadata.Read(doc.RootElement, named, RosterRoleMetadata.Groups); return null; }
        catch (InvalidDataException) { return "bad-record"; }
    }

    [Fact]
    public void Ingress_refuses_a_group_the_relay_does_not_advertise_and_still_admits_displayRole()
    {
        Assert.Null(RosterFields.Check(Record(), "machine", out _, out _, out _));
        Assert.Null(Direct(Shared));
        Assert.Equal("bad-record", RosterFields.Check(Record(Shared, name: "builder-7"), "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record($$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}"""), "machine", out _, out _, out _));
    }

    // R2 (#4969): the name and lifecycle groups ride the same envelope as displayRole, observations shared or separate.
    [Theory]
    [InlineData($$"""{"o":[[1,"{{At}}","person-claim","untrusted","known"]],"name":[0,{"source":"person"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"name":[0,{"source":"import"}]}""")]
    [InlineData($$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}""")]
    [InlineData($$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","unknown"]],"lifecycle":[0,null]}""")]
    [InlineData(Shared)]
    public void Name_and_lifecycle_metadata_is_retained_losslessly(string metadata)
    {
        using var doc = JsonDocument.Parse(metadata);
        Assert.Equal(metadata, RosterRoleMetadata.Read(doc.RootElement, named: true, RosterRoleMetadata.Groups).GetRawText());
    }

    [Theory]
    [InlineData("\"source\":\"person\"", "\"source\":\"workspace\"")]
    [InlineData("\"source\":\"person\"", "\"source\":\"person\",\"name\":\"x\"")]
    [InlineData("\"class\":\"builder-assignment\"", "\"class\":\"forever\"")]
    [InlineData("policy_1", "policy/1")]
    [InlineData("policy_1", "")]
    [InlineData("\"protected\":false", "\"protected\":\"false\"")]
    [InlineData(",\"endWhenIdle\":false", "")]
    [InlineData("\"endWhenIdle\":false", "\"endWhenIdle\":false,\"stop\":true")]
    [InlineData("\"lifecycle\":[0,", "\"lifecycle\":[1,")]
    [InlineData("\"name\":[1,", "\"name\":[0,")]
    [InlineData("\"name\":[1,", "\"name\":[2,")]
    [InlineData("\"name\":[1,", "\"name\":[1.0,")]
    [InlineData("\"person-claim\",\"untrusted\"", "\"person-claim\",\"verified\"")]
    [InlineData("\"person-claim\",\"untrusted\",\"known\"", "\"person-claim\",\"untrusted\",\"partial\"")]
    [InlineData("\"name\":[1,", "\"queue\":[1,")]
    [InlineData("\"lifecycle\":[0,", "\"lifecycle\":[0,null,")]
    public void Malformed_name_or_lifecycle_metadata_refuses_the_whole_record(string before, string after)
    {
        Assert.Null(Direct(Shared));
        var changed = Shared.Replace(before, after);
        Assert.NotEqual(Shared, changed);
        Assert.Equal("bad-record", Direct(changed));
    }

    // A known name describes the record's own name, so it needs one; lifecycle is a launcher's claim only.
    [Fact]
    public void A_known_name_needs_the_records_name_and_each_group_keeps_its_own_sources()
    {
        Assert.Equal("bad-record", Direct(Shared, named: false));
        Assert.Equal("bad-record", Direct($$"""{"o":[[2,"{{At}}","person-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}"""));
        Assert.Equal("bad-record", Direct($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"displayRole":[0,{"role":"lead"}]}"""));
    }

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
