namespace AgentBridge.Inbox.Store;

public enum InputOwner { Legacy, Inbox }

// r-0 (§6, console-input-retirement.md): the shared sessions gate keyed by logical session id. Only inbox-owned sessions have a row, so a
// missing record (every pre-upgrade or legacy session) is legacy, never inbox. Bounded at MaxOwnedSessions rows, charged in BootstrapDb;
// written as control progress. INERT: nothing reads it for routing yet; activation (r-t) persists ownership here before publishing.
public sealed partial class InboxStore
{
    internal const int MaxOwnedSessions = 128;

    public InputOwner OwnerOf(string logicalSession) =>
        Rows("SELECT 1 FROM sessions WHERE session = $0", r => InputOwner.Inbox, logicalSession).SingleOrDefault();

    // Compare-and-set from the owner the caller read: legacy to inbox adds the row, inbox to legacy (a migration back, or the end) removes it.
    public string? SetOwner(string logicalSession, InputOwner expected, InputOwner next)
    {
        if (string.IsNullOrEmpty(logicalSession) || !Fits(logicalSession, MaxNameBytes)) { return "field-too-long"; }
        if (!Enum.IsDefined(expected) || !Enum.IsDefined(next)) { return "invalid-owner"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (OwnerOf(logicalSession) != expected) { return "stale-owner"; }
            if (expected == next) { return (string?)null; }
            if (next == InputOwner.Inbox)
            {
                if (Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
                Exec("INSERT INTO sessions VALUES($0, $1)", logicalSession, clock().UtcTicks);
            }
            else { Exec("DELETE FROM sessions WHERE session = $0", logicalSession); }
            Commit();
            return (string?)null;
        });
    }
}
