using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 activation: the host's one inbox store, <profile folder>\inbox for the signed-in account (inbox-contract §4: one store per account),
// shared by everything in the host that reads or writes it: input ownership here, keeper.session's ownership write (L3c-2) through OrCreate.
// - Existing never creates: an account with no store has no inbox-owned session, so a host that never ran the pilot opens and writes nothing.
// - A sign-out or a different account closes the previous account's store; a read racing that close throws, and ownership reads a throw as
//   inbox-owned (InboxInputOwnership), so nothing is typed on the strength of a closed store.
internal sealed class HostInbox(string root, Func<string?> account, Func<DateTimeOffset> clock) : IDisposable
{
    readonly Lock gate = new();
    (string Account, InboxStore Store)? open;
    bool disposed;

    public InboxStore? Existing() => Get(create: false);

    public InboxStore? OrCreate() => Get(create: true);

    InboxStore? Get(bool create)
    {
        var now = account();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (open is { } held && held.Account == now) { return held.Store; }
            open?.Store.Dispose();
            open = null;
            if (string.IsNullOrEmpty(now) || !create && !File.Exists(InboxStore.FileOf(root, now))) { return null; }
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
