using AgentBridge.Local.Updates;

namespace AgentBridge.Host;

// #8403 (epic #8397, decision D3): the host's end of the supervisor's "hand over" (host.handover).
//
// Every other way to stop this host is a request it may refuse: host.stop while a delivery or typing outlasts the fence,
// while a typing worker's end cannot be proven (set once, never cleared), while another stop is preparing, and for an
// update also while a headless session is in a turn. The slot hand-over that came before this (#8367, #8374) went
// through those same doors, ended only the sign-in task, and then recorded "handed over once" so it was never tried
// again. A machine sat a day on one release behind one turn.
//
// So this asks nothing. It consults no fence, latch, turn or keeper and remembers nothing: once accepted, the host is
// gone inside LeaveWithin by its own clock, and the supervisor ends it at 3 s whatever happens here. All that is left to
// do in that time is leave cleanly: new deliveries are closed out at once, a typed send already under way gets Grace to
// finish, then the host stops as host.stop does. A send cut by the exit was marked before it began (the typed-send mark), so
// the next host can say so: nothing is written on the way out, because a host ended at 3 s writes nothing.
sealed class SupervisorHandOver(Func<bool> supervisorOwns, Func<TimeSpan, Task<bool>> closeToNewWork, Action stop, Action exit, TimeProvider time, Action<string> log)
{
    // Under the supervisor's 3 s (HostSwitcher.HandOver), with room for the answer to cross the pipe.
    public static readonly TimeSpan LeaveWithin = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);
    // The answer's head start on the pipe before the stop follows without it (Copilot on #8507: a stalled write must not skip the stop).
    public static readonly TimeSpan HeadStart = TimeSpan.FromMilliseconds(500);

    readonly Lock sync = new();
    long? accepted;
    ITimer? deadline, headStart;
    Task<bool>? closing;
    int leaving;

    // The switch file, read at each ask and never cached: it alone decides, at the moment of asking.
    public static bool Owns(string payload) => UpdateOwner.RootOf(payload) is { } root && UpdateOwner.Supervisor(root);

    // Null only where the installation is not the supervisor's: the caller then answers as a host without this op.
    // Never throws, and nothing in it waits.
    public HandOverResult? Accept()
    {
        try { if (!supervisorOwns()) { return null; } }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        bool first;
        TimeSpan left;
        lock (sync)
        {
            first = accepted is null;
            accepted ??= time.GetTimestamp();
            // The clock before anything else, so nothing after this line can keep the host. A second ask finds it running
            // and does not start it again: asking twice must not buy more time.
            deadline ??= time.CreateTimer(_ => exit(), null, LeaveWithin, Timeout.InfiniteTimeSpan);
            left = LeaveWithin - time.GetElapsedTime(accepted.Value);
            // Copilot on #8507: closed with the ask, before the answer may stall on the pipe; LeaveAsync waits for the rest.
            if (first)
            {
                try { closing = closeToNewWork(Grace); }
                catch (Exception e) when (e is not OutOfMemoryException) { closing = Task.FromException<bool>(e); }
                // The answer's callback normally leaves; if the write stalls, this leaves without it (LeaveAsync runs once).
                headStart = time.CreateTimer(_ => _ = LeaveAsync(), null, HeadStart, Timeout.InfiniteTimeSpan);
            }
        }
        Say(first ? $"handing over: asked to leave; out within {LeaveWithin.TotalSeconds:0.#} s whatever is in progress" : "handing over: asked again; already leaving");
        return new(true, (int)Math.Max(0, left.TotalMilliseconds));
    }

    // After the answer, or without it if it could not be sent. Never throws out: this is a stop path.
    public async Task LeaveAsync()
    {
        if (Interlocked.Exchange(ref leaving, 1) != 0) { return; }
        try
        {
            // Closed to new deliveries from here; the wait is only for those already typing, and is bounded twice over.
            // False is what refuses a host.stop. Here it is only said: the stop below follows either way.
            if (!await (Volatile.Read(ref closing) ?? Task.FromResult(true)).WaitAsync(Grace + Grace, time).ConfigureAwait(false))
            { Say($"handing over: a delivery or typing was still in progress after {Grace.TotalSeconds:0.#} s; leaving all the same"); }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say($"handing over: deliveries were not closed out ({e.GetType().Name}); leaving all the same");
        }
        try { stop(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Say($"handing over: the stop failed ({e.GetType().Name}); the host exits at its deadline"); }
    }

    // A log that cannot be written must not turn the answer into an error, or keep the host.
    void Say(string message)
    {
        try { log(message); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    // The real way out, at the deadline itself (Copilot on #8507: no exit handlers, which may hang, and no second wait).
    // Exit code 0, a stop on purpose, so today's launcher does not start this version again (HostSupervisor): the
    // supervisor starts the next host. Process.Kill would end it with -1, which the launcher reads as a crash.
    public static void ExitNow()
    {
        if (OperatingSystem.IsWindows()) { TerminateProcess(GetCurrentProcess(), 0); }
        else { Environment.Exit(0); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool TerminateProcess(nint process, uint exitCode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();
}
