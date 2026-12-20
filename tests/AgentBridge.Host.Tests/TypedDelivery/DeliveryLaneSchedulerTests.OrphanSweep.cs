using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Xunit;

// #8315: never-routed bodies a restart keeps (S8) have an aggregate cap and a running-host 7-day sweep.
public sealed partial class DeliveryLaneSchedulerTests
{
    static DeliveryQueueItem Orphan(Fake f, string body, TimeSpan age) =>
        Saved(Guid.NewGuid(), body, new("user")) with { At = f.Clock.GetUtcNow() - age };

    [Theory]
    [InlineData("count"), InlineData("bytes")]
    public void TypedDelivery_Restore_keeps_never_routed_bodies_under_the_cap_and_drops_the_oldest_first(string cap)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        using var f = new Fake([], dispatch: true, store: store);
        var logs = new List<string>();
        f.Scheduler.Log = logs.Add;
        if (cap == "count") { f.Scheduler.OrphanCount = 2; } else { f.Scheduler.OrphanBytes = 2 * "body-1".Length; }
        var items = Enumerable.Range(0, 3).Select(i => Orphan(f, $"body-{i}", TimeSpan.FromHours(3 - i))).ToArray();
        foreach (var item in items) { Assert.True(store.Save(item)); }
        f.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
        Assert.Equal([false, true, true], items.Select(i => store.Exists(i.Request)));
        Assert.Contains($"collected never-routed payload {items[0].Request:D} (over the cap", Assert.Single(logs));
    }

    [Fact]
    public void TypedDelivery_A_running_host_collects_a_kept_body_after_7_days_but_never_one_held_or_offered_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        using var f = new Fake([], dispatch: true, store: store) { Screen = (false, true) };
        var logs = new List<string>();
        f.Scheduler.Log = logs.Add;
        var (spent, held, offered) = (Orphan(f, "spent", TimeSpan.FromDays(6)), Orphan(f, "held", TimeSpan.FromDays(6)), Orphan(f, "offered", TimeSpan.FromDays(6)));
        foreach (var item in new[] { spent, held, offered }) { Assert.True(store.Save(item)); }
        f.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
        Assert.True(store.Exists(spent.Request) && store.Exists(held.Request) && store.Exists(offered.Request));
        store.Hold(held.Request);
        // The original is offered again before the sweep: from then on the journal owns its body.
        Assert.Equal(DeliveryOfferState.Queued, f.Scheduler.Offer(offered.Request, offered.Target, offered.Sender, offered.Body, () => true, durable: offered).State);
        using var sweep = f.Scheduler.StartOrphanSweep();
        f.Clock.Advance(TimeSpan.FromHours(23));
        Assert.True(store.Exists(spent.Request));
        f.Clock.Advance(TimeSpan.FromHours(1));
        Assert.False(store.Exists(spent.Request));
        Assert.True(store.Exists(held.Request));
        Assert.True(store.Exists(offered.Request));
        Assert.Contains($"collected never-routed payload {spent.Request:D} (older than 7 days)", Assert.Single(logs));
    }
}