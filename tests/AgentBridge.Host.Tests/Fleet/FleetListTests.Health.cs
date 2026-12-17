using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

public sealed partial class FleetListTests
{
    static readonly (int? Compactions, long? Bytes, string? Unavailable)[] HealthCases =
    [
        (null, null, null), (0, 0, null), (int.MaxValue, long.MaxValue, null),
        (3, null, "access-denied"), (1, null, "path-unavailable"), (1, null, "not-a-file"),
        (1, null, "not-found"), (1, null, "io-error"), (1, null, "invalid-path"),
    ];

    public static IEnumerable<object?[]> HealthValues =>
        HealthCases.Select(value => new object?[] { value.Compactions, value.Bytes, value.Unavailable });

    [Theory]
    [MemberData(nameof(HealthValues))]
    public async Task Health_values_are_admitted_and_reach_roster_without_side_reads(int? compactions, long? bytes, string? unavailable)
    {
        var (record, _) = await PublishHealth(compactions, bytes, unavailable);
        var machine = Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = Device, online = true, record })]));
        var session = Assert.Single(machine.Sessions);
        Assert.Equal("gpt-6.1-sol", session.Model);
        Assert.Equal(new RosterSessionHealth(compactions, bytes, unavailable, "medium", "long"), session.HealthData);
    }

    static async Task<(JsonElement Record, Dictionary<string, object?> Fields)> PublishHealth(int? compactions, long? bytes, string? unavailable)
    {
        var fields = new Dictionary<string, object?>
        {
            ["id"] = "1234567890abcdef", ["node"] = Node, ["state"] = "working", ["since"] = Started,
            ["model"] = "gpt-6.1-sol", ["effort"] = "medium", ["contextTier"] = "long",
        };
        if (compactions is not null) { fields["compactions"] = compactions; }
        if (bytes is not null) { fields["transcriptBytes"] = bytes; }
        if (unavailable is not null) { fields["transcriptBytesUnavailable"] = unavailable; }
        var record = JsonSerializer.SerializeToElement(new
        { v = 1, machine = Device, epoch = "aaaaaaaaaaaaaaaa", seq = 1, at = Started, truncated = false, sessions = new[] { fields } });
        Assert.Null(RosterFields.Check(record, Device, out _, out _, out _));
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with
        {
            Id = "1234567890abcdef1234567890abcdef", Status = SessionStatus.Working, StatusSince = Started,
            Model = "gpt-6.1-sol", Effort = "medium", Context = "long", TranscriptBytes = bytes,
            TranscriptBytesUnavailable = unavailable, Activity = new Activity { Compactions = compactions },
        }] };
        var publication = new FleetPublication(source, Device, share: true);
        Assert.True(await publication.PollAsync((value, _) => { record = value; return Task.CompletedTask; }, relaySupportsSessionHealth: true));
        Assert.Null(RosterFields.Check(record, Device, out _, out _, out _));
        return (record, fields);
    }

    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Health_values_reach_cli_without_side_reads()
    {
        foreach (var value in HealthCases)
        {
            var (record, fields) = await PublishHealth(value.Compactions, value.Bytes, value.Unavailable);
            roster.Machines = RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = Device, online = true, record })]);
            var op = Op();
            var caller = Hello(AgentProtocol.ScopeRead);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = await FleetListCommands.ExecuteAsync(["fleet", "list", "--json"], output, error, "fixture-token",
                async (verb, data) => verb == FleetList.Op
                    ? JsonSerializer.SerializeToElement(await op.HandleAsync(caller, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options)
                    : Body("{}"));
            Assert.Equal(0, code);
            Assert.Empty(error.ToString());
            var row = Assert.Single(Body(output.ToString()).GetProperty("sessions").EnumerateArray());
            foreach (var field in fields.Where(p => p.Key is not ("id" or "since")))
            { Assert.Equal(JsonSerializer.Serialize(field.Value), row.GetProperty(field.Key).GetRawText()); }
            foreach (var field in new[] { "compactions", "transcriptBytes", "transcriptBytesUnavailable" }.Except(fields.Keys))
            { Assert.False(row.TryGetProperty(field, out _)); }
            Assert.False(row.TryGetProperty("contextUse", out _));
            Assert.DoesNotContain("private", output.ToString());
        }
    }

    [Theory]
    [InlineData("compactions", "-1")]
    [InlineData("compactions", "2147483648")]
    [InlineData("compactions", "1.5")]
    [InlineData("transcriptBytes", "-1")]
    [InlineData("transcriptBytes", "9223372036854775808")]
    [InlineData("transcriptBytes", "\"123\"")]
    [InlineData("transcriptBytesUnavailable", "\"private path\"")]
    [InlineData("transcriptBytesUnavailable", "null")]
    [InlineData("effort", "\"\"")]
    [InlineData("contextTier", "\"private text\"")]
    [InlineData("effort", "\"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"")]
    [InlineData("transcriptBytes", "0,\"transcriptBytesUnavailable\":\"not-found\"")]
    public void Invalid_health_metadata_refuses_the_record(string field, string value)
    {
        var record = Body($$"""
            {"v":1,"machine":"{{Device}}","epoch":"aaaaaaaaaaaaaaaa","seq":1,"at":"2026-11-07T12:00:00Z","truncated":false,
             "sessions":[{"id":"1234567890abcdef","node":"{{Node}}","state":"working","since":"2026-11-07T12:00:00Z","{{field}}":{{value}}}]}
            """);
        Assert.Equal("bad-record", RosterFields.Check(record, Device, out _, out _, out _));
    }

    [Fact]
    public async Task Health_publication_downgrades_on_reconnect_and_unknown_values_clear_without_zero_filling()
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with
        { Model = "gpt-6.1-sol", Effort = "high", Context = "long", TranscriptBytes = 10, Activity = new Activity { Compactions = 2 } }] };
        var publication = new FleetPublication(source, Device, share: true);
        JsonElement record = default;
        Task Put(JsonElement value, CancellationToken _) { record = value; return Task.CompletedTask; }
        await publication.PollAsync(Put, relaySupportsSessionHealth: true);
        Assert.Equal(2, record.GetProperty("sessions")[0].GetProperty("compactions").GetInt32());
        await publication.PollAsync(Put, force: true, relaySupportsModelContext: true);
        var legacy = record.GetProperty("sessions")[0];
        Assert.True(legacy.TryGetProperty("model", out _));
        Assert.All(RosterSessionHealth.Members, field => Assert.False(legacy.TryGetProperty(field, out _)));
        source.Sessions[0] = source.Sessions[0] with
        { Model = null, Effort = null, Context = null, TranscriptBytes = null, Activity = new Activity() };
        Assert.True(await publication.PollAsync(Put, relaySupportsSessionHealth: true));
        var unknown = record.GetProperty("sessions")[0];
        Assert.False(unknown.TryGetProperty("model", out _));
        Assert.All(RosterSessionHealth.Members, field => Assert.False(unknown.TryGetProperty(field, out _)));
        Assert.False(await publication.PollAsync(Put, relaySupportsSessionHealth: true));
    }

    [Fact]
    public async Task Invalid_source_health_is_reported_and_omitted_while_other_fields_publish()
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with
        { Model = "gpt-6.1-sol", Effort = "private text", Context = "long", TranscriptBytes = -1,
            TranscriptBytesUnavailable = "private path", Activity = new Activity { Compactions = -1 } }] };
        var logs = new List<string>();
        JsonElement record = default;
        var publication = new FleetPublication(source, Device, share: true, log: logs.Add);
        await publication.PollAsync((value, _) => { record = value; return Task.CompletedTask; }, relaySupportsSessionHealth: true);
        Assert.Contains("fleet session health: invalid metadata omitted", logs);
        Assert.Null(RosterFields.Check(record, Device, out _, out _, out _));
        var row = record.GetProperty("sessions")[0];
        Assert.Equal("long", row.GetProperty("contextTier").GetString());
        Assert.All(new[] { "compactions", "transcriptBytes", "transcriptBytesUnavailable", "effort" },
            field => Assert.False(row.TryGetProperty(field, out _)));
        Assert.DoesNotContain("private", record.GetRawText());
    }
}
