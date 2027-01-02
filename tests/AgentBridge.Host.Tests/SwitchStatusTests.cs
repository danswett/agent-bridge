using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using Xunit;

// host.status carries the last measured switch (#8398) as one optional member: absent where there is none, ignored by an
// app that does not know it. And the host's stop and restart tell the measurement, and do what they did.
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
            Profile = "test", Folder = Path.GetTempPath(), Version = "0.1.2", Machine = new("test", "Test", "windows", "0.1.2"),
            Running = new(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => throw new NotSupportedException(), LastSwitch = () => last,
        });

        var before = JsonSerializer.Serialize(control.Status(), ProtocolJson.Options);
        Assert.DoesNotContain("lastSwitch", before);

        last = new SwitchStatus("switch: host away 7.4 s, slow (over 5 s) (...)", "update", "0.1.1", "0.1.2", "slot", new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), 7400, 10400, 2, 2, Final: true, Slow: true);
        var after = JsonSerializer.Serialize(control.Status(), ProtocolJson.Options);
        Assert.Contains("\"awayMs\":7400,\"relayMs\":10400,\"keepers\":2,\"keepersBefore\":2,\"final\":true,\"slow\":true}", after);
        Assert.Equal(last, JsonSerializer.Deserialize<HostStatus>(after, ProtocolJson.Options)!.LastSwitch);
        Assert.Equal(JsonUnmappedMemberHandling.Skip, ProtocolJson.Options.UnmappedMemberHandling);
        Assert.Equal(new OlderStatus("0.1.2", "test", Environment.ProcessId), JsonSerializer.Deserialize<OlderStatus>(after, ProtocolJson.Options));
        var at = after.IndexOf(",\"lastSwitch\":", StringComparison.Ordinal);
        Assert.Equal(before, after.Remove(at, after.Length - 1 - at));
    }

    // The calls as Program composes them around the real stop fence and restart: a refused stop records nothing, a fence
    // given back is forgotten, and a restart is measured from its ask to its commit.
    [Fact]
    public async Task The_stop_fence_and_the_restart_commit_tell_the_measurement_and_behave_as_before()
    {
        var root = Directory.CreateTempSubdirectory("switch-status-").FullName;
        try
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
            var path = InstallStateFile.SwitchPath(root, "default", byHost: true)!;
            var measured = new HostSwitch(new SwitchFile(path), "0.1.1", _ => { }, "in-place", clock.GetUtcNow(), clock, (_, _) => Task.Delay(Timeout.Infinite), "old") { Counts = () => (3, 4) };
            measured.Mark(SwitchRecord.Pipe);
            measured.Mark(SwitchRecord.Stores, 4);
            var gate = new DeliveryGate();
            var stops = new PlannedStops(gate, TimeSpan.FromMilliseconds(50), _ => { });
            async Task<IDisposable?> UpdateStop()
            {
                if (await stops.PrepareStopAsync() is not { } fence) { return null; }
                measured.Asked("update", "app");
                measured.Held();
                return new Lease(() => { measured.Released(); fence.Dispose(); });
            }

            var delivery = gate.TryEnterDelivery()!;
            Assert.Null(await UpdateStop());   // refused busy: nothing held, nothing recorded
            delivery.Dispose();
            clock.Advance(TimeSpan.FromSeconds(5));
            (await UpdateStop())!.Dispose();   // held, then given back: the keepers were in a turn
            await measured.Flushed;
            Assert.False(SwitchRecord.Read(path)!.Has(SwitchRecord.Closed));

            clock.Advance(TimeSpan.FromSeconds(5));
            using var ending = new CancellationTokenSource();
            var handovers = 0;
            var restart = new SettledRestart(null, () => { handovers++; measured.Closed(); }, ending.Cancel, ending.Token, ct => gate.PrepareStopAsync(TimeSpan.FromSeconds(30), ct), stops.TryCommitRestart);
            measured.Asked("restart", "app");
            clock.Advance(TimeSpan.FromSeconds(2));
            await restart.RunAsync(stops.RestartToken());
            await measured.Flushed;

            Assert.Equal((1, true), (handovers, ending.IsCancellationRequested));
            var left = SwitchRecord.Read(path)!;
            Assert.Equal(("restart", "app", "0.1.1", 3, 4), (left.Cause, left.By, left.From, left.KeepersBefore, left.SessionsBefore));
            Assert.Equal(TimeSpan.FromSeconds(2), SwitchRecord.Between(left, SwitchRecord.Asked, SwitchRecord.Closed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // Program's top-level code cannot be run without starting a host, so its wiring is read here (as RestartMarkerTests does).
    [Theory]
    [InlineData("    var switches = AgentBridge.Local.Updates.UpdateOwner.RootOf(AppContext.BaseDirectory) is { } installRoot && AgentBridge.Local.Updates.UpdateOwner.Supervisor(installRoot)")]
    [InlineData("    using var exited = new Released(() => switches?.Exited());")]
    [InlineData("        switches.Asked(\"stop\", by);")]
    [InlineData("        void Tell() { if (!told && switches is not null) { told = true; switches.Asked(\"update\", by); switches.Held(); } }")]
    [InlineData("            suspend is null ? null : async (held, ct) => { Tell(); return await suspend(held, ct); }, cancellation);")]
    [InlineData("        finally { if (fence is null && told) { switches!.Released(); } }")]
    [InlineData("        switches.Asked(\"stop\", by);\n        switches.Held();")]
    [InlineData("        return switches is null ? fence : new Released(() => { switches.Released(); fence.Dispose(); });")]
    [InlineData("switches is null ? PrepareStop : () => MeasuredStop(\"console\"),")]
    [InlineData("            () => { switches?.Closed(); stop.Cancel(); }, Log);")]
    [InlineData("VelopackHostUpdates.StopForUpdate(() => usageMonitor?.AbandonProbesForUpdate(), () => { switches?.Closed(); stop.Cancel(); })")]
    [InlineData("prepareStop: () => PrepareUpdateStop(null, false, \"updater\", default)));")]
    [InlineData("handingOver?.Invoke(); handover.Request(); switches?.Closed(); }, stop.Cancel, stop.Token,")]
    [InlineData("        switches?.Asked(cause is null ? \"update\" : \"restart\", cause?.ToString().ToLowerInvariant() ?? \"app-unasked\");")]
    [InlineData("        Stop = () => { switches?.Closed(); stop.Cancel(); },")]
    [InlineData("        PrepareStop = switches is null ? PrepareStop : () => MeasuredStop(\"app\"),")]
    [InlineData("        PrepareUpdateStop = (turnWait, overTurns, cancellation) => PrepareUpdateStop(turnWait, overTurns, \"app\", cancellation),")]
    [InlineData("        LastSwitch = () => Volatile.Read(ref lastSwitch),")]
    [InlineData("        switches.Changed = () => { Volatile.Write(ref lastSwitch, SwitchStatusOf(switches.View)); control.Refresh(); };")]
    [InlineData("registered: (request, channel, release) => { headless.Channels.Registered(request, channel, release); switches?.Keeper(request); }, forms:")]
    [InlineData("    if (local is not null) { switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Pipe); }")]
    [InlineData("    switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Stores, source.Snapshot().Count);")]
    [InlineData("    if (switches is not null) { switches.Counts = () => (headless.Channels.Connected().Count, source.Snapshot().Count); }")]
    [InlineData("            switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Relay);")]
    public void The_host_tells_the_measurement_at_each_point_of_its_start_and_its_leaving(string line)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains(line, File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")).ReplaceLineEndings("\n"));
    }
}
