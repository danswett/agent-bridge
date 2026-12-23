namespace AgentBridge.App.Core;

// #8272: the handover a restart for an update makes from the app that ends to the one it starts. The ending app has let
// its lock go, so a started app that takes the lock and then hangs before it shows would leave the person with no app:
// a second start is turned away by that lock. So the two decide once, through a named one-slot semaphore made for this
// handover: the started app takes the slot just before it shows and says it is up; the ending app, with no sign of it
// in time, takes the slot itself, and the started app that reaches it later finds it gone and quits without showing.
// The ending app stays up and shown the whole time; when the started app did not come up, it takes its lock back, beside
// the stood-down app's when that one still holds it, and owns it once it is let go. Nothing here ends a process.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class RelaunchHandoff
{
    // Bound to the handover, so no other start of the profile can say the handed-over one is up.
    public static string ReadyName(string profile, string id) => $@"Local\AgentBridgeApp.{profile}.ready.{id}";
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
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(profile, Id));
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
            // The started app took it first: it sets ready the next moment, unless it ends or hangs instead. A hang is
            // nothing proven, so it is stood down and the recovery start runs beside it.
            seen = WaitHandle.WaitAny(signs, proof);
            return seen switch { 0 => Outcome.Ready, 1 => Outcome.Exited, _ => Outcome.StoodDown };
        }

        public void Dispose()
        {
            decision.Dispose();
            ready.Dispose();
        }
    }

    // When this app may try a restart for an update again (Fable's condition (ii) on #8499): never in a tight loop. After a
    // failed one, the next waits 5 minutes, doubling to an hour; a restart toward a different entry starts afresh, and
    // one that worked resets it. The supervisor's own count of failed proofs (design rule 4e) is not kept here.
    public sealed class Backoff(TimeProvider time)
    {
        static readonly TimeSpan First = TimeSpan.FromMinutes(5), Most = TimeSpan.FromHours(1);
        string? target;
        int failures;
        DateTimeOffset notBefore;

        public bool MayTry(string to) => to != target || failures == 0 || time.GetUtcNow() >= notBefore;

        public void Failed(string to)
        {
            if (to != target) { target = to; failures = 0; }
            failures++;
            var wait = TimeSpan.FromTicks(Math.Min(Most.Ticks, First.Ticks << Math.Min(failures - 1, 10)));
            notBefore = time.GetUtcNow() + wait;
        }

        public void Succeeded() { target = null; failures = 0; }
    }

    // The started app's side, just before it shows: false when the app that started it has stood it down, and the
    // app then quits without showing. A start with no handover (or one whose starter has gone) just shows; only the
    // handed-over start can say it is up.
    public static bool MayShow(string profile, string? id)
    {
        if (!ValidId(id) || !Semaphore.TryOpenExisting(DecisionName(profile, id!), out var decision)) { return true; }
        using (decision)
        {
            if (!decision.WaitOne(0)) { return false; }
        }
        if (EventWaitHandle.TryOpenExisting(ReadyName(profile, id!), out var ready))
        {
            using (ready) { ready.Set(); }
        }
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
    // False only for a lock taken back beside a stood-down start, until that start lets it go.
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
        }) { IsBackground = true, Name = "profile lock (beside a stood-down start)" };
        waiting.Start();
    }

    // Null when another start holds the lock (it is asked to show its window unless quiet). Beside a stood-down start
    // (recovery) it is taken anyway: the app holding the lock is one that will not show.
    // Started by slots off (handover names the profile): the app it replaces is told, and the lock is waited for as it closes.
    public static ProfileLock? TryClaim(string name, bool quiet, bool recovery = false, string? handover = null)
    {
        var mutex = new Mutex(true, $@"Local\{name}", out var mine);
        if (!mine && handover is not null) { AppHandover.Confirm(handover); mine = AppHandover.Claim(mutex, AppHandover.Wait); }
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
