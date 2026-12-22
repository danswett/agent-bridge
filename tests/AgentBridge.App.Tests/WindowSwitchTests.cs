using AgentBridge.App.Core;
using AgentBridge.Host.Core.Switches;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The app window's measured switch (#8398): the app that closes an open window says when, the next one says when its own
// was usable, and the number is said after "Updated to version X." beside the host's. Never a fault, never a wait.
public sealed class WindowSwitchTests : IDisposable
{
    static readonly string Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    readonly string folder = Path.Combine(Path.GetTempPath(), "abw-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider clock = new(Make.T0);
    readonly List<string> logged = [];

    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    string File_ => Path.Combine(folder, SwitchRecord.WindowFile);
    void After(double seconds) => clock.Advance(TimeSpan.FromSeconds(seconds));
    WindowSwitch App(string run, string version, string? at = null, ISwitchStore? store = null, Action<string>? log = null) =>
        new(at ?? folder, version, log ?? logged.Add, "slot", clock.GetUtcNow(), clock, run, store);

    async Task<WindowSwitch> UpdatedAsync(bool open = true)
    {
        var old = App("old", "0.1.1");
        After(60);
        old.Closing("update", open);
        old.Closing("quit", open: true);   // the quit that follows an update's close is the same going
        old.Shown();
        await old.Flushed;   // written behind the quit: here it had the time, and where it has not the next start reads "?"
        After(1.1);
        var next = App("new", "0.1.2");
        After(2.1);
        next.Shown();
        next.Shown();
        await next.Flushed;
        return next;
    }

    [Fact]
    public async Task The_window_that_closed_for_an_update_and_the_one_that_came_back_make_one_fixed_line()
    {
        var next = await UpdatedAsync();

        var line = $"switch: window gone 3.2 s (close->start 1.1, start->shown 2.1) 0.1.1 -> 0.1.2 cause=update by=? layout=slot arch={Arch}";
        Assert.Equal([line], logged);
        Assert.Equal(line, SwitchRecord.Summarize(SwitchRecord.Read(File_)!).Line);
        Assert.Equal(line, SwitchRecord.Summarize(Assert.Single(SwitchRecord.History(File_))).Line);
        // A later start measures only itself: the record it found is finished.
        logged.Clear();
        After(100);
        var later = App("later", "0.1.2");
        After(1.5);
        later.Shown();
        await later.Flushed;
        Assert.Equal([$"switch: window gone ? s (close->start ?, start->shown 1.5) ? -> 0.1.2 cause=unknown by=? layout=slot arch={Arch}"], logged);
        Assert.NotNull(next.Last);
    }

    [Fact]
    public async Task An_app_with_no_open_window_leaves_nothing_to_miss()
    {
        var next = await UpdatedAsync(open: false);

        Assert.StartsWith("switch: window gone ? s (close->start ?, start->shown 2.1) ? -> 0.1.2 cause=unknown", Assert.Single(logged));
        Assert.Null(next.Said(null));
    }

    [Fact]
    public async Task The_cost_is_said_after_the_version_only_as_far_as_it_was_measured_for_this_update()
    {
        var next = await UpdatedAsync();
        var back = Make.T0.AddSeconds(70);   // after the old window closed at +60
        SwitchStatus Host(DateTimeOffset? at, long? away = 7449) => new("switch: host away ...", "update", At: at, AwayMs: away);

        Assert.Equal("The window was gone 3.2 s.", next.Said(Host(Make.T0.AddSeconds(59))));   // the host's last switch was before this update
        Assert.Equal("The window was gone 3.2 s.", next.Said(Host(back, away: null)));
        Assert.Equal("The window was gone 3.2 s.", next.Said(null));
        Assert.Equal("The host was away 7.4 s and the window was gone 3.2 s.", next.Said(Host(back)));
        Assert.Equal("The host was away 7.4 s and the window was gone 3.2 s.", next.Said(null));   // once heard, it stays said
        var unseen = App("unseen", "0.1.2");   // started in the tray: no window shown, and it found no departure
        Assert.Equal("The host was away 7.4 s.", unseen.Said(Host(clock.GetUtcNow())));
        Assert.Equal("The host was away 7.4 s.", unseen.Said(Host(clock.GetUtcNow().AddSeconds(-1))));   // this update's, once seen
        Assert.Null(App("early", "0.1.2").Said(Host(clock.GetUtcNow().AddSeconds(-1))));

        var bar = new AppUpdateViewModel(() => null, _ => Task.FromResult<string?>(null)) { Measured = () => next.Said(Host(back)) };
        Assert.Equal("", bar.UpdatedMessage);
        bar.Show(new UpdateAnnouncement(true, "0.1.1", "0.1.2", "0.1.2", WindowOpen: true));
        Assert.Equal("Updated to version 0.1.2. The host was away 7.4 s and the window was gone 3.2 s.", bar.UpdatedMessage);
        bar.Measured = () => null;
        Assert.Equal("Updated to version 0.1.2.", bar.UpdatedMessage);
    }

    [Fact]
    public async Task The_host_switch_said_is_this_updates_and_a_later_restart_does_not_replace_it_or_stand_in_for_it()
    {
        var next = await UpdatedAsync();
        var back = Make.T0.AddSeconds(70);

        // A slot update that never stopped the host: a restart from Settings after it is not its cost.
        Assert.Equal("The window was gone 3.2 s.", next.Said(new("switch: host away ...", "restart", At: back, AwayMs: 9000)));
        Assert.Equal("The host was away 7.4 s and the window was gone 3.2 s.", next.Said(new("switch: host away ...", "update", At: back, AwayMs: 7449)));
        Assert.Equal("The host was away 7.4 s and the window was gone 3.2 s.", next.Said(new("switch: host away ...", "update", At: back.AddMinutes(5), AwayMs: 9000)));
        Assert.Equal("The host was away 7.4 s and the window was gone 3.2 s.", next.Said(new("switch: host away ...", "restart", At: back.AddMinutes(6), AwayMs: 9000)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"v\":7,\"kind\":\"window\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":\"2026-12-18T09:00:00Z\"}}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":\"2026-12-18T09:00:00Z\"}}}")]
    [InlineData(null)]
    public async Task A_record_it_cannot_use_or_write_is_no_measurement_and_is_said_once(string? found)
    {
        Directory.CreateDirectory(folder);
        if (found is not null) { File.WriteAllText(File_, found); }
        // No record at all, in a folder that cannot be made: every write fails.
        var app = App("new", "0.1.2", found is null ? Path.Combine(File_ + "-is-a-file", "profile") : null);
        if (found is null) { File.WriteAllText(File_ + "-is-a-file", ""); }
        After(2);
        app.Shown();
        app.Closing("quit", open: true);
        await app.Flushed;

        Assert.StartsWith("switch: window gone ? s (close->start ?, start->shown 2.0) ? -> 0.1.2 cause=unknown", logged[0]);
        Assert.Equal(found is null ? 1 : 0, logged.Count(l => l.StartsWith("switch: not measured: ", StringComparison.Ordinal)));
        Assert.Equal(found is null ? 2 : 1, logged.Count);
    }

    // Every call is made on the UI thread: none may wait for the record or for the log, the quit's least of all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_store_or_a_log_that_never_answers_holds_up_no_call_made_on_the_ui_thread(bool stuckStore)
    {
        using var never = new ManualResetEventSlim();
        var store = new Stuck(never, stuckStore);
        WindowSwitch? app = null;
        string? said = "unset";
        await Task.Run(() =>
        {
            app = App("new", "0.1.2", store: store, log: _ => never.Wait());
            app.Shown();
            said = app.Said(new("switch: host away ...", "update", At: clock.GetUtcNow(), AwayMs: 2000));
            app.Closing("quit", open: true);
        }).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("The host was away 2.0 s.", said);
        Assert.False(app!.Flushed.IsCompleted);
        never.Set();
        await app.Flushed.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((true, 2, 1), (app.Last is not null, store.Written, store.Appended));
    }

    // One writer, in the order asked: the window shown and closed again at once leaves the closing, whatever the disk does.
    [Fact]
    public async Task A_shown_write_still_under_way_never_replaces_the_closing_asked_for_after_it()
    {
        using var disk = new ManualResetEventSlim();
        var store = new SlowShown(disk);
        var app = App("new", "0.1.2", store: store);
        After(2);
        app.Shown();
        await store.Writing.Task.WaitAsync(TimeSpan.FromSeconds(20));
        After(1);
        app.Closing("quit", open: true);
        await Task.Delay(50);   // a closing that did not wait its turn would be on the disk by now, and then overwritten
        disk.Set();
        await app.Flushed.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["shown", "closed"], store.Written);
        Assert.Equal(("quit", "0.1.2", false), (store.Latest!.Cause, store.Latest.From, store.Latest.Has(SwitchRecord.Shown)));
    }

    // The write of a completed switch is slow; any other is immediate.
    sealed class SlowShown(ManualResetEventSlim disk) : ISwitchStore
    {
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Written = [];
        public SwitchEntry? Latest;
        public SwitchEntry? Read() => null;
        public void Write(SwitchEntry entry)
        {
            if (entry.Has(SwitchRecord.Shown)) { Writing.TrySetResult(); disk.Wait(); }
            lock (Written) { Written.Add(entry.Has(SwitchRecord.Shown) ? "shown" : "closed"); Latest = entry; }
        }
        public void Append(SwitchEntry entry) { }
    }

    sealed class Stuck(ManualResetEventSlim release, bool waits) : ISwitchStore
    {
        public int Written, Appended;
        void Wait() { if (waits) { release.Wait(); } }
        public SwitchEntry? Read() { Wait(); return null; }
        public void Write(SwitchEntry entry) { Wait(); Written++; }
        public void Append(SwitchEntry entry) { Wait(); Appended++; }
    }

    [Fact]
    public async Task The_host_switch_line_is_logged_once_behind_the_UI_thread_and_a_stuck_log_holds_up_nothing()
    {
        using var stuck = new ManualResetEventSlim();
        var heard = new HostSwitchLine(l => { stuck.Wait(); logged.Add(l); }, Make.T0);
        SwitchStatus Host(int s, bool final = true) => new($"switch: host {s}", "update", At: Make.T0.AddSeconds(s), Final: final);

        var told = Task.Run(() => new[] { heard.Heard(null), heard.Heard(Host(5, final: false)), heard.Heard(Host(5)), heard.Heard(Host(5)), heard.Heard(Host(-1)), heard.Heard(Host(9)) });
        Assert.Same(told, await Task.WhenAny(told, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(new[] { false, true, true, false, true, true }, await told);
        Assert.Empty(logged);
        stuck.Set();
        await heard.Flushed;
        Assert.Equal(["switch: host 5", "switch: host 9"], logged);
    }

    // Q2 P2 (#8446): an app started in the tray (sign-in, a toast) and opened later still completes the return the last
    // app's open window left, measured to when it was opened.
    [Fact]
    public async Task A_start_in_the_tray_opened_later_completes_the_return_the_last_open_window_left()
    {
        var old = App("old", "0.1.1");
        After(60);
        old.Closing("quit", open: true);
        await old.Flushed;
        After(1.1);
        var tray = App("tray", "0.1.2");
        await tray.Flushed;
        Assert.Null(tray.Last);
        After(30);
        tray.Shown();
        tray.Shown();
        await tray.Flushed;

        Assert.Equal([$"switch: window gone 31.1 s (close->start 1.1, start->shown 30.0) 0.1.1 -> 0.1.2 cause=quit by=? layout=slot arch={Arch}"], logged);
        Assert.Null(SwitchRecord.Read(File_)!.Unfinished());
    }

    // The app's own start and quit cannot be run here (a window, a real updater), so their wiring is read.
    [Theory]
    [InlineData("Program.cs", "        WindowClosing?.Invoke(\"update\");")]
    [InlineData("App.xaml.cs", "        Program.WindowClosing?.Invoke(\"quit\");")]
    [InlineData("App.xaml.cs", "cause => windowSwitch.Closing(cause, window?.IsOpen == true);")]
    [InlineData("App.xaml.cs", "        if (!options.Background && !options.ToastActivated) { window.Activate(); Usable(); }")]
    [InlineData("App.xaml.cs", "                if (a.WindowOpen) { window.Activate(); Usable(); }")]
    // Every later opening (the tray, a second start's Show, a toast, the tray's feedback) goes through ShowInFront.
    [InlineData("App.xaml.cs", "        window.Brought = Usable;")]
    [InlineData("MainWindow.xaml.cs", "        TrayIcon.SetForegroundWindow(Handle);\n        Brought?.Invoke();")]
    [InlineData("App.xaml.cs", "            appUpdate.Measured = () => windowSwitch?.Said(connection.Status?.LastSwitch);")]
    [InlineData("App.xaml.cs", "            var hostSwitch = new HostSwitchLine(AppLog.Write, new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero));")]
    [InlineData("MainWindow.xaml.cs", "        var updated = update.HasUpdated ? update.UpdatedMessage : null;\n        if (updated != saidUpdated)\n        {\n            saidUpdated = updated;\n            if (updated is not null) { AnnounceLive(UpdatedBar); }")]
    [InlineData("App.xaml.cs", "            if (windowSwitch is not null) { windowSwitch.Changed = () => ui.Post(appUpdate.Changed); }")]
    [InlineData("App.xaml.cs", "            connection.Changed += () => { if (hostSwitch.Heard(connection.Status?.LastSwitch)) { appUpdate.Changed(); } };")]
    public void The_app_tells_the_measurement_when_its_window_goes_and_when_it_is_usable(string file, string line)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains(line, File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", file)).ReplaceLineEndings("\n"));
    }
}
