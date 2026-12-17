using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 activation: the host's inbox stores, <profile folder>\inbox, one per account (inbox-contract §4), read for input ownership (§6) and
// opened for the signed-in account's keeper.session write (L3c-2, through OrCreate).
// Owns (#7788) reads each store on disk for the session's row: the signed-in account's through its open store, any other (its keepers outlive
// a sign-out) and the signed-in one whose Open throws by a read-only look at the file (InboxStore.HasSessionRow). A session is inbox-owned
// if any store has its row. A folder it cannot list or a store it cannot read even that way throws, and ownership refuses typing for every
// session (fails closed, §6). With no store on disk (a host that never ran the pilot) every session is legacy and nothing is opened.
// Only folders shaped as stores (InboxStore.IsStoreFolder) count: the keeper's drain-locks beside them is not another account's store.
// A store fault is host attention (host.status inboxStore), cleared by the next read that finds every store readable.
// §4 GC: every Sweep the open store collects acked results past retention, a few bounded batches at a time; a failure is logged, never fatal.
internal sealed class HostInbox(string root, Func<string?> account, Func<DateTimeOffset> clock, Action<string>? log = null) : IDisposable
{
    readonly Lock gate = new();
    (string Account, InboxStore Store)? open;
    bool disposed;
    string? attention;
    Timer? sweep;
    internal static readonly TimeSpan Sweep = TimeSpan.FromMinutes(10);

    public string? Attention => Volatile.Read(ref attention);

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

    void Raise(string? now)
    {
        if (Interlocked.Exchange(ref attention, now) != now && now is not null) { log?.Invoke(now); }
    }

    public InboxStore? OrCreate() => Open(account());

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
            var store = InboxStore.Open(root, now, clock);
            store.Alarm = m => log?.Invoke(m);
            open = (now, store);
            sweep ??= new Timer(_ => Collect(), null, TimeSpan.FromMinutes(1), Sweep);
            return store;
        }
    }

    // Under the gate, so a sign-out cannot close the store mid-batch; at most 8 batches a round keeps Owns waits short.
    internal int Collect()
    {
        lock (gate)
        {
            if (disposed || open is not { } held) { return 0; }
            var (total, batch) = (0, 0);
            try { for (var i = 0; i < 8 && (batch = held.Store.Collect()) > 0; i++) { total += batch; } }
            catch (Exception e) { log?.Invoke($"Inbox GC failed ({e.GetType().Name}); retrying next sweep"); }
            return total;
        }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; sweep?.Dispose(); open?.Store.Dispose(); open = null; }
    }
}
