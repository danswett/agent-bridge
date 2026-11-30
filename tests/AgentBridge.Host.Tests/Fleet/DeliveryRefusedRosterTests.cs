using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #4791: a session this host refused to type into is marked in the roster, only to a relay that takes the marker, and a
// marker left out of a record is said, never silent.
public sealed class DeliveryRefusedRosterTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly SessionRegistry registry;
    readonly DeliveryRefusals refusals;
    readonly List<JsonElement> sent = [];

    public DeliveryRefusedRosterTests() { registry = new(time); refusals = new(time); }

    FleetPublisher Publisher(Func<string, string?>? name = null) => new(source, "machine", name, time, refusals: refusals);
    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(registry.Put("account", "machine", record));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }
    async Task Publish(FleetPublisher publisher)
    {
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true, relaySupportsRefusals: true));
    }
    static string Short(Session s) => HaContract.NodeId(s.Id)["agent_bridge_".Length..];
    JsonElement Row(Session s) => sent[^1].GetProperty("sessions").EnumerateArray().Single(r => r.GetProperty("id").GetString() == Short(s));
    int Rows() => sent[^1].GetProperty("sessions").GetArrayLength();
    int Marked() => sent[^1].GetProperty("sessions").EnumerateArray().Count(r => r.TryGetProperty("deliveryRefused", out _));
    bool SaysIncomplete() => sent[^1].TryGetProperty("markersComplete", out var v) && !v.GetBoolean();

    [Fact]
    public async Task A_refused_session_carries_the_latest_code_and_the_first_refusals_time_and_stays_idle()
    {
        var stuck = source.Sessions[0];
        refusals.Refused(stuck.Id, DeliveryRefusedCodes.NoBox);
        time.Advance(TimeSpan.FromMinutes(5));
        refusals.Refused(stuck.Id, DeliveryRefusedCodes.Occupied);

        await Publish(Publisher());

        var marker = Row(stuck).GetProperty("deliveryRefused");
        Assert.Equal(["code", "since"], marker.EnumerateObject().Select(p => p.Name));
        Assert.Equal("occupied", marker.GetProperty("code").GetString());
        Assert.Equal("2026-11-30T16:00:00Z", marker.GetProperty("since").GetString());
        Assert.Equal("idle", Row(stuck).GetProperty("state").GetString());
        Assert.Equal("none", Row(stuck).GetProperty("attention").GetProperty("kind").GetString());
        Assert.Equal(1, Marked());
        Assert.False(sent[^1].TryGetProperty("markersComplete", out _));
    }

    [Fact]
    public async Task An_old_relay_that_refuses_the_whole_record_is_never_sent_the_new_members()
    {
        string[] record = ["v", "machine", "epoch", "seq", "at", "truncated", "total", "sessions", "sig"];
        string[] session = ["id", "node", "name", "state", "since", "startedAt", "sessionId", "attention", "openAsks", "observedAt"];
        Task OldRelay(JsonElement r, CancellationToken ct)
        {
            if (r.EnumerateObject().Any(p => !record.Contains(p.Name))
                || r.GetProperty("sessions").EnumerateArray().Any(s => s.EnumerateObject().Any(p => !session.Contains(p.Name))))
            { throw new InvalidOperationException("bad-record"); }
            sent.Add(r.Clone());
            return Task.CompletedTask;
        }
        foreach (var s in source.Sessions) { refusals.Refused(s.Id, DeliveryRefusedCodes.Held); }
        var publisher = Publisher();

        await publisher.PublishAsync(OldRelay, force: true, relaySupportsEvidence: true);

        Assert.Equal(source.Sessions.Count, Rows());
        // The fake bites: sent unasked, the same record would have taken every session out of the roster.
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(OldRelay, force: true, relaySupportsEvidence: true, relaySupportsRefusals: true));
    }

    [Fact]
    public async Task A_host_rolled_back_to_the_previous_build_replaces_a_marked_record_with_an_unmarked_one()
    {
        refusals.Refused(source.Sessions[0].Id, DeliveryRefusedCodes.Screen);
        await Publish(Publisher());
        Assert.Equal(1, Marked());
        time.Advance(TimeSpan.FromSeconds(30));

        // The previous build has no marker store and passes no capability.
        await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, relaySupportsEvidence: true);

        Assert.Equal(0, Marked());
        Assert.False(sent[^1].TryGetProperty("markersComplete", out _));
        Assert.DoesNotContain("deliveryRefused", Assert.Single(registry.Read("account")).Json);
    }

    [Fact]
    public async Task A_record_over_the_limit_gives_up_markers_before_any_row_and_says_so()
    {
        static string Long(string _) => new('+', 64);
        var publisher = Publisher(Long);
        // The most sessions that fit unmarked, so that any marker is over the limit.
        source.Sessions = Enumerable.Range(1, 30).Select(FleetPublisherTests.NewSession).ToList();
        await Publish(publisher);
        while (Rows() == source.Sessions.Count)
        {
            source.Sessions.Add(FleetPublisherTests.NewSession(source.Sessions.Count + 1));
            await Publish(publisher);
        }
        source.Sessions.RemoveAt(source.Sessions.Count - 1);
        await Publish(publisher);
        var fit = source.Sessions.Count;
        Assert.Equal(fit, Rows());
        foreach (var s in source.Sessions) { refusals.Refused(s.Id, DeliveryRefusedCodes.Occupied); }

        await Publish(publisher);

        Assert.Equal(fit, Rows());
        Assert.Equal(0, Marked());
        Assert.True(SaysIncomplete());
    }

    [Fact]
    public async Task A_marked_session_cut_from_the_record_makes_the_record_say_markers_are_incomplete()
    {
        source.Sessions = Enumerable.Range(1, 70).Select(FleetPublisherTests.NewSession).ToList();
        // The least recently changed is the first cut.
        refusals.Refused(source.Sessions[0].Id, DeliveryRefusedCodes.NotReady);

        await Publish(Publisher());

        Assert.Equal(0, Marked());
        Assert.True(SaysIncomplete());
    }

    [Fact]
    public async Task A_marker_is_kept_through_a_discovery_hold_and_dropped_when_its_session_ends()
    {
        var gone = source.Sessions[0];
        refusals.Refused(gone.Id, DeliveryRefusedCodes.Occupied);
        source.Sessions.RemoveAt(0);
        source.Held = new DiscoveryHeld("discovery incomplete", [AgentKind.Copilot]);
        await new FleetPublisher(source, "machine", time: time, refusals: refusals).PublishAsync(Put, force: true);
        Assert.NotNull(refusals.Get(gone.Id));

        source.Held = null;
        await Publish(Publisher());

        Assert.Null(refusals.Get(gone.Id));
    }

    [Fact]
    public async Task A_marker_goes_when_its_sessions_process_changes()
    {
        var restarted = source.Sessions[0] = source.Sessions[0] with { ProcessId = 7 };
        refusals.Refused(restarted.Id, DeliveryRefusedCodes.Occupied, 7);
        await Publish(Publisher());
        Assert.Equal(1, Marked());

        source.Sessions[0] = restarted with { ProcessId = 8 };
        await Publish(Publisher());

        Assert.Equal(0, Marked());
        refusals.Refused(restarted.Id, DeliveryRefusedCodes.Occupied, 7);
        time.Advance(TimeSpan.FromMinutes(1));
        refusals.Refused(restarted.Id, DeliveryRefusedCodes.Occupied, 8);
        Assert.Equal(time.GetUtcNow(), refusals.Get(restarted.Id)!.Since);
    }

    [Fact]
    public void A_code_outside_the_closed_set_is_kept_as_unknown_so_the_session_stays_marked()
    {
        refusals.Refused("s", "something typed here");
        Assert.Equal(DeliveryRefusedCodes.Unknown, refusals.Get("s")!.Code);
        refusals.Clear("s");
        Assert.Null(refusals.Get("s"));
    }

    [Fact]
    public async Task Marking_and_publishing_leave_the_machines_real_profile_untouched()
    {
        static string[] Entries() => Directory.Exists(HostProcessIsolation.RealRoot())
            ? [.. Directory.GetFileSystemEntries(HostProcessIsolation.RealRoot()).Order(StringComparer.Ordinal)] : [];
        var configs = HostProcessIsolation.RealConfigSnapshot();
        var entries = Entries();

        refusals.Refused(source.Sessions[0].Id, DeliveryRefusedCodes.Occupied);
        await Publish(Publisher());
        refusals.Clear(source.Sessions[0].Id);

        Assert.Equal(configs, HostProcessIsolation.RealConfigSnapshot());
        Assert.Equal(entries, Entries());
    }
}
