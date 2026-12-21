namespace AgentBridge.Host.Delivery.Windows;

// When the worker tries AttachConsole again, and for how long. Only the policy: the attempt and
// the wait are the caller's, so it is tested with no console (the worker compiles this file in).
//
// #6168: a worker that detaches from a console (FreeConsole) and attaches to the same one again
// at once is sometimes refused with ERROR_INVALID_FUNCTION (1), before the detach has settled. A
// plan that leaves no pause between two sends failed so in about 17% of CI runs, on x64 and
// ARM64 alike; a long reply typed in chunks re-attaches some 45 times, 40 ms apart. Nothing
// about the session is wrong, so the same attach is tried again a little later.
//
// Only error 1 is tried again. 5 (the session is elevated), 6 and 87 (no console, or no such
// process) and every other code say something that waiting does not change, and are returned at
// once. When the wait runs out the last error, still 1, is returned as it always was.
internal sealed class ConsoleAttachRetry
{
    public const int RetryableError = 1; // ERROR_INVALID_FUNCTION
    public const int StepMs = 20;
    // The most one attach waits, as the sum of its steps (a sleep may run a timer tick long).
    public const int AttachBoundMs = 500;
    // The most one worker process waits over all its attaches. The host gives a worker its plan's
    // own pauses and 15 s more (WorkerInjector.RunAsync), and a plan of many sends must not use
    // that up 500 ms at a time.
    public const int ProcessBoundMs = 5000;

    int waited;

    // attempt: null once attached, else the Win32 error; it is called again after each wait, so
    // it must itself do whatever precedes an attach (the worker's FreeConsole).
    // Returns null once attached, else the error of the last attempt.
    public int? Attach(Func<int?> attempt, Action<int> pause, out int retries)
    {
        retries = 0;
        for (var here = 0; ; here += StepMs)
        {
            var error = attempt();
            if (error != RetryableError || here + StepMs > AttachBoundMs || waited + StepMs > ProcessBoundMs) { return error; }
            pause(StepMs);
            waited += StepMs;
            retries++;
        }
    }
}
