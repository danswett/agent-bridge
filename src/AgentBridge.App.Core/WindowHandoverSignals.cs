using System.Text.Json;

namespace AgentBridge.App.Core;

// The named objects of a profile's window hand-over (#8404), beside its single-instance lock
// (Local\<name>): the next window's own lock (.next), so one take-over runs at a time, and its
// "ready" signal (.ready) to the old window, with the offer (.offer) the old window accepts or the
// take-over withdraws, exactly one of the two. The main lock is the single-instance one, opened
// unowned by the new app; a lock abandoned by an old window that died counts as let go.
public sealed class NamedHandoverSignals(string name, Mutex main) : IHandoverSignals, IDisposable
{
    readonly EventWaitHandle ready = new(false, EventResetMode.AutoReset, ReadyName(name));
    readonly Semaphore offer = new(0, 1, OfferName(name));
    Mutex? next;
    bool nextHeld;

    public static string ReadyName(string name) => $@"Local\{name}.ready";
    static string OfferName(string name) => $@"Local\{name}.offer";

    // The old window's side: takes the offer of a take-over still waiting, so it can no longer give up.
    // An offer left by a take-over that is gone (no longer holding .next) is not taken.
    public static bool Accept(string name)
    {
        if (!Waiting(name)) { return false; }
        using var offer = new Semaphore(0, 1, OfferName(name));
        return offer.WaitOne(0);
    }

    // Whether a take-over holds .next, so is still waiting for this window to let go. Asked of a lock this thread never holds.
    public static bool Waiting(string name)
    {
        using var next = new Mutex(false, $@"Local\{name}.next");
        bool free;
        try { free = next.WaitOne(0); }
        catch (AbandonedMutexException) { free = true; }
        if (free) { next.ReleaseMutex(); }
        return !free;
    }

    public bool ClaimNext()
    {
        next ??= new Mutex(false, $@"Local\{name}.next");
        try { nextHeld = next.WaitOne(0); }
        catch (AbandonedMutexException) { nextHeld = true; }
        return nextHeld;
    }

    public void SayReady()
    {
        // One offer at most: drop any left by a take-over that died before withdrawing it (this one holds .next).
        offer.WaitOne(0);
        offer.Release();
        ready.Set();
    }

    public bool Withdraw() => offer.WaitOne(0);

    public bool TakeMain(TimeSpan wait)
    {
        try { return main.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }

    public void Dispose()
    {
        if (nextHeld)
            try { next!.ReleaseMutex(); }
            catch (ApplicationException) { }
        next?.Dispose();
        ready.Dispose();
        offer.Dispose();
    }
}

// What the old window leaves the one taking over (<profile>-view.<Windows session>.json), read
// once: whether it was shown, so a window hidden in the tray comes back hidden. Placement has its
// own file. Per Windows session, as the Local\ hand-over objects are, so two sessions' swaps never
// read or delete each other's.
public sealed record WindowView(bool Shown)
{
    public static string PathFor(string folder, string profile, int windowsSession) => Path.Combine(folder, $"{profile}-view.{windowsSession}.json");

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this));

    public static WindowView? Take(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            try { return JsonSerializer.Deserialize<WindowView>(File.ReadAllText(path)); }
            finally { File.Delete(path); }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
