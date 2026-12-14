using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 pilot (1): the host's IInputOwnership over the inbox store's sessions gate (inbox-contract §6, r-0). A session is inbox-owned from the moment
// keeper.session persists its row, before it is published, and every legacy typing route (ReplyService, the doorbell) refuses it from then on.
// Running gates only the keeper's dispatch (Chief and NATIVE, Dec 13 19:30). The host binds it over HostInbox.Owns (L5 activation).
// - No store (the host never had one, so no session can be inbox-owned) is legacy for every session.
// - A store that exists but cannot be read is not evidence of legacy: the session is treated as inbox-owned, so nothing is typed into a session
//   the inbox may own. Logged once per failure run, not per call.
internal sealed class InboxInputOwnership(Func<string, bool> owns, Action<string> log) : IInputOwnership
{
    int failing;

    public InboxInputOwnership(Func<InboxStore?> store, Action<string> log) : this(id => store()?.OwnerOf(id) == InputOwner.Inbox, log) { }

    public bool InboxOwns(string sessionId)
    {
        try
        {
            var owned = owns(sessionId);
            Interlocked.Exchange(ref failing, 0);
            return owned;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref failing, 1) == 0) { log($"input ownership unreadable; legacy typing refused until it reads: {error.GetType().Name}"); }
            return true;
        }
    }
}
