namespace AgentBridge.Host;

// A person's purge (#5868; docs/design/doorbell-mailbox-delivery.md, section 6).
internal sealed partial class MailboxStore
{
    internal static bool ValidSession(string session) => SessionId.IsMatch(session);

    // One committed batch, under the session lock every transition takes. #5217: a message on a served page (the store's
    // holds and the reader's `served`, which takes only the reader's gate) or mid-parts is skipped, never dropped.
    internal (int Purged, int Skipped, long First, long Last) Purge(string session, Func<MailboxEntry, bool> selected, Func<IReadOnlySet<Guid>> served)
    {
        lock (sessions.GetOrAdd(session, _ => new()))
        {
            if (journal.Uncertain) { throw new InvalidOperationException("Mailbox journal uncertain; recovery comes first."); }
            var chosen = journal.Mailbox(session).Where(e => e.State == "mailboxed" && selected(e)).ToArray();
            var busy = served();
            var purged = chosen.Where(e => !e.Parts && !Held(session, e.Id) && !busy.Contains(e.Id)).ToArray();
            if (purged.Length == 0) { return (0, chosen.Length, 0, 0); }
            journal.CommitMailbox(session, purged.Select(e => new MailboxChange(e.Id, "dropped", "purged")).ToArray());
            WriteIndex(session);
            // Purged bodies go now; a failed delete is retried by the 7-day trim, which never counts a gone blob twice.
            lock (store)
            {
                foreach (var e in purged)
                {
                    try { remove(e.Id); trimmed.Add(e.Id); }
                    catch (Exception x) when (x is IOException or UnauthorizedAccessException)
                    { log($"mailbox purge blob delete failed ({x.GetType().Name}); the trim removes it later"); }
                }
            }
            var (first, last) = (purged.Min(e => e.M), purged.Max(e => e.M));
            log($"inbox purge: session={session} count={purged.Length} seq=m{first}-m{last}");
            return (purged.Length, chosen.Length - purged.Length, first, last);
        }
    }
}
