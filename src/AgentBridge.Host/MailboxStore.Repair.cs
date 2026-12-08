namespace AgentBridge.Host;

// The repair path for damaged mailbox history (#5895). Person-only: the verb wiring arrives with the
// person gate of #5921. Held entries stay held and their blobs stay counted.
internal sealed partial class MailboxStore
{
    // False when the session had no damage to repair; the log names the session, never a message.
    internal bool Repair(string session)
    {
        if (!SessionId.IsMatch(session)) { throw new ArgumentException("Mailbox repair names no valid session.", nameof(session)); }
        lock (sessions.GetOrAdd(session, _ => new()))
        lock (store)
        {
            if (!journal.RepairMailbox(session)) { return false; }
            log($"mailbox repair: session={session}; held entries stay held, new routes resume");
            WriteIndex(session);
            return true;
        }
    }
}
