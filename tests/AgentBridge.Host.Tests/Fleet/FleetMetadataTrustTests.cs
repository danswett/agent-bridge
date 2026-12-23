using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8996 N3: a reader holding the host's key checks `sig` over the base and keeps metadata only when `msig` holds; failing
// metadata costs only the metadata, never the row or its health. Without a key nothing is trusted and metadata reads as before.
public sealed class FleetMetadataTrustTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Start);
    readonly World world = new();
    readonly RosterVerifier keyed;
    // The same host, serving a different signing key.
    readonly RosterVerifier rotated;
    // Never fed: a reader without a pinned roster holds no key for any host.
    readonly RosterVerifier? unkeyed = null;

    public FleetMetadataTrustTests()
    {
        world.Genesis("P");
        world.AddHostV2("H", "P", "H", "G");
        keyed = new(world.AccountId, world.GenerationId, () => world.Now) { AcceptHostSign = true };
        Assert.All(world.Feed(keyed, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        var other = new World();
        other.Genesis("P");
        other.AddHostV2("H", "P", "H", "G", hostSignOf: "K");
        rotated = new(other.AccountId, other.GenerationId, () => other.Now) { AcceptHostSign = true };
        Assert.All(other.Feed(rotated, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
    }

    JsonObject Signed(JsonObject? head = null)
    {
        var record = RegistryMetadataStreamTests.Full(1);
        record["machine"] = world.Id("H");
        if (head is not null) { record["head"] = head; }
        record["health"] = JsonNode.Parse("""{"load":{"value":"not-measured","state":"unavailable","observedAt":"2026-12-01T20:00:00Z"}}""");
        return JsonNode.Parse(FleetRecordSigning.SignWithMetadata(JsonSerializer.SerializeToElement(record), World.Keys("H").Sign.Sign).GetRawText())!.AsObject();
    }

    JsonElement Frame(JsonObject record) => JsonSerializer.SerializeToElement(new { machine = world.Id("H"), online = true, record });

    FleetMachine Read(JsonObject record, RosterVerifier? roster) => Assert.Single(new RelayFleetRoster(() => roster, time).Read([Frame(record)]));

    static void Whole(FleetMachine m, bool metadata)
    {
        Assert.Equal(3, m.Sessions.Count);
        Assert.Equal(metadata, m.MachineMetadata is not null);
        Assert.All(m.Sessions, s => Assert.Equal(metadata, s.Metadata is not null));
    }

    [Fact]
    public void A_whole_signed_record_keeps_its_metadata_and_its_health()
    {
        var m = Read(Signed(), keyed);
        Whole(m, metadata: true);
        Assert.NotNull(m.HealthReader!());
    }

    public static TheoryData<string> Tampers => ["session", "msig", "sig", "machine"];

    [Theory]
    [MemberData(nameof(Tampers))]
    public void Metadata_failing_its_signature_drops_only_the_metadata(string tamper)
    {
        var record = Signed();
        if (tamper == "session") { record["sessions"]![1]!.AsObject().Remove("metadata"); }
        else if (tamper == "msig") { record[RosterMetadataSignature.Member] = record["sig"]!.DeepClone(); }
        // `msig` excludes the signature members, so it still holds here; a base `sig` failure must cost the metadata too.
        else if (tamper == "sig") { record["sig"] = record[RosterMetadataSignature.Member]!.DeepClone(); }
        else { record.Remove(RosterMachineMetadata.Member); }
        var m = Read(record, keyed);
        Whole(m, metadata: false);
        Assert.Equal(tamper != "sig", m.HealthReader!() is not null);
        // No key: nothing is verified, so metadata reads as it always has and health stays unread.
        var untrusted = Read(record, unkeyed);
        Assert.Equal(3, untrusted.Sessions.Count);
        Assert.Equal(tamper != "machine", untrusted.MachineMetadata is not null);
        Assert.Null(untrusted.HealthReader!());
    }

    // An assembled page set copies page 0's msig over every page's sessions, so it cannot vouch for them: fail closed, even
    // when its msig happens to hold.
    [Fact]
    public void An_assembled_page_set_drops_its_metadata_but_keeps_health_from_its_head()
    {
        var record = Signed(head: Signed());
        Assert.True(FleetRecordSigning.VerifyMetadata(JsonSerializer.SerializeToElement(record), World.Keys("H").Sign.Public));
        var m = Read(record, keyed);
        Whole(m, metadata: false);
        Assert.NotNull(m.HealthReader!());
        Whole(Read(record, unkeyed), metadata: true);
    }

    // The registry reducer reuses a parse for unchanged bytes; the verdict must follow the key, not the bytes.
    [Fact]
    public async Task The_reducer_rereads_metadata_when_the_key_changes()
    {
        var record = Signed();
        record[RosterMetadataSignature.Member] = record["sig"]!.DeepClone();
        RosterVerifier? roster = keyed;
        var registry = new Registry(world.Id("H"), Frame(record));
        var reader = new RelayFleetRoster(() => roster, time);
        reader.AttachRegistry(registry);
        Whole(Assert.Single((await reader.ReadScopedAsync(default)).Machines), metadata: false);
        roster = unkeyed;
        registry.Touch();
        Whole(Assert.Single((await reader.ReadScopedAsync(default)).Machines), metadata: true);
    }

    // #9768: held stale history was settled under the key it was first read with; a later key must not restore what it rejects.
    [Theory]
    [InlineData("none", "keyed", true, false)]
    [InlineData("keyed", "rotated", false, false)]
    [InlineData("none", "keyed", false, true)]
    public async Task Held_stale_history_follows_the_key_that_reads_it(string from, string to, bool tamper, bool metadata)
    {
        var record = Signed();
        if (tamper) { record[RosterMetadataSignature.Member] = record["sig"]!.DeepClone(); }
        RosterVerifier? Pick(string name) => name == "keyed" ? keyed : name == "rotated" ? rotated : unkeyed;
        var roster = Pick(from);
        var registry = new Registry(world.Id("H"), JsonSerializer.SerializeToElement(new { machine = world.Id("H"), online = true, stale = true, record }));
        var reader = new RelayFleetRoster(() => roster, time);
        reader.AttachRegistry(registry);
        Whole(Assert.Single((await reader.ReadScopedAsync(default)).Machines), metadata: true);
        roster = Pick(to);
        registry.Touch();
        Whole(Assert.Single((await reader.ReadScopedAsync(default)).Machines), metadata);
    }

    // #9768: a changed keyed row is vetted once, not again when its machine is read.
    [Fact]
    public void The_reducer_verifies_a_changed_keyed_row_once()
    {
        var registry = new Registry(world.Id("H"), Frame(Signed()));
        var reader = new RelayFleetRoster(() => keyed, time);
        RelayFleetRoster.MetadataChecks = 0;
        reader.AttachRegistry(registry);
        Assert.Equal(1, RelayFleetRoster.MetadataChecks);
    }

    sealed class Registry(string id, JsonElement frame) : ILocalFleetRegistry
    {
        public string AccountId => "synthetic-account";
        public RelayRegistrySnapshot? RegistrySnapshot { get; private set; } = new("0000000000000001", 1, [frame]);
        public PresenceSnapshot Snapshot { get; } = new([new PresenceEntry(id, "H", "host", Start)], null);
        public string? RegistryStreamError => null;
        public event Action? RegistryChanged;
        public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged { add { } remove { } }
        public void Touch() { RegistrySnapshot = RegistrySnapshot! with { Revision = RegistrySnapshot.Revision + 1 }; RegistryChanged?.Invoke(); }
    }
}
