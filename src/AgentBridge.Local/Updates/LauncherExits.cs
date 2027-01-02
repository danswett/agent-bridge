namespace AgentBridge.Local.Updates;

// #8398: the launcher's part in the host's own record: each end of the host's process it sees (HostSupervisor.Exited),
// for the next host to read (SwitchRecord.WithExit). The mark is taken as the host ended; the file is written behind the
// launcher, so it starts the host again without waiting for it, and one write at a time in the order seen, so a later
// end never lands under an earlier one (#9221 item 3). A write lost reads as "?".
public sealed class LauncherExits(string path, TimeProvider time)
{
    readonly Lock gate = new();
    Task chain = Task.CompletedTask;

    // The host's exit when another host already serves the profile (HostSupervisor's contract): it never served, so it
    // has nothing to tell, and the file another launcher wrote is left as it is (#10805 review).
    public const int ProfileTaken = 3;

    public Task Flushed { get { lock (gate) { return chain; } } }

    public void Exited(int code, bool crash)
    {
        if (code == ProfileTaken && !crash) { return; }
        var exit = new LauncherExit(SwitchRecord.Now(time), code, crash);
        lock (gate) { chain = chain.ContinueWith(_ => SwitchRecord.WriteExit(path, exit), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
    }

    // Dark: only where update-owner.json hands this installation to the supervisor, and only for a launcher that serves a
    // profile (a shadow run shares the profile and never stopped the serving host, #9221 item 2). Null elsewhere.
    public static LauncherExits? For(string payload, string? profile, bool serves, TimeProvider time) =>
        serves && profile is not null && UpdateOwner.RootOf(payload) is { } root && UpdateOwner.Supervisor(root)
        && InstallStateFile.ProfilePath(root, "host-switch", profile, ".host") is { } path ? new(path, time) : null;
}
