using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class LayoutResetTests : IDisposable
{
    const int Cycle = unchecked((int)0x802B0014);
    const int CycleDetected = unchecked((int)0x88000FA8);
    static readonly string[] Layout = ["window", "reading", "panes"];
    readonly string folder = Directory.CreateTempSubdirectory("ab-layout-reset-").FullName;
    readonly List<string> log = [];

    public void Dispose() => Directory.Delete(folder, recursive: true);

    string Saved(string name)
    {
        var file = Path.Combine(folder, $"default-{name}.json");
        File.WriteAllText(file, "{}");
        return file;
    }

    [Fact]
    public void A_run_ended_by_a_layout_cycle_sets_the_saved_layout_aside_and_keeps_everything_else()
    {
        var files = Layout.Select(Saved).ToArray();
        var settings = Saved("settings");
        var other = Path.Combine(folder, "other-window.json");
        File.WriteAllText(other, "{}");

        var moved = LayoutReset.Apply(new PreviousRun(true, Crash: "Microsoft.UI.Xaml.LayoutCycleException 0x802B0014") { CrashHResult = Cycle }, folder, "default", log.Add);

        Assert.Equal(Layout.Select(name => $"default-{name}.json"), moved);
        Assert.All(files, file => Assert.False(File.Exists(file)));
        Assert.All(files, file => Assert.True(File.Exists(file + ".layout-reset")));
        Assert.True(File.Exists(settings));
        Assert.True(File.Exists(other));
        Assert.Contains(log, line => line.Contains("layout reset", StringComparison.Ordinal));
    }

    [Fact]
    public void A_wrapped_layout_cycle_counts_and_a_missing_file_is_skipped()
    {
        var crash = RunMarker.DescribeCrash(new System.Reflection.TargetInvocationException(new COMException("private", Cycle)));
        var window = Saved("window");

        var moved = LayoutReset.Apply(new PreviousRun(true, Crash: crash) { CrashHResult = unchecked((int)0x80131604) }, folder, "default", log.Add);

        Assert.Equal(["default-window.json"], moved);
        Assert.False(File.Exists(window));
    }

    // #8724, #8779: a survived cycle then a clean quit sets aside only the window's place, which may be what cycled; the
    // reading and pane widths stay. A crash in teardown after it is a run a cycle ended, so all of it goes as before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_survived_cycle_resets_only_the_place_after_a_clean_quit_and_all_layout_if_teardown_crashes(bool teardownCrash)
    {
        var files = Layout.Select(Saved).ToArray();
        using var marker = RunMarker.Start(Path.Combine(folder, "runs"), "test");
        var error = new COMException("private", Cycle);
        marker.RecordCrash(error);
        marker.Complete();
        if (teardownCrash) { marker.RecordCrash(error); }
        marker.Dispose();
        var previous = RunMarker.ReadPrevious(Path.Combine(folder, "runs"));
        Assert.Contains("0x802B0014", previous.Crash);

        var moved = LayoutReset.Apply(previous, folder, "default", log.Add);

        Assert.Equal(teardownCrash ? Layout.Select(name => $"default-{name}.json") : ["default-window.json"], moved);
        Assert.False(File.Exists(files[0]));
        Assert.True(File.Exists(files[0] + ".layout-reset"));
        Assert.All(files.Skip(1), file => Assert.Equal(!teardownCrash, File.Exists(file)));
        Assert.Contains(log, line => line.Contains("layout reset", StringComparison.Ordinal));
    }

    // Once only: the start that resets consumes the run's record, so the start after it (a run with no cycle) keeps the
    // place the person chose since; a survived error that wasn't a cycle never resets it.
    [Fact]
    public void The_place_is_reset_at_one_start_only_and_never_after_a_run_with_no_cycle()
    {
        var runs = Path.Combine(folder, "runs");
        var window = Saved("window");
        using (var cycled = RunMarker.Start(runs, "test"))
        {
            cycled.RecordCrash(new COMException("private", Cycle));
            cycled.Complete();
        }
        using (var reset = RunMarker.Start(runs, "test"))
        {
            Assert.Equal(["default-window.json"], LayoutReset.Apply(reset.Previous, folder, "default", log.Add));
            Saved("window");
            reset.RecordCrash(new InvalidOperationException("private"));
            reset.Complete();
        }
        using var next = RunMarker.Start(runs, "test");

        Assert.False(next.Previous.LayoutCycle);
        Assert.Empty(LayoutReset.Apply(next.Previous, folder, "default", log.Add));
        Assert.True(File.Exists(window));
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(true, unchecked((int)0x80131509), "System.InvalidOperationException 0x80131509")]
    [InlineData(false, Cycle, "Microsoft.UI.Xaml.LayoutCycleException 0x802B0014")]
    public void Any_other_previous_run_keeps_the_saved_layout(bool unclean, int? hresult, string? crash)
    {
        var files = Layout.Select(Saved).ToArray();

        Assert.Empty(LayoutReset.Apply(new PreviousRun(unclean, Crash: crash) { CrashHResult = hresult }, folder, "default", log.Add));
        Assert.All(files, file => Assert.True(File.Exists(file)));
        Assert.Empty(log);
    }

    [Fact]
    public void A_layout_cycle_is_known_by_its_HResult_anywhere_in_the_chain()
    {
        Assert.True(LayoutReset.IsLayoutCycle(new COMException("cycle", Cycle)));
        Assert.True(LayoutReset.IsLayoutCycle(new COMException("cycle detected", CycleDetected)));
        Assert.True(LayoutReset.IsLayoutCycle(new InvalidOperationException("outer", new COMException("cycle", Cycle))));
        Assert.False(LayoutReset.IsLayoutCycle(new COMException("class not available", unchecked((int)0x80040111))));
    }

    // HOME P0 (Dec 14): the start's 0x802B0014 was followed by a queued callback's 0x88000FA8 and then a CoreMessaging
    // fail-fast, so the run's last recorded crash was never the cycle the reset looked for, and every start crashed again.
    [Theory]
    [InlineData(unchecked((int)0x80131509))]
    [InlineData(CycleDetected)]
    public void A_run_that_died_after_a_cycle_resets_layout_whatever_error_was_recorded_last(int last)
    {
        var files = Layout.Select(Saved).ToArray();
        var runs = Path.Combine(folder, "runs");
        using (var marker = RunMarker.Start(runs, "test"))
        {
            marker.RecordCrash(new COMException("private", Cycle));
            marker.RecordCrash(new COMException("private", last));
        }
        var previous = RunMarker.ReadPrevious(runs);
        Assert.True(previous.LayoutCycle);

        var moved = LayoutReset.Apply(previous, folder, "default", log.Add);

        Assert.Equal(Layout.Length, moved.Count);
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }
}
