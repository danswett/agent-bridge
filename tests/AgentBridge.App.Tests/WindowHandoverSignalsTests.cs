using AgentBridge.App.Core;
using Xunit;

// #8404 piece B: the named objects of a profile's window hand-over, and the view the old window leaves the new one.
public sealed class WindowHandoverSignalsTests : IDisposable
{
    readonly string name = $"AgentBridgeApp.test.{Guid.NewGuid():N}";
    readonly string folder = Directory.CreateTempSubdirectory("view").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void Only_one_take_over_claims_the_next_window_at_a_time()
    {
        // Named synchronization primitives exist only on Windows, as does the app.
        if (!OperatingSystem.IsWindows()) { return; }
        using var main = new Mutex(false, $@"Local\{name}");
        using (var first = new NamedHandoverSignals(name, main))
        {
            Assert.True(first.ClaimNext());
            using var second = new NamedHandoverSignals(name, main);
            Assert.False(OnAnotherThread(second.ClaimNext));
        }

        using var later = new NamedHandoverSignals(name, main);
        Assert.True(OnAnotherThread(later.ClaimNext));
    }

    [Fact]
    public void Ready_is_seen_by_the_old_window_under_the_profiles_name()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var main = new Mutex(false, $@"Local\{name}");
        using var old = new EventWaitHandle(false, EventResetMode.AutoReset, NamedHandoverSignals.ReadyName(name));
        using var signals = new NamedHandoverSignals(name, main);

        Assert.False(old.WaitOne(0));
        signals.SayReady();
        Assert.True(old.WaitOne(0));
    }

    [Fact]
    public void The_main_lock_is_taken_only_once_the_old_window_lets_go()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var held = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var old = new Thread(() =>
        {
            using var mine = new Mutex(true, $@"Local\{name}");
            held.Set();
            letGo.Wait();
            mine.ReleaseMutex();
        });
        old.Start();
        held.Wait();
        using var main = new Mutex(false, $@"Local\{name}");
        using var signals = new NamedHandoverSignals(name, main);

        Assert.False(signals.TakeMain(TimeSpan.FromMilliseconds(50)));
        letGo.Set();
        Assert.True(signals.TakeMain(TimeSpan.FromSeconds(5)));
        old.Join();
        main.ReleaseMutex();
    }

    // An old window that died holding the lock has let go of it.
    [Fact]
    public void A_lock_abandoned_by_an_old_window_that_died_is_taken()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var old = new Thread(() => new Mutex(true, $@"Local\{name}").WaitOne());
        using var main = new Mutex(false, $@"Local\{name}");
        old.Start();
        old.Join();
        using var signals = new NamedHandoverSignals(name, main);

        Assert.True(signals.TakeMain(TimeSpan.FromSeconds(5)));
        main.ReleaseMutex();
    }

    // The old window hands over only to a take-over still waiting: one that gave up (OldStayed) let go of .next.
    [Fact]
    public void A_take_over_is_waiting_only_while_it_holds_the_next_lock()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var main = new Mutex(false, $@"Local\{name}");
        Assert.False(NamedHandoverSignals.Waiting(name));
        using (var signals = new NamedHandoverSignals(name, main))
        {
            Assert.True(signals.ClaimNext());
            Assert.True(OnAnotherThread(() => NamedHandoverSignals.Waiting(name)));
        }
        Assert.False(OnAnotherThread(() => NamedHandoverSignals.Waiting(name)));
    }

    // The offer is taken once, by one side: the old window accepting it, or the take-over withdrawing it as it gives up.
    [Fact]
    public void An_offer_is_either_accepted_by_the_old_window_or_withdrawn_never_both()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var main = new Mutex(false, $@"Local\{name}");
        using var signals = new NamedHandoverSignals(name, main);
        Assert.True(signals.ClaimNext());
        Assert.False(OnAnotherThread(() => NamedHandoverSignals.Accept(name)));

        signals.SayReady();
        Assert.True(OnAnotherThread(() => NamedHandoverSignals.Accept(name)));
        Assert.False(signals.Withdraw());

        signals.SayReady();
        Assert.True(signals.Withdraw());
        Assert.False(OnAnotherThread(() => NamedHandoverSignals.Accept(name)));
    }

    [Fact]
    public void An_offer_left_by_a_take_over_that_is_gone_is_not_accepted()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var main = new Mutex(false, $@"Local\{name}");
        using (var gone = new NamedHandoverSignals(name, main))
        {
            Assert.True(gone.ClaimNext());
            gone.SayReady();
        }
        Assert.False(OnAnotherThread(() => NamedHandoverSignals.Accept(name)));
    }

    [Fact]
    public void The_view_is_read_once_and_a_missing_or_broken_one_reads_as_none()
    {
        var file = Path.Combine(folder, "default-view.json");
        Assert.Null(WindowView.Take(file));

        new WindowView(Shown: false).Save(file);
        Assert.Equal(new WindowView(Shown: false), WindowView.Take(file));
        Assert.Null(WindowView.Take(file));

        File.WriteAllText(file, "{ not json");
        Assert.Null(WindowView.Take(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Each_Windows_session_has_its_own_view_file()
    {
        // The Local\ hand-over objects are per Windows session, so two sessions' swaps must not share one read-once file.
        Assert.Equal(Path.Combine(folder, "default-view.2.json"), WindowView.PathFor(folder, "default", 2));
        Assert.NotEqual(WindowView.PathFor(folder, "default", 1), WindowView.PathFor(folder, "default", 2));
    }

    static bool OnAnotherThread(Func<bool> run)
    {
        var result = false;
        var thread = new Thread(() => result = run());
        thread.Start();
        thread.Join();
        return result;
    }
}
