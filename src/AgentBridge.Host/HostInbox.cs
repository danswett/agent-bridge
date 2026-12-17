using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 activation: the host's inbox stores, <profile folder>\inbox, one per account (inbox-contract §4), read for input ownership (§6) and
// opened for the signed-in account's keeper.session write (L3c-2, through OrCreate).
// Owns fails closed (§6): a folder it cannot list, a store it cannot open, or another account's store (its keepers outlive a sign-out) throws,
// and ownership refuses typing. With no store on disk (a host that never ran the pilot) every session is legacy and nothing is opened.
// Only folders shaped as stores (InboxStore.IsStoreFolder) count: the keeper's drain-locks beside them is not another account's store.
internal sealed class HostInbox(string root, Func<string?> account, Func<DateTimeOffset> clock) : IDisposable
{
    readonly Lock gate = new();
    (string Account, InboxStore Store)? open;
    bool disposed;

    public bool Owns(string session)
    {
        string[] stores;
        try { stores = [.. Directory.GetDirectories(root).Where(d => InboxStore.IsStoreFolder(Path.GetFileName(d)))]; }
        catch (DirectoryNotFoundException) { return false; }
        if (stores.Length == 0) { return false; }
        var now = account();
        var mine = string.IsNullOrEmpty(now) ? null : Path.GetDirectoryName(InboxStore.FileOf(root, now));
        if (stores.FirstOrDefault(store => !string.Equals(Path.GetFullPath(store), mine, StringComparison.OrdinalIgnoreCase)) is { } other)
        {
            throw new InvalidOperationException($"an inbox store not readable for the signed-in account is in {other}");
        }
        return Open(now)!.OwnerOf(session) == InputOwner.Inbox;
    }

    public InboxStore? OrCreate() => Open(account());

    // #8018: the signed-in account's store only when it is already on disk. A receipt probe reads through this, so asking what became of
    // a message is never the reason a store exists: a host that never ran a headless session keeps no inbox folder, as before.
    public InboxStore? Existing() => account() is { Length: > 0 } now && File.Exists(InboxStore.FileOf(root, now)) ? Open(now) : null;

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
            open = (now, store);
            return store;
        }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; open?.Store.Dispose(); open = null; }
    }
}
