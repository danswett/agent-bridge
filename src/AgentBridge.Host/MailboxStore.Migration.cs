namespace AgentBridge.Host;

// #5934 (docs/design/doorbell-mailbox-delivery.md, section 5, Migration). #6192 calls it under its
// setting, reader proof and dispatch gate. Items come in typed lane order; each keeps its lane class, re-checked
// against the authenticated owner flag, so an agent is never filed as owner. An item the caps refuse, or one not
// provably still pending, stays typed and in order. Logs carry ids and classes, never bodies.
internal sealed partial class MailboxStore
{
    // deferred: refused for a TTL batch, decided here once; a later clock resample could miss it and let typed expiry run.
    internal IReadOnlyList<Guid> Migrate(string session, IReadOnlyList<(DeliveryQueueItem Item, DeliveryClass Class)> items, out bool deferred)
    {
        deferred = false;
        if (!SessionId.IsMatch(session)) { throw new ArgumentException("Mailbox migration lacks its session.", nameof(session)); }
        lock (sessions.GetOrAdd(session, _ => new()))
        lock (store)
        {
            if (journal.Uncertain) { throw new InvalidOperationException("Delivery journal is uncertain; no mailbox migration."); }
            if (journal.MailboxDamaged) { log("mailbox migration refused: reason=damaged history"); return []; }
            if (freeDisk() < caps.DiskFloor) { log("mailbox migration refused: reason=lowDisk"); return []; }
            // Its overdue items expire in the batch itself, and one TTL batch per journal millisecond keeps summaries
            // exact: mail already due expires first, and the move waits for the next millisecond.
            if (Expire(session, () => new HashSet<Guid>(), out deferred) > 0 || deferred || TtlBatchedNow(session))
            { deferred = true; log("mailbox migration refused: reason=ttlBatch"); return []; }
            var now = Now();
            var sized = items.Select(x => (x.Item, Name: MailboxSenderClass.Name(x.Class), Size: Charge(x.Item))).ToArray();
            // Only an eligible item may claim room: one that stays typed never trims retained mail.
            var valid = sized.Select(x => OwnerMatches(x.Name, x.Item.Sender) && journal.Migratable(session, x.Item, x.Name) && save(x.Item)).ToArray();
            Trim(sized.Where((_, i) => valid[i]).Sum(x => x.Size));
            var total = Total();
            var moving = new List<(DeliveryQueueItem, string, long)>();
            foreach (var ((item, name, size), i) in sized.Select((x, i) => (x, i)))
            {
                var reason = !valid[i] ? "invalid"
                    : total + size > caps.Store + (name == "owner" ? caps.OwnerReserve : 0) ? "storeFull" : null;
                if (reason is not null) { log($"mailbox migration kept typed: id={item.Request:D} reason={reason} class={name}"); continue; }
                moving.Add((item, name, size));
                total += size;
            }
            log($"mailbox migration: session={session}, moved={moving.Count}, kept={sized.Length - moving.Count}");
            if (moving.Count == 0) { return []; }
            journal.Migrate(session, moving, (cls, priority, at) => Due(cls, priority, at, now));
            WriteIndex(session);
            return moving.Select(x => x.Item1.Request).ToArray();
        }
    }
}
