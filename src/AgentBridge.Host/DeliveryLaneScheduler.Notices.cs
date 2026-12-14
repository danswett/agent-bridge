using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal enum SystemNoticeOutcome { Filed, Known, Ended, Unavailable }
internal sealed record SystemNotice(SystemNoticeOutcome Outcome, string? Code = null, Guid? Id = null)
{
    internal static SystemNotice Unavailable(string code, Guid? id = null) => new(SystemNoticeOutcome.Unavailable, code, id);
}

internal sealed partial class DeliveryLaneScheduler
{
    // Design Q1 (docs/design/doorbell-mailbox-delivery.md): the host's own notice to one session, filed as system mail on a
    // normal priority and never typed. Unlike Offer, nothing here writes a journal record, so a refusal never pins the
    // notice's UUID and a later attempt may still file it; a repeat of filed words is Known. The UUID is the journal's keyed
    // derivation of (session, key), so it is stable across restarts and no agent can take it first.
    internal SystemNotice FileNotice(DeliveryQueueItem template, string key, Func<bool> current, Func<bool> revoked)
    {
        if (string.IsNullOrEmpty(key) || template.Sender.Owner || template.Owner is not null || template.Relay is not null || template.Target != template.Address)
        { throw new ArgumentException("A system notice is the host's own mail to one session.", nameof(template)); }
        lock (sync)
        {
            var item = template with { Request = journal.NoticeId(template.Target, key) };
            return File(item, current, revoked) is var filed && filed.Outcome is SystemNoticeOutcome.Filed or SystemNoticeOutcome.Known
                ? filed with { Id = item.Request } : filed;
        }
    }

    // Called under sync.
    SystemNotice File(DeliveryQueueItem item, Func<bool> current, Func<bool> revoked)
    {
        if (journal.Find(item.Request) is not null) { return SystemNotice.Unavailable("requestReused"); }
        if (journal.MailboxOwns(item.Request))
        {
            return journal.Mailbox(item.Target).Any(e => e.Id == item.Request && e.Class == "system") && journal.MailboxBody(item.Request, item.Body)
                ? new(SystemNoticeOutcome.Known) : SystemNotice.Unavailable("requestReused");
        }
        if (Mailbox is not { Off: false } mail) { return SystemNotice.Unavailable("notMailbox"); }
        LatchJournalUncertainty();
        if (uncertain) { return SystemNotice.Unavailable("journalUncertain"); }
        // Checked here by name: the store's own damaged admission maps to no code on the route.
        if (journal.Refuses(item.Target, new DeliveryHeader("system", item.Request.ToString("D"), null, time.GetUtcNow(), "normal", 0)))
        { return SystemNotice.Unavailable("mailbox-damaged"); }
        var first = Invisible.First(DeliveryEnvelope.NormalizeBody(item.Body));
        if (first is null or '/' or '!') { return SystemNotice.Unavailable("invalidNotice"); }
        var latch = new RevocationLatch(revoked);
        if (latch.Probe() || !current()) { return SystemNotice.Unavailable("authorityChanged"); }
        var choice = mail.Choose(item);
        if (choice.Code is { } full) { return SystemNotice.Unavailable(full); }
        if (choice.Route != MessageRoute.Mailbox) { return SystemNotice.Unavailable(choice.Route == MessageRoute.Typed ? "notMailbox" : "mailboxUnavailable"); }
        MessageRoute route; string? code;
        try { route = mail.Route(item, choice, DeliveryClass.System, "normal", current, latch.Probe, out code); }
        finally { LatchJournalUncertainty(); }
        return route == MessageRoute.Mailbox ? new(SystemNoticeOutcome.Filed) : SystemNotice.Unavailable(code ?? "mailboxUnavailable");
    }
}
