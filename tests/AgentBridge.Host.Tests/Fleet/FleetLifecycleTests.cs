using System.Text.Json;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 16b (#5743; Eng ruling Dec 14): a session's lifecycle comes from its launch record and the reaper's own protected list.
// keepAlive and protected are known only when they truly are; absent is unknown, never false. Without a launch record, none.
public sealed class FleetLifecycleTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-lifecycle-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    const string Session = "0f0e0d0c-0b0a-4908-8706-050403020100";

    public void Dispose() => Directory.Delete(folder, true);

    LaunchRequestStore Launched(string? displayRole, bool? endWhenIdle)
    {
        var requests = LaunchRequestStore.Open(folder, time).Store!;
        requests.Enqueue("req-1", "launch", new LaunchRequest { Request = "req-1", EndWhenIdle = endWhenIdle, DisplayRole = displayRole });
        Assert.True(requests.Begin("req-1") && requests.Launched("req-1", Session));
        return requests;
    }

    [Theory]
    [InlineData("lead", null, "persistent", false, null)]
    [InlineData("reviewer", true, "reviewer-once", true, false)]
    [InlineData("reviewer", null, "reviewer-once", true, false)]           // unsaid: ends when idle, as the stop path reads it
    [InlineData("reviewer", false, "manual", false, null)]
    [InlineData("builder", true, "builder-assignment", true, false)]
    [InlineData("builder", null, "builder-assignment", false, null)]
    [InlineData("helper", null, "manual", false, null)]
    [InlineData(null, null, "manual", false, null)]
    public void The_class_end_when_idle_and_keep_alive_come_from_the_launch_record(string? role, bool? endWhenIdle, string cls, bool ends, bool? keepAlive)
    {
        var lifecycle = FleetLifecycles.Of(Launched(role, endWhenIdle), SessionReaperSettings.Default, Session)!;
        Assert.Equal((cls, "req-1", ends, keepAlive), (lifecycle.Class, lifecycle.PolicyRef, lifecycle.EndWhenIdle, lifecycle.KeepAlive));
    }

    [Fact]
    public void Protected_is_known_only_from_a_list_the_reaper_reads_and_no_record_publishes_no_lifecycle()
    {
        var requests = Launched("builder", true);
        static SessionReaperSettings Reaper(string[] ids, string[]? names = null) => new() { ProtectedIds = ids, ProtectedNames = names ?? [] };
        Assert.True(FleetLifecycles.Of(requests, Reaper([Session.ToUpperInvariant()]), Session)!.Protected);
        Assert.False(FleetLifecycles.Of(requests, Reaper(["11111111-1111-4111-8111-111111111111"]), Session)!.Protected);
        Assert.Null(FleetLifecycles.Of(requests, null, Session)!.Protected);                       // unread: unknown, never false
        // A list the reaper reads as unread (it then keeps every session) publishes no single answer.
        Assert.Null(FleetLifecycles.Of(requests, Reaper(["not-a-session"]), Session)!.Protected);
        Assert.Null(FleetLifecycles.Of(requests, Reaper([], ["builder"]), Session)!.Protected);
        Assert.Null(FleetLifecycles.Of(requests, SessionReaperSettings.Default, "22222222-2222-4222-8222-222222222222")); // no record
        Assert.Null(FleetLifecycles.Of(null, SessionReaperSettings.Default, Session));
    }

    [Fact]
    public void Each_publication_reads_the_reaper_settings_as_they_are_now()
    {
        var config = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(config, "{\"reaper\":{\"protectedIds\":[\"" + Session + "\"]}}");
        Assert.True(FleetLifecycles.For(Launched("lead", null), FleetLifecycles.Reaper(folder))(Session)!.Protected);
        File.WriteAllText(config, """{"reaper":{"protectedIds":"all"}}""");
        Assert.Null(FleetLifecycles.Reaper(folder));                                                // a config problem: unknown
    }

    [Fact]
    public async Task The_row_carries_it_only_for_a_relay_that_takes_it_and_the_relay_admits_it()
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1)] };
        var sent = new List<JsonElement>();
        Task Put(JsonElement record, CancellationToken ct)
        {
            Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
            sent.Add(record.Clone());
            return Task.CompletedTask;
        }
        var publisher = new FleetPublisher(source, "machine", time: time,
            lifecycle: () => _ => new RosterLifecycle.Lifecycle("reviewer-once", "req-1", true, false, true));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLifecycle: true));
        var lifecycle = sent[^1].GetProperty("sessions")[0].GetProperty("lifecycle");
        Assert.Equal(["class", "policyRef", "endWhenIdle", "keepAlive", "protected"], lifecycle.EnumerateObject().Select(p => p.Name));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLifecycle: false));
        Assert.False(sent[^1].GetProperty("sessions")[0].TryGetProperty("lifecycle", out _));
    }

    [Fact]
    public void The_relay_takes_only_the_closed_shape()
    {
        static bool Valid(object lifecycle) => RosterLifecycle.ValidRow(JsonSerializer.SerializeToElement(new { lifecycle }));
        Assert.True(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = false }));
        Assert.True(Valid(new { @class = "reviewer-once", policyRef = "req-1", endWhenIdle = true, keepAlive = false, @protected = false }));
        Assert.False(Valid(new { @class = "forever", policyRef = "req-1", endWhenIdle = false }));
        Assert.False(Valid(new { @class = "manual", endWhenIdle = false }));
        Assert.False(Valid(new { @class = "manual", policyRef = "req 1", endWhenIdle = false }));
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1" }));
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = true, keepAlive = true }));   // contradictory
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = false, keepAlive = true }));  // keepAlive is published only as false
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = false, keepAlive = false }));
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = false, owner = "x" }));
        Assert.False(Valid(new { @class = "manual", policyRef = "req-1", endWhenIdle = false, @protected = "yes" }));
        Assert.Contains(RosterFieldCatalog.Fields, f => f.Name == "lifecycle" && f.Group.Capability == RosterLifecycle.RelayCapability);
    }
}
