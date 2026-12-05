using System.Globalization;

namespace AgentBridge.App.Core;

// The host-only recovery window and explicit update hold. Downloaded updates do not wait for hours.
public sealed partial class SettingsViewModel
{
    public const string InstallAnyTimeNote = "Host recovery can restart an idle host at any hour. Downloaded updates do not wait for this window.";
    public const string InstallHeldNote = "Nothing installs by itself. Restart to update still works.";
    public const string InstallHeldWaiting = "An update is ready; it is held until you turn the hold off or choose Restart to update.";

    // 0 the update window, 1 any time, 2 hold: the order Settings lists them in.
    public int InstallWhenIndex
    {
        get => InstallWindow.Of(prefs()) is { Held: true } ? 2 : InstallWindow.Of(prefs()).AllDay ? 1 : 0;
        set
        {
            if (value is < 0 or > 2 || value == InstallWhenIndex) { return; }
            var p = prefs();
            Save(value switch
            {
                2 => p with { InstallHold = true },
                1 => p with { InstallHold = false, InstallWindowStart = "00:00", InstallWindowEnd = "00:00" },
                // Back to the window: the hours a person set and kept through a hold stay; all day gives way to the default.
                _ => InstallWindow.Of(p with { InstallHold = false }).AllDay
                    ? p with { InstallHold = false, InstallWindowStart = null, InstallWindowEnd = null }
                    : p with { InstallHold = false },
            });
        }
    }

    public bool InstallWindowEditable => InstallWhenIndex == 0;

    public TimeSpan InstallWindowStartTime { get => InstallWindow.Of(prefs()).Start.ToTimeSpan(); set => SetInstallTime(value, start: true); }
    public TimeSpan InstallWindowEndTime { get => InstallWindow.Of(prefs()).End.ToTimeSpan(); set => SetInstallTime(value, start: false); }

    // A start the same as the end would be all day, which is its own choice, so it is refused; the picker is told to show
    // what is kept. So is anything that is not a time of day.
    void SetInstallTime(TimeSpan value, bool start)
    {
        var window = InstallWindow.Of(prefs());
        var other = start ? window.End : window.Start;
        if (value >= TimeSpan.Zero && value < TimeSpan.FromDays(1) && new TimeOnly(value.Hours, value.Minutes) is var chosen && chosen != other)
        {
            if (chosen != (start ? window.Start : window.End)) { SaveInstallHours(start ? chosen : other, start ? other : chosen); }
            return;
        }
        Raise(start ? nameof(InstallWindowStartTime) : nameof(InstallWindowEndTime));
    }

    void SaveInstallHours(TimeOnly start, TimeOnly end) =>
        Save(prefs() with { InstallWindowStart = Hhmm(start), InstallWindowEnd = Hhmm(end) });

    static string Hhmm(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    // What the choice does, in one sentence (ui.md §8).
    public string InstallWhenNote
    {
        get
        {
            var w = InstallWindow.Of(prefs());
            if (w.Held) { return InstallHeldNote; }
            return w.AllDay ? InstallAnyTimeNote : $"Host recovery can restart an idle host only from {w.Start:HH\\:mm} to {w.End:HH\\:mm} {w.ZoneLabel}. Downloaded updates do not wait for this window.";
        }
    }

    // An explicit hold is still shown beside a ready download; the recovery window never defers it.
    public string InstallWaitNote
    {
        get
        {
            var p = prefs();
            if (!p.AutoUpdate || p.WhenReady != UpdateWhenReady.InstallBetweenTurns || updater.InstalledVersion is null || updater.Ready is null) { return ""; }
            var w = InstallWindow.Of(p);
            if (w.Held) { return InstallHeldWaiting; }
            return "";
        }
    }

    public bool HasInstallWaitNote => InstallWaitNote.Length > 0;
}
