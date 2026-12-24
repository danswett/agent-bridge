using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// B1 (#7696; efficiency slice 3a, #2305): the host meter counts timers and calls, and is read over the pipe.
public sealed class HostMeterTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "host-meter-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    [Fact]
    public void Counting_time_provider_counts_timers_created_and_fired_per_owner()
    {
        var clock = new FakeTimeProvider();
        var meter = new HostMeter(clock);
        using var once = meter.Time.For("Sweep").CreateTimer(_ => { }, null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        using var ticking = meter.Time.For("Tick").CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        for (var i = 0; i < 10; i++) { clock.Advance(TimeSpan.FromSeconds(1)); }
        var timers = meter.Snapshot().Timers.ToDictionary(t => t.Owner);
        Assert.Equal((1, 1), (timers["Sweep"].Created, timers["Sweep"].Fired));
        Assert.Equal((1, 10), (timers["Tick"].Created, timers["Tick"].Fired));
    }

    [Fact]
    public void Counting_time_provider_does_not_change_timer_due_times()
    {
        var clock = new FakeTimeProvider();
        var counted = new HostMeter(clock).Time.For("Due");
        var fired = new List<DateTimeOffset>();
        using var timer = counted.CreateTimer(_ => fired.Add(clock.GetUtcNow()), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
        var start = clock.GetUtcNow();
        for (var i = 0; i < 7; i++) { clock.Advance(TimeSpan.FromSeconds(1)); if (i == 1) { Assert.Empty(fired); } }
        Assert.Equal([start.AddSeconds(3), start.AddSeconds(5), start.AddSeconds(7)], fired);
        Assert.Equal((clock.GetUtcNow(), clock.GetTimestamp(), clock.TimestampFrequency), (counted.GetUtcNow(), counted.GetTimestamp(), counted.TimestampFrequency));
        Assert.True(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(3, fired.Count);
    }

    [Fact]
    public void Calls_are_counted_by_verb_and_an_unbounded_name_never_grows_the_meter()
    {
        var meter = new HostMeter(new FakeTimeProvider());
        meter.Call("launch.options");
        meter.Call("launch.options");
        meter.Call("not an op\n");
        for (var i = 0; i < HostMeter.MaxVerbs + 10; i++) { meter.Call($"made.up{i}"); }
        var calls = meter.Snapshot().Calls;
        Assert.Equal(2, calls.Single(c => c.Verb == "launch.options").Count);
        Assert.True(calls.Length <= HostMeter.MaxVerbs + 1);
        Assert.True(calls.Single(c => c.Verb == HostMeter.Other).Count >= 11);
    }

    [Fact]
    public void New_names_arriving_at_once_never_pass_the_bounds()
    {
        var meter = new HostMeter(new FakeTimeProvider());
        Parallel.For(0, 4 * HostMeter.MaxVerbs, i => { meter.Call($"verb.{i}"); _ = meter.Time.For($"Owner{i}").CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); });
        var snapshot = meter.Snapshot();
        Assert.Equal(HostMeter.MaxVerbs, snapshot.Calls.Count(c => c.Verb != HostMeter.Other));
        Assert.Equal(HostMeter.MaxOwners, snapshot.Timers.Count(t => t.Owner != HostMeter.Other));
        Assert.Equal(4L * HostMeter.MaxVerbs, snapshot.Calls.Sum(c => c.Count));
        Assert.Equal(4L * HostMeter.MaxOwners, snapshot.Timers.Sum(t => t.Created));
    }

    [Fact]
    public async Task Host_diagnostics_report_timer_allocation_and_gc_counts_over_the_pipe()
    {
        var clock = new FakeTimeProvider();
        var meter = new HostMeter(clock);
        using var timer = meter.Time.For("Probe").CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        clock.Advance(TimeSpan.FromSeconds(1));
        var handler = meter.Counted(LocalApi.Handler(new SessionService(null!, new MachineInfo("machine1", "Test", "windows", "0.1.0")), null!,
            new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), meter: meter));
        var endpoint = LocalEndpoint.For(Directory.CreateDirectory(root).FullName);
        await using var pipe = LocalServer.Start(endpoint, handler);
        await using var channel = await LocalClient.ConnectAsync(endpoint);
        var read = await channel.ReadAsync<HostMeterSnapshot>(HostMeter.Op, new { });
        Assert.Equal(HostMeter.Schema, read.Schema);
        Assert.True(read.AllocatedBytes > 0);
        Assert.Equal(3, read.Collections.Length);
        Assert.Equal(new HostMeterTimers("Probe", 1, 1), Assert.Single(read.Timers));
        Assert.Equal(1, read.Calls.Single(c => c.Verb == HostMeter.Op).Count);
        await Assert.ThrowsAnyAsync<Exception>(() => channel.CallAsync(HostMeter.Op, new { extra = 1 }));
    }

    [Fact]
    public async Task The_meter_verb_prints_one_json_line_and_says_when_the_host_does_not_answer()
    {
        var meter = new HostMeter(new FakeTimeProvider());
        meter.Call("launch.options");
        var (output, error) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, await HostMeterCommands.RunAsync(["meter", "--profile", "work"], root, output, error,
            where => Task.FromResult(JsonSerializer.SerializeToElement(meter.Snapshot(), ProtocolJson.Options))));
        var printed = JsonSerializer.Deserialize<HostMeterSnapshot>(output.ToString().Trim(), ProtocolJson.Options)!;
        Assert.Equal(1, printed.Calls.Single(c => c.Verb == "launch.options").Count);
        Assert.Single(output.ToString().Trim().Split('\n'));
        Assert.Equal(6, await HostMeterCommands.RunAsync(["meter"], root, new StringWriter(), error, _ => throw new IOException("no host")));
        Assert.Equal(2, await HostMeterCommands.RunAsync(["meter", "--json"], root, new StringWriter(), new StringWriter()));
    }

    // B1 (#7696): a window's before and after give rates, each name's growth only, over the window the host's own clock measured.
    [Fact]
    public async Task The_meter_window_prints_rates_over_the_window_and_none_across_a_host_restart()
    {
        var clock = new FakeTimeProvider();
        var meter = new HostMeter(clock);
        meter.Call("launch.options");
        using var timer = meter.Time.For("Tick").CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var calls = 0;
        // As the host sees a read: its hello and host.meter are counted before the snapshot is taken.
        Task<JsonElement> Read(LocalEndpoint _)
        {
            calls++;
            meter.Call(Ops.Hello);
            meter.Call(HostMeter.Op);
            return Task.FromResult(JsonSerializer.SerializeToElement(meter.Snapshot(), ProtocolJson.Options));
        }
        Task Wait(TimeSpan span)
        {
            for (var i = 0; i < span.TotalSeconds; i++) { clock.Advance(TimeSpan.FromSeconds(1)); }
            for (var i = 0; i < 6; i++) { meter.Call("launch.options"); }
            meter.Call("fleet.find");
            return Task.CompletedTask;
        }
        var output = new StringWriter();
        Assert.Equal(0, await HostMeterCommands.RunAsync(["meter", "--window", "60", "--profile", "default"], root, output, new StringWriter(), Read, Wait));
        var rates = JsonSerializer.Deserialize<HostMeterRates>(output.ToString().Trim(), ProtocolJson.Options)!;
        Assert.Equal((2, 60.0), (calls, rates.WindowSeconds));
        Assert.Equal([new HostMeterCallRate("launch.options", 360), new HostMeterCallRate("fleet.find", 60)], rates.Calls);
        Assert.Equal(new HostMeterTimerRate("Tick", 0, 60), Assert.Single(rates.Timers));
        Assert.Equal(3, rates.CollectionsPerMinute.Length);

        var restarted = 0;
        Task<JsonElement> Restarting(LocalEndpoint _) =>
            Task.FromResult(JsonSerializer.SerializeToElement((restarted++ == 0 ? meter : new HostMeter(new FakeTimeProvider(clock.GetUtcNow().AddSeconds(1)))).Snapshot(), ProtocolJson.Options));
        var error = new StringWriter();
        Assert.Equal(6, await HostMeterCommands.RunAsync(["meter", "--window", "5"], root, new StringWriter(), error, Restarting, _ => Task.CompletedTask));
        Assert.Contains("restarted", error.ToString());
        var back = 0;
        var past = meter.Snapshot() with { At = meter.Snapshot().At.AddSeconds(-1) };
        Task<JsonElement> Back(LocalEndpoint _) => Task.FromResult(JsonSerializer.SerializeToElement(back++ == 0 ? meter.Snapshot() : past, ProtocolJson.Options));
        Assert.Equal(6, await HostMeterCommands.RunAsync(["meter", "--window", "5"], root, new StringWriter(), error, Back, _ => Task.CompletedTask));
        Assert.Contains("clock moved", error.ToString());
        // A wall clock set forward during the window does not stretch it: the window is the host's monotonic elapsed time.
        var ahead = 0;
        var start = meter.Snapshot();
        Task<JsonElement> Ahead(LocalEndpoint _)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            var now = meter.Snapshot();
            return Task.FromResult(JsonSerializer.SerializeToElement(ahead++ == 0 ? start : now with { At = now.At.AddHours(1) }, ProtocolJson.Options));
        }
        var jumped = new StringWriter();
        Assert.Equal(6, await HostMeterCommands.RunAsync(["meter", "--window", "5"], root, new StringWriter(), jumped, Ahead, _ => Task.CompletedTask));
        Assert.Contains("clock moved", jumped.ToString());
        foreach (var bad in new[] { new[] { "meter", "--window", "0" }, ["meter", "--window", "86401"], ["meter", "--window"], ["meter", "--window", "5", "--window", "6"], ["meter", "--profile", "a", "--profile", "b"] })
        { Assert.Equal(2, await HostMeterCommands.RunAsync(bad, root, new StringWriter(), new StringWriter(), Read, Wait)); }
    }

    // #7764 review: a schema-1 host from before elapsed omits it. A one-shot read keeps it omitted, and a window is refused at
    // once, before any wait, asking for a host update.
    [Fact]
    public async Task An_older_host_without_elapsed_prints_none_and_gets_no_window()
    {
        var old = JsonSerializer.SerializeToNode(new HostMeter(new FakeTimeProvider()).Snapshot(), ProtocolJson.Options)!.AsObject();
        Assert.True(old.Remove("elapsed"));
        Task<JsonElement> Old(LocalEndpoint _) => Task.FromResult(JsonSerializer.SerializeToElement(old));
        var output = new StringWriter();
        Assert.Equal(0, await HostMeterCommands.RunAsync(["meter"], root, output, new StringWriter(), Old));
        Assert.DoesNotContain("elapsed", output.ToString());
        var waited = false;
        var error = new StringWriter();
        Assert.Equal(6, await HostMeterCommands.RunAsync(["meter", "--window", "86400"], root, new StringWriter(), error, Old,
            _ => { waited = true; return Task.CompletedTask; }));
        Assert.False(waited);
        Assert.Contains("update", error.ToString());
    }

    // #7764 review: within the tolerance, a wall clock that went back still gives a reversed interval; it is refused on its own.
    [Fact]
    public async Task A_window_whose_wall_time_did_not_advance_gives_no_rates()
    {
        var clock = new FakeTimeProvider();
        var meter = new HostMeter(clock);
        var start = meter.Snapshot();
        clock.Advance(TimeSpan.FromSeconds(1));
        var now = meter.Snapshot();
        foreach (var at in new[] { start.At.AddSeconds(-0.5), start.At })
        {
            var reads = 0;
            Task<JsonElement> Read(LocalEndpoint _) =>
                Task.FromResult(JsonSerializer.SerializeToElement(reads++ == 0 ? start : now with { At = at }, ProtocolJson.Options));
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.Equal(6, await HostMeterCommands.RunAsync(["meter", "--window", "1"], root, output, error, Read, _ => Task.CompletedTask));
            Assert.Equal("", output.ToString());
            Assert.Contains("clock moved", error.ToString());
        }
    }
}
