using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host;
using AgentBridge.Host.Core.Switches;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// host.status carries the last measured switch (#8398) as one optional member: absent where there is none, ignored by an
// app that does not know it, and null to an app reading a host that does not send it.
public sealed class SwitchStatusTests
{
    // What an app built before the member reads of the status: nothing of lastSwitch.
    sealed record OlderStatus(string Version, string Profile, int ProcessId);

    [Fact]
    public void The_last_switch_is_an_optional_member_of_host_status_that_an_older_app_ignores()
    {
        SwitchStatus? last = null;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = Path.GetTempPath(), Version = "0.1.2",
            Machine = new MachineInfo("test", "Test", "windows", "0.1.2"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => throw new NotSupportedException(),
            LastSwitch = () => last,
        }, _ => { });

        var before = JsonSerializer.Serialize(control.Status(), ProtocolJson.Options);
        Assert.DoesNotContain("lastSwitch", before);
        Assert.Null(JsonSerializer.Deserialize<HostStatus>(before, ProtocolJson.Options)!.LastSwitch);

        last = new SwitchStatus("switch: host away 7.4 s (...) 0.1.1 -> 0.1.2 cause=update by=app layout=slot arch=x64", "update", "0.1.1", "0.1.2", "slot", new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), 7400, 10400, 2, 2, Final: true);
        var after = JsonSerializer.Serialize(control.Status(), ProtocolJson.Options);
        Assert.Contains("\"lastSwitch\":{\"line\":\"switch: host away 7.4 s", after);
        Assert.Contains("\"at\":\"2026-12-18T09:00:00.000Z\",\"awayMs\":7400,\"relayMs\":10400,\"keepers\":2,\"keepersBefore\":2,\"final\":true}", after);
        Assert.Equal(last, JsonSerializer.Deserialize<HostStatus>(after, ProtocolJson.Options)!.LastSwitch);

        Assert.Equal(JsonUnmappedMemberHandling.Skip, ProtocolJson.Options.UnmappedMemberHandling);
        Assert.Equal(new OlderStatus("0.1.2", "test", Environment.ProcessId), JsonSerializer.Deserialize<OlderStatus>(after, ProtocolJson.Options));
        // Everything else in the status is as it was without the member.
        Assert.Equal(before, after.Remove(after.IndexOf(",\"lastSwitch\":", StringComparison.Ordinal), after.Length - 1 - after.IndexOf(",\"lastSwitch\":", StringComparison.Ordinal)));
    }

    // The calls as the host composes them (Program.cs) around the real stop fence and restart: they do exactly what they
    // did, a refused stop records no departure, and a fence held for a stop that was not carried out is forgotten.
    [Fact]
    public async Task The_stop_fence_and_the_restart_commit_tell_the_measurement_and_behave_as_before()
    {
        var folder = Path.Combine(Path.GetTempPath(), "abw-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
            var measured = new HostSwitch(folder, "0.1.1", _ => { }, "in-place", clock.GetUtcNow(), clock, (_, _) => Task.Delay(Timeout.Infinite), "old") { Counts = () => (3, 4) };
            measured.Mark(SwitchRecord.Pipe);
            measured.Mark(SwitchRecord.Stores, 4);
            var gate = new DeliveryGate();
            var (pumpStops, pumpAborts, handovers) = (0, 0, 0);
            var stops = new PlannedStops(gate, TimeSpan.FromMilliseconds(50), _ => { }) { StopHeld = () => pumpStops++, StopAborted = () => pumpAborts++ };
            // PrepareUpdateStop, as Program has it: once the fence is held the measurement is told of the ask and the fence,
            // and told again when the lease is given back.
            async Task<IDisposable?> UpdateStop()
            {
                if (await stops.PrepareStopAsync() is not { } fence) { return null; }
                measured.Asked("update", "app");
                measured.Held();
                return new Lease(() => { measured.Released(); fence.Dispose(); });
            }

            // An update's stop refused busy: nothing is held, nothing recorded.
            var delivery = gate.TryEnterDelivery()!;
            Assert.Null(await UpdateStop());
            delivery.Dispose();
            // One that held the fence and was not carried out (the keepers were in a turn): given back.
            clock.Advance(TimeSpan.FromSeconds(5));
            (await UpdateStop())!.Dispose();
            Assert.Equal((1, 1), (pumpStops, pumpAborts));
            await measured.Flushed;
            Assert.False(SwitchRecord.Read(Path.Combine(folder, SwitchRecord.HostFile))!.Has(SwitchRecord.Closed));

            // A restart: asked, committed through the same fence, then the stop, as SettledRestartTests has it.
            clock.Advance(TimeSpan.FromSeconds(5));
            using var ending = new CancellationTokenSource();
            var restart = new SettledRestart(null, () => { handovers++; measured.Closed(); }, ending.Cancel, ending.Token, ct => gate.PrepareStopAsync(TimeSpan.FromSeconds(30), ct), stops.TryCommitRestart);
            measured.Asked("restart", "app");
            clock.Advance(TimeSpan.FromSeconds(2));
            await restart.RunAsync(stops.RestartToken());
            await measured.Flushed;

            Assert.Equal((1, true, 2, 1), (handovers, ending.IsCancellationRequested, pumpStops, pumpAborts));
            var left = SwitchRecord.Read(Path.Combine(folder, SwitchRecord.HostFile))!;
            Assert.Equal(("restart", "app", "0.1.1", 3, 4), (left.Cause, left.By, left.From, left.KeepersBefore, left.SessionsBefore));
            // From the restart's ask to its commit: the fence the abandoned update stop held 7 s ago is not this stop's.
            Assert.Equal(TimeSpan.FromSeconds(2), SwitchRecord.Between(left, SwitchRecord.Asked, SwitchRecord.Closed));
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }
    }

    sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // Program's top-level code cannot be run in a test without starting a host, so its wiring is read here (as RestartMarkerTests does).
    [Theory]
    [InlineData("    var switches = new HostSwitch(folder, HostVersion(), Log);")]
    [InlineData("    using var exited = new Released(switches.Exited);")]
    [InlineData("if (await PrepareStop() is not null) { switches.Asked(\"stop\", \"console\"); switches.Closed(); stop.Cancel(); }")]
    [InlineData("        switches.Asked(\"stop\", \"app\");")]
    [InlineData("        return new Released(() => { switches.Released(); fence.Dispose(); });")]
    [InlineData("        switches.Asked(\"update\", by);")]
    [InlineData("        switches.Held();")]
    [InlineData("        if (suspended is null) { switches.Released(); fence.Dispose(); return null; }")]
    [InlineData("        return new Released(() => { switches.Released(); if (suspended != fence) { suspended.Dispose(); } fence.Dispose(); });")]
    [InlineData("StopForUpdate(() => usageMonitor?.AbandonProbesForUpdate(), () => { switches.Closed(); stop.Cancel(); }), Log,")]
    [InlineData("            prepareStop: () => PrepareUpdateStop(default, \"home-assistant\")));")]
    [InlineData("    switches.Counts = () => (headless.Channels.Connected().Count, source.Snapshot().Count);")]
    [InlineData("handingOver?.Invoke(); handover.Request(); switches.Closed(); }, stop.Cancel, stop.Token,")]
    [InlineData("        switches.Asked(cause is null ? \"update\" : \"restart\", cause?.ToString().ToLowerInvariant() ?? \"app-unasked\");")]
    [InlineData("        Stop = () => { switches.Closed(); stop.Cancel(); },")]
    [InlineData("        PrepareStop = PrepareAppStop,")]
    [InlineData("        PrepareUpdateStop = cancellation => PrepareUpdateStop(cancellation, \"app\"),")]
    [InlineData("registered: (request, channel) => { headless.Channels.Registered(request, channel); switches.Keeper(request); }),")]
    [InlineData("    if (local is not null) { switches.Mark(SwitchRecord.Pipe); }")]
    [InlineData("    switches.Mark(SwitchRecord.Stores, source.Snapshot().Count);")]
    [InlineData("            switches.Mark(SwitchRecord.Relay);")]
    [InlineData("    SwitchStatus? lastSwitch = null;")]
    [InlineData("        LastSwitch = () => Volatile.Read(ref lastSwitch),")]
    [InlineData("        Volatile.Write(ref lastSwitch, switches.View is not { Entry: var last, Summary: var sum, Done: var final } ? null : new SwitchStatus(")]
    [InlineData("last.Keepers, last.KeepersBefore, final));")]
    [InlineData("        control.Refresh();")]
    public void The_host_tells_the_measurement_at_each_point_of_its_start_and_its_leaving(string line)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains(line, File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")));
    }
}
