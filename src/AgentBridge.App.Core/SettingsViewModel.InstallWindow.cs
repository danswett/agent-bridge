using System.Globalization;

namespace AgentBridge.App.Core;

// When this machine installs by itself (#4468; #8409 D2 "at once, everywhere"): At once (the default) or Daily window,
// 02:00-05:00 Pacific Time as offered, per machine and profile, kept in the app's preferences for AutoUpdater to read at
// its next look (InstallWindow.Of). A person's own Restart to update is never limited by either. A hold is no longer
// offered; one set by other means (the supervisor) is still honoured and said.
public sealed partial class SettingsViewModel
{
    readonly TimeProvider clock;

    public const string InstallAnyTimeNote = "Installs by itself at any hour. Restart to update is never limited.";
    public const string InstallHeldNote = "Nothing installs by itself. Restart to update still works.";
    public const string InstallHeldWaiting = "An update is ready; automatic installation is on hold. Choose Restart to update to install now.";
    // Restart to update set by other means after the migration (#8782 review): it overrides either schedule, which is kept.
    public const string InstallManualNote = "Restart to update is set for this machine: nothing installs by itself until you choose it. The schedule above is kept for when that is lifted.";

    // 0 At once, 1 Daily window: the order Settings lists them in, picked by the schedule alone. A hold set by other means
    // (the supervisor) is kept through a change of schedule and said in the note.
    public int InstallWhenIndex
    {
        get => Schedule(Settled()).AllDay ? 0 : 1;
        set
        {
            if (value is < 0 or > 1 || value == InstallWhenIndex) { return; }
            var p = Settled();
            var kept = p with { InstallWindowStart = p.InstallWindowKeptStart, InstallWindowEnd = p.InstallWindowKeptEnd, InstallWindowKeptStart = null, InstallWindowKeptEnd = null };
            Save(value == 0
                // At once: the hours are unset, so every app version reads it as any hour; they are kept for Daily window.
                ? p with { InstallWindowStart = null, InstallWindowEnd = null, InstallWindowKeptStart = p.InstallWindowStart, InstallWindowKeptEnd = p.InstallWindowEnd }
                // Daily window: the hours a person set and kept through At once; from none, the offered default hours.
                : Schedule(kept).AllDay
                    ? kept with { InstallWindowStart = InstallWindow.DefaultStart.ToString("HH:mm"), InstallWindowEnd = InstallWindow.DefaultEnd.ToString("HH:mm") }
                    : kept);
        }
    }

    // The hours as chosen, whatever a hold says of them.
    static InstallWindow Schedule(AppPreferences p) => InstallWindow.Of(p with { InstallHold = false });

    // The schedule as migrated (#8409): preferences whose migration AppPreferences.Load could not save are shown and edited
    // as migrated, so an edit saves the migration with it and the next start does not move the chosen hours aside for At
    // once (#8782 review). What the file holds meanwhile still applies, and the notes say it.
    AppPreferences Settled() => prefs() is var p && !p.UpdateWhenMigrated ? UpdateWhenMigration.Apply(p, p.SavedRestartToUpdate) : prefs();

    public bool InstallWindowEditable => InstallWhenIndex == 1;

    public TimeSpan InstallWindowStartTime { get => Schedule(Settled()).Start.ToTimeSpan(); set => SetInstallTime(value, start: true); }
    public TimeSpan InstallWindowEndTime { get => Schedule(Settled()).End.ToTimeSpan(); set => SetInstallTime(value, start: false); }

    // A start the same as the end would be all day, which is its own choice, so it is refused; the picker is told to show
    // what is kept. So is anything that is not a time of day.
    void SetInstallTime(TimeSpan value, bool start)
    {
        var window = Schedule(Settled());
        // Loading or refreshing a picker is not an edit, including saved equal endpoints (#4867).
        if (value == (start ? window.Start : window.End).ToTimeSpan() || window.AllDay) { return; }
        var other = start ? window.End : window.Start;
        if (value >= TimeSpan.Zero && value < TimeSpan.FromDays(1) && new TimeOnly(value.Hours, value.Minutes) is var chosen && chosen != other)
        {
            if (chosen != (start ? window.Start : window.End)) { SaveInstallHours(start ? chosen : other, start ? other : chosen); }
            return;
        }
        Raise(start ? nameof(InstallWindowStartTime) : nameof(InstallWindowEndTime));
    }

    void SaveInstallHours(TimeOnly start, TimeOnly end) =>
        Save(Settled() with { InstallWindowStart = Hhmm(start), InstallWindowEnd = Hhmm(end) });

    static string Hhmm(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    // What the choice does, in one sentence (ui.md §8).
    public string InstallWhenNote
    {
        get
        {
            var w = InstallWindow.Of(prefs());
            if (prefs().WhenReady == UpdateWhenReady.RestartToUpdate) { return InstallManualNote; }
            if (w.Held) { return InstallHeldNote; }
            return w.AllDay ? InstallAnyTimeNote : $"Installs by itself only from {w.Start:HH\\:mm} to {w.End:HH\\:mm} {w.ZoneLabel}. Restart to update is never limited.";
        }
    }

    // Said where a person looks: a release downloaded that the window or the hold keeps waiting, and when it goes. Only
    // for what installs by itself (Install between turns, with downloads on); a press needs no window.
    public string InstallWaitNote
    {
        get
        {
            var p = prefs();
            if (!p.AutoUpdate || p.WhenReady != UpdateWhenReady.InstallBetweenTurns || updater.InstalledVersion is null || updater.Ready is null) { return ""; }
            var w = InstallWindow.Of(p);
            if (w.Held) { return InstallHeldWaiting; }
            return w.IsOpen(clock.GetUtcNow()) ? "" : $"An update is ready; it installs at {w.Start:HH\\:mm} {w.ZoneLabel}.";
        }
    }

    public bool HasInstallWaitNote => InstallWaitNote.Length > 0;
}
