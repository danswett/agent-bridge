using System.Reflection;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetListTests
{
    // Admitted members deliberately not in the fleet.list projection, each with its documented reason.
    static readonly Dictionary<string, string> NotListedSession = new(StringComparer.Ordinal)
    {
        ["id"] = "carried as node's suffix (agent_bridge_<id>); node is the row key",
        ["stale"] = "reader-derived: the list marks cached offline rows stale (agent-operations.md)",
        ["claim"] = "TODO #6398: no FleetPublisher producer yet (native-launcher.md S9 claim on roster)",
        ["metadata"] = "TODO #6398: no FleetPublisher producer for the R1 role-metadata group",
        ["unsentLength"] = "TODO #6398: no composer producer yet (roster-contract.md cut 22)",
        ["unsentHash"] = "TODO #6398: no composer producer yet (roster-contract.md cut 22)",
        ["provenance"] = "TODO #6398: no sender-proof producer yet (roster-contract.md cut 22)",
        ["senderVerified"] = "TODO #6398: no sender-proof producer yet (roster-contract.md cut 22)",
        ["lastReplyAt"] = "TODO #6398: no reply-time producer yet (roster-contract.md cut 14)",
        // A 3-second delivery-time signal that grants nothing (roster.md); a paged, cached list would show it stale.
        ["screenIdle"] = "delivery-time signal, read by the deliverer at send, not listed",
        ["mainInputReady"] = "delivery-time signal, read by the deliverer at send, not listed",
        ["screenObservedAt"] = "delivery-time signal, read by the deliverer at send, not listed",
        ["activationId"] = "durable errors are dark; read into sessionsByState decisions, not a list column (roster.md Durable errors)",
        ["errorSupport"] = "durable errors are dark; read into sessionsByState decisions, not a list column (roster.md Durable errors)",
        // Roster cut 7 (#6122): dark until the host flips rosterExecutionIdentityV1 after the relay reader floor; then listed (cut 7c).
        ["agentKind"] = "dark: published only to a relay offering rosterExecutionIdentityV1, which production does not yet send (cut 7)",
        ["hostVersion"] = "dark: published only to a relay offering rosterExecutionIdentityV1, which production does not yet send (cut 7)",
        ["cliVersion"] = "dark: its producer is cut 7b (#7361), behind the same rosterExecutionIdentityV1 flag",
        ["stopIntent"] = "dark: published only to a relay offering rosterStopIntentV1, which production does not yet send (cut 16a)",
    };

    static readonly Dictionary<string, string> NotListedRecord = new(StringComparer.Ordinal)
    {
        ["v"] = "wire version only",
        ["epoch"] = "internal ordering (RelayFleetRoster.Settle)",
        ["seq"] = "internal ordering (RelayFleetRoster.Settle)",
        ["at"] = "internal ordering and health freshness",
        ["total"] = "only beside truncated, which the list reports as complete:false",
        ["sig"] = "signature; verified, never listed",
        ["page"] = "page-set assembly in RelayRegistryCache",
        ["pages"] = "page-set assembly in RelayRegistryCache",
        ["view"] = "R2 shard envelope; no FleetPublisher producer (roster-r2-transport.md)",
        ["groups"] = "R2 shard envelope; no FleetPublisher producer (roster-r2-transport.md)",
        ["manifest"] = "R2 shard envelope; no FleetPublisher producer (roster-r2-transport.md)",
        ["shards"] = "R2 shard envelope; no FleetPublisher producer (roster-r2-transport.md)",
        ["health"] = "listed only from a pinned serving host's verified signature (MachineHealthTests)",
        ["machineMetadata"] = "TODO #6398: no FleetPublisher producer for the R2 machine-metadata groups (#4969)",
    };

    static HashSet<string> Admitted(string field) =>
        (HashSet<string>)typeof(RosterFields).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public async Task Every_admitted_member_survives_to_the_list()
    {
        Session Full(int i) => FleetPublisherTests.NewSession(i) with
        {
            Id = $"{i:x8}-0000-4000-8000-000000000000", Status = SessionStatus.Working, StatusSince = Started, Model = "gpt-6.1-sol", Effort = "high", Context = "long",
            ContextUse = new(200000, 50000, 25, "complete"), TurnStartedAt = Started, LastActivityAt = Started.AddSeconds(3), AnsweredAt = Started.AddSeconds(2), Activity = new Activity { Compactions = 2, Turn = "AbCdEfGhIjKlMn_-", CurrentTool = new() { Id = "t1", Name = "powershell", Status = ToolStatus.Done, StartedAt = Started, EndedAt = Started.AddSeconds(3) } }, WaitingOn = "helper",
            QueueDeferral = new("lane-parked", Started, Started, 0, false) { LaneError = "composer-unverified" },
            Owner = new() { State = SessionEvidenceState.Known, Principal = "owner@fixture" },
            Pr = new() { State = SessionEvidenceState.Known, Number = 42 },
            Finished = new() { State = SessionEvidenceState.Known, Value = false },
        };
        // transcriptBytes and transcriptBytesUnavailable are exclusive, so two rows carry them between them.
        var source = new FleetPublisherTests.Source
        {
            Sessions = [Full(1) with { TranscriptBytes = 10 }, Full(2) with { TranscriptBytesUnavailable = "not-found" },
                Full(3) with { Question = FleetPublisherTests.Ask(QuestionKind.Form) with { AskedAt = Started } },
                Full(4) with { QueueDeferral = new("composerNotEmpty", Started, Started, 0, true) { LaneError = "composer-unverified" } }],
            Binding = _ => new SessionProcess(42, Started),
        };
        var offer = new FleetLaunchOffer(1, true, [new("copilot", ["gpt-6.1-sol"], ["high"], [])], [new("repo")]);
        var publisher = new FleetPublisher(source, Device, _ => "survival", new FixedTime(Started), sessionRole: (_, _) => SessionRoles.Lead,
            launchOffers: () => offer, displayRole: (_, _) => "builder", health: at => new MachineHealth(new("1.2.3", at), new("current", at)),
            screen: (_, _) => new RosterScreenProof(true, true, Started), turnHold: _ => (Started, 2, 1),
            replaces: (_, _) => "0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0",
            replacesChain: (_, _) => ["0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0", "1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0"],
            doorbell: (_, _) => RosterDoorbell.ReaderUnproven);
        var sent = new List<JsonElement>();
        Assert.True(await publisher.PublishAsync((r, _) => { sent.Add(r); return Task.CompletedTask; }, relaySupportsSessionId: true, relaySupportsEvidence: true,
            relaySupportsSessionRole: true, relaySupportsLaunchOffers: true, relaySupportsDisplayRole: true, relaySupportsHealth: true, relaySupportsLaneErrors: true,
            relaySupportsFieldObservedAt: true, relaySupportsLaneDelivery: true, relaySupportsAwaitingAnswer: true, relaySupportsModelContext: true,
            relaySupportsDevBoxKeepAwake: true, relaySupportsScreenProof: true, relaySupportsSessionHealth: true, relaySupportsPages: true, relaySupportsWait: true, relaySupportsLaneHold: true, relaySupportsLastTool: true, relaySupportsTurn: true, relaySupportsTurnHold: true, relaySupportsReplaces: true, relaySupportsReplacesChain: true, relaySupportsActivityTimes: true, relaySupportsDoorbell: true));
        var record = Assert.Single(sent);
        Assert.Null(RosterFields.Check(record, Device, out _, out _, out _));

        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 0, part = 1, of = 1, machine = Device, online = true, record }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 0, known = new object[0] })]));
        var machines = RelayFleetRoster.Parse(cache.Snapshot!.Frames);
        var list = JsonSerializer.SerializeToElement(Assert.Single(FleetList.Pack("survival", machines, true, Started)), ProtocolJson.Options);
        var rows = list.GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);

        var dropped = new List<string>();
        var published = record.GetProperty("sessions").EnumerateArray().ToList();
        foreach (var member in Admitted("SessionMembers").Where(m => !NotListedSession.ContainsKey(m)).Order(StringComparer.Ordinal))
        {
            var carriers = published.Where(s => s.TryGetProperty(member, out _)).ToList();
            if (carriers.Count == 0) { dropped.Add($"{member}: never published"); continue; }
            if (carriers.Any(s => !rows[s.GetProperty("node").GetString()!].TryGetProperty(member, out var listed) || !Same(s.GetProperty(member), listed)))
            { dropped.Add($"{member}: lost before the list"); }
        }
        var listedMachine = Assert.Single(list.GetProperty("machines").EnumerateArray());
        foreach (var member in Admitted("RecordMembers").Where(m => !NotListedRecord.ContainsKey(m)))
        {
            var survives = member switch
            {
                "machine" => listedMachine.GetProperty("machine").GetString() == Device,
                "truncated" => listedMachine.GetProperty("complete").GetBoolean() == !record.GetProperty("truncated").GetBoolean(),
                "sessions" => rows.Count == published.Count,
                // Served by fleet.list launchOptions from the parsed machine, not the listing.
                "launch" => JsonElement.DeepEquals(record.GetProperty("launch"), Assert.Single(machines).Launch!.Value),
                _ => false,
            };
            if (!survives) { dropped.Add($"record {member}: lost before the list"); }
        }
        Assert.Empty(dropped);
        Assert.Subset(Admitted("SessionMembers"), NotListedSession.Keys.ToHashSet());
        Assert.Subset(Admitted("RecordMembers"), NotListedRecord.Keys.ToHashSet());
    }

    // Equal JSON, reading timestamps as instants since the list writes them in its own format.
    static bool Same(JsonElement a, JsonElement b) => (a.ValueKind, b.ValueKind) switch
    {
        (JsonValueKind.String, JsonValueKind.String) => a.GetString() == b.GetString()
            || a.TryGetDateTimeOffset(out var x) && b.TryGetDateTimeOffset(out var y) && x == y,
        (JsonValueKind.Object, JsonValueKind.Object) => a.EnumerateObject().Count() == b.EnumerateObject().Count()
            && a.EnumerateObject().All(p => b.TryGetProperty(p.Name, out var q) && Same(p.Value, q)),
        _ => JsonElement.DeepEquals(a, b),
    };
}
