using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 activation: the host's inbox stores, <profile folder>\inbox, one per account (inbox-contract §4), read for input ownership (§6) and
// opened for the signed-in account's keeper.session write (L3c-2, through OrCreate).
// Owns (#7788) reads each store on disk for the session's row: the signed-in account's through its open store, any other (its keepers outlive
// a sign-out) and the signed-in one whose Open throws by a read-only look at the file (InboxStore.HasSessionRow). A session is inbox-owned
// if any store has its row. A folder it cannot list or a store it cannot read even that way throws, and ownership refuses typing for every
// session (fails closed, §6). With no store on disk (a host that never ran the pilot) every session is legacy and nothing is opened.
// Only folders shaped as stores (InboxStore.IsStoreFolder) count: the keeper's drain-locks beside them is not another account's store.
// A store fault is host attention (host.status inboxStore), cleared by the next read that finds every store readable. Each change tells
// host.status subscribers (Changed); a fault is logged when it differs from the last one logged or that log is ten minutes old, so a fault
// alternating with a clear does not log on every read.
// The host sweeps every store under root (#8568; StartSweeping; #8585 for the others): it is the custodian of everything admitted there (§4), so every settled
// row is acknowledged and GC collects past retention without waiting for a keeper's drain. Another account's store (left by a sign-out or a
// switch) still charges the host-wide caps, so it is swept by its folder too. The signed-in store still with no room for a new session's
// first append after that is its own attention (stuck), which an ownership read's clear does not hide.
internal sealed class HostInbox(string root, Func<string?> account, Func<DateTimeOffset> clock, Action<string>? log = null) : IDisposable
{
    readonly Lock gate = new();
    (string Account, InboxStore Store)? open;
    bool disposed;
    string? attention, stuck;
    Timer? sweeper;
    int sweeping;
    readonly Lock raising = new();
    (string Text, DateTimeOffset At)? logged;

    public string? Attention => Volatile.Read(ref attention) ?? Volatile.Read(ref stuck);

    // Test seam: store caps (StoreLimits.Default when null).
    internal StoreLimits? Limits { get; init; }

    // #8586 (Eng R7b): whether a session is gone from this host (true), still here (false) or unknown (null, or a throw). A session's queued
    // work ends TargetEnded only when it is gone, with no live keeper and no suspended launch, on two sweeps at least EndHold apart; a
    // lapse or a fault starts the proof over. Waiting already leaves out a session with a dispatch claim.
    internal Func<string, bool?>? Gone { get; set; }
    internal Func<Guid, bool> KeeperAlive { get; set; } = _ => true;
    internal TimeSpan EndHold { get; init; } = TimeSpan.FromMinutes(15);
    readonly Dictionary<string, DateTimeOffset> ending = new(StringComparer.Ordinal);
    string? endingFor;

    // A runtime's end (its session left this host with no live keeper): only work addressed to that epoch ends; successor-allowed work
    // stays for a resume.
    internal void RuntimeEnded(string session, Guid epoch)
    {
        var n = OrCreate()?.EndTarget(session, epoch, $"target-ended: runtime {epoch:D} of session {session} ended") ?? 0;
        if (n > 0) { log?.Invoke($"inbox: ended {n} queued operations of session {session} addressed to its ended runtime {epoch:D}"); }
    }

    bool? Ended(InboxStore store, string session)
    {
        try
        {
            if (store.LaunchOf(session) is { } launch && (store.Launch(launch) is { Suspended: true } || KeeperAlive(launch))) { return false; }
            return Gone?.Invoke(session);
        }
        catch (Exception e) when (e is not ObjectDisposedException) { return null; }
    }

    int EndProven(InboxStore store, string? now)
    {
        if (endingFor != now) { ending.Clear(); endingFor = now; }
        var at = clock();
        var waiting = store.Waiting();
        foreach (var stale in ending.Keys.Except(waiting).ToList()) { ending.Remove(stale); }
        var ended = 0;
        foreach (var session in waiting)
        {
            if (Ended(store, session) != true) { ending.Remove(session); continue; }
            if (!ending.TryGetValue(session, out var first)) { ending[session] = at; continue; }
            if (at - first < EndHold) { continue; }
            ending.Remove(session);
            var n = store.EndTarget(session, null, $"target-ended: session {session} left this host with no keeper");
            if (n > 0) { log?.Invoke($"inbox: ended {n} queued operations of session {session}: it left this host with no keeper"); }
            ended += n;
        }
        return ended;
    }

    public event Action? Changed;

    public bool Owns(string session)
    {
        string[] stores;
        try { stores = [.. Directory.GetDirectories(root).Where(d => InboxStore.IsStoreFolder(Path.GetFileName(d)))]; }
        catch (DirectoryNotFoundException) { Raise(null); return false; }
        catch (Exception e) { throw Unreadable(e); }
        var now = account();
        var mine = string.IsNullOrEmpty(now) ? null : Path.GetDirectoryName(InboxStore.FileOf(root, now));
        string? fault = null;
        var owned = false;
        try
        {
            foreach (var store in stores)
            {
                if (string.Equals(Path.GetFullPath(store), mine, StringComparison.OrdinalIgnoreCase))
                {
                    InboxStore? own = null;
                    try { own = Open(now); }
                    catch (Exception e) when (e is not ObjectDisposedException)
                    {
                        fault = $"Inbox store for the signed-in account cannot open ({e.GetType().Name}): typing reads its ownership read-only, inbox delivery is unavailable";
                    }
                    if (own is not null) { owned |= own.OwnerOf(session) == InputOwner.Inbox; continue; }
                }
                owned |= InboxStore.HasSessionRow(Path.Combine(store, "inbox.db"), session);
            }
        }
        catch (Exception e) when (e is not ObjectDisposedException) { throw Unreadable(e); }
        Raise(fault);
        return owned;
    }

    Exception Unreadable(Exception e)
    {
        Raise($"Inbox store unreadable ({e.GetType().Name}): every console session refuses typing");
        return new InvalidOperationException("an inbox store cannot be read for input ownership", e);
    }

    void Raise(string? now) => Raise(ref attention, now);

    void Raise(ref string? slot, string? now)
    {
        bool announce;
        lock (raising)
        {
            if (slot == now) { return; }
            Volatile.Write(ref slot, now);
            var at = clock();
            announce = now is not null && (logged is not { } last || last.Text != now || at - last.At >= TimeSpan.FromMinutes(10));
            if (announce) { logged = (now!, at); }
        }
        if (announce) { log?.Invoke(now!); }
        Changed?.Invoke();
    }

    public InboxStore? OrCreate() => Open(account());

    // One sweep: ack every settled row, collect what retention permits, then check a new session's first append still fits. Every other
    // account's store under root is swept too (#8585): each still charges the host-wide caps, and its keepers may be gone.
    internal void Sweep()
    {
        var now = account();
        var store = Open(now);
        var mine = string.IsNullOrEmpty(now) ? null : Path.GetFileName(Path.GetDirectoryName(InboxStore.FileOf(root, now)));
        if (store is not null)
        {
            try { EndProven(store, now); }
            catch (Exception e) when (e is not ObjectDisposedException) { ending.Clear(); log?.Invoke($"inbox: end check failed ({e.GetType().Name}: {e.Message})"); }
            if (store.ExpireStale() is > 0 and var expired) { log?.Invoke($"inbox: expired {expired} operations undelivered for {InboxStore.Backstop.TotalDays:0} days"); }
        }
        var (acked, collected) = store is null ? (0, 0) : (store.AckAllSettled(), store.Collect());
        string[] others = [];
        try { others = [.. Directory.GetDirectories(root).Select(Path.GetFileName).OfType<string>().Where(InboxStore.IsStoreFolder)
            .Where(f => !string.Equals(f, mine, StringComparison.OrdinalIgnoreCase))]; }
        catch (DirectoryNotFoundException) { }
        foreach (var folder in others)
        {
            try { var (a, c) = InboxStore.Maintain(root, folder, clock, Limits); (acked, collected) = (acked + a, collected + c); }
            catch (Exception e) when (e is not ObjectDisposedException) { log?.Invoke($"inbox: sweep of another account's store failed ({e.GetType().Name}: {e.Message})"); }
        }
        if (acked > 0 || collected > 0) { log?.Invoke($"inbox: sweep acknowledged {acked} settled and collected {collected} retained operations"); }
        if (store is null) { Raise(ref stuck, null); return; }
        Raise(ref stuck, store.Headroom(0) is { } why
            ? $"Inbox store is stuck at its cap after GC ({why}): new mail and headless launches are refused until settled mail ages out"
            : null);
    }

    public void StartSweeping(TimeSpan first, TimeSpan every)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            sweeper ??= new Timer(_ =>
            {
                if (Interlocked.Exchange(ref sweeping, 1) == 1) { return; }
                try { Sweep(); }
                catch (ObjectDisposedException) { }
                catch (Exception e) { log?.Invoke($"inbox: sweep failed ({e.GetType().Name}: {e.Message})"); }
                finally { Volatile.Write(ref sweeping, 0); }
            }, null, first, every);
        }
    }

    // The signed-in account's store, kept open; a sign-out or another account closes it, and a read racing that close throws (refused).
    InboxStore? Open(string? now)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (open is { } held && held.Account == now) { return held.Store; }
            open?.Store.Dispose();
            open = null;
            if (string.IsNullOrEmpty(now)) { return null; }
            var store = InboxStore.Open(root, now, clock, Limits);
            store.Alarm = m => log?.Invoke(m);
            open = (now, store);
            return store;
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (gate) { disposed = true; timer = sweeper; sweeper = null; }
        // Waits for a sweep in flight, so it never runs on a disposed store.
        if (timer is not null) { using var done = new ManualResetEvent(false); if (timer.Dispose(done)) { done.WaitOne(); } }
        lock (gate) { open?.Store.Dispose(); open = null; }
    }
}
