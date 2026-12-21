using System.Text.Json;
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
    // account's store under root is swept too (#8585): each still charges the host-wide caps, and its keepers may be gone. The others go
    // first, and a refused signed-in store only raises the stuck attention (#8585 GdKt2): sweeping the others is what frees the caps.
    internal void Sweep()
    {
        var now = account();
        var mine = string.IsNullOrEmpty(now) ? null : Path.GetFileName(Path.GetDirectoryName(InboxStore.FileOf(root, now)));
        var (acked, collected) = (0, 0);
        string[] others = [];
        try { others = [.. Directory.GetDirectories(root).Select(Path.GetFileName).OfType<string>().Where(InboxStore.IsStoreFolder)
            .Where(f => !string.Equals(f, mine, StringComparison.OrdinalIgnoreCase))]; }
        catch (DirectoryNotFoundException) { }
        foreach (var folder in others)
        {
            try { var (a, c) = InboxStore.Maintain(root, folder, clock, Limits); (acked, collected) = (acked + a, collected + c); }
            catch (Exception e) when (e is not ObjectDisposedException) { log?.Invoke($"inbox: sweep of another account's store failed ({e.GetType().Name}: {e.Message})"); }
        }
        InboxStore? store;
        try { store = Open(now); }
        catch (StoreBackpressureException e)
        {
            Raise(ref stuck, $"Inbox store for the signed-in account is refused at the host-wide cap ({e.Message}): inbox delivery is stuck");
            store = null;
        }
        if (store is not null) { var (a, c) = (store.AckAllSettled(), store.Collect()); (acked, collected) = (acked + a, collected + c); }
        if (acked > 0 || collected > 0) { log?.Invoke($"inbox: sweep acknowledged {acked} settled and collected {collected} retained operations"); }
        if (store is not null || string.IsNullOrEmpty(now)) { Restuck(store); }
    }

    // #8568 item 4, the person's `inbox clear-ended` (inbox.clear-ended): {} previews the signed-in store's sessions that have ended (live says
    // which have not) with their operations and a digest of the account and every operation id; {apply: true, expect: <digest>} clears exactly
    // those operations, only while that digest still names the ended set (#8593: a count alone accepts a different set of the same size).
    internal const string ClearEndedOp = "inbox.clear-ended";

    // connected: the requests of the keepers connected now or registering (KeeperChannels.Kept, the #9051 lifecycle fence).
    // Their sessions are read from this open store (#9051 Gx7Bp): kept() runs under the store's gate in ClearSessions, so reopening
    // the store there (HostInbox.Open) inverts the gate order against an account switch.
    // held: discovery is held, so which sessions ended is unknown (#9051 GepwN): refused up front and, re-read per batch, every session is
    // kept while it is held.
    internal object ClearEnded(JsonElement data, Func<string, bool> live, Func<IReadOnlyCollection<Guid>>? connected = null, Func<bool>? held = null)
    {
        if (held?.Invoke() == true) { throw new InvalidOperationException("refused: discovery is held, so which sessions ended is unknown; try again shortly"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name is not ("apply" or "expect"))
            || data.TryGetProperty("apply", out var a) && a.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || data.TryGetProperty("expect", out var e) && e.ValueKind != JsonValueKind.String)
        { throw new ArgumentException("inbox.clear-ended takes {} to preview or {apply: true, expect: <digest previewed>}"); }
        var who = account();
        var store = Open(who) ?? throw new InvalidOperationException("refused: no account is signed in, so there is no inbox store");
        // Gdnac: a suspended launch's session (an update stopped its keeper; a resume loads it again) has no keeper and is not discovered,
        // but its mail waits for the resume, so it has not ended; re-read per check, as ClearSessions re-checks per batch.
        bool kept(string s) => live(s) || held?.Invoke() == true || store.LaunchOf(s) is { } r
            && (store.Launch(r) is { Suspended: true } || connected?.Invoke().Contains(r) == true);
        var ended = store.HeldSessions().Where(s => !kept(s.Session)).Select(s => (s.Session, Ops: store.OpsOf(s.Session))).ToList();
        var ops = ended.Sum(s => s.Ops.Count);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", ended.Select(s => s.Session + "\t" + string.Join(",", s.Ops)).Prepend(who)))));
        var list = ended.Select(s => new { session = s.Session, ops = s.Ops.Count }).ToList();
        if (!data.TryGetProperty("apply", out a) || !a.GetBoolean()) { return new { sessions = list, ops, expect = digest }; }
        if (!data.TryGetProperty("expect", out e) || e.GetString() != digest)
        { throw new InvalidOperationException("refused: the ended sessions' mail changed since the preview; preview again"); }
        var (cleared, complete) = store.ClearSessions(ended, s => !kept(s));
        log?.Invoke($"inbox: the person cleared {cleared} of {ops} operations of {ended.Count} ended sessions{(complete ? "" : "; not all of it")}");
        Restuck(store);
        return new { sessions = list, ops, cleared, complete };
    }

    void Restuck(InboxStore? store)
    {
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
