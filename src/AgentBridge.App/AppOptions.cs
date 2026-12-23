using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Transport;
using Microsoft.UI.Dispatching;

namespace AgentBridge.App;

// What the command line asked for. Velopack's own hook arguments are not ours: Program runs
// Velopack first, which handles and exits on those.
sealed record AppOptions
{
    public string Profile { get; init; } = "default";
    // Started at sign-in: into the notification area, without a window.
    public bool Background { get; init; }
    // Windows started this process to deliver a toast click (the activator's command line).
    public bool ToastActivated { get; init; }
    // Started to replace this profile's running window (#8404): hidden until the old one lets go.
    public bool TakeOver { get; init; }
    // Started by slots off from the app it replaces (AppHandover), which still holds this profile's lock as it closes.
    public bool Handover { get; init; }
    // A pretend host inside the app, for trying it without agents and for CI.
    public bool Demo { get; init; }
    // Draw the demo's cards, write what was drawn to this file and exit (CI's smoke test).
    public string? SelfTest { get; init; }
    public bool HistoryScrollBudget { get; init; }
    public bool HistoryScrollPreserve { get; init; }
    public bool WheelNotch { get; init; }
    public bool LiveListReplay { get; init; }
    // --self-test-shard i/n (#1755): which stages of the self-test run; the whole run without it. A bad one is kept to be refused.
    public SelfTestShard SelfTestShard { get; init; } = SelfTestShard.Whole;
    public string? BadSelfTestShard { get; init; }

    public static AppOptions Parse(string[] args)
    {
        var o = new AppOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--profile" when i + 1 < args.Length && Identity.IsValidProfile(args[i + 1]): o = o with { Profile = args[++i] }; break;
                case "--background": o = o with { Background = true }; break;
                case "-ToastActivated" or "--toast-activated": o = o with { ToastActivated = true }; break;
                case "--take-over": o = o with { TakeOver = true }; break;
                case AppHandover.Argument: o = o with { Handover = true }; break;
                case "--demo": o = o with { Demo = true }; break;
                case "--self-test" when i + 1 < args.Length: o = o with { SelfTest = Path.GetFullPath(args[++i]), Demo = true }; break;
                case "--self-test-history-scroll" when i + 1 < args.Length: o = o with { SelfTest = Path.GetFullPath(args[++i]), Demo = true, HistoryScrollBudget = true }; break;
                case "--self-test-scroll-preserve" when i + 1 < args.Length: o = o with { SelfTest = Path.GetFullPath(args[++i]), Demo = true, HistoryScrollPreserve = true }; break;
                case "--self-test-wheel-notch" when i + 1 < args.Length: o = o with { SelfTest = Path.GetFullPath(args[++i]), Demo = true, WheelNotch = true }; break;
                case "--self-test-shard" when i + 1 < args.Length:
                    o = SelfTestShard.TryParse(args[++i], out var shard) ? o with { SelfTestShard = shard } : o with { BadSelfTestShard = args[i] };
                    break;
                case "--self-test-shard": o = o with { BadSelfTestShard = "(no value)" }; break;
                case "--self-test-live-list" when i + 1 < args.Length: o = o with { SelfTest = Path.GetFullPath(args[++i]), Demo = true, LiveListReplay = true }; break;
            }
        }
        return o;
    }

    // The default profile is the installed app's; another (a developer's) keeps its own
    // toasts, Run entry and single-instance lock out of the way of it.
    public bool IsDefaultProfile => Profile == "default";
}

static class Paths
{
    public static string? DiagnosticRoot { get; set; }
    public static string DataRoot => Identity.DefaultRoot;
    public static string AppData => DiagnosticRoot ?? Path.Combine(DataRoot, "app");
    // The root's stable AgentBridge.exe once a stable entry is installed (#6636, D2), so the Run
    // entry and toasts outlive a slot switch; this process's own image until then. A stable entry
    // that cannot be resolved (logged) still names the root's path, never a slot-specific one a
    // switch would leave behind, and never keeps the app from starting.
    public static string Exe
    {
        get
        {
            var own = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AgentBridge.exe");
            try
            {
                return SlotEntry.StablePath(AppContext.BaseDirectory, "AgentBridge.exe") ?? own;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLog.Write($"stable-entry failed: {e.GetType().Name}: {e.Message}");
                try { return SlotEntry.RootForPayload(AppContext.BaseDirectory) is { } root ? Path.Combine(root, "AgentBridge.exe") : own; }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException or InvalidDataException) { return own; }
            }
        }
    }
}

static class CrashLog
{
    // #7765: the app's own frames are named in a crash report only once the app has handed over its own assembly;
    // without this they all read as external, here and in the app's journal alike.
    static CrashLog() => AgentBridge.App.Core.Feedback.CrashFrames.Trust(typeof(CrashLog).Assembly);

    // The app's own diagnostics journal (#737) also records only exception type and frames; this profile's (AppJournal).
    // Set as the options are read: a Velopack hook or update helper, which has no profile, writes the default one.
    internal static string Profile { get; set; } = "default";
    internal static readonly Lazy<DiagnosticsJournal> Journal = new(() => new DiagnosticsJournal(TimeProvider.System, Path.Combine(Paths.AppData, AppJournal.FileName(Profile))));

    // A XAML failure surfaces only as 0xC000027B in Microsoft.UI.Xaml.dll with the real
    // exception lost (S3), so every unhandled exception is written down first.
    public static void Write(Exception? e)
    {
        try { Program.Marker?.RecordCrash(e); }
        catch (Exception error) { AppLog.Write($"crash marker not written: {error.GetType().Name}"); }
        try
        {
            Directory.CreateDirectory(Paths.AppData);
            File.AppendAllText(Path.Combine(Paths.AppData, "crash.log"), $"{DateTime.Now:O} {RunMarker.DescribeCrash(e)}\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Journal.Value.Record(JournalEvents.Crash(e, JournalEvents.Version(typeof(CrashLog).Assembly)));
    }
}

static class AppLog
{
    static readonly object Gate = new();
    static readonly object RecentGate = new();
    static readonly Queue<string> Recent = new();

    public static IReadOnlyList<string> RecentLines()
    {
        lock (RecentGate) { return Recent.ToArray(); }
    }

    public static void Write(string line) => WriteLines([line]);

    // One locked append for many entries (#7529: a layout cycle summary is up to 131 lines, written off the UI thread).
    public static void WriteLines(IReadOnlyList<string> entries)
    {
        if (entries.Count == 0) { return; }
        var now = DateTime.Now;
        var text = new System.Text.StringBuilder();
        var recentLines = new List<string>();
        foreach (var line in entries)
        {
            var entry = $"{now:O} {FeedbackRedactor.Redact(line)}";
            text.Append(entry).Append('\n');
            recentLines.AddRange(entry.Split('\n').TakeLast(40).Select(l => l.TrimEnd('\r'))
                .Select(l => l.Length <= 2048 ? l : l[..2048]));
        }
        // The watchdog must not wait for the UI thread's disk write to finish.
        lock (RecentGate)
        {
            foreach (var recent in recentLines.TakeLast(40))
            {
                Recent.Enqueue(recent);
                if (Recent.Count > 40) { Recent.Dequeue(); }
            }
        }
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.AppData);
                var file = Path.Combine(Paths.AppData, "app.log");
                if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) { File.Move(file, file + ".1", overwrite: true); }
                File.AppendAllText(file, text.ToString());
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
// View models change on the UI thread; the host's events arrive on the pipe's.
sealed class QueueDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => TryPost(action);

    // False when the queue has shut down and took nothing (the hang watchdog stops then rather than call it a hang).
    public bool TryPost(Action action)
    {
        if (queue.HasThreadAccess)
        {
            action();
            return true;
        }
        return queue.TryEnqueue(UiCallbacks.Guarded(action));
    }
}
