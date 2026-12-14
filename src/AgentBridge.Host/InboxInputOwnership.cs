using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Host;

// L5 pilot (1): the host's IInputOwnership over the inbox store's sessions gate (inbox-contract §6, r-0). A session is inbox-owned from the moment
// keeper.session persists its row, before it is published, and every legacy typing route (ReplyService, the doorbell) refuses it from then on.
// Running gates only the keeper's dispatch (Chief and NATIVE, Dec 13 19:30). INERT: the headless launch composition (L3) passes it to the routes.
// - No store (`store` returns null: the account never had one, so no session can be inbox-owned) is legacy for every session.
// - A store that exists but cannot be read is not evidence of legacy: the session is treated as inbox-owned, so nothing is typed into a session
//   the inbox may own. Logged once per failure run, not per call.
internal sealed class InboxInputOwnership(Func<InboxStore?> store, Action<string> log) : IInputOwnership
{
    int failing;

    public bool InboxOwns(string sessionId)
    {
        try
        {
            var owned = store()?.OwnerOf(sessionId) == InputOwner.Inbox;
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
