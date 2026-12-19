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
}
