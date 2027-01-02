namespace AgentBridge.App.Core;

// #8409 (D2 "at once, everywhere"; Eng R7b): Settings offers two choices, At once and Daily window. A saved Restart to
// update or hold becomes At once, once, and hours a person set are kept (InstallWindowKeptStart and End, the hours
// themselves unset) for Daily window. A window chosen without either stays the window. Pure and idempotent, so the
// supervisor (#8401) can run it on its own file. Only a saved restartToUpdate is the legacy choice: a value this version
// does not know also reads as RestartToUpdate ([UnknownAs]) and keeps waiting for a press, so the caller that read the
// file says which it was (#8782 review).
public static class UpdateWhenMigration
{
    public static AppPreferences Apply(AppPreferences p, bool savedRestartToUpdate)
    {
        if (p.UpdateWhenMigrated) { return p; }
        var restart = savedRestartToUpdate && p.WhenUpdateReady == UpdateWhenReady.RestartToUpdate;
        var keep = (restart || p.InstallHold) && (p.InstallWindowStart is not null || p.InstallWindowEnd is not null);
        return p with
        {
            UpdateWhenMigrated = true,
            WhenUpdateReady = restart ? null : p.WhenUpdateReady,
            InstallHold = false,
            InstallWindowStart = keep ? null : p.InstallWindowStart,
            InstallWindowEnd = keep ? null : p.InstallWindowEnd,
            InstallWindowKeptStart = keep ? p.InstallWindowStart : p.InstallWindowKeptStart,
            InstallWindowKeptEnd = keep ? p.InstallWindowEnd : p.InstallWindowKeptEnd,
        };
    }
}