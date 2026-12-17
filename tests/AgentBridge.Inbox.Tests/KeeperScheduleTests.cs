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
        Assert.Equal((object)7L, migrated.Pragma("user_version"));
        Assert.Null(migrated.RecordSchedule("sess", epoch, 1, "p", 60_000, true, now));
        Assert.Single(migrated.Schedules("sess"));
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

    // #8288 row 1 (N1c): after a session/load the ledger's schedules are made again in the new runtime, each once.
    sealed class Rig : IDisposable
    {
        public readonly KeeperSchedules Schedules = new();
        public readonly List<string> Armed = [], Log = [];
        public string? Refuse;
        readonly CancellationTokenSource stop = new();
        readonly Task run;
        public Rig(Func<InboxStore> open) => run = Schedules.RunAsync(open, line => { lock (Log) { Log.Add(line); } }, stop.Token);
        public Task Rearm(Guid epoch, DateTimeOffset at) => Schedules.RearmAsync("sess", epoch, at, text => { if (Refuse is null) { Armed.Add(text); } return Refuse; }).WaitAsync(TimeSpan.FromSeconds(10));
        // A sentinel notice the store refuses: once it is logged, every earlier item was handled.
        public async Task Settle()
        {
            Schedules.Post(new("sess", Guid.NewGuid(), 999, true, null, null, false, default));
            for (var i = 0; i < 500; i++) { lock (Log) { if (Log.Any(l => l.Contains("#999"))) { Log.RemoveAll(l => l.Contains("#999")); return; } } await Task.Delay(10); }
            throw new TimeoutException();
        }
        public int Reloads;
        // N1d: the wake's reload check; reload answers null while a turn runs.
        public Task<bool> Reload(Func<int, Guid?> reload) => Schedules.ReloadIfPendingAsync("sess", _ => Task.FromResult(reload(++Reloads)),
            text => { Armed.Add(text); return null; }, () => DateTimeOffset.MinValue, TimeSpan.FromMilliseconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        public void Dispose() { stop.Cancel(); run.Wait(TimeSpan.FromSeconds(10)); }
    }

    (Guid Report, Guid Tidy) TwoSchedules()
    {
        using var s = Open();
        Assert.Null(s.RecordSchedule("sess", epoch, 1, "report", 3_600_000, true, now));
        Assert.Null(s.RecordSchedule("sess", epoch, 2, "tidy", null, true, now));
        return s.Schedules("sess") is [var a, var b] ? (a.Id, b.Id) : default;
    }

    object? Marks() => Sql("SELECT count(*) FROM meta WHERE name LIKE 'schedules-reload:%'");

    [Fact]
    public async Task Cancelling_one_of_two_reloads_once_and_rearms_only_the_other()
    {
        var (_, tidy) = TwoSchedules();
        using (var s = Open()) { Assert.Null(s.CancelSchedule("sess", tidy)); }
        Assert.Equal((object)1L, Marks());
        var next = Guid.NewGuid();
        using var rig = new Rig(Open);
        Assert.True(await rig.Reload(_ => next));
        Assert.Equal<string>(["/every 1h report"], rig.Armed);
        Assert.Equal((object)0L, Marks());
        rig.Schedules.Post(new("sess", next, 1, false, "report", 3_600_000, true, now));
        await rig.Settle();
        Assert.False(await rig.Reload(_ => Guid.NewGuid())); // nothing pending: no second reload
        Assert.Equal(1, rig.Reloads);
        using var after = Open();
        Assert.Equal(("report", next), after.Schedules("sess") is [var only] ? (only.Prompt, only.Epoch) : default);
    }

    [Fact]
    public async Task A_keeper_killed_between_the_cancel_and_the_reload_rearms_only_the_rest_on_restart()
    {
        var (_, tidy) = TwoSchedules();
        using (var s = Open()) { Assert.Null(s.CancelSchedule("sess", tidy)); } // killed here: its runtime goes with it
        using var rig = new Rig(Open);
        await rig.Rearm(Guid.NewGuid(), now); // the restart's session/load and re-arm
        Assert.Equal<string>(["/every 1h report"], rig.Armed);
        Assert.Equal((object)0L, Marks());
        Assert.False(await rig.Reload(_ => Guid.NewGuid()));
        Assert.Equal(0, rig.Reloads);
        Assert.Equal<string>(["/every 1h report"], rig.Armed);
        using var after = Open();
        Assert.Equal("report", after.Schedules("sess") is [var only] ? only.Prompt : null);
    }

    [Fact]
    public async Task Cancelling_an_unknown_or_fired_one_off_is_refused_and_reloads_nothing()
    {
        using (var s = Open())
        {
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "once", 60_000, false, now));
            var once = s.Schedules("sess").Single().Id;
            Assert.Null(s.ScheduleFired("sess", epoch, 1, now.AddMinutes(1)));
            Assert.Equal("unknown-schedule", s.CancelSchedule("sess", once));
            Assert.Equal("unknown-schedule", s.CancelSchedule("sess", Guid.NewGuid()));
            Assert.Null(s.RecordSchedule("other", epoch, 1, "theirs", 60_000, true, now));
            Assert.Equal("unknown-schedule", s.CancelSchedule("sess", s.Schedules("other").Single().Id)); // another session's
            Assert.Single(s.Schedules("other"));
        }
        Assert.Equal((object)0L, Marks());
        using var rig = new Rig(Open);
        Assert.False(await rig.Reload(_ => Guid.NewGuid()));
        Assert.Equal(0, rig.Reloads);
        Assert.Empty(rig.Armed);
    }

    [Fact]
    public async Task A_cancel_during_a_turn_waits_for_it_then_reloads_and_rearms()
    {
        var (report, _) = TwoSchedules();
        using (var s = Open()) { Assert.Null(s.CancelSchedule("sess", report)); }
        using var rig = new Rig(Open);
        Assert.True(await rig.Reload(n => { Assert.Empty(rig.Armed); return n <= 3 ? null : Guid.NewGuid(); })); // a turn runs for three tries
        Assert.Equal(4, rig.Reloads);
        Assert.Equal<string>(["/every tidy"], rig.Armed);
        Assert.Equal((object)0L, Marks());
    }

    [Fact]
    public async Task A_reload_rearms_each_schedule_once_and_its_created_notice_moves_the_row()
    {
        using (var s = Open())
        {
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "report", 3_600_000, true, now.AddMinutes(-30)));
            Assert.Null(s.RecordSchedule("sess", epoch, 2, "tidy", null, true, now.AddMinutes(-30)));
            Assert.Null(s.RecordSchedule("sess", epoch, 3, "later", 3_600_000, false, now.AddMinutes(-30)));
        }
        var next = Guid.NewGuid();
        using var rig = new Rig(Open);
        await rig.Rearm(next, now);
        Assert.Equal<string>(["/every 1h report", "/every tidy", "/after 30m later"], rig.Armed);
        rig.Schedules.Post(new("sess", next, 1, false, "report", 3_600_000, true, now));
        rig.Schedules.Post(new("sess", next, 2, false, "tidy", null, true, now));
        rig.Schedules.Post(new("sess", next, 3, false, "later", 1_800_000, false, now));
        await rig.Settle();
        Assert.Empty(rig.Log);
        using var after = Open();
        var rows = after.Schedules("sess");
        Assert.Equal<string>(["1 report 3600000", "2 tidy ", "3 later 3600000"], rows.Select(r => $"{r.RuntimeId} {r.Prompt} {r.IntervalMs}"));
        Assert.All(rows, r => Assert.Equal((next, now.AddMinutes(-30)), (r.Epoch, r.CreatedAt)));
        // The same incarnation loading again (a reconnect) makes nothing twice.
        await rig.Rearm(next, now);
        Assert.Equal(3, rig.Armed.Count);
    }

    [Fact]
    public async Task A_keeper_killed_before_the_created_notice_rearms_once_more_and_keeps_one_row()
    {
        using (var s = Open()) { Assert.Null(s.RecordSchedule("sess", epoch, 1, "report", 3_600_000, true, now.AddMinutes(-30))); }
        using (var first = new Rig(Open)) { await first.Rearm(Guid.NewGuid(), now); Assert.Single(first.Armed); } // killed: no notice recorded
        var third = Guid.NewGuid();
        using var rig = new Rig(Open);
        await rig.Rearm(third, now.AddMinutes(1));
        Assert.Equal<string>(["/every 1h report"], rig.Armed);
        rig.Schedules.Post(new("sess", third, 1, false, "report", 3_600_000, true, now.AddMinutes(1)));
        await rig.Settle();
        using var after = Open();
        Assert.Equal((third, 1L), after.Schedules("sess") is [var only] ? (only.Epoch, only.RuntimeId) : default);
    }

    [Fact]
    public async Task An_overdue_schedule_fires_once_then_a_recurring_one_is_made_again_and_a_one_off_ends()
    {
        using (var s = Open())
        {
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "report", 3_600_000, true, now.AddHours(-3)));
            Assert.Null(s.RecordSchedule("sess", epoch, 2, "once", 60_000, false, now.AddHours(-3)));
        }
        var next = Guid.NewGuid();
        using (var rig = new Rig(Open))
        {
            await rig.Rearm(next, now);
            Assert.Equal<string>(["report", "/every 1h report", "once"], rig.Armed);
        }
        using var after = Open();
        Assert.Equal((epoch, (DateTimeOffset?)now), after.Schedules("sess") is [var only] ? (only.Epoch, only.LastFiredAt) : default);
        // Killed before its created notice: the stamp holds, so the next load re-makes it without a second catch-up.
        using var again = new Rig(Open);
        await again.Rearm(Guid.NewGuid(), now.AddMinutes(1));
        Assert.Equal<string>(["/every 1h report"], again.Armed);
    }

    [Fact]
    public async Task A_users_schedule_of_another_shape_does_not_take_a_rearmed_rows_place()
    {
        using (var s = Open()) { Assert.Null(s.RecordSchedule("sess", epoch, 1, "report", 3_600_000, true, now.AddMinutes(-30))); }
        var next = Guid.NewGuid();
        using var rig = new Rig(Open);
        await rig.Rearm(next, now);
        rig.Schedules.Post(new("sess", next, 7, false, "report", 1_800_000, true, now)); // the user's /every 30m report, first
        rig.Schedules.Post(new("sess", next, 8, false, "report", 1_800_000, false, now)); // and an /after 30m report
        rig.Schedules.Post(new("sess", next, 9, false, "report", 3_600_000, true, now));
        await rig.Settle();
        using var after = Open();
        // The re-made one (9) moved the row, keeping its created time; the user's two are rows of their own.
        Assert.Equal<string>(["9 3600000 True", "7 1800000 False", "8 1800000 False"],
            after.Schedules("sess").Select(r => $"{r.RuntimeId} {r.IntervalMs} {r.CreatedAt == now.AddMinutes(-30)}"));
        Assert.All(after.Schedules("sess"), r => Assert.Equal(next, r.Epoch));
    }

    [Fact]
    public async Task A_refused_arm_is_said_and_stops_the_rest()
    {
        using (var s = Open())
        {
            Assert.Null(s.RecordSchedule("sess", epoch, 1, "a", 3_600_000, true, now));
            Assert.Null(s.RecordSchedule("sess", epoch, 2, "b", 3_600_000, true, now));
        }
        using var rig = new Rig(Open) { Refuse = "acp:transport-closed" };
        var next = Guid.NewGuid();
        await rig.Rearm(next, now);
        Assert.Equal<string>(["keeper: schedules were not re-armed (acp:transport-closed)"], rig.Log);
        // Nothing unarmed is expected: the user's own schedule of the same shape is a row of its own.
        rig.Schedules.Post(new("sess", next, 5, false, "a", 3_600_000, true, now.AddMinutes(1)));
        await rig.Settle();
        using var after = Open();
        Assert.Equal<string>([$"1 {epoch}", $"2 {epoch}", $"5 {next}"], after.Schedules("sess").Select(r => $"{r.RuntimeId} {r.Epoch}"));
    }

    [Theory]
    [InlineData(1L, "1m"), InlineData(60_000L, "1m"), InlineData(60_001L, "2m"), InlineData(3_600_000L, "1h"), InlineData(5_400_000L, "90m"), InlineData(7_200_000L, "2h")]
    public void A_span_is_whole_minutes_rounded_up_or_hours(long ms, string span) => Assert.Equal(span, KeeperSchedules.Span(ms));

    [Fact]
    public void Ending_the_keepers_ownership_forgets_its_schedules()
    {
        using var s = Open();
        Assert.Null(s.SetOwner("sess", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Null(s.RecordSchedule("sess", epoch, 1, "a", 60_000, true, now));
        Assert.Null(s.RecordSchedule("other", epoch, 1, "b", 60_000, true, now));
        Assert.Null(s.SetOwner("sess", InputOwner.Inbox, InputOwner.Legacy));
        Assert.Empty(s.Schedules("sess"));
        Assert.Single(s.Schedules("other"));
    }
}
