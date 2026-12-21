using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #8951 (#4972 R4c, Product-approved lifecycle policy, Phase 1): the host records the class a launch claims, and a launch that
// claims none is manual, so protected. The class and end-when-idle are fixed for the activation; an older host's record is unknown.
public sealed class LaunchLifecycleTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-launch-lifecycle-").FullName;
    const string Session = "7b7b7b7b-7b7b-4b7b-8b7b-7b7b7b7b7b7b";
    static readonly SessionProcess Process = new(770, DateTimeOffset.Parse("2026-12-20T00:00:00Z"));
    readonly List<string> logged = [];
    string Path => System.IO.Path.Combine(folder, "launch-provenance.json");
    LaunchProvenance Open() => new(Path, logged.Add);
    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData("persistent", null, "persistent", false)]
    [InlineData("reviewer-once", true, "reviewer-once", true)]
    [InlineData("builder-assignment", false, "builder-assignment", false)]
    [InlineData("manual", true, "manual", true)]
    [InlineData(null, null, "manual", false)]
    [InlineData("ephemeral", true, "manual", true)]
    [InlineData("Persistent", null, "manual", false)]
    public void The_claimed_class_and_end_when_idle_are_recorded_and_a_missing_or_unknown_claim_is_manual(string? claimed, bool? endWhenIdle, string recorded, bool ends)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, agentOrigin: true, lifecycle: claimed, endWhenIdle: endWhenIdle);
        Assert.Null(store.LifecycleOf(Session, Process));
        store.Bound(request, Session, Process);
        var reopened = Open();
        Assert.Equal(new LaunchLifecycle(recorded, ends), reopened.LifecycleOf(Session, Process));
        Assert.Null(reopened.LifecycleOf(Session, Process with { Id = 771 }));
        Assert.Null(reopened.LifecycleOf(Session, null));
    }

    [Fact]
    public void A_reserved_fleet_launch_records_its_claim()
    {
        var store = Open();
        var request = Guid.NewGuid();
        Assert.Null(store.ReserveFleet(request, Session, null, new FleetLimits(5, 5), DateTimeOffset.UtcNow, _ => null, lifecycle: "builder-assignment", endWhenIdle: true));
        store.Bound(request, Session, Process);
        Assert.Equal(new LaunchLifecycle("builder-assignment", true), Open().LifecycleOf(Session, Process));
    }

    [Fact]
    public void A_record_an_older_host_wrote_has_no_class_and_stays_unknown()
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session, lifecycle: "persistent");
        store.Bound(request, Session, Process);
        var stored = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        Assert.Equal("persistent", stored[request.ToString()]!["lifecycle"]!.GetValue<string>());
        stored[request.ToString()]!.AsObject().Remove("lifecycle");
        stored[request.ToString()]!.AsObject().Remove("endWhenIdle");
        File.WriteAllText(Path, stored.ToJsonString());
        Assert.Null(Open().LifecycleOf(Session, Process));
        Assert.DoesNotContain(logged, l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public void A_resume_keeps_the_class_every_record_agrees_on_and_otherwise_is_manual()
    {
        var store = Open();
        var first = Guid.NewGuid();
        store.Preparing(first, Session, lifecycle: "reviewer-once", endWhenIdle: true);
        store.Bound(first, Session, Process);
        Assert.Equal("reviewer-once", store.LifecycleKept(Session));
        Assert.Null(store.LifecycleKept(Guid.NewGuid().ToString()));
        var resumed = Guid.NewGuid();
        store.Preparing(resumed, Session, lifecycle: store.LifecycleKept(Session));
        var next = Process with { Id = 772 };
        store.Bound(resumed, Session, next);
        Assert.Equal(new LaunchLifecycle("reviewer-once", false), Open().LifecycleOf(Session, next));
        var other = Guid.NewGuid();
        store.Preparing(other, Session, lifecycle: "persistent");
        store.Bound(other, Session, next);
        Assert.Null(store.LifecycleKept(Session));
    }

    [Theory]
    [InlineData("Persistent")]
    [InlineData("ephemeral")]
    [InlineData("")]
    public void A_stored_class_outside_the_policy_makes_the_record_unreadable(string kind)
    {
        var store = Open();
        var request = Guid.NewGuid();
        store.Preparing(request, Session);
        store.Bound(request, Session, Process);
        var stored = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        stored[request.ToString()]!["lifecycle"] = kind;
        File.WriteAllText(Path, stored.ToJsonString());
        Assert.Null(Open().LifecycleOf(Session, Process));
        Assert.Contains(logged, l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ephemeral", null, true)]
    [InlineData("Manual", null, true)]
    [InlineData("persistent", "abc", false)]
    [InlineData("ephemeral", "abc", false)]
    [InlineData("persistent", null, true)]
    [InlineData(null, "abc", true)]
    public void A_launch_claims_a_class_only_for_a_new_session_and_an_unknown_one_is_not_refused(string? lifecycle, string? resume, bool accepted)
    {
        var problem = LaunchProtocol.Check(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Lifecycle = lifecycle, Resume = resume });
        Assert.Equal(accepted, problem is null);
    }
}
