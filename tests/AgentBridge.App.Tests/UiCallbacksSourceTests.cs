using System.Text.RegularExpressions;
using Xunit;

namespace AgentBridge.App.Tests;

// HOME P0 (Dec 14): a layout cycle raised inside a queued callback the app had not guarded ended the process in CoreMessagingXP
// (0xC000027B), though App.UnhandledException had marked it handled. Every callback the app queues, and every timer tick, runs
// inside UiCallbacks' guard; the self-test, which survives nothing, is exempt.
public sealed class UiCallbacksSourceTests
{
    static IEnumerable<(string File, int Line, string Text)> AppLines()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "AgentBridge.App"))) { root = root.Parent; }
        Assert.NotNull(root);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, "src", "AgentBridge.App"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("SelfTest", StringComparison.Ordinal) || name == "UiCallbacks.cs") { continue; }
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++) { yield return (name, i + 1, lines[i]); }
        }
    }

    [Fact]
    public void Every_queued_callback_and_timer_tick_runs_inside_the_guard()
    {
        var all = AppLines().ToList();
        // The quit's close, the update's quit and the window hand-over's answer are the exceptions: a quit that fails midway
        // must still end the process.
        var raw = all.Where(l => l.Text.Contains(".TryEnqueue(", StringComparison.Ordinal) && !l.Text.Contains("Guarded(", StringComparison.Ordinal)
            && !l.Text.Contains("closing.DispatcherQueue.TryEnqueue(", StringComparison.Ordinal) && !l.Text.Contains("queue.TryEnqueue(AnswerUpdateQuit)", StringComparison.Ordinal)
            && !l.Text.Contains("queue.TryEnqueue(() => AnswerTakeOver(appData))", StringComparison.Ordinal));
        var ticks = all.Where(l => Regex.IsMatch(l.Text, @"\.Tick \+= (?!UiCallbacks\.(Timer)?Ticks\()") && !l.Text.Contains("Tick += OnSaveSoon;", StringComparison.Ordinal));
        Assert.Empty(raw.Concat(ticks).Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}"));
        // The one tick handler kept by name (it is removed and added again) guards its own body.
        Assert.Contains(all, l => l.Text.Contains("void OnSaveSoon(DispatcherQueueTimer sender, object args) => UiCallbacks.Guard.Run(", StringComparison.Ordinal));
        Assert.True(all.Count(l => l.Text.Contains("TryEnqueueGuarded(", StringComparison.Ordinal)) > 40);
    }

    // #8992 (one VM, Dec 19 and again Dec 20): the update tick's XAML DispatcherTimer stopped firing after a layout cycle the app survived,
    // and with it every check until a restart. The tick is the updater's own clock (AutoUpdater.StartClock), never a XAML timer.
    [Fact]
    public void The_update_tick_is_never_a_XAML_DispatcherTimer()
    {
        var app = AppLines().Where(l => l.File == "App.xaml.cs").ToList();
        Assert.DoesNotContain(app, l => Regex.IsMatch(l.Text, @"autoUpdater\.TickAsync\(\)") && l.Text.Contains(".Tick +=", StringComparison.Ordinal));
        Assert.DoesNotContain(app, l => l.Text.Contains("updateTimer", StringComparison.Ordinal));
        Assert.Contains(app, l => l.Text.Contains("autoUpdater.StartClock();", StringComparison.Ordinal));
        Assert.Contains(app, l => l.Text.Contains("autoUpdater?.StopClock();", StringComparison.Ordinal));
    }

    // #7605 (7 crash reports, 0x88000FA8 from SettingsView.AnnounceOffers): Settings' announcements wait for their list's own layout pass and
    // never force one. An UpdateLayout queued in a callback that landed inside a layout pass raised a layout cycle, and a few in a row end the app.
    [Theory]
    [InlineData("void AnnounceOffers()", "internal ItemsControl Offers")]
    [InlineData("internal void Announce(string id, string expected)", "internal List<(string Id, string Text)> Announced")]
    public void Settings_announcements_never_force_a_layout_pass(string from, string to)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "AgentBridge.App"))) { root = root.Parent; }
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SettingsView.xaml.cs"));
        var start = source.IndexOf(from, StringComparison.Ordinal);
        var end = source.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"{from} .. {to} not found");
        var path = source[start..end];
        Assert.DoesNotContain(".UpdateLayout()", path);
        Assert.Contains("AfterLayout(", path);
    }
}
