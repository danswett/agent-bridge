using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Xunit;

// #4468: what installs unasked goes at any time by default (owner, Dec 13 10:27 PT: no 02:00-05:00 window); a person may
// choose the update window in Settings, 02:00-05:00 Pacific Time as offered, read in that zone at the given instant so
// daylight saving moves it with the clock.
public sealed class InstallWindowTests
{
    static readonly InstallWindow Default = InstallWindow.Of(new AppPreferences());
    static readonly InstallWindow Chosen = InstallWindow.Of(new AppPreferences { InstallWindowStart = "02:00", InstallWindowEnd = "05:00" });

    static DateTimeOffset Utc(string at) => DateTimeOffset.Parse(at + "Z", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    // A standard-time day (PST, UTC-8): 02:00-05:00 is 10:00-13:00 UTC, the start in and the end out.
    [InlineData("2026-11-24T09:59:59", false)]
    [InlineData("2026-11-24T10:00:00", true)]
    [InlineData("2026-11-24T12:59:59", true)]
    [InlineData("2026-11-24T13:00:00", false)]
    // A summer day (PDT, UTC-7): the same hours an hour earlier in UTC.
    [InlineData("2026-07-01T08:59:59", false)]
    [InlineData("2026-07-01T09:00:00", true)]
    [InlineData("2026-07-01T11:59:59", true)]
    [InlineData("2026-07-01T12:00:00", false)]
    // Spring forward, 2026-03-08: 02:00 PST becomes 03:00 PDT at 10:00 UTC, so 02:xx never happens and the window
    // opens at 03:00 PDT; it still ends at 05:00 PDT.
    [InlineData("2026-03-08T09:30:00", false)]
    [InlineData("2026-03-08T10:00:00", true)]
    [InlineData("2026-03-08T11:59:59", true)]
    [InlineData("2026-03-08T12:00:00", false)]
    // Fall back, 2026-11-01: 01:00-02:00 happens twice (PDT, then PST from 09:00 UTC); neither is in the window, which
    // opens at 02:00 PST.
    [InlineData("2026-11-01T08:30:00", false)]
    [InlineData("2026-11-01T09:30:00", false)]
    [InlineData("2026-11-01T10:00:00", true)]
    [InlineData("2026-11-01T12:59:59", true)]
    [InlineData("2026-11-01T13:00:00", false)]
    public void The_chosen_window_is_02_to_05_Pacific_Time_including_daylight_saving_days(string utc, bool open) =>
        Assert.Equal(open, Chosen.IsOpen(Utc(utc)));

    [Fact]
    public void The_chosen_window_says_its_hours_and_zone() => Assert.Equal("02:00-05:00 Pacific Time", Chosen.Label);

    [Theory]
    [InlineData("2026-11-24T00:00:00")]
    [InlineData("2026-11-24T11:00:00")]
    [InlineData("2026-11-24T20:00:00")]
    [InlineData("2026-03-08T10:30:00")]
    public void The_default_is_any_time(string utc)
    {
        Assert.True(Default.IsOpen(Utc(utc)));
        Assert.True(Default.AllDay);
        Assert.Equal("any time", Default.Label);
    }

    [Theory]
    [InlineData("2:00", "05:00", "America/Los_Angeles")]
    [InlineData("02:00", "25:00", "America/Los_Angeles")]
    [InlineData("02:00", "05:00", "Nowhere/Never")]
    public void A_chosen_value_that_cannot_be_read_is_the_offered_window_never_open_at_any_hour(string start, string end, string zone)
    {
        var window = InstallWindow.Of(new AppPreferences { InstallWindowStart = start, InstallWindowEnd = end, InstallWindowZone = zone });
        Assert.Equal(Chosen.IsOpen(Utc("2026-11-24T11:00:00")), window.IsOpen(Utc("2026-11-24T11:00:00")));
        Assert.False(window.IsOpen(Utc("2026-11-24T20:00:00")));
    }

    static double HoursOpen(InstallWindow window) =>
        Enumerable.Range(0, 24 * 60).Count(m => window.IsOpen(Utc("2026-11-24T00:00:00").AddMinutes(m))) / 60.0;

    // #4509's review (P1): one time unset or unreadable is the WHOLE offered window pair. Falling back per time could make the start
    // equal the end, which is all day: the reader's probes, in hours open a day.
    [Theory]
    [InlineData("05:00", null)]
    [InlineData("05:00", "25:00")]
    [InlineData("garbage", "02:00")]
    [InlineData(null, "02:00")]
    [InlineData("02:00", null)]
    public void A_half_set_or_unreadable_window_is_the_whole_default_never_open_all_day(string? start, string? end)
    {
        var window = InstallWindow.Of(new AppPreferences { InstallWindowStart = start, InstallWindowEnd = end });

        Assert.Equal(3, HoursOpen(window));
        Assert.Equal("02:00-05:00 Pacific Time", window.Label);
    }

    // Both times set and readable are used as they are: a window over midnight, and the same start and end, all day.
    [Theory]
    [InlineData("05:00", "02:00", 21)]
    [InlineData("00:00", "00:00", 24)]
    public void Both_times_set_and_readable_are_used_as_they_are(string start, string end, double hours) =>
        Assert.Equal(hours, HoursOpen(InstallWindow.Of(new AppPreferences { InstallWindowStart = start, InstallWindowEnd = end })));
    // #4509's review (P3): a machine that knows no time zone for the window gets it closed, saying why, never a throw
    // from AutoUpdater's state.
    [Fact]
    public void With_no_time_zone_known_a_chosen_window_is_closed_and_says_why_but_any_time_still_installs()
    {
        var window = InstallWindow.Of(new AppPreferences { InstallWindowStart = "02:00", InstallWindowEnd = "05:00" }, _ => null);

        Assert.Equal(0, HoursOpen(window));
        Assert.Equal("02:00-05:00 Pacific Time, closed: no time zone for it is known on this machine", window.Label);
        Assert.Equal(24, HoursOpen(InstallWindow.Of(new AppPreferences(), _ => null)));
    }
    [Fact]
    public void The_same_start_and_end_is_all_day()
    {
        var allDay = InstallWindow.Of(new AppPreferences { InstallWindowStart = "00:00", InstallWindowEnd = "00:00" });
        Assert.All(new[] { "2026-11-24T00:00:00", "2026-11-24T07:59:59", "2026-11-24T20:00:00" }, at => Assert.True(allDay.IsOpen(Utc(at))));
    }

    // #4468 slice 2: a hold is the person's "nothing unasked", at every hour, whatever window is also set.
    [Theory]
    [InlineData("2026-11-24T11:00:00")]
    [InlineData("2026-11-24T20:00:00")]
    public void A_hold_is_never_open_even_inside_the_window_or_set_all_day(string utc)
    {
        Assert.False(InstallWindow.Of(new AppPreferences { InstallHold = true }).IsOpen(Utc(utc)));
        Assert.False(InstallWindow.Of(new AppPreferences { InstallHold = true, InstallWindowStart = "00:00", InstallWindowEnd = "00:00" }).IsOpen(Utc(utc)));
    }

    [Fact]
    public void A_hold_and_all_day_say_so_and_the_default_is_all_day()
    {
        var held = InstallWindow.Of(new AppPreferences { InstallHold = true });
        Assert.True(held.Held);
        Assert.Equal("held", held.Label);
        Assert.False(held.AllDay);
        Assert.True(InstallWindow.Of(new AppPreferences { InstallWindowStart = "00:00", InstallWindowEnd = "00:00" }).AllDay);
        Assert.True(Default.AllDay);
        Assert.False(Default.Held);
        Assert.False(Chosen.AllDay);
        Assert.Equal("Pacific Time", Chosen.ZoneLabel);
    }

    [Theory]
    [InlineData("2026-11-24T23:30:00", true)]
    [InlineData("2026-11-25T00:30:00", true)]
    [InlineData("2026-11-25T01:00:00", false)]
    [InlineData("2026-11-24T22:59:59", false)]
    public void A_window_over_midnight_is_open_on_both_sides_of_it(string utc, bool open)
    {
        var night = InstallWindow.Of(new AppPreferences { InstallWindowStart = "23:00", InstallWindowEnd = "01:00", InstallWindowZone = "UTC" });
        Assert.Equal(open, night.IsOpen(Utc(utc)));
    }

    // #8409 (D2 "at once, everywhere"; Eng R7b): a saved Restart to update or hold reads as At once, once, and the
    // window hours a person set are kept for Daily window. A window chosen without either stays the window.
    [Theory]
    [InlineData(UpdateWhenReady.RestartToUpdate, false)]
    [InlineData(UpdateWhenReady.RestartToUpdate, true)]
    [InlineData(UpdateWhenReady.InstallBetweenTurns, true)]
    [InlineData(null, true)]
    public void A_saved_Restart_to_update_or_hold_reads_as_At_once_and_keeps_the_hours(UpdateWhenReady? when, bool hold)
    {
        var migrated = UpdateWhenMigration.Apply(new AppPreferences { WhenUpdateReady = when, InstallHold = hold, InstallWindowStart = "01:30", InstallWindowEnd = "04:00" }, savedRestartToUpdate: true);

        Assert.Equal((UpdateWhenReady.InstallBetweenTurns, false, true), (migrated.WhenReady, migrated.InstallHold, migrated.UpdateWhenMigrated));
        // Unset while At once, so an older app slot reading the same preferences installs at any hour too.
        Assert.Equal(((string?)null, (string?)null, "01:30", "04:00"), (migrated.InstallWindowStart, migrated.InstallWindowEnd, migrated.InstallWindowKeptStart, migrated.InstallWindowKeptEnd));
        Assert.True(InstallWindow.Of(migrated).AllDay);
    }

    [Fact]
    public void A_window_chosen_without_a_hold_stays_the_window_and_the_migration_runs_once()
    {
        var window = UpdateWhenMigration.Apply(new AppPreferences { InstallWindowStart = "02:00", InstallWindowEnd = "05:00" }, savedRestartToUpdate: false);
        Assert.Equal(("02:00", "05:00", true), (window.InstallWindowStart, window.InstallWindowEnd, window.UpdateWhenMigrated));
        Assert.False(InstallWindow.Of(window).AllDay);

        // Whatever is set after the migration (the supervisor's own hold, say) is not migrated again.
        var later = window with { InstallHold = true, WhenUpdateReady = UpdateWhenReady.RestartToUpdate };
        Assert.Same(later, UpdateWhenMigration.Apply(later, savedRestartToUpdate: true));
    }

    [Fact]
    public void Preferences_read_from_disk_are_migrated()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8409-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate","installHold":true}""");
            Assert.Equal((UpdateWhenReady.InstallBetweenTurns, false, true), (AppPreferences.Load(file) is var p ? (p.WhenReady, p.InstallHold, p.UpdateWhenMigrated) : default));
        }
        finally { File.Delete(file); }
    }

    // #8782 Q2: an ordinary start that finds nothing to migrate still saves the marker, so a hold set in the file before
    // the next start (the supervisor's own) is kept by it rather than migrated to At once.
    [Fact]
    public void A_hold_set_after_a_start_that_migrated_nothing_is_kept_by_the_next_start()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, "{\"setUp\":true,\"installWindowStart\":\"02:00\",\"installWindowEnd\":\"05:00\"}");
            Assert.False(AppPreferences.Load(file).InstallHold);

            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            json["installHold"] = true;
            File.WriteAllText(file, json.ToJsonString());

            Assert.True(AppPreferences.Load(file).InstallHold);
        }
        finally { File.Delete(file); }
    }

    // #8782 review: a migration that cannot be saved is not in effect, so the hold the file still holds keeps holding,
    // and the next start tries again.
    [WindowsFact("File.Replace sharing semantics are Windows-only")]
    public void A_migration_that_cannot_be_saved_leaves_the_preferences_as_read_and_the_next_load_retries()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate","installHold":true}""");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var held = AppPreferences.Load(file);
                Assert.Equal((UpdateWhenReady.RestartToUpdate, true, false), (held.WhenReady, held.InstallHold, held.UpdateWhenMigrated));
            }
            var migrated = AppPreferences.Load(file);
            Assert.Equal((UpdateWhenReady.InstallBetweenTurns, false, true), (migrated.WhenReady, migrated.InstallHold, migrated.UpdateWhenMigrated));
        }
        finally { File.Delete(file); }
    }

    // #8782 review: only a saved restartToUpdate is the legacy choice. A value this version does not know reads as Restart
    // to update ([UnknownAs]) and still waits for the person's press, before and after the migration.
    // The marker is written into the file as read, changing only what the migration changed, so a later version that knows
    // the unknown value (or a field this one has no property for) still finds it.
    [Theory]
    [InlineData("restartToUpdate", UpdateWhenReady.InstallBetweenTurns, null)]
    [InlineData("someLaterMode", UpdateWhenReady.RestartToUpdate, "someLaterMode")]
    public void Only_an_explicit_Restart_to_update_is_migrated_never_a_value_this_version_does_not_know(string saved, UpdateWhenReady reads, string? onDisk)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, $$"""{"whenUpdateReady":"{{saved}}","laterField":7}""");
            Assert.Equal((reads, true), (AppPreferences.Load(file) is var p ? (p.WhenReady, p.UpdateWhenMigrated) : default));
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal((onDisk, 7, true), ((string?)raw["whenUpdateReady"], (int)raw["laterField"]!, (bool)raw["updateWhenMigrated"]!));
            Assert.Equal(reads, AppPreferences.Load(file).WhenReady);
        }
        finally { File.Delete(file); }
    }

    // A bare file name is the current directory's, as it was before the first load saved anything.
    [Fact]
    public void Preferences_named_without_a_directory_are_migrated_in_the_current_one()
    {
        var name = $"ab-8782-{Guid.NewGuid():N}.json";
        try
        {
            File.WriteAllText(Path.GetFullPath(name), """{"whenUpdateReady":"restartToUpdate"}""");
            Assert.Equal((UpdateWhenReady.InstallBetweenTurns, true), (AppPreferences.Load(name) is var p ? (p.WhenReady, p.UpdateWhenMigrated) : default));
            Assert.Contains("updateWhenMigrated", File.ReadAllText(Path.GetFullPath(name)));
        }
        finally { File.Delete(Path.GetFullPath(name)); }
    }

    // Another app session's save between this read and the migration's write is not overwritten: the file is read again
    // and that is what is migrated.
    [Fact]
    public void A_save_by_another_session_after_the_read_is_migrated_not_overwritten()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        var raced = 0;
        void Other(string path)
        {
            if (path == file && Interlocked.Exchange(ref raced, 1) == 0) { File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate","autoUpdate":false}"""); }
        }
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate"}""");
            AppPreferences.BeforeMigrationSave += Other;
            var p = AppPreferences.Load(file);
            Assert.Equal((false, UpdateWhenReady.InstallBetweenTurns, true), (p.AutoUpdate, p.WhenReady, p.UpdateWhenMigrated));
            Assert.Equal((false, true), (AppPreferences.Load(file) is var again ? (again.AutoUpdate, again.UpdateWhenMigrated) : default));
        }
        finally { AppPreferences.BeforeMigrationSave -= Other; File.Delete(file); }
    }

    // #8782 review: after a migration that could not be saved, a save of any other setting saves the marker with it, so a
    // hold the supervisor sets before the next start is kept by it rather than migrated away.
    [WindowsFact("File.Replace sharing semantics are Windows-only")]
    public void Any_save_after_a_migration_that_could_not_be_saved_finishes_it()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate","installHold":true}""");
            AppPreferences held;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) { held = AppPreferences.Load(file); }
            Assert.False(held.UpdateWhenMigrated);

            (held with { Toasts = !held.Toasts }).Save(file);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal((true, false), ((bool)raw["updateWhenMigrated"]!, raw["installHold"] is { } h && (bool)h));

            raw["installHold"] = true;
            File.WriteAllText(file, raw.ToJsonString());
            Assert.True(AppPreferences.Load(file).InstallHold);
        }
        finally { File.Delete(file); }
    }

    // #8782 review: a save that finishes a migration the load could not save writes into the file as it is, so a value this
    // version does not know (a later whenUpdateReady, a field it has no property for) is kept, as the load's own write keeps it.
    [WindowsFact("File.Replace sharing semantics are Windows-only")]
    public void A_save_that_finishes_a_migration_keeps_what_this_version_does_not_know()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"someLaterMode","installHold":true,"laterField":7}""");
            AppPreferences held;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) { held = AppPreferences.Load(file); }
            Assert.False(held.UpdateWhenMigrated);

            (held with { Toasts = false }).Save(file);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal(("someLaterMode", 7, true, false), ((string?)raw["whenUpdateReady"], (int)raw["laterField"]!, (bool)raw["updateWhenMigrated"]!, (bool)raw["toasts"]!));
            Assert.False(raw["installHold"] is { } h && (bool)h);
        }
        finally { File.Delete(file); }
    }

    // #8782 review: a save writes what changed since the preferences it started from, so a setting another app session saved
    // meanwhile, which this one did not change, is kept rather than written over with what this one read before.
    [Fact]
    public void A_save_keeps_a_setting_another_session_saved_since_this_one_read()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            var mine = AppPreferences.Load(file);
            (AppPreferences.Load(file) with { AutoUpdate = false }).Save(file, AppPreferences.Load(file));

            (mine with { Toasts = false }).Save(file, mine);
            var after = AppPreferences.Load(file);
            Assert.Equal((false, false, true), (after.AutoUpdate, after.Toasts, after.UpdateWhenMigrated));
        }
        finally { File.Delete(file); }
    }

    // #8782 review: a migration the load could not save is published only once a save has written it, so while the file
    // cannot be written the hold it holds keeps holding; the edit that failed to save still applies, and the next save writes it.
    [WindowsFact("File.Replace sharing semantics are Windows-only")]
    public void A_migration_is_published_only_once_a_save_has_written_it()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"whenUpdateReady":"restartToUpdate","installHold":true}""");
            var log = new List<string>();
            PreferencesFile store;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                store = new PreferencesFile(file, AppPreferences.Load(file));
                store.SaveOrKeep(store.Current with { Toasts = false }, log.Add);
            }
            Assert.Equal((true, false, false), (store.Current.InstallHold, store.Current.UpdateWhenMigrated, store.Current.Toasts));
            Assert.Single(log);

            store.SaveOrKeep(store.Current with { FinishedToasts = false }, log.Add);
            Assert.Equal((false, true), (store.Current.InstallHold, store.Current.UpdateWhenMigrated));
            var after = AppPreferences.Load(file);
            Assert.Equal((false, false, false, true), (after.InstallHold, after.Toasts, after.FinishedToasts, after.UpdateWhenMigrated));
            Assert.Single(log);
        }
        finally { File.Delete(file); }
    }

    // #8782 review: a first start, with no file yet, saves the marker alone, so a hold set before the next start is kept.
    [Fact]
    public void A_start_with_no_preferences_file_saves_the_marker_alone()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(AppPreferences.Load(file).UpdateWhenMigrated);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal(new[] { "updateWhenMigrated" }, raw.Select(p => p.Key));

            File.WriteAllText(file, """{"updateWhenMigrated":true,"installHold":true}""");
            Assert.True(AppPreferences.Load(file).InstallHold);
        }
        finally { File.Delete(file); }
    }

    // #8782 review: the marker a first start saves before anything else still reads as a first run, so a first start that
    // stopped before saving its guide opens Get started next time. Anything more in the file is an existing install.
    [Fact]
    public void A_file_holding_only_the_marker_is_still_a_first_run()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            AppPreferences.Load(file);
            Assert.True(AppPreferences.IsFirstRun(file));

            File.WriteAllText(file, """{"updateWhenMigrated":true,"toasts":false}""");
            Assert.False(AppPreferences.IsFirstRun(file));
            File.WriteAllText(file, """{"updateWhenMigrated":false}""");
            Assert.False(AppPreferences.IsFirstRun(file));
        }
        finally { File.Delete(file); }
    }

    // #8782 review: an ordinary save waits while another app session holds the file for its migration's read, comparison
    // and write.
    [Fact]
    public void A_save_waits_while_another_session_holds_the_preferences()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-8782-{Guid.NewGuid():N}.json");
        try
        {
            Thread saving;
            using (AppPreferences.Exclusive(file))
            {
                saving = new Thread(() => new AppPreferences { Toasts = false }.Save(file));
                saving.Start();
                Assert.False(saving.Join(TimeSpan.FromMilliseconds(500)));
                Assert.False(File.Exists(file));
            }
            Assert.True(saving.Join(TimeSpan.FromSeconds(30)));
            Assert.False(AppPreferences.Load(file).Toasts);
        }
        finally { File.Delete(file); }
    }
}