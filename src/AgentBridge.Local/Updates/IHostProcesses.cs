namespace AgentBridge.Local.Updates;

// What HostSwitcher needs of the machine (#8403). The real adapters are a later slice; the tests use a fake.
// Only the two calls that talk to a host may throw or never return, and the switcher bounds both. The others never
// throw, and all but Pin (which reads the folder) answer at once: a process is always named by pid AND exact start
// time, never by name, so a pid Windows has handed to another program is not that host (the kill-by-name of an
// unreadable same-named process is audit row 45).
public interface IHostProcesses
{
    // Asks the host to stop taking work, write down what was in flight and leave. An ask, and nothing more: the host
    // may answer yes, answer no, not answer, or fail. None of that changes when it is ended.
    Task AskHandOver(HostSeen host, CancellationToken ct);

    // Whether that exact process still runs. One that cannot be looked at counts as running.
    bool Alive(int pid, long started);

    // Ends that exact process. True only once it is provably gone (it was ended, or was already gone).
    bool End(int pid, long started);

    // Checks the version's folder as a launch does and holds its files unchanged until the lease is disposed; null when it
    // does not pass. HostSwitcher takes the new version's before the old host is asked to leave: the check reads every
    // payload file, and made in Start it ran while no host served, outside the proof's 20 s (#10811; #8397 R6, verify
    // before switching). Only the rollback after a failed proof still pins the previous version while no host serves.
    IDisposable? Pin(VersionRef version);

    // Starts the profile's host from the version's folder, held by its Pin; null when it could not be started. The lease is
    // Start's from then: kept for the started host's life, and let go at once when no host is started.
    HostSeen? Start(string profile, VersionRef version, IDisposable pinned);

    // What the host says of itself now; null while it has said nothing yet.
    Task<Proof?> ReadProof(HostSeen host, CancellationToken ct);
}

// A started host's own report. Serving is only what the host itself controls: its pipe answers, its stores are open
// and it has taken its sessions back. The relay is reported and never required: a machine with no network must still
// update, and a proof that needed the relay would send every offline machine back to the previous version for ever
// (#7279 required it). Unresolved names the sessions it could not take back; they are said, not failed on.
public sealed record Proof(bool PipeAnswered, bool StoresOpen, bool Reattached, bool RelayConnected, IReadOnlyList<string> Unresolved)
{
    public bool Serving => PipeAnswered && StoresOpen && Reattached;

    public string Missing => string.Join(", ", new[] { PipeAnswered ? null : "its pipe does not answer", StoresOpen ? null : "its stores are not open",
        Reattached ? null : "its sessions are not re-attached" }.OfType<string>());
}
