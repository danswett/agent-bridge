using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;
using MachineLoad = AgentBridge.Host.Core.Load.MachineLoad;
using SessionLoad = AgentBridge.Host.Core.Load.SessionLoad;

// #4974 R6a: the host builds its machineMetadata from what it knows; unknown stays unknown, never empty. Not yet published (#8996 N3).
public sealed class FleetMachineMetadataTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-25T12:00:00Z");
    static readonly TimeSpan Stale = TimeSpan.FromSeconds(30);
    const long MiB = 1024 * 1024;

    static ProcessLoadReport Load(DateTimeOffset at, double? cpu = 12.2, int processors = 8, long? available = 3 * MiB + 5, long? total = 16 * MiB) =>
        new(at, new MachineLoad(processors, cpu, available, TotalMemoryBytes: total), new Dictionary<string, SessionLoad>());

    static JsonElement Built(string? role = "agents", string? version = "0.1.14600", ProcessLoadReport? load = null, MachineSessionCounts? counts = null, bool noLoad = false)
    {
        var value = FleetMachineMetadata.Build(7, Now, role, version, noLoad ? null : load ?? Load(Now.AddSeconds(-4)), Stale, counts ?? new(2, 1, 3, 0, true));
        Assert.NotNull(value);
        Assert.NotNull(RosterMachineMetadata.Read(value.Value));
        return value.Value;
    }

    static (JsonElement Observation, JsonElement Value) Group(JsonElement m, string name) =>
        (m.GetProperty("o")[m.GetProperty(name)[0].GetInt32()], m.GetProperty(name)[1]);

    [Fact]
    public void What_the_host_knows_is_a_record_the_relay_admits()
    {
        var m = Built();
        var (identity, who) = Group(m, "identity");
        Assert.Equal("""[7,"2026-12-25T12:00:00Z","person-claim","untrusted","known"]""", identity.GetRawText());
        Assert.Equal("""{"role":"agents","hostVersion":"0.1.14600"}""", who.GetRawText());
        var (measured, load) = Group(m, "load");
        Assert.Equal("""[7,"2026-12-25T11:59:56Z","host-observed","untrusted","known"]""", measured.GetRawText());
        // CPU rounds up and memory down, so headroom is never overstated.
        Assert.Equal("""{"cpuPercent":13,"cores":8,"availableMemoryMiB":3,"totalMemoryMiB":16}""", load.GetRawText());
        var (counted, counts) = Group(m, "counts");
        Assert.Equal("""[7,"2026-12-25T12:00:00Z","host-observed","untrusted","known"]""", counted.GetRawText());
        Assert.Equal("""{"working":2,"waiting":1,"idle":3,"ending":0,"complete":true}""", counts.GetRawText());
        Assert.False(m.TryGetProperty("connectivity", out _));
    }

    [Theory]
    [InlineData(null, "0.1.14600")]
    [InlineData("agents", null)]
    [InlineData("agents", "0.1 14600")]
    [InlineData("agents", "")]
    public void An_unset_or_bad_identity_is_unknown_never_empty(string? role, string? version)
    {
        var (observation, value) = Group(Built(role, version), "identity");
        Assert.Equal("unknown", observation[4].GetString());
        Assert.Equal(JsonValueKind.Null, value.ValueKind);
    }

    public static TheoryData<ProcessLoadReport> UnknownLoads => new()
    {
        Load(Now.AddSeconds(-31)), Load(Now.AddSeconds(5)), Load(Now, cpu: null), Load(Now, processors: 0),
        Load(Now, available: null), Load(Now, total: null), Load(Now, available: 17 * MiB), Load(Now, cpu: 101),
    };

    [Theory]
    [MemberData(nameof(UnknownLoads))]
    public void A_stale_partial_or_impossible_sample_is_unknown_load(ProcessLoadReport sample)
    {
        var (observation, value) = Group(Built(load: sample), "load");
        Assert.Equal("unknown", observation[4].GetString());
        Assert.Equal(JsonValueKind.Null, value.ValueKind);
    }

    [Fact]
    public void No_sample_or_no_discovery_is_unknown()
    {
        var m = FleetMachineMetadata.Build(1, Now, "general", "0.1.1", null, Stale, null);
        Assert.NotNull(m);
        Assert.NotNull(RosterMachineMetadata.Read(m.Value));
        Assert.Equal(JsonValueKind.Null, Group(m.Value, "load").Value.ValueKind);
        Assert.Equal(JsonValueKind.Null, Group(m.Value, "counts").Value.ValueKind);
    }

    [Fact]
    public void Discovery_counts_errored_as_waiting_and_a_held_one_as_incomplete()
    {
        SessionStatus[] found = [SessionStatus.Working, SessionStatus.Errored, SessionStatus.Waiting, SessionStatus.Idle, SessionStatus.Ending, SessionStatus.Idle];
        Assert.Equal(new MachineSessionCounts(1, 2, 2, 1, true), FleetMachineMetadata.Count(found, complete: true));
        Assert.False(FleetMachineMetadata.Count(found, complete: false).Complete);
    }

    [Fact]
    public void A_value_the_relay_would_refuse_is_never_built()
    {
        var widest = new string('9', 64);
        var most = new MachineSessionCounts(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, true);
        Assert.Null(FleetMachineMetadata.Build(9007199254740991, Now, "control-plane", widest, Load(Now, processors: 65535, available: long.MaxValue / 2, total: long.MaxValue / 2), Stale, most));
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"fleet":{}}""", null)]
    [InlineData("""{"fleet":{"machineRole":null}}""", null)]
    [InlineData("""{"fleet":{"machineRole":"general"}}""", "general")]
    [InlineData("""{"fleet":{"machineRole":"agents"}}""", "agents")]
    [InlineData("""{"fleet":{"machineRole":"coordinators"}}""", "coordinators")]
    [InlineData("""{"fleet":{"machineRole":"ci-only"}}""", "ci-only")]
    [InlineData("""{"fleet":{"machineRole":"control-plane"}}""", "control-plane")]
    public void The_person_set_role_is_read_and_unset_or_null_is_unknown(string json, string? expected)
    {
        var (settings, problem) = HostSettings.Parse(json, "fixture-config");
        Assert.Null(problem);
        Assert.Equal(expected, settings.FleetMachineRole);
    }

    [Theory]
    [InlineData("\"boss\"")]
    [InlineData("\"Agents\"")]
    [InlineData("\"\"")]
    [InlineData("3")]
    [InlineData("true")]
    [InlineData("""["agents"]""")]
    [InlineData("""{"role":"agents"}""")]
    public void Any_other_role_value_is_a_config_problem(string value)
    {
        var (_, problem) = HostSettings.Parse("{\"fleet\":{\"machineRole\":" + value + "}}", "fixture-config");
        Assert.NotNull(problem);
        Assert.Contains("fleet.machineRole", problem);
    }

    [Fact]
    public void Config_set_writes_a_valid_role_and_refuses_an_invalid_one_unwritten()
    {
        var folder = Directory.CreateTempSubdirectory("abh-machine-role-").FullName;
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, ConfigCommands.Run(["config", "set", "fleet.machineRole", "ci-only"], folder, output, error));
            Assert.Equal("ci-only", HostSettings.Load(folder).Settings.FleetMachineRole);
            var written = File.ReadAllText(Path.Combine(folder, HostSettings.FileName));
            Assert.Equal(1, ConfigCommands.Run(["config", "set", "fleet.machineRole", "boss"], folder, output, error));
            Assert.Equal(1, ConfigCommands.Run(["config", "set", "fleet.machineRole", "3"], folder, output, error));
            Assert.Equal(written, File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));
            Assert.Contains("fleet.machineRole", error.ToString());
            Assert.Equal(0, ConfigCommands.Run(["config", "unset", "fleet.machineRole"], folder, output, error));
            Assert.Null(HostSettings.Load(folder).Settings.FleetMachineRole);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
