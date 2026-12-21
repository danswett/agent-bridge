using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8544: a session the doorbell setting covers whose reader is unproven carries doorbell under rosterDoorbellV1 only.
// agentKind stays behind rosterExecutionIdentityV1 (Eng ruling (b)); a doorbell row does not carry it early.
public sealed class FleetDoorbellTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    // #8562 review renamed the receipt's code to readerUnproven; the roster publishes the mailbox's code, so it must be that same code.
    [Fact]
    public void The_roster_takes_the_code_a_send_receipt_gives() => Assert.True(RosterDoorbell.IsCode(AgentBridge.Host.Lite.LiteDoorbell.Unproven));

    [Fact]
    public async Task The_doorbell_reaches_only_a_relay_with_the_capability_and_agentKind_stays_behind_execution_identity()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2) with { Agent = AgentKind.Codex },
            FleetPublisherTests.NewSession(3), FleetPublisherTests.NewSession(4)];
        var (codex, proven, junk) = (source.Sessions[1].Id, source.Sessions[2].Id, source.Sessions[3].Id);
        // As in production, the mailbox never covers a Codex session, so it never yields a code for one.
        var publisher = new FleetPublisher(source, "machine", time: time,
            doorbell: (id, _) => id == codex || id == proven ? null : id == junk ? "doorbellOff:other" : RosterDoorbell.ReaderUnproven);
        Assert.True(await publisher.PublishAsync(Put, force: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r =>
        {
            Assert.False(r.TryGetProperty("doorbell", out _));
            Assert.False(r.TryGetProperty("agentKind", out _));
        });

        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsDoorbell: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var rows = Rows();
        Assert.Equal(RosterDoorbell.ReaderUnproven, RosterDoorbell.Read(rows[0]));
        Assert.False(rows[0].GetProperty("fieldObservedAt").TryGetProperty("doorbell", out _));
        Assert.All(rows, r => Assert.False(r.TryGetProperty("agentKind", out _)));
        foreach (var i in new[] { 1, 2, 3 }) { Assert.False(rows[i].TryGetProperty("doorbell", out _)); }

        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsDoorbell: true, relaySupportsExecutionIdentity: true));
        rows = Rows();
        Assert.Equal(["copilot", "codex", "copilot", "copilot"], rows.Select(RosterExecutionIdentity.ReadKind));
        Assert.False(rows[1].TryGetProperty("doorbell", out _));
    }

    // A session row marked stale is a cached copy even on an online machine, so the list carries no doorbell for it.
    [Fact]
    public void The_list_carries_no_doorbell_for_a_stale_row()
    {
        var since = time.GetUtcNow();
        FleetSession Row(string node, string? evidence) => new(node, node, "idle", since)
        { Doorbell = RosterDoorbell.ReaderUnproven, Evidence = evidence is null ? null : SessionEvidence.Read(JsonDocument.Parse(evidence).RootElement) };
        var machine = new FleetMachine("machine", true, [Row("agent_bridge_live", null), Row("agent_bridge_stale", """{"stale":true}""")]);
        var list = JsonSerializer.SerializeToElement(Assert.Single(FleetList.Pack("doorbell", [machine], true, since)), ProtocolJson.Options);
        var bells = list.GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!, r => r.TryGetProperty("doorbell", out _));
        Assert.True(bells["agent_bridge_live"]);
        Assert.False(bells["agent_bridge_stale"]);
    }

    List<JsonElement> Rows()
    {
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        return source.Sessions.Select(s => rows[HaContract.NodeId(s.Id)]).ToList();
    }
}