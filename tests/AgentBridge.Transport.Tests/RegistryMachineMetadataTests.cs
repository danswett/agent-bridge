using System.Text.Json;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

// R2 (#4969): record-level machine metadata rides the session envelope with its own four groups and 512-byte budget.
// R2h advertises rosterMetadataMachineV1, so the relay admits the member; a group it does not name still refuses the record.
public sealed class RegistryMachineMetadataTests
{
    const string At = "2026-12-01T20:00:00Z";
    public const string Machine = $$"""{"o":[[1,"{{At}}","person-claim","untrusted","known"],[2,"{{At}}","host-observed","untrusted","known"]],"identity":[0,{"role":"agents","hostVersion":"0.1.1+abc"}],"load":[1,{"cpuPercent":50,"cores":8,"availableMemoryMiB":8192,"totalMemoryMiB":16384}],"connectivity":[1,{"hostOnline":true,"relayOnline":false,"lastSeen":"2026-12-01T19:59:30Z"}],"counts":[1,{"working":2,"waiting":1,"idle":0,"ending":0,"complete":true}]}""";

    public static JsonElement Record(string machine) => JsonDocument.Parse(
        $$"""{"v":1,"machine":"machine","epoch":"0123456789abcdef","seq":1,"at":"{{At}}","truncated":false,"sessions":[{"id":"0123456789abcdef","node":"agent_bridge_0123456789abcdef","state":"idle","since":"{{At}}"}],"machineMetadata":{{machine}}}""").RootElement.Clone();

    static string? Check(string machine)
    {
        try
        {
            using var doc = JsonDocument.Parse(machine);
            RosterMachineMetadata.Read(doc.RootElement);
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { return "bad-record"; }
    }

    [Fact]
    public void Ingress_admits_advertised_machine_metadata_and_refuses_a_group_it_does_not_name()
    {
        Assert.True(RosterMachineMetadata.Advertised);
        Assert.Null(RosterFields.Check(Record(Machine), "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record(Machine.Insert(Machine.Length - 1, RegistryRoleMetadataTests.Future)), "machine", out _, out _, out _));
    }

    [Theory]
    [InlineData(Machine)]
    [InlineData($$"""{"o":[[1,"{{At}}","person-claim","untrusted","unknown"]],"identity":[0,null]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"load":[0,{"cpuPercent":100,"cores":65535,"availableMemoryMiB":0,"totalMemoryMiB":0}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"connectivity":[0,{"hostOnline":false,"relayOnline":true,"lastSeen":"{{At}}"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"counts":[0,{"working":2147483647,"waiting":0,"idle":0,"ending":0,"complete":false}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","person-claim","untrusted","known"],[2,"{{At}}","host-observed","untrusted","unknown"],[3,"{{At}}","host-observed","untrusted","known"],[4,"{{At}}","host-observed","untrusted","unknown"]],"identity":[0,{"role":"ci-only","hostVersion":"1"}],"load":[1,null],"connectivity":[2,{"hostOnline":true,"relayOnline":true,"lastSeen":"{{At}}"}],"counts":[3,null]}""")]
    public void Machine_metadata_is_retained_losslessly(string machine)
    {
        using var doc = JsonDocument.Parse(machine);
        Assert.Equal(machine, RosterMachineMetadata.Read(doc.RootElement)?.GetRawText());
    }

    [Theory]
    [InlineData("\"agents\"", "\"placement\"")]
    [InlineData("\"0.1.1+abc\"", "\"0.1.1 abc\"")]
    [InlineData("\"0.1.1+abc\"", "\"0.1.1/abc\"")]
    [InlineData("\"0.1.1+abc\"", "\"\"")]
    [InlineData("\"0.1.1+abc\"", "\"0123456789012345678901234567890123456789012345678901234567890123x\"")]
    [InlineData("\"hostVersion\":\"0.1.1+abc\"", "\"hostVersion\":\"0.1.1+abc\",\"name\":\"m\"")]
    [InlineData("\"cpuPercent\":50", "\"cpuPercent\":101")]
    [InlineData("\"cpuPercent\":50", "\"cpuPercent\":50.5")]
    [InlineData("\"cores\":8", "\"cores\":0")]
    [InlineData("\"cores\":8", "\"cores\":65536")]
    [InlineData("\"cores\":8", "\"cores\":8,\"cores\":8")]
    [InlineData("\"availableMemoryMiB\":8192", "\"availableMemoryMiB\":16385")]
    [InlineData("\"totalMemoryMiB\":16384", "\"totalMemoryMiB\":\"16384\"")]
    [InlineData("\"totalMemoryMiB\":16384", "\"totalMemoryMiB\":9007199254740992")]
    [InlineData("\"lastSeen\":\"2026-12-01T19:59:30Z\"", "\"lastSeen\":\"2026-12-01T20:00:01Z\"")]
    [InlineData("\"lastSeen\":\"2026-12-01T19:59:30Z\"", "\"lastSeen\":null")]
    [InlineData("\"hostOnline\":true", "\"hostOnline\":1")]
    [InlineData("\"relayOnline\":false,", "")]
    [InlineData("\"working\":2", "\"working\":2147483648")]
    [InlineData("\"complete\":true", "\"complete\":null")]
    [InlineData("\"complete\":true", "\"complete\":true,\"runners\":1")]
    [InlineData("\"counts\":[", "\"health\":[")]
    [InlineData("\"o\":[", "\"x\":{},\"o\":[")]
    [InlineData("\"counts\":[1,", "\"counts\":[2,")]
    [InlineData("\"load\":[1,", "\"load\":[0,")]
    [InlineData("[1,\"2026-12-01T20:00:00Z\",\"person-claim\"", "[1,\"2026-12-01T20:00:00Z\",\"host-observed\"")]
    [InlineData("\"host-observed\",\"untrusted\",\"known\"", "\"host-observed\",\"untrusted\",\"partial\"")]
    [InlineData("\"host-observed\",\"untrusted\",\"known\"", "\"host-observed\",\"untrusted\",\"unknown\"")]
    [InlineData("\"host-observed\",\"untrusted\"", "\"host-observed\",\"verified\"")]
    [InlineData("\"known\"]],\"identity\"", "\"known\"],[3,\"2026-12-01T20:00:00Z\",\"host-observed\",\"untrusted\",\"known\"]],\"identity\"")]
    public void Malformed_machine_metadata_refuses_the_whole_record(string before, string after)
    {
        Assert.Null(Check(Machine));
        var changed = Machine.Replace(before, after);
        Assert.NotEqual(Machine, changed);
        Assert.Equal("bad-record", Check(changed));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]]}""")]
    public void Machine_metadata_needs_a_typed_group(string machine) => Assert.Equal("bad-record", Check(machine));

    [Fact]
    public void The_machine_budget_is_512_bytes_with_the_canonical_key()
    {
        var fits = Machine.Insert(1, new string(' ', 493 - System.Text.Encoding.UTF8.GetByteCount(Machine)));
        Assert.Null(Check(fits));
        Assert.Equal("bad-record", Check(fits.Insert(1, " ")));
        var escaped = Record(Machine).GetRawText().Replace("\"machineMetadata\":", "\"\\u006dachineMetadata\":");
        using var doc = JsonDocument.Parse(escaped);
        Assert.Equal("bad-record", RosterFields.Check(doc.RootElement, "machine", out _, out _, out _));
    }
}
