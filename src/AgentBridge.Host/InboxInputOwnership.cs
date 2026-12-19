using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 pilot (1): IInputOwnership over the inbox sessions gate (inbox-contract §6), bound over HostInbox.Owns. A session is inbox-owned once keeper.session
// persists its row, and every legacy typing route refuses it from then on (Running gates only the keeper's dispatch). No store: every session is legacy.
// A store that cannot be read is not evidence of legacy, so the session reads as inbox-owned; logged once per failure run.
internal sealed class InboxInputOwnership(Func<string, bool> owns, Action<string> log) : IInputOwnership
{
    int failing;

    public InboxInputOwnership(Func<InboxStore?> store, Action<string> log) : this(id => store()?.OwnerOf(id) == InputOwner.Inbox, log) { }

    public bool InboxOwns(string sessionId) => Read(sessionId) is { Owned: true } or { Unreadable: not null };

    public OwnershipRead Read(string sessionId)
    {
        try
        {
            var owned = owns(sessionId);
            Interlocked.Exchange(ref failing, 0);
            return new(owned, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // HostInbox.Owns wraps a store failure; the cause is the one to name.
            var cause = (error.InnerException ?? error).GetType().Name;
            if (Interlocked.Exchange(ref failing, 1) == 0) { log($"input ownership unreadable; legacy typing refused until it reads: {cause}"); }
            return new(false, cause);
        }
    }
}
