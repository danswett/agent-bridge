using System.Diagnostics;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// The owner's app froze with the UI thread blocked and the list still scrolling, and no dump was taken. A background thread posts a no-op to the UI
// dispatcher every few seconds; unanswered for more than 15 s, the app is hung and ONE minidump is written for that freeze, from that thread; the UI
// answering again re-arms it for the next freeze. Tick() is one beat.
public sealed class UiHangWatchdogTests
{
    static readonly TimeSpan Beat = UiHangWatchdog.PingEvery;

    // A UI thread that answers (Run) or is blocked (the posted no-ops pile up unrun).
    sealed class FakeUi : IUiDispatcher
    {
        readonly object gate = new();
        readonly List<Action> pending = [];
        public bool Throws { get; set; }
        public bool Refuses { get; set; }
        public bool TryPost(Action action)
        {
            if (Refuses) { return false; }
            Post(action);
            return true;
        }
        public void Post(Action action)
        {
            if (Throws) { throw new InvalidOperationException("the queue is closed"); }
            lock (gate) { pending.Add(action); }
        }
        public void Run()
        {
            Action[] actions;
            lock (gate) { actions = [.. pending]; pending.Clear(); }
            foreach (var action in actions) { action(); }
        }
    }

    sealed class FakeDump(string? result = "C:\\dumps\\hang.dmp", bool throws = false) : IHangDumpWriter
    {
        public int Writes { get; private set; }
        public string? Write()
        {
            Writes++;
            return throws ? throw new IOException("disk full") : result;
        }
    }

    sealed class SkippingDump(string reason) : IHangDumpWriter
    {
        public int Writes { get; private set; }
        public string? Write() { Writes++; throw new HangDumpSkipped(reason); }
    }

    sealed class CallbackDump(Action action) : IHangDumpWriter
    {
        public string? Write() { action(); return @"C:\dumps\x.dmp"; }
    }

    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    readonly FakeUi ui = new();
    readonly FakeDump dump = new();
    readonly List<string> said = [];

    UiHangWatchdog Watchdog(IHangDumpWriter? writer = null, Func<bool>? debugger = null, Func<string>? uiState = null, Action<TimeSpan>? recordHang = null) =>
        new(ui, writer ?? dump, time, said.Add, debuggerAttached: debugger ?? (() => false), uiState: uiState, recordHang: recordHang);

    // Beats a hung UI for this long, one beat at a time.
    void Hang(UiHangWatchdog watchdog, TimeSpan total)
    {
        for (var elapsed = TimeSpan.Zero; elapsed <= total; elapsed += Beat) { watchdog.Tick(); time.Advance(Beat); }
    }

    [Fact]
    public void A_ui_that_answers_every_ping_never_dumps()
    {
        var records = 0;
        var watchdog = Watchdog(recordHang: _ => records++);
        for (var i = 0; i < 200; i++) { watchdog.Tick(); ui.Run(); time.Advance(Beat); }

        Assert.Equal(0, dump.Writes);
        Assert.Equal(0, records);
    }

    [Fact]
    public void Fifteen_seconds_unanswered_is_not_yet_a_hang_but_more_than_fifteen_is()
    {
        var watchdog = Watchdog();
        for (var i = 0; i < 5; i++) { watchdog.Tick(); time.Advance(Beat); }  // t=0..12: the first ping is posted and never run
        time.Advance(TimeSpan.Zero);
        watchdog.Tick();                       // t=15
        Assert.Equal(0, dump.Writes);

        time.Advance(TimeSpan.FromMilliseconds(1));
        watchdog.Tick();
        Assert.Equal(1, dump.Writes);
    }

    [Fact]
    public void A_hang_writes_exactly_one_dump_however_long_it_lasts()
    {
        var watchdog = Watchdog();

        Hang(watchdog, TimeSpan.FromMinutes(10));

        Assert.Equal(1, dump.Writes);
        Assert.Contains(said, line => line.Contains("hang.dmp", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_hang_is_recoverable_before_the_dump_is_attempted_even_when_the_dump_fails(int failure)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-watchdog-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var marker = RunMarker.Start(folder, "1.2.3", time);
            var notifications = 0;
            var recordedBeforeDump = false;
            var writer = new CallbackDump(() =>
            {
                recordedBeforeDump = notifications == 1;
                if (failure == 1) { throw new IOException("synthetic dump failure"); }
                if (failure == 2) { throw new HangDumpSkipped("synthetic skip"); }
            });
            using var watchdog = Watchdog(writer, recordHang: stalled =>
            {
                marker.RecordHang(42, stalled, []);
                notifications++;
            });

            Hang(watchdog, TimeSpan.FromSeconds(30));
            marker.Dispose();
            using var restarted = RunMarker.Start(folder, "1.2.4", time);

            Assert.True(recordedBeforeDump);
            Assert.Equal(1, notifications);
            Assert.True(restarted.Previous.Unclean);
            var hang = Assert.IsType<HangRecord>(restarted.Previous.Hang);
            Assert.Equal(42, hang.ThreadId);
            Assert.Equal(18, hang.SecondsStalled);
            Assert.Equal(time.GetUtcNow().AddSeconds(-15), hang.At);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }
    }

    [Fact]
    public void Hang_recording_rearms_after_a_response_and_runs_once_for_each_freeze()
    {
        var recorded = new List<TimeSpan>();
        using var watchdog = Watchdog(recordHang: recorded.Add);
        Hang(watchdog, TimeSpan.FromSeconds(30));
        ui.Run();
        watchdog.Tick();
        ui.Run();
        time.Advance(Beat);

        Hang(watchdog, TimeSpan.FromSeconds(30));

        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, stalled => Assert.Equal(TimeSpan.FromSeconds(18), stalled));
        Assert.Equal(2, dump.Writes);
    }

    [Fact]
    public void A_failed_hang_record_does_not_prevent_the_dump_or_leak_the_failure_message()
    {
        var notifications = 0;
        using var watchdog = Watchdog(recordHang: _ => { notifications++; throw new IOException("private marker path"); });

        Hang(watchdog, TimeSpan.FromSeconds(30));

        Assert.Equal(1, notifications);
        Assert.Equal(1, dump.Writes);
        Assert.False(watchdog.Stopped);
        Assert.Contains(said, line => line.Contains("hang marker not written: IOException", StringComparison.Ordinal));
        Assert.DoesNotContain(said, line => line.Contains("private marker path", StringComparison.Ordinal));
    }

    [Fact]
    public void Recovery_re_arms_so_a_second_freeze_writes_a_second_dump_and_each_freeze_exactly_one()
    {
        var watchdog = Watchdog();
        Hang(watchdog, TimeSpan.FromSeconds(60));
        Assert.Equal(1, dump.Writes);              // the first freeze, however long it lasted

        ui.Run();                                  // it answers at last
        watchdog.Tick();
        ui.Run();
        watchdog.Tick();
        Assert.Contains(said, line => line.Contains("answered again", StringComparison.Ordinal));
        Assert.Equal(1, dump.Writes);

        Hang(watchdog, TimeSpan.FromSeconds(120)); // and it freezes a second time

        Assert.Equal(2, dump.Writes);
    }

    [Fact]
    public void A_ui_that_answers_late_but_within_the_limit_is_not_a_freeze_and_does_not_arm_anything()
    {
        var watchdog = Watchdog();
        for (var i = 0; i < 4; i++) { watchdog.Tick(); time.Advance(Beat); }  // 12 s unanswered
        ui.Run();
        for (var i = 0; i < 20; i++) { watchdog.Tick(); ui.Run(); time.Advance(Beat); }

        Assert.Equal(0, dump.Writes);
        Assert.DoesNotContain(said, line => line.Contains("answered again", StringComparison.Ordinal));
    }

    [Fact]
    public void A_gap_between_beats_is_a_sleep_or_a_pause_not_a_hang()
    {
        var records = 0;
        var watchdog = Watchdog(recordHang: _ => records++);
        watchdog.Tick();                              // posted, unanswered
        time.Advance(TimeSpan.FromHours(8));          // the machine slept: the watchdog thread was suspended too
        watchdog.Tick();
        Assert.Equal(0, dump.Writes);
        Assert.Equal(0, records);

        time.Advance(Beat);                           // and the next beat starts from a fresh ping
        watchdog.Tick();
        Assert.Equal(0, dump.Writes);
    }

    // Resume from sleep: the system says so (power mode), and what the ping waited through proves nothing, even when the clock did not count the sleep.
    [Fact]
    public void A_resume_discards_the_ping_and_gives_the_ui_a_full_window_again()
    {
        var watchdog = Watchdog();
        for (var i = 0; i < 4; i++) { watchdog.Tick(); time.Advance(Beat); }   // 12 s unanswered
        watchdog.NoteResume();
        for (var i = 0; i < 4; i++) { watchdog.Tick(); time.Advance(Beat); }   // 24 s since the first ping, 12 s since the resume
        Assert.Equal(0, dump.Writes);

        Hang(watchdog, TimeSpan.FromSeconds(30));                              // a real freeze after the resume still counts

        Assert.Equal(1, dump.Writes);
    }

    [Fact]
    public void A_dump_the_writer_skips_is_said_with_its_reason_never_thrown()
    {
        var skipping = new SkippingDump("only 412 MB of disk is free, a dump needs 1 GB");
        var watchdog = Watchdog(skipping);

        Hang(watchdog, TimeSpan.FromMinutes(1));

        Assert.Equal(1, skipping.Writes);
        Assert.Contains(said, line => line.Contains("only 412 MB of disk is free", StringComparison.Ordinal) && line.Contains("not written", StringComparison.Ordinal));
    }

    [Fact]
    public void The_dump_is_written_on_the_watchdogs_own_thread_never_the_ui_thread()
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var wrote = new ManualResetEventSlim();
        var threads = new List<(int Id, string? Name)>();
        var writer = new CallbackDump(() => { threads.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.Name)); wrote.Set(); });
        using var watchdog = new UiHangWatchdog(ui, writer, TimeProvider.System, said.Add, pingEvery: TimeSpan.FromMilliseconds(20),
            hangAfter: TimeSpan.FromMilliseconds(250), debuggerAttached: () => false);

        watchdog.Start();                         // the posted no-ops are never run: this thread is the "blocked" UI thread
        Assert.True(wrote.Wait(TimeSpan.FromSeconds(10)));
        watchdog.Dispose();

        var (id, name) = Assert.Single(threads);
        Assert.NotEqual(uiThread, id);
        Assert.Equal("UI hang watchdog", name);
    }

    // A logger that throws (a full disk, a closed file) must never escape a beat: on the background thread that is an unhandled exception, which ends the app.
    [Fact]
    public void A_logger_that_throws_never_escapes_a_beat_and_the_dump_is_still_taken()
    {
        var watchdog = new UiHangWatchdog(ui, dump, time, _ => throw new InvalidOperationException("the log is gone"), debuggerAttached: () => false);

        Hang(watchdog, TimeSpan.FromMinutes(1));
        ui.Run();                                   // it answers again: the recovery line throws too
        watchdog.Tick();
        ui.Run();
        watchdog.Tick();

        Assert.Equal(1, dump.Writes);
        Assert.False(watchdog.Stopped);
    }

    [Fact]
    public void A_logger_that_throws_does_not_end_the_watchdog_thread_or_crash_the_process()
    {
        var wrote = new ManualResetEventSlim();
        var writer = new CallbackDump(() => wrote.Set());
        using var watchdog = new UiHangWatchdog(ui, writer, TimeProvider.System, _ => throw new IOException("the log is gone"),
            pingEvery: TimeSpan.FromMilliseconds(20), hangAfter: TimeSpan.FromMilliseconds(250), debuggerAttached: () => false);

        watchdog.Start();
        Assert.True(wrote.Wait(TimeSpan.FromSeconds(10)));
        Thread.Sleep(200);                           // beats after the throwing line: still running, nothing unhandled

        Assert.False(watchdog.Stopped);
        watchdog.Dispose();
        Assert.True(watchdog.Stopped);
    }

    // QueueDispatcher.Post ignored TryEnqueue's result: a queue that refuses the ping (the app is closing) looked like a hung UI thread.
    [Fact]
    public void A_dispatcher_that_refuses_the_ping_stops_the_watchdog_and_is_never_a_hang()
    {
        ui.Refuses = true;
        var watchdog = Watchdog();

        Hang(watchdog, TimeSpan.FromMinutes(5));

        Assert.Equal(0, dump.Writes);
        Assert.True(watchdog.Stopped);
        Assert.Contains(said, line => line.Contains("refused", StringComparison.Ordinal));
    }

    [Fact]
    public void A_dispatcher_that_starts_refusing_later_stops_it_the_same_way()
    {
        var watchdog = Watchdog();
        watchdog.Tick();
        ui.Run();                                    // the first ping is answered
        ui.Refuses = true;
        watchdog.Tick();

        Hang(watchdog, TimeSpan.FromMinutes(2));

        Assert.Equal(0, dump.Writes);
        Assert.True(watchdog.Stopped);
    }

    // The stuck-UI snapshot: what the UI looked like at its last answered ping, written to the log at the freeze. It is read on the UI thread, by the ping
    // itself, because the watchdog thread cannot touch the XAML; it must never stop the ping being answered.
    [Fact]
    public void The_ui_state_is_read_by_the_ping_on_the_ui_thread_never_by_the_watchdog_thread()
    {
        var readOn = new List<int>();
        var watchdog = Watchdog(uiState: () => { readOn.Add(Environment.CurrentManagedThreadId); return "S"; });

        watchdog.Tick();
        Assert.Empty(readOn);                        // posting the ping reads nothing

        ui.Run();                                    // the UI thread runs it (here, this thread stands in for it)

        Assert.Single(readOn);
    }

    [Fact]
    public void A_freeze_logs_the_last_ui_state_with_how_long_before_it_was_seen()
    {
        var watchdog = Watchdog(uiState: () => "popups: 1 (Flyout 'MenuFlyout'); focus: TextBox 'SearchBox'; pointer capture: none");
        watchdog.Tick();
        ui.Run();                                    // answered: the state is recorded
        time.Advance(Beat);

        Hang(watchdog, TimeSpan.FromSeconds(40));

        Assert.Equal(1, dump.Writes);
        Assert.Contains(said, line => line.Contains("last UI state", StringComparison.Ordinal) && line.Contains("Flyout 'MenuFlyout'", StringComparison.Ordinal)
            && line.Contains(" s before", StringComparison.Ordinal));
    }

    [Fact]
    public void Recovery_during_dump_writing_cannot_replace_the_logged_pre_hang_state()
    {
        var state = "focus: Button 'BeforeHang'";
        var loggedBeforeDump = false;
        var writer = new CallbackDump(() =>
        {
            loggedBeforeDump = said.Any(line => line.Contains("last UI state", StringComparison.Ordinal));
            time.Advance(Beat);
            state = "focus: Button 'Recovered'";
            ui.Run();
        });
        var watchdog = Watchdog(writer, uiState: () => state);
        watchdog.Tick();
        ui.Run();
        time.Advance(Beat);

        Hang(watchdog, TimeSpan.FromSeconds(18));

        Assert.True(loggedBeforeDump);
        var snapshot = Assert.Single(said, line => line.Contains("last UI state", StringComparison.Ordinal));
        Assert.Contains("BeforeHang", snapshot);
        Assert.DoesNotContain("Recovered", snapshot);
        Assert.Contains("21 s before", snapshot);
    }

    [Fact]
    public void Recovery_between_the_hang_check_and_the_state_read_cannot_replace_the_logged_pre_hang_state()
    {
        var state = "focus: Button 'BeforeHang'";
        var watchdog = Watchdog(uiState: () => state, recordHang: _ =>
        {
            state = "focus: Button 'Recovered'";
            ui.Run();
        });
        watchdog.Tick();
        ui.Run();
        time.Advance(Beat);

        Hang(watchdog, TimeSpan.FromSeconds(18));

        var snapshot = Assert.Single(said, line => line.Contains("last UI state", StringComparison.Ordinal));
        Assert.Contains("BeforeHang", snapshot);
        Assert.DoesNotContain("Recovered", snapshot);
        Assert.Contains("21 s before", snapshot);
    }

    [Fact]
    public void A_ui_state_reader_that_throws_never_stops_the_ping_being_answered_and_is_said_unavailable()
    {
        var watchdog = Watchdog(uiState: () => throw new InvalidOperationException("the tree is gone"));
        for (var i = 0; i < 10; i++) { watchdog.Tick(); ui.Run(); time.Advance(Beat); }   // still answered: no hang
        Assert.Equal(0, dump.Writes);

        Hang(watchdog, TimeSpan.FromSeconds(40));

        Assert.Equal(1, dump.Writes);
        Assert.Contains(said, line => line.Contains("last UI state", StringComparison.Ordinal) && line.Contains("unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public void A_freeze_before_any_ping_was_ever_answered_says_no_state_was_recorded()
    {
        var watchdog = Watchdog(uiState: () => "S");

        Hang(watchdog, TimeSpan.FromSeconds(40));

        Assert.Contains(said, line => line.Contains("last UI state", StringComparison.Ordinal) && line.Contains("none was recorded", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_skipped_or_failed_dump_still_logs_the_last_ui_state(bool skipped)
    {
        IHangDumpWriter writer = skipped ? new SkippingDump("not enough free disk") : new FakeDump(throws: true);
        var watchdog = Watchdog(writer, uiState: () => "focus: Button 'SendButton'");
        watchdog.Tick();
        ui.Run();
        time.Advance(Beat);

        Hang(watchdog, TimeSpan.FromSeconds(40));

        Assert.Contains(said, line => line.Contains("minidump was not written", StringComparison.Ordinal));
        Assert.Single(said, line => line.Contains("last UI state", StringComparison.Ordinal) && line.Contains("SendButton", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_ui_state_reader_the_freeze_log_has_no_state_line()
    {
        var watchdog = Watchdog();

        Hang(watchdog, TimeSpan.FromSeconds(40));

        Assert.DoesNotContain(said, line => line.Contains("last UI state", StringComparison.Ordinal));
    }

    [Fact]
    public void A_debugger_attached_is_never_a_hang()
    {
        var records = 0;
        var watchdog = Watchdog(debugger: () => true, recordHang: _ => records++);

        Hang(watchdog, TimeSpan.FromMinutes(2));

        Assert.Equal(0, dump.Writes);
        Assert.Equal(0, records);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("C:\\dumps\\x.dmp", true)]
    public void A_dump_that_fails_or_throws_is_said_never_thrown_and_not_retried(string? result, bool throws)
    {
        var failing = new FakeDump(result, throws);
        var watchdog = Watchdog(failing);

        Hang(watchdog, TimeSpan.FromMinutes(2));

        Assert.Equal(1, failing.Writes);
        Assert.Contains(said, line => line.Contains("dump", StringComparison.OrdinalIgnoreCase) && line.Contains("not", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_dispatcher_that_has_shut_down_stops_the_watchdog_quietly()
    {
        var watchdog = Watchdog();
        watchdog.Tick();
        ui.Throws = true;
        ui.Run();
        time.Advance(Beat);

        watchdog.Tick();                  // posting throws: the app is closing
        Hang(watchdog, TimeSpan.FromMinutes(1));

        Assert.Equal(0, dump.Writes);
    }

    [Fact]
    public void Start_runs_a_background_thread_that_stops_on_dispose_and_never_dumps_a_live_ui()
    {
        using var watchdog = new UiHangWatchdog(ui, dump, TimeProvider.System, said.Add, pingEvery: TimeSpan.FromMilliseconds(10), debuggerAttached: () => false);

        watchdog.Start();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < 200) { ui.Run(); Thread.Sleep(5); }
        watchdog.Dispose();

        Assert.Equal(0, dump.Writes);
        Assert.True(watchdog.Stopped);
    }
}
