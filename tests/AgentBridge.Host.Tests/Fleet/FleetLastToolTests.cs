using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 14 (#5728): the latest tool call reaches the row as lastTool, by category only, under rosterLastToolV1 only.
public sealed class FleetLastToolTests
{
    static readonly DateTimeOffset Started = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Started.AddMinutes(1));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    // As the host holds it: a running call is current and in the history; a finished one is in the history only (session.get).
    static Session With(int i, params ToolCall[] calls) => FleetPublisherTests.NewSession(i) with
    {
        Activity = new Activity { CurrentTool = calls.LastOrDefault(c => c.Status == ToolStatus.Running), History = calls.Length == 0 ? null : calls },
    };

    static ToolCall Tool(string name, ToolStatus status, DateTimeOffset? ended = null) =>
        new() { Id = "t", Name = name, Summary = "Remove-Item C:\\secret", Status = status, StartedAt = Started, EndedAt = ended };

    Dictionary<string, JsonElement> Rows() => sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);

    [Fact]
    public async Task Each_tool_state_reaches_the_row_by_category_and_a_quiet_session_carries_none()
    {
        source.Sessions = [With(1, Tool("powershell", ToolStatus.Running)), With(2, Tool("Edit", ToolStatus.Done, Started.AddSeconds(4))),
            With(3, Tool("view", ToolStatus.Done, Started.AddSeconds(1)), Tool("mcp-custom-thing", ToolStatus.Failed, Started.AddSeconds(2))), With(4),
            With(5, Tool("grep", ToolStatus.Done, Started.AddSeconds(-1)))];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsLastTool: true));
        var rows = Rows();
        RosterLastTool.Read(rows[HaContract.NodeId(source.Sessions[0].Id)]).ShouldBe(("shell", "running", Started, null));
        RosterLastTool.Read(rows[HaContract.NodeId(source.Sessions[1].Id)]).ShouldBe(("edit", "done", Started, Started.AddSeconds(4)));
        RosterLastTool.Read(rows[HaContract.NodeId(source.Sessions[2].Id)]).ShouldBe(("other", "failed", Started, Started.AddSeconds(2)));
        Assert.False(rows[HaContract.NodeId(source.Sessions[3].Id)].TryGetProperty("lastTool", out _));
        // An end read before the start is left out, never sent for the relay to refuse the record.
        RosterLastTool.Read(rows[HaContract.NodeId(source.Sessions[4].Id)]).ShouldBe(("search", "done", Started, null));
        // The category only: no name, summary or arguments.
        Assert.DoesNotContain("secret", sent[^1].GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("powershell", sent[^1].GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finished_call_the_client_budget_dropped_still_reaches_the_row()
    {
        var full = With(1, Tool("bash", ToolStatus.Done, Started.AddSeconds(5)));
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Unbudgeted = id => id == full.Id ? full : null;
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsLastTool: true));
        RosterLastTool.Read(Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray())).ShouldBe(("shell", "done", Started, Started.AddSeconds(5)));
    }

    [Fact]
    public async Task Nothing_goes_to_a_relay_without_the_capability_and_it_is_never_stamped()
    {
        source.Sessions = [With(1, Tool("grep", ToolStatus.Running))];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("lastTool", out _)));

        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsLastTool: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var row = Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.Equal("search", row.GetProperty("lastTool").GetProperty("kind").GetString());
        Assert.True(row.GetProperty("fieldObservedAt").TryGetProperty("state", out _));
        Assert.False(row.GetProperty("fieldObservedAt").TryGetProperty("lastTool", out _));
    }

    [Theory]
    [InlineData("bash", "shell")]
    [InlineData("view", "read")]
    [InlineData("create", "edit")]
    [InlineData("Glob", "search")]
    [InlineData("WebFetch", "web")]
    [InlineData("task", "agent")]
    [InlineData("github-mcp-server-get_file_contents", "other")]
    [InlineData(null, "other")]
    public void A_tool_name_maps_to_one_closed_category(string? name, string kind)
    {
        Assert.Equal(kind, RosterLastTool.KindOf(name));
        Assert.Contains(kind, RosterLastTool.Kinds);
    }

    [Fact]
    public void The_relay_takes_only_the_closed_shape()
    {
        static bool Valid(string tool) => RosterLastTool.ValidRow(JsonDocument.Parse("{\"state\":\"working\"" + tool + "}").RootElement);
        const string At = "\"startedAt\":\"2026-12-15T09:00:00Z\"";
        Assert.True(Valid(""));
        Assert.True(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"running\"," + At + "}"));
        Assert.True(Valid(",\"lastTool\":{\"kind\":\"edit\",\"state\":\"done\"," + At + ",\"endedAt\":\"2026-12-15T09:00:04Z\"}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"powershell\",\"state\":\"running\"," + At + "}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"paused\"," + At + "}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"running\"}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"running\"," + At + ",\"endedAt\":\"2026-12-15T09:00:04Z\"}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"done\"," + At + ",\"endedAt\":\"2026-12-15T08:59:00Z\"}"));
        Assert.False(Valid(",\"lastTool\":{\"kind\":\"shell\",\"state\":\"done\"," + At + ",\"summary\":\"x\"}"));
        Assert.False(Valid(",\"lastTool\":\"shell\""));
    }
}

static class LastToolAssert
{
    public static void ShouldBe(this (string Kind, string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt)? actual,
        (string Kind, string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt) expected) => Assert.Equal(expected, actual);
}
