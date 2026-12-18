using AgentBridge.Host.Core.Switches;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Every switch measures itself (#8398): the host that leaves writes the record, the one that comes back completes it, and
// the headline numbers come out of it. A record that is missing, older, damaged or unwritable is no measurement, never a fault.
public sealed class SwitchRecordTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    static readonly string Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    readonly string folder = Path.Combine(Path.GetTempPath(), "abs-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider clock = new(T0);
    readonly List<string> logged = [];
    readonly TaskCompletionSource window = new();

    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    string File_ => Path.Combine(folder, SwitchRecord.HostFile);
    void After(double seconds) => clock.Advance(TimeSpan.FromSeconds(seconds));
    HostSwitch Host(string run, string version = "0.1.2", string? at = null, FakeTimeProvider? time = null) =>
        new(at ?? folder, version, logged.Add, "slot", (time ?? clock).GetUtcNow(), time ?? clock, (_, _) => window.Task, run);

    // A host that served, was asked to leave for an update with two keepers and five sessions, and left.
    async Task<HostSwitch> LeftAsync(string cause = "update")
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 5);
        After(30);
        old.Counts = () => (2, 5);
        old.Asked(cause, "app");
        After(0.2);
        old.Held();
        old.Counts = () => (0, 5);   // suspended behind the fence: what there was is what was read as it was taken
        After(0.3);   // an update's stop suspends the keepers behind the fence before it commits
        old.Closed();
        After(0.5);
        old.Exited();
        await old.Flushed;
        logged.Clear();
        return old;
    }

    [Fact]
    public async Task A_switch_is_written_by_the_host_that_leaves_and_completed_by_the_one_that_comes_back_in_one_fixed_line()
    {
        await LeftAsync();
        After(1.9);
        var back = Host("new");
        var told = 0;
        back.Changed = () => told++;
        Assert.Null(back.Last);
        After(2.1);
        back.Mark(SwitchRecord.Pipe);
        After(2.6);
        back.Mark(SwitchRecord.Stores, 5);
        After(3.0);
        back.Mark(SwitchRecord.Relay);
        back.Mark(SwitchRecord.Pipe);   // only the first time counts: a relay reconnect, say, moves nothing
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        back.Keeper(first);
        back.Keeper(first);
        Assert.DoesNotContain(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal));
        Assert.False(back.Done);
        After(1.1);
        back.Keeper(second);
        await back.Flushed;
        Assert.Equal((true, 3), (back.Done, told));   // whoever shows the status is told behind the write: back, relay, final

        var line = $"switch: host away 7.4 s (ask->stop 0.2; stop->exit 0.8, exit->start 1.9, start->pipe 2.1, pipe->stores 2.6; relay +3.0; keepers 2/2 by +4.1; sessions 5/5) 0.1.1 -> 0.1.2 cause=update by=app layout=slot arch={Arch}";
        Assert.Equal(line, Assert.Single(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal)));
        Assert.Equal(["started", "pipe", "stores", "relay", "keeper1"], logged.Where(l => l.StartsWith("switch: phase ", StringComparison.Ordinal)).Select(l => l.Split(' ')[2]));
        var summary = SwitchRecord.Summarize(back.Last!);
        Assert.Equal(TimeSpan.FromSeconds(7.4), summary.Away);
        Assert.Equal(TimeSpan.FromSeconds(10.4), summary.Relay);
        Assert.Equal(line, summary.Line);
        Assert.Equal(line, SwitchRecord.Summarize(SwitchRecord.Read(File_)!).Line);
        Assert.Equal(line, SwitchRecord.Summarize(Assert.Single(SwitchRecord.History(File_), e => e.Cause == "update")).Line);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Keepers_that_do_not_all_come_back_are_counted_when_the_minute_ends_and_a_stale_ask_is_not_the_cause()
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 1);
        old.Asked("stop", "app");   // refused busy, say: the host went on
        old.Held();
        After(16 * 60);
        old.Exited();
        await old.Flushed;
        logged.Clear();
        After(4);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 1);
        back.Keeper(Guid.NewGuid());
        Assert.DoesNotContain(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal));

        window.SetResult();   // the minute ends: the await continues here, before this returns
        await back.Flushed;

        Assert.Contains($"switch: host away 4.0 s (ask->stop ?; stop->exit 0.0, exit->start 4.0, start->pipe 0.0, pipe->stores 0.0; relay ?; keepers 1/? by +0.0; sessions 1/?) 0.1.1 -> 0.1.2 cause=unknown by=? layout=slot arch={Arch}", logged);
    }

    [Fact]
    public async Task A_clock_set_back_between_the_two_processes_is_unknown_for_that_phase_never_a_negative_time()
    {
        await LeftAsync();
        var earlier = new FakeTimeProvider(T0.AddSeconds(10));   // before the old host stopped
        var back = Host("new", time: earlier);
        earlier.Advance(TimeSpan.FromSeconds(2));
        back.Mark(SwitchRecord.Pipe);
        earlier.Advance(TimeSpan.FromSeconds(1));
        back.Mark(SwitchRecord.Stores, 5);

        var summary = SwitchRecord.Summarize(back.Last!);
        Assert.Null(summary.Away);
        Assert.Null(SwitchRecord.Between(back.Last!, SwitchRecord.Exited, SwitchRecord.Started));
        Assert.Contains("host away ? s (ask->stop 0.2; stop->exit 0.8, exit->start ?, start->pipe 2.0, pipe->stores 1.0;", summary.Line);
        Assert.DoesNotContain("-", summary.Line.Replace("->", "").Replace("in-place", ""));
        // Within one process the wall clock is not used at all: set forward 100 s here, the phase is still its 2 s.
        var stepped = new SwitchEntry().With(SwitchRecord.Pipe, new(T0, "new", 1000)).With(SwitchRecord.Stores, new(T0.AddSeconds(100), "new", 3000));
        Assert.Equal(TimeSpan.FromSeconds(2), SwitchRecord.Between(stepped, SwitchRecord.Pipe, SwitchRecord.Stores));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"v\":0,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":\"2026-12-18T09:00:00Z\"}}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":null}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"run\":\"x\"}}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":12}}}")]
    [InlineData("big")]
    public async Task A_missing_older_damaged_or_oversized_record_is_no_measurement_and_the_start_is_still_measured(string? text)
    {
        Directory.CreateDirectory(folder);
        if (text is not null) { File.WriteAllText(File_, text == "big" ? "{\"v\":1,\"pad\":\"" + new string('x', SwitchRecord.MaxBytes) + "\"}" : text); }
        File.WriteAllText(SwitchRecord.HistoryFile(File_), text ?? "{");
        Assert.Null(SwitchRecord.Read(File_));
        Assert.Empty(SwitchRecord.History(File_));

        var back = Host("new");
        After(2);
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 0);
        back.Closed();
        await back.Flushed;

        Assert.DoesNotContain(logged, l => l.Contains("not measured", StringComparison.Ordinal));
        Assert.Contains(logged, l => l.StartsWith("switch: host away ? s (ask->stop ?; stop->exit ?, exit->start ?, start->pipe 2.0, pipe->stores 0.0;", StringComparison.Ordinal) && l.Contains("cause=unknown"));
        Assert.Single(SwitchRecord.History(File_));
    }

    [Fact]
    public async Task A_record_that_cannot_be_written_is_said_once_and_stops_nothing()
    {
        Directory.CreateDirectory(folder);
        var blocked = Path.Combine(folder, "a-file");
        File.WriteAllText(blocked, "");
        var host = Host("new", at: Path.Combine(blocked, "profile"));
        host.Mark(SwitchRecord.Pipe);
        host.Mark(SwitchRecord.Stores, 3);
        host.Asked("restart", "app");
        host.Exited();
        await host.Flushed;

        Assert.Single(logged, l => l.StartsWith("switch: not measured: ", StringComparison.Ordinal));
        Assert.NotNull(host.Last);
        SwitchRecord.HostExited(Path.Combine(blocked, "profile"), -1, crash: true, clock);
    }

    [Fact]
    public void The_history_keeps_the_last_fifty_switches()
    {
        for (var i = 0; i < SwitchRecord.HistoryMax + 5; i++) { SwitchRecord.Append(File_, new SwitchEntry { Cause = $"n{i}" }); }

        var kept = SwitchRecord.History(File_);
        Assert.Equal((SwitchRecord.HistoryMax, "n5", $"n{SwitchRecord.HistoryMax + 4}"), (kept.Count, kept[0].Cause, kept[^1].Cause));
        Assert.Equal(["switch-host-history.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_host_that_never_served_leaves_the_departure_it_found_and_the_next_one_measures_from_the_first_stop()
    {
        await LeftAsync("restart");
        After(2);
        var never = Host("stopped-while-starting");
        never.Mark(SwitchRecord.Pipe);
        After(1);
        never.Exited();
        await never.Flushed;
        // And one the launcher saw crash before it served: the same departure, with the crash beside who asked.
        After(1);
        var crashed = Host("crashed");
        crashed.Mark(SwitchRecord.Pipe);
        await crashed.Flushed;
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        After(3);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);

        Assert.Equal(TimeSpan.FromSeconds(7.8), SwitchRecord.Summarize(back.Last!).Away);
        Assert.Equal(("restart", "app+exit-0xE0434352", "0.1.1"), (back.Last!.Cause, back.Last.By, back.Last.From));
    }

    [Fact]
    public async Task The_launcher_times_a_crash_as_a_departure_of_its_own_and_leaves_any_other_exit_alone()
    {
        await LeftAsync();
        var planned = File.ReadAllText(File_);
        SwitchRecord.HostExited(folder, 0, crash: false, clock);
        Assert.Equal(planned, File.ReadAllText(File_));   // the host had already marked its own exit

        var served = Host("new");
        served.Mark(SwitchRecord.Pipe);
        served.Mark(SwitchRecord.Stores, 5);
        await served.Flushed;
        var running = File.ReadAllText(File_);
        SwitchRecord.HostExited(folder, 3, crash: false, clock);   // a second host that found the profile taken, say
        Assert.Equal(running, File.ReadAllText(File_));

        After(60);
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        After(3);
        var again = Host("after-crash", "0.1.2");
        After(1);
        again.Mark(SwitchRecord.Pipe);
        again.Mark(SwitchRecord.Stores, 5);
        Assert.Equal(TimeSpan.FromSeconds(4), SwitchRecord.Summarize(again.Last!).Away);
        Assert.Equal(("crash", "exit-0xE0434352"), (again.Last!.Cause, again.Last.By));
    }

    [Fact]
    public void The_window_has_its_own_number_from_the_old_one_closed_to_the_new_one_usable()
    {
        var entry = new SwitchEntry { Kind = SwitchRecord.Window, Cause = "update", From = "0.1.1", To = "0.1.2", Layout = "in-place", Arch = "x64" }
            .With(SwitchRecord.Closed, new(T0, "old", 0)).With(SwitchRecord.Started, new(T0.AddSeconds(1.1), "new")).With(SwitchRecord.Shown, new(T0.AddSeconds(3.2), "new", 9000));

        var summary = SwitchRecord.Summarize(entry);
        Assert.Null(summary.Away);
        Assert.Equal(TimeSpan.FromSeconds(3.2), summary.Gone);
        Assert.Equal("switch: window gone 3.2 s (close->start 1.1, start->shown 2.1) 0.1.1 -> 0.1.2 cause=update by=? layout=in-place arch=x64", summary.Line);
    }
}
