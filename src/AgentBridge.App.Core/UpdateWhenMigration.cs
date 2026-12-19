namespace AgentBridge.App.Core;

// #8409 (D2 "at once, everywhere"; Eng R7b): Settings offers two choices, At once and Daily window. A saved Restart to
// update or hold becomes At once, once, and hours a person set are kept (InstallWindowOff) for Daily window. A window
// chosen without either stays the window. Pure and idempotent, so the supervisor (#8401) can run it on its own file.
public static class UpdateWhenMigration
{
    public static AppPreferences Apply(AppPreferences p)
    {
        if (p.UpdateWhenMigrated) { return p; }
        var atOnce = p.WhenUpdateReady == UpdateWhenReady.RestartToUpdate || p.InstallHold;
        return p with
        {
            UpdateWhenMigrated = true,
            WhenUpdateReady = atOnce ? null : p.WhenUpdateReady,
            InstallHold = false,
            InstallWindowOff = p.InstallWindowOff || (atOnce && (p.InstallWindowStart is not null || p.InstallWindowEnd is not null)),
        };
    }
}