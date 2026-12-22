using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;

// #8288 row 1 (N1b): the keeper's schedule ledger. The runtime forgets its schedules when it ends; the ledger does not.
public sealed class KeeperScheduleTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-schedule-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    readonly Guid epoch = Guid.NewGuid();

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Open() => OperatingSystem.IsWindows()
        ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);

    object? Sql(string text)
    {
        using var c = new SqliteConnection($"Data Source={Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = text;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void A_schedule_is_recorded_once_survives_a_reopen_and_its_prompt_is_sealed()
    {
        using (var s = Open())
        {
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "report the fleet", 3_600_000, true, now));
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "report the fleet", 3_600_000, true, now.AddSeconds(1))); // the same notice again
            Assert.Null(s.RecordSchedule("sess", epoch, 2, "tidy", null, true, now.AddSeconds(2)));
            Assert.Null(s.RecordSchedule("other", epoch, 1, "x", 60_000, false, now));
        }
        Assert.Equal(0L, Sql("SELECT count(*) FROM keeper_schedules WHERE instr(prompt, CAST('report' AS BLOB)) > 0"));
        using var reopened = Open();
        var rows = reopened.Schedules("sess");
        Assert.Equal<string>(["1 report the fleet 3600000 False", "2 tidy  True"], rows.Select(r => $"{r.RuntimeId} {r.Prompt} {r.IntervalMs} {r.SelfPaced}"));
        Assert.Equal<DateTimeOffset>([now, now.AddSeconds(2)], rows.Select(r => r.CreatedAt));
        Assert.All(rows, r => Assert.Equal((epoch, true, (DateTimeOffset?)null), (r.Epoch, r.Recurring, r.LastFiredAt)));
    }

    [Fact]
    public void A_fire_stamps_a_recurring_schedule_and_ends_a_one_off()
    {
        using var s = Open();
        Assert.Null(s.RecordSchedule("sess", epoch, 1, "every", 60_000, true, now));
        Assert.Null(s.RecordSchedule("sess", epoch, 2, "after", 60_000, false, now));
        Assert.Null(s.ScheduleFired("sess", epoch, 1, now.AddMinutes(1)));
        Assert.Null(s.ScheduleFired("sess", epoch, 2, now.AddMinutes(1)));
        Assert.Equal("unknown-schedule", s.ScheduleFired("sess", epoch, 2, now.AddMinutes(2)));
        Assert.Equal("unknown-schedule", s.ScheduleFired("sess", Guid.NewGuid(), 1, now.AddMinutes(2))); // another incarnation's id 1
        Assert.Equal((1L, (DateTimeOffset?)now.AddMinutes(1)), s.Schedules("sess") is [var only] ? (only.RuntimeId, only.LastFiredAt) : default);
    }

    [Fact]
    public void A_schedule_past_the_cap_too_long_or_malformed_is_refused()
    {
        using var s = Open();
        for (var i = 1; i <= InboxStore.MaxSchedulesPerSession; i++) { Assert.Null(s.RecordSchedule("sess", epoch, i, "p", 60_000, true, now)); }
        Assert.Equal("backpressure: schedules", s.RecordSchedule("sess", epoch, 99, "p", 60_000, true, now));
        Assert.Null(s.RecordSchedule("sess", epoch, 1, "p", 60_000, true, now)); // a known one is still idempotent at the cap
        Assert.Null(s.RecordSchedule("other", epoch, 99, "p", 60_000, true, now)); // the cap is per session
        Assert.Equal("field-too-long", s.RecordSchedule("other", epoch, 100, new string('p', InboxStore.MaxEnvelopeBytes + 1), 60_000, true, now));
        Assert.Equal("field-too-long", s.RecordSchedule(new string('s', InboxStore.MaxNameBytes + 1), epoch, 1, "p", 60_000, true, now));
        Assert.Equal("bad-schedule", s.RecordSchedule("other", epoch, 0, "p", 60_000, true, now));
        Assert.Equal("bad-schedule", s.RecordSchedule("other", epoch, 101, "p", 0, true, now));
        Assert.Single(s.Schedules("other"));
    }

    [Fact]
    public void A_version_6_store_gains_the_ledger_in_place()
    {
        using (Open()) { }
        Sql("DROP TABLE keeper_schedules; PRAGMA user_version=6;");
        using var migrated = Open();
        Assert.Equal((object)6L, migrated.Pragma("user_version"));
        Assert.Null(migrated.RecordSchedule("sess", epoch, 1, "p", 60_000, true, now));
        Assert.Single(migrated.Schedules("sess"));
    }

    [Fact]
    public void A_store_with_the_ledger_stays_at_version_6_so_a_version_6_only_keeper_opens_it()
    {
        using (var s = Open()) { Assert.Null(s.RecordSchedule("sess", epoch, 1, "p", 60_000, true, now)); }
        // Older keepers accept exactly version 6 and never name keeper_schedules, so the ledger must not bump the version.
        Assert.Equal((6L, 1L), ((long)Sql("PRAGMA user_version")!, (long)Sql("SELECT count(*) FROM sqlite_schema WHERE name = 'keeper_schedules'")!));
        using var reopened = Open();
        Assert.Single(reopened.Schedules("sess"));
    }

    [Fact]
    public async Task The_recorder_writes_notices_in_order_and_says_what_it_could_not()
    {
        var log = new List<string>();
        var recorder = new KeeperSchedules();
        using var stop = new CancellationTokenSource();
        var opened = 0;
        var run = recorder.RunAsync(() => { opened++; return Open(); }, line => { lock (log) { log.Add(line); } }, stop.Token);
        recorder.Post(new("sess", epoch, 1, false, "every", 60_000, true, now));
        recorder.Post(new("sess", epoch, 2, false, "after", 60_000, false, now));
        recorder.Post(new("sess", epoch, 2, true, null, null, false, now.AddMinutes(1)));
        recorder.Post(new("sess", epoch, 1, true, null, null, false, now.AddMinutes(1)));
        recorder.Post(new("sess", epoch, 7, true, null, null, false, now.AddMinutes(1))); // last: its refusal says all were written
        for (var i = 0; i < 500; i++)
        {
            lock (log) { if (log.Count > 0) { break; } }
            await Task.Delay(10);
        }
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal<string>(["keeper: schedule #7 was not marked fired (unknown-schedule)"], log);
        Assert.Equal(1, opened);
        using var s = Open();
        Assert.Equal((1L, (DateTimeOffset?)now.AddMinutes(1)), s.Schedules("sess") is [var only] ? (only.RuntimeId, only.LastFiredAt) : default);
    }

    // #8303 GUsFm/HH_9i: an orderly stop (Complete) writes every notice already posted before the recorder ends; a later one is dropped.
    [Fact]
    public async Task Completing_the_recorder_writes_every_notice_already_posted()
    {
        var recorder = new KeeperSchedules();
        var gate = new TaskCompletionSource();
        var run = recorder.RunAsync(() => { gate.Task.Wait(); return Open(); }, _ => { }, default);
        for (var i = 1; i <= 20; i++) { recorder.Post(new("sess", epoch, i, false, "p", 60_000, true, now)); }
        var done = recorder.CompleteAsync(TimeSpan.FromSeconds(10));
        recorder.Post(new("sess", epoch, 99, false, "late", 60_000, true, now));
        Assert.False(done.IsCompleted);
        gate.SetResult();
        await done.WaitAsync(TimeSpan.FromSeconds(10));
        // RunAsync signals the drain in its finally, before its own task completes: await it rather than read its state (#8303 HaSls).
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        using var s = Open();
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), s.Schedules("sess").Select(x => x.RuntimeId).Order());
    }
}
