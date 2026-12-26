using AgentBridge.Host.Core.Switches;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Every switch measures itself (#8398): the host that leaves writes the record, the one that comes back completes it, and
// the headline numbers come out of it. A record that is missing, older, damaged or unwritable is no measurement, never a fault.
public sealed class SwitchRecordTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    readonly string folder = Path.Combine(Path.GetTempPath(), "abs-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    string File_ => Path.Combine(folder, SwitchRecord.HostFile);

    [Fact]
    public void The_history_keeps_the_last_fifty_switches()
    {
        for (var i = 0; i < SwitchRecord.HistoryMax + 5; i++) { SwitchRecord.Append(File_, new SwitchEntry { Cause = $"n{i}" }); }

        var kept = SwitchRecord.History(File_);
        Assert.Equal((SwitchRecord.HistoryMax, "n5", $"n{SwitchRecord.HistoryMax + 4}"), (kept.Count, kept[0].Cause, kept[^1].Cause));
        Assert.Equal(["switch-host-history.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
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

    // #8540 review: stores open but the pipe never listened, then the start crashed. The first departure still runs.
    [Fact]
    public void A_host_with_stores_open_but_no_pipe_is_not_back_and_a_crash_keeps_the_first_departure()
    {
        var closed = new SwitchMark(T0, "old", 0);
        SwitchRecord.Write(File_, new SwitchEntry { Cause = "update" }.With(SwitchRecord.Closed, closed).With(SwitchRecord.Stores, new(T0.AddSeconds(2), "new")));

        SwitchRecord.HostExited(folder, -1, crash: true, new FakeTimeProvider(T0.AddSeconds(3)), (_, _) => false);

        var entry = SwitchRecord.Read(File_)!;
        Assert.Equal(("update", closed), (entry.Cause, entry.Marks[SwitchRecord.Closed]));
    }

    // #8540 review: two writes that overlap never share a staging file, so each publishes whole JSON.
    [Fact]
    public void Overlapping_writes_each_publish_a_whole_record()
    {
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            try { SwitchRecord.Write(File_, new SwitchEntry { Cause = $"n{i}" }); }
            catch (UnauthorizedAccessException) { } // Windows: a rename over a file another rename holds open; the record stays whole.
        });

        Assert.NotNull(SwitchRecord.Read(File_));
        Assert.Equal([SwitchRecord.HostFile], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    // #8540 review: a damaged record's monotonic marks that overflow are no measurement, never a throw.
    [Fact]
    public void Monotonic_marks_that_overflow_are_unknown()
    {
        var entry = new SwitchEntry().With(SwitchRecord.Closed, new(T0, "r", long.MinValue)).With(SwitchRecord.Pipe, new(T0, "r", long.MaxValue))
            .With(SwitchRecord.Stores, new(T0, "r", long.MaxValue));

        Assert.Null(SwitchRecord.Between(entry, SwitchRecord.Closed, SwitchRecord.Pipe));
        Assert.Null(SwitchRecord.Summarize(entry).Away);
    }

    // #8540 review: the exit time is the one the launcher saw, not when the pool got round to the file.
    [Fact]
    public void The_exit_mark_is_the_one_taken_when_the_host_ended()
    {
        var time = new FakeTimeProvider(T0);
        var ended = SwitchRecord.Now(time);
        time.Advance(TimeSpan.FromSeconds(2));

        SwitchRecord.HostExited(folder, -1, crash: true, time, (_, _) => false, ended);

        Assert.Equal(ended, SwitchRecord.Read(File_)!.Marks[SwitchRecord.Exited]);
    }
}
