using AgentBridge.Local.Updates;

namespace AgentBridge.Host;

// #8403 (epic #8397, decision D3): the host's end of the supervisor's "hand over" (host.handover, which
// IHostProcesses.AskHandOver sends).
//
// Every other way to stop this host is a request it may refuse: host.stop while a delivery or typing outlasts the fence,
// while a typing worker's end cannot be proven (set once, never cleared), while another stop is preparing, and for an
// update also while a headless session is in a turn. The slot hand-over that came before this (#8367, #8374) went
// through those same doors, ended only the sign-in task, and then recorded "handed over once" so it was never tried
// again. A machine sat a day on one release behind one turn.
//
// So this asks nothing. It consults no fence, latch, turn or keeper and remembers nothing: once accepted, the host is
// gone inside LeaveWithin by its own clock, and the supervisor ends it at HostSwitcher.HandOver whatever happens here.
// All that is left to do in that time is leave cleanly: new work is shut out at once, a typed send already under way gets
// Grace to finish, then the host stops as an update's host.stop does. Nothing is written on the way out, because a host
// ended by the supervisor writes nothing.
sealed class SupervisorHandOver(Func<bool> supervisorOwns, Func<TimeSpan, Task<bool>> closeToNewWork, Action stop, Action exit, TimeProvider time, Action<string> log)
{
    // Inside the supervisor's end (HostSwitcher.HandOver), with room for the answer to cross the pipe.
    public static readonly TimeSpan LeaveWithin = HostSwitcher.HandOver - TimeSpan.FromMilliseconds(500);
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
    // Never throws, and nothing in it waits. Once accepted, the switch file is not read again (Q43): a host already leaving
    // answers so, whatever the file says now.
    public HandOverResult? Accept()
    {
        bool leavingAlready;
        lock (sync) { leavingAlready = accepted is not null; }
        try { if (!leavingAlready && !supervisorOwns()) { return null; } }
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
            // Copilot on #8507: shut with the ask, before the answer may stall on the pipe; LeaveAsync waits for the rest. Under
            // this lock so a second ask cannot close twice. The close takes PlannedStops' and the gate's locks and also runs
            // their callbacks (the lane pump's stop, a waiting restart's cancellation, a revoked lease's expiry, queued to the
            // pool); none of them calls back here.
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
            // Shut to new work from here; the wait is only for what is already typing, and is bounded twice over. False is
            // what refuses a host.stop. Here it is only said: the stop below follows either way.
            if (!await (Volatile.Read(ref closing) ?? Task.FromResult(true)).WaitAsync(Grace + Grace, time).ConfigureAwait(false))
            { Say($"handing over: a delivery or typing was still in progress after {Grace.TotalSeconds:0.#} s; leaving all the same"); }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say($"handing over: waiting for typing already under way ended in {e.GetType().Name}; leaving all the same");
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

    // The real way out, at the deadline itself, with no second wait (Copilot on #8507). Exit code 0, a plain stop: today's
    // launcher neither starts it again as a crash (HostSupervisor.IsCrash) nor as a restart, and the supervisor starts the
    // next host. On Windows TerminateProcess runs no exit handlers, which may hang; elsewhere Environment.Exit runs them,
    // and one that hangs there is left to the supervisor's end at HostSwitcher.HandOver.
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
