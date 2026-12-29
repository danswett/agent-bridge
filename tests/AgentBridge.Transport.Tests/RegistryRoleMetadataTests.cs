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
    public const string Shared = $$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","known"],[3,"{{At}}","person-claim","untrusted","known"]],"displayRole":[0,{"role":"builder"}],"lifecycle":[0,{{Life}}],"name":[1,{"source":"person"}]}""";

    // Fixtures run the validator with every group, as the relay does since it advertises them (R2h).
    static string? Direct(string metadata, bool named = true)
    {
        using var doc = JsonDocument.Parse(metadata);
        try { RosterRoleMetadata.Read(doc.RootElement, named, RosterRoleMetadata.Groups); return null; }
        catch (InvalidDataException) { return "bad-record"; }
    }

    // R2h: the relay advertises and admits every group it validates; a group no capability names still refuses the record.
    public const string Future = ",\"future\":[0,{\"x\":1}]";

    [Fact]
    public void Ingress_admits_every_advertised_group_and_refuses_one_no_capability_names()
    {
        Assert.Equal(RosterRoleMetadata.Groups, RosterRoleMetadata.Advertised);
        Assert.Null(RosterFields.Check(Record(), "machine", out _, out _, out _));
        Assert.Null(RosterFields.Check(Record(Shared, name: "builder-7"), "machine", out _, out _, out _));
        Assert.Null(RosterFields.Check(Record($$"""{"o":[[2,"{{At}}","launcher-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}"""), "machine", out _, out _, out _));
        Assert.Null(RosterFields.Check(Record(Provenance), "machine", out _, out _, out _));
        Assert.Null(RosterFields.Check(Record(Meter), "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record(Meter.Insert(Meter.Length - 1, Future)), "machine", out _, out _, out _));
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
        Assert.Equal(metadata, RosterRoleMetadata.Read(doc.RootElement, named: true, RosterRoleMetadata.Groups)?.GetRawText());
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

    const string Long = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"; // "o/" + Long is one past the 128-character cap
    const string Seg100 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Seg101 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"; // one past a segment's 100
    const string U1 = "00000000-0000-4000-8000-000000000001", U2 = "00000000-0000-4000-8000-000000000002", Sha = "0123456789abcdef0123456789abcdef01234567";
    const string Launch = $$"""{"requestId":"{{U1}}","launcherKind":"agent","launcherSessionId":"{{U2}}","launcherActivationId":"{{U1}}","leadSessionId":"{{U2}}","leadActivationId":"{{U1}}"}""";
    const string Work = $$"""{"project":"agent-bridge","provider":"github","repository":"danswett_agent-bridge","refs":[{"kind":"pr","id":"8837","head":"{{Sha}}"},{"kind":"issue","id":"4969"}],"branch":"builder/roster-4969","head":"{{Sha}}","worktreeId":"wt_1","statusRef":"s1"}""";
    public const string Provenance = $$"""{"o":[[4,"{{At}}","host-observed","untrusted","known"],[5,"{{At}}","launcher-claim","untrusted","known"]],"launch":[0,{{Launch}}],"assignment":[1,{{Work}}]}""";

    // R2c (#4969): launch provenance and the work assignment, each exactly as the contract types them.
    [Theory]
    [InlineData(Provenance)]
    [InlineData($$"""{"o":[[1,"{{At}}","launcher-claim","untrusted","known"]],"launch":[0,{"requestId":"{{U1}}","launcherKind":"agent"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"launch":[0,{"requestId":"{{U1}}","launcherKind":"person","leadSessionId":"{{U2}}","leadActivationId":"{{U1}}"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","person-claim","untrusted","known"]],"assignment":[0,{"project":"p","provider":"ado","repository":"r","refs":[]}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","unknown"]],"assignment":[0,null]}""")]
    // R4b-1 (#8950): a repository is an id or an owner/name label, as the committed work claim holds it.
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"assignment":[0,{"project":"p","provider":"github","repository":"danswett/agent-bridge","refs":[]}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"assignment":[0,{"project":"p","provider":"github","repository":"my-org/x.github.io","refs":[]}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"assignment":[0,{"project":"p","provider":"github","repository":"o/{{Seg100}}","refs":[]}]}""")]
    // #9727: a session's own assignment claim reads under session-claim, and stays dark at the relay until assignment is advertised.
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"assignment":[0,{{Work}}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","unknown"]],"assignment":[0,null]}""")]
    public void Launch_and_assignment_metadata_is_retained_losslessly(string metadata)
    {
        using var doc = JsonDocument.Parse(metadata);
        Assert.Equal(metadata, RosterRoleMetadata.Read(doc.RootElement, named: false, RosterRoleMetadata.Groups)?.GetRawText());
    }

    [Theory]
    [InlineData("\"launcherKind\":\"agent\"", "\"launcherKind\":\"robot\"")]
    [InlineData("\"launcherKind\":\"agent\"", "\"launcherKind\":\"person\"")]
    [InlineData($",\"launcherActivationId\":\"{U1}\"", "")]
    [InlineData($",\"leadSessionId\":\"{U2}\"", "")]
    [InlineData($"\"requestId\":\"{U1}\",", "")]
    [InlineData($"\"requestId\":\"{U1}\"", "\"requestId\":\"00000000-0000-4000-8000-00000000000A\"")]
    [InlineData($"\"requestId\":\"{U1}\"", "\"requestId\":\"000000000000400080000000000000001\"")]
    [InlineData("\"host-observed\",\"untrusted\"", "\"person-claim\",\"untrusted\"")]
    [InlineData("\"provider\":\"github\"", "\"provider\":\"gitlab\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett/agent/bridge\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"../agent-bridge\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett/..\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett/.git\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"/agent-bridge\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett/\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett\\\\agent-bridge\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"https://github.com/danswett/agent-bridge\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"danswett.x\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"o/" + Long + "\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"" + Seg101 + "/x\"")]
    [InlineData("\"repository\":\"danswett_agent-bridge\"", "\"repository\":\"x/" + Seg101 + "\"")]
    [InlineData("\"project\":\"agent-bridge\"", "\"project\":\"danswett/agent-bridge\"")]
    [InlineData("\"kind\":\"issue\"", "\"kind\":\"commit\"")]
    [InlineData("\"id\":\"4969\"}", "\"id\":\"4969\",\"head\":\"" + Sha + "\"}")]
    [InlineData("\"id\":\"4969\"}", "\"id\":\"4969\",\"title\":\"x\"}")]
    [InlineData("{\"kind\":\"issue\",\"id\":\"4969\"}]", "{\"kind\":\"issue\",\"id\":\"1\"},{\"kind\":\"issue\",\"id\":\"2\"},{\"kind\":\"issue\",\"id\":\"3\"},{\"kind\":\"issue\",\"id\":\"4\"}]")]
    [InlineData("\"branch\":\"builder/roster-4969\"", "\"branch\":\"builder/../main\"")]
    [InlineData("\"branch\":\"builder/roster-4969\"", "\"branch\":\"builder//x\"")]
    [InlineData("\"branch\":\"builder/roster-4969\"", "\"branch\":\"/builder\"")]
    [InlineData("\"branch\":\"builder/roster-4969\"", "\"branch\":\".\"")]
    [InlineData("\"branch\":\"builder/roster-4969\"", "\"branch\":\"C:\\\\x\"")]
    [InlineData($"\"head\":\"{Sha}\",\"worktreeId\"", "\"head\":\"0123456789ABCDEF0123456789abcdef01234567\",\"worktreeId\"")]
    [InlineData($"\"head\":\"{Sha}\",\"worktreeId\"", "\"head\":\"0123456789abcdef0123456789abcdef0123456\",\"worktreeId\"")]
    [InlineData("\"statusRef\":\"s1\"", "\"statusRef\":\"s1\",\"seat\":\"lead\"")]
    [InlineData("\"refs\":[{\"kind\":\"pr\"", "\"refs\":[1,{\"kind\":\"pr\"")]
    public void Malformed_launch_or_assignment_metadata_refuses_the_whole_record(string before, string after)
    {
        Assert.Null(Direct(Provenance));
        var changed = Provenance.Replace(before, after);
        Assert.NotEqual(Provenance, changed);
        Assert.Equal("bad-record", Direct(changed));
    }

    const string Queue = """{"depth":3,"oldestAt":"2026-12-01T19:59:00Z"}""";
    const string Bucket = """{"provider":"copilot","unit":"tokens","used":12345,"scale":0,"windowId":"w1"}""";
    const string Usage = $$"""{"buckets":[{{Bucket}},{"provider":"copilot","unit":"credits","used":125,"scale":2,"windowId":"w1"}],"coverage":"complete"}""";
    public const string Meter = $$"""{"o":[[6,"{{At}}","host-observed","untrusted","known"],[7,"{{At}}","host-observed","untrusted","known"]],"queue":[0,{{Queue}}],"usage":[1,{{Usage}}]}""";

    // R2d (#4969): the recipient's queue and measured usage, host-observed only; partial quality is usage's alone.
    [Theory]
    [InlineData(Meter)]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"queue":[0,{"depth":0,"oldestAt":null}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"queue":[0,{"depth":2147483647,"oldestAt":"{{At}}"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","partial"]],"usage":[0,{"buckets":[{{Bucket}}],"coverage":"partial"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"usage":[0,{"buckets":[],"coverage":"complete"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","host-observed","untrusted","unknown"]],"usage":[0,null]}""")]
    public void Queue_and_usage_metadata_is_retained_losslessly(string metadata)
    {
        using var doc = JsonDocument.Parse(metadata);
        Assert.Equal(metadata, RosterRoleMetadata.Read(doc.RootElement, named: false, RosterRoleMetadata.Groups)?.GetRawText());
    }

    [Theory]
    [InlineData("\"depth\":3", "\"depth\":0")]
    [InlineData("\"oldestAt\":\"2026-12-01T19:59:00Z\"", "\"oldestAt\":null")]
    [InlineData("\"oldestAt\":\"2026-12-01T19:59:00Z\"", "\"oldestAt\":\"2026-12-01T20:00:01Z\"")]
    [InlineData("\"oldestAt\":\"2026-12-01T19:59:00Z\"", "\"oldestAt\":\"2026-12-01 19:59:00Z\"")]
    [InlineData("\"depth\":3", "\"depth\":2147483648")]
    [InlineData("\"depth\":3", "\"depth\":-1")]
    [InlineData("\"depth\":3", "\"depth\":3,\"lanes\":1")]
    [InlineData("\"unit\":\"tokens\"", "\"unit\":\"dollars\"")]
    [InlineData("\"scale\":2", "\"scale\":10")]
    [InlineData("\"used\":12345", "\"used\":9007199254740992")]
    [InlineData("\"used\":12345", "\"used\":1.5")]
    [InlineData("\"used\":12345", "\"used\":\"12345\"")]
    [InlineData("\"windowId\":\"w1\"}]", "\"windowId\":\"w/1\"}]")]
    [InlineData("\"provider\":\"copilot\",\"unit\":\"tokens\"", "\"provider\":\"\",\"unit\":\"tokens\"")]
    [InlineData("\"windowId\":\"w1\"}]", "\"windowId\":\"w1\",\"usd\":1}]")]
    [InlineData("\"coverage\":\"complete\"", "\"coverage\":\"mostly\"")]
    [InlineData("\"coverage\":\"complete\"", "\"coverage\":\"partial\"")]
    [InlineData("\"buckets\":[", "\"buckets\":[" + Bucket + "," + Bucket + "," + Bucket + ",")]
    [InlineData("[6,\"2026-12-01T20:00:00Z\",\"host-observed\"", "[6,\"2026-12-01T20:00:00Z\",\"launcher-claim\"")]
    [InlineData("[7,\"2026-12-01T20:00:00Z\",\"host-observed\"", "[7,\"2026-12-01T20:00:00Z\",\"person-claim\"")]
    [InlineData("[6,\"2026-12-01T20:00:00Z\",\"host-observed\",\"untrusted\",\"known\"", "[6,\"2026-12-01T20:00:00Z\",\"host-observed\",\"untrusted\",\"partial\"")]
    [InlineData("[7,\"2026-12-01T20:00:00Z\",\"host-observed\",\"untrusted\",\"known\"", "[7,\"2026-12-01T20:00:00Z\",\"host-observed\",\"untrusted\",\"partial\"")]
    public void Malformed_queue_or_usage_metadata_refuses_the_whole_record(string before, string after)
    {
        Assert.Null(Direct(Meter));
        var changed = Meter.Replace(before, after);
        Assert.NotEqual(Meter, changed);
        Assert.Equal("bad-record", Direct(changed));
    }

    // Known empty usage needs affirmative complete coverage; partial quality needs partial coverage, and only usage takes it.
    [Theory]
    [InlineData("known", """{"buckets":[],"coverage":"unknown"}""")]
    [InlineData("known", """{"buckets":[],"coverage":"partial"}""")]
    [InlineData("partial", """{"buckets":[],"coverage":"complete"}""")]
    [InlineData("partial", """{"buckets":[],"coverage":"partial"}""")]
    public void Usage_coverage_must_match_its_quality(string quality, string usage) =>
        Assert.Equal("bad-record", Direct($$"""{"o":[[1,"{{At}}","host-observed","untrusted","{{quality}}"]],"usage":[0,{{usage}}]}"""));

    // Metadata is untrusted description: only the relay's validator, the host's fleet list, the host's machine-metadata builder
    // (#4974 R6a, which validates what it built), and the shard-row check (validity only, the value discarded) touch it, and no
    // host, relay or protocol code reads the parsed value, so no claim can authorize, route or seat anything (#4969).
    // RosterMetadataSignature (#8996) uses only group and member names, to strip metadata from a signed base.
    // The fleet publisher only builds the launch and assignment groups (#4972) and may call nothing else.
    [Fact]
    public void No_metadata_claim_reaches_an_authorization_or_routing_decision()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        string[] projects = ["AgentBridge.Host", "AgentBridge.Host.Core", "AgentBridge.Relay", "AgentBridge.Protocol", "AgentBridge.Roster"];
        var files = projects.SelectMany(p => Directory.EnumerateFiles(Path.Combine(root.FullName, "src", p), "*.cs", SearchOption.AllDirectories))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).ToArray();
        Assert.Equal(["FleetList.cs", "FleetPublisher.cs", "RelayFleetRoster.Shards.cs", "RosterFieldCatalog.cs", "RosterMachineMetadata.cs", "RosterMetadataSignature.cs", "RosterRoleMetadata.cs"],
            files.Where(f => f.Text.Contains("RosterRoleMetadata", StringComparison.Ordinal)).Select(f => f.Name).Order().ToArray());
        Assert.All(System.Text.RegularExpressions.Regex.Matches(files.Single(f => f.Name == "FleetPublisher.cs").Text, @"RosterRoleMetadata\.?\w*"),
            m => Assert.Equal("RosterRoleMetadata.Session", m.Value));
        Assert.Equal(["FleetList.cs", "FleetMachineMetadata.cs", "RosterFields.cs", "RosterMachineMetadata.cs", "RosterMetadataSignature.cs"],
            files.Where(f => f.Text.Contains("RosterMachineMetadata", StringComparison.Ordinal)).Select(f => f.Name).Order().ToArray());
        Assert.Empty(files.Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Text, @"(?<!GetEndpoint\(\)\?|Serialization)\.Metadata\b")).Select(f => f.Name));
    }

    // #10104 review: with neither group a row builds nothing, so the dark path allocates nothing per row.
    [Fact]
    public void Neither_group_builds_no_envelope()
    {
        Assert.Null(RosterRoleMetadata.Session(null, null, "2026-12-01T09:00:00Z"));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var none = RosterRoleMetadata.Session(null, null, "2026-12-01T09:00:00Z");
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Null(none);
    }

    // A known name describes the record's own name, so it needs one; lifecycle is a launcher's claim only.
    [Fact]
    public void A_known_name_needs_the_records_name_and_each_group_keeps_its_own_sources()
    {
        Assert.Equal("bad-record", Direct(Shared, named: false));
        Assert.Equal("bad-record", Direct($$"""{"o":[[2,"{{At}}","person-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}"""));
        Assert.Equal("bad-record", Direct($$"""{"o":[[1,"{{At}}","host-observed","untrusted","known"]],"displayRole":[0,{"role":"lead"}]}"""));
    }

    // R3b (#4971): a person's clear is a versioned tombstone, so a reconnect cannot bring the old name back. It is a person's
    // own claim, and it describes a row that carries no name.
    public const string Cleared = $$"""{"o":[[4,"{{At}}","person-claim","untrusted","known"]],"name":[0,{"source":"person","cleared":true}]}""";

    [Fact]
    public void A_cleared_name_is_a_persons_tombstone_on_a_row_with_no_name()
    {
        using var doc = JsonDocument.Parse(Cleared);
        Assert.Equal(Cleared, RosterRoleMetadata.Read(doc.RootElement, named: false, RosterRoleMetadata.Groups)?.GetRawText());
        Assert.Null(RosterFields.Check(Record(Cleared), "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record(Cleared, name: "builder-7"), "machine", out _, out _, out _));
    }

    [Theory]
    [InlineData("\"cleared\":true", "\"cleared\":false")]
    [InlineData("\"cleared\":true", "\"cleared\":1")]
    [InlineData("\"cleared\":true", "\"cleared\":null")]
    [InlineData("\"source\":\"person\"", "\"source\":\"launcher\"")]
    [InlineData("\"source\":\"person\"", "\"source\":\"import\"")]
    [InlineData("\"person-claim\"", "\"host-observed\"")]
    [InlineData("\"person-claim\"", "\"launcher-claim\"")]
    public void A_clear_that_is_not_a_persons_own_refuses_the_whole_record(string before, string after)
    {
        Assert.Null(Direct(Cleared, named: false));
        var changed = Cleared.Replace(before, after);
        Assert.NotEqual(Cleared, changed);
        Assert.Equal("bad-record", Direct(changed, named: false));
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
    // #9727: session-claim is the session's own word: assignment only, never verified, and past ingress only where the relay advertises assignment (R2h).
    const string SelfClaimed = $$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"assignment":[0,{{Work}}]}""";

    [Theory]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"displayRole":[0,{"role":"builder"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"name":[0,{"source":"person"}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"lifecycle":[0,{{Life}}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"launch":[0,{{Launch}}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","untrusted","known"]],"queue":[0,{"depth":0,"oldestAt":null}]}""")]
    [InlineData($$"""{"o":[[1,"{{At}}","session-claim","verified","known"]],"assignment":[0,{{Work}}]}""")]
    public void A_session_claim_outside_assignment_or_marked_verified_refuses_the_whole_record(string metadata)
    {
        Assert.Null(Direct(SelfClaimed));
        Assert.Equal("bad-record", Direct(metadata));
        // R2h: the relay advertises assignment, so ingress admits the self-claim and still refuses every other use.
        Assert.Null(RosterFields.Check(Record(SelfClaimed), "machine", out _, out _, out _));
        Assert.Equal("bad-record", RosterFields.Check(Record(metadata, name: "builder-7"), "machine", out _, out _, out _));
    }
}
