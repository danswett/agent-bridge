namespace AgentBridge.App.Core;

// #8272: the handover a restart for an update makes from the app that ends to the one it starts. The ending app has let
// its lock go, so a started app that takes the lock and then hangs before it shows would leave the person with no app:
// a second start is turned away by that lock. So the two decide once, through a named one-slot semaphore made for this
// handover: the started app takes the slot just before it shows and says it is up; the ending app, with no sign of it
// in time, takes the slot itself, and the started app that reaches it later finds it gone and quits without showing.
// The recovery start the ending app then makes runs even though the stood-down app still holds the lock, and takes the
// lock as soon as it is let go. Nothing here ends a process.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class RelaunchHandoff
{
    public static string ReadyName(string profile) => $@"Local\AgentBridgeApp.{profile}.ready";
    public static string DecisionName(string profile, string id) => $@"Local\AgentBridgeApp.{profile}.handoff.{id}";

    // The id a started app is given on its command line: only what NewId makes is used in a name.
    public static bool ValidId(string? id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);

    public enum Outcome
    {
        // The started app said it is up.
        Ready,
        // The started app ended before it said so: its lock went with it.
        Exited,
        // No sign of it in time: it is told to stand down and a recovery start runs beside it.
        StoodDown,
    }

    // The ending app's side, made before the start so the started app finds the slot.
    public sealed class Waiter : IDisposable
    {
        readonly EventWaitHandle ready;
        readonly Semaphore decision;
        public string Id { get; } = Guid.NewGuid().ToString("N");

        public Waiter(string profile)
        {
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(profile));
            ready.Reset();
            decision = new Semaphore(1, 1, DecisionName(profile, Id));
        }

        // Waits for the started app's ready or its end (exited, when its process could be watched), up to proof.
        public Outcome Await(WaitHandle? exited, TimeSpan proof)
        {
            WaitHandle[] signs = exited is null ? [ready] : [ready, exited];
            var seen = WaitHandle.WaitAny(signs, proof);
            if (seen == 0) { return Outcome.Ready; }
            // Ended or slow: the slot decides. Taken here, the started app can no longer show.
            if (decision.WaitOne(0)) { return seen == 1 ? Outcome.Exited : Outcome.StoodDown; }
            // The started app took it first: it sets ready the next moment, unless it ends instead.
            seen = WaitHandle.WaitAny(signs, proof);
            return seen == 1 ? Outcome.Exited : Outcome.Ready;
        }

        public void Dispose()
        {
            decision.Dispose();
            ready.Dispose();
        }
    }

    // The started app's side, just before it shows: false when the app that started it has stood it down, and the
    // app then quits without showing. A start with no handover (or one whose starter has gone) just says it is up.
    public static bool MayShow(string profile, string? id)
    {
        if (ValidId(id) && Semaphore.TryOpenExisting(DecisionName(profile, id!), out var decision))
        {
            using (decision)
            {
                if (!decision.WaitOne(0)) { return false; }
            }
        }
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(profile));
        ready.Set();
        return true;
    }
}

// The app's single-instance lock for a profile, and the signal a second start sends to show the window.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ProfileLock : IDisposable
{
    readonly Mutex mutex;
    readonly Thread? waiting;
    readonly ManualResetEventSlim release = new();
    volatile bool owned;
    bool disposed;

    public EventWaitHandle Show { get; }
    // False only for a recovery start until the stood-down app lets the lock go.
    public bool Owned => owned;

    ProfileLock(Mutex mutex, EventWaitHandle show, bool owned)
    {
        this.mutex = mutex;
        Show = show;
        this.owned = owned;
        if (owned) { return; }
        // A mutex is let go by the thread that holds it: this thread takes it once free and lets it go at Dispose.
        waiting = new Thread(() =>
        {
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException) { }
            this.owned = true;
            release.Wait();
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }) { IsBackground = true, Name = "profile lock (recovery)" };
        waiting.Start();
    }

    // Null when another start holds the lock (it is asked to show its window unless quiet). A recovery start after a
    // stood-down handover runs anyway: the app holding the lock is one that will not show.
    public static ProfileLock? TryClaim(string name, bool quiet, bool recovery = false)
    {
        var mutex = new Mutex(true, $@"Local\{name}", out var mine);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show");
        if (mine || recovery) { return new ProfileLock(mutex, show, mine); }
        if (!quiet) { show.Set(); }
        show.Dispose();
        mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        if (waiting is null) { try { mutex.ReleaseMutex(); } catch (ApplicationException) { } }
        else
        {
            release.Set();
            // Still waiting for a lock that never came: the thread is a background one and ends with the process.
            if (owned) { waiting.Join(TimeSpan.FromSeconds(5)); }
        }
        if (waiting is null || owned) { mutex.Dispose(); }
        Show.Dispose();
    }
}
