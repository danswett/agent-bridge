using System.Globalization;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.FleetView;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// Fleet Health figures (#7652, ui.md §6.6.1 rule 3): the lines under a card's Health word, from the machine's load on its end-to-end
// channel while the page is shown. Unknown is left out, never 0; the age is the record's, never a timer's.
public sealed class FleetHealthTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 22, 0, 0, TimeSpan.Zero);
    const long Gb = 1024L * 1024 * 1024;

    static MachineLoad Load(MachineLoadState state = MachineLoadState.Fresh, long? age = 12_000, double? cpu = 38, long? free = 9 * Gb + Gb / 10,
        long? total = 32 * Gb, params SessionLoadState[] sessions) => new()
    {
        State = state,
        AgeMs = age,
        StaleAfterMs = 15_000,
        Cpu = cpu is null ? null : new(cpu),
        Memory = free is null && total is null ? null : new(total, free),
        Sessions = [.. sessions.Select((s, i) => new SessionLoad { Session = $"s{i}", State = s })],
    };

    static FleetHealthLines Lines(MachineLoad? load) => FleetHealth.Lines(load, Now, TimeZoneInfo.Utc, CultureInfo.InvariantCulture);

    [Fact]
    public void Fresh_figures_say_what_the_host_sent_and_leave_out_what_it_did_not()
    {
        Assert.Equal(new("CPU 38% · 9.1 GB free of 32 GB", "Updated 12s ago", false), Lines(Load()));
        Assert.Equal(new("9.1 GB free of 32 GB", "Updated just now", false), Lines(Load(cpu: null, age: 3_000)));
        Assert.Equal(new("CPU 38% · 9.1 GB free", "Updated 12s ago", false), Lines(Load(total: null)));
        Assert.Equal(new("CPU 0%", "Updated 12s ago", false), Lines(Load(cpu: 0, free: null, total: null)));
        Assert.Equal(new(null, "Updated 12s ago", false), Lines(Load(cpu: 140, free: null, total: null)));
        Assert.Equal(FleetHealthLines.None, Lines(null));
    }

    [Fact]
    public void A_measurement_not_fresh_is_said_in_words_and_the_last_figures_are_greyed()
    {
        var partial = Load(MachineLoadState.Partial, sessions: [SessionLoadState.Fresh, SessionLoadState.Fresh, SessionLoadState.Partial]);
        Assert.Equal("Partial · 2 of 3 sessions measured · Updated 12s ago", Lines(partial).Note);
        Assert.Equal("Partial · Updated 12s ago", Lines(Load(MachineLoadState.Partial)).Note);
        Assert.Equal(new("CPU 38% · 9.1 GB free of 32 GB", "Last measured 4 min ago", true), Lines(Load(MachineLoadState.Stale, age: 240_000)));
        // The record's own age past its own limit is stale, as the host would call it next.
        Assert.Equal("Last measured 20s ago", Lines(Load(age: 20_000)).Note);
        Assert.Equal(new(null, "Can't be measured on this machine", false), Lines(Load(MachineLoadState.Unavailable)));
        // An age the wire allows (2^53 ms) reaching back before year 1 has no wording: unknown, not a throw.
        Assert.Equal(new("CPU 38% · 9.1 GB free of 32 GB", "Not measured recently", true), Lines(Load(age: 9_007_199_254_740_991)));
    }

    [Fact]
    public void The_reserve_is_as_wide_as_any_figures_and_note_so_a_refresh_never_grows_the_card()
    {
        var reserve = FleetHealth.Reserve(CultureInfo.InvariantCulture).Split('\n');
        var widest = Lines(Load(MachineLoadState.Partial, age: 400L * 86_400_000, cpu: 100, free: 888 * Gb + 8 * Gb / 10, total: 888 * Gb + 8 * Gb / 10,
            sessions: [.. Enumerable.Repeat(SessionLoadState.Partial, 999)]) with { StaleAfterMs = long.MaxValue });
        Assert.Equal(widest.Figures!.Length, reserve[0].Length);
        Assert.All(new[] { widest.Note, Lines(Load(MachineLoadState.Stale, age: 400L * 86_400_000)).Note, Lines(Load(MachineLoadState.Unavailable)).Note },
            n => Assert.True(n!.Length <= reserve[1].Length, n));
    }

    [Fact]
    public void The_figures_are_in_the_culture_asked_for_not_the_threads()
    {
        var was = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("CPU 38% · 9.1 GB free of 32 GB", Lines(Load()).Figures);
            Assert.Equal("CPU 38% · 9,1 GB free of 32 GB", FleetHealth.Lines(Load(), Now, TimeZoneInfo.Utc).Figures);
        }
        finally { CultureInfo.CurrentCulture = was; }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_gap_on_the_connection_drops_the_held_figures_and_asks_for_the_record_again()
    {
        var asked = 0;
        await using var other = new FakeHost { Instance = "run-1" };
        other.Capabilities.Add(Capabilities.SessionsPatch);
        other.Capabilities.Add(Capabilities.Load);
        other.Sessions.Add(Make.Session("a"));
        other.On(FleetLoadWatch.Subscribe, _ => Interlocked.Increment(ref asked) == 1 ? DemoHost.DemoLoad() : DemoHost.DemoLoad() with { Cpu = new(50, 16) });
        other.Start();
        await using var host = other.Connect();
        await Wait.UntilAsync(() => host.Sessions.Complete, "the snapshot");
        var watch = new FleetLoadWatch(host);
        await Wait.UntilAsync(() => watch.Load?.Cpu?.Percent == 38, "the subscribe's record");

        // A patch on a base the app does not hold: a gap, as a dropped load.update would be.
        await other.SendAsync(Events.SessionPatch, new SessionPatch { Id = "a", Base = 9999, Set = JsonSerializer.SerializeToElement(new { status = "working" }) });
        await Wait.UntilAsync(() => watch.Load?.Cpu?.Percent == 50, "the record asked for again");
        Assert.Equal(2, Volatile.Read(ref asked));
        watch.Dispose();
    }

    // Which is newer is the wire's order, not the order the UI thread happens to run the two posts in: the subscribe's answer and a
    // load.update arrive on different threads. An update sent before the answer is older than it, one sent after is newer, either way
    // round on the dispatcher (#7768).
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task An_answer_and_an_update_are_taken_in_wire_order_whichever_the_dispatcher_runs_first(bool reversed, bool updateAfter)
    {
        var asked = 0;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var other = new FakeHost { Instance = "run-1" };
        other.Capabilities.Add(Capabilities.SessionsPatch);
        other.Capabilities.Add(Capabilities.Load);
        other.Sessions.Add(Make.Session("a"));
        other.OnAsync(FleetLoadWatch.Subscribe, async _ =>
        {
            if (Interlocked.Increment(ref asked) == 1) { return DemoHost.DemoLoad(); }
            await answer.Task;
            return DemoHost.DemoLoad() with { Cpu = new(70, 16) };
        });
        other.Start();
        // The capability refresh posts on its own every 10 s: past that, one held among the answer and the update took the count past 1 (#7731).
        var ui = new HoldingDispatcher();
        await using var host = other.Connect(ui, refresh: TimeSpan.FromHours(1));
        await Wait.UntilAsync(() => host.Sessions.Complete, "the snapshot");
        var watch = new FleetLoadWatch(host);
        await Wait.UntilAsync(() => watch.Load?.Cpu?.Percent == 38, "the subscribe's record");

        await other.SendAsync(Events.SessionPatch, new SessionPatch { Id = "a", Base = 9999, Set = JsonSerializer.SerializeToElement(new { status = "working" }) });
        // The gap's own snapshot whole too (a gap leaves Complete as it was): its posts held with the answer threw the counts off (#9213).
        await Wait.UntilAsync(() => Volatile.Read(ref asked) == 2 && host.Sessions.Snapshots == 2 && host.Sessions.Complete, "the record asked for again",
            why: () => $"asked {Volatile.Read(ref asked)}, snapshots {host.Sessions.Snapshots}, complete {host.Sessions.Complete}");
        ui.Hold();
        var update = DemoHost.DemoLoad() with { Cpu = new(50, 16) };
        if (!updateAfter)
        {
            await other.SendAsync(FleetLoadWatch.UpdateEvent, update);
            await Wait.UntilAsync(() => ui.QueuedCount == 1, "the update, held");
        }
        answer.SetResult();
        await Wait.UntilAsync(() => ui.QueuedCount == (updateAfter ? 1 : 2), "the answer, held", why: () => $"{ui.QueuedCount} held");
        if (updateAfter) { await other.SendAsync(FleetLoadWatch.UpdateEvent, update); }
        await Wait.UntilAsync(() => ui.QueuedCount == 2, "the answer and the update, held");

        var held = ui.TakeHeld();
        if (reversed) { held.Reverse(); }
        foreach (var a in held) { ui.Post(a); }
        Assert.Equal(updateAfter ? 50 : 70, watch.Load?.Cpu?.Percent);
        watch.Dispose();
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_watch_subscribes_takes_each_update_and_unsubscribes_when_the_card_goes()
    {
        await using var demo = DemoHost.Start(remote: true);
        var ui = new LockedDispatcher();
        await using var host = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), ui) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        host.Start();
        var watch = new FleetLoadWatch(host);
        await Wait.UntilAsync(() => watch.Load?.Cpu?.Percent == 38 && demo.LoadSubscribers == 1, "the subscribe's record");

        await demo.SetLoadAsync(DemoHost.DemoLoad() with { State = MachineLoadState.Stale, AgeMs = 240_000 });
        await Wait.UntilAsync(() => watch.Load?.State == MachineLoadState.Stale, "the pushed update");

        watch.Dispose();
        await Wait.UntilAsync(() => demo.LoadSubscribers == 0, "the unsubscribe");
        await demo.SetLoadAsync(DemoHost.DemoLoad());
        Assert.Equal(MachineLoadState.Stale, watch.Load?.State);
    }
}
