using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record InboxPersonRequest(string? Verb, string? Session, string? Sender = null, string? Through = null, string? Text = null);

internal sealed record InboxPersonReply(string? Text = null, string? Refused = null);

// docs/design/doorbell-mailbox-delivery.md section 6, host side: a person's show, spill, purge and ring, reached only
// over the person-gated pipe op. None of them marks a message read; only purge changes state.
internal sealed class MailboxPersonCommands(MailboxStore store, DeliveryJournal journal, Func<Guid, DeliveryQueueItem?> load,
    Func<string, IReadOnlySet<Guid>> served, DoorbellRinger ringer, Func<string, (DoorbellTarget Target, long Position)?> live,
    string spillFolder, Func<long> freeDisk, TimeProvider time, Action<string> log, long diskFloor = 1L << 30)
{
    internal const string Op = "inbox.person";
    const int SpillFiles = 10, SpillBytes = 8 << 20, NoteBytes = 128, ReplyBytes = 48 << 10;
    static readonly TimeSpan SpillRetention = TimeSpan.FromDays(7);
    static readonly object SpillGate = new();

    internal object Handle(JsonElement data) => Run(data.Deserialize<InboxPersonRequest>(ProtocolJson.Options) ?? new(null, null));

    internal InboxPersonReply Run(InboxPersonRequest r)
    {
        if (r.Verb is not ("show" or "spill" or "purge" or "ring")) { return new(Refused: "verb"); }
        if (r.Session is not { } session || !MailboxStore.ValidSession(session)) { return new(Refused: "session-id"); }
        // A short id names the one session with mail it prefixes; two such sessions refuse rather than guess.
        if (FleetSessionId.IsShort(session) && journal.Mailbox().Select(e => e.Accepted.Session).Where(s => FleetSessionId.Names(session, s))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray() is { Length: > 0 } named)
        { if (named.Length > 1) { return new(Refused: "session-ambiguous"); } session = named[0]; }
        var (through, text) = (long.MaxValue, 0L);
        if (r.Through is not null && !Seq(r.Through, out through)) { return new(Refused: "through"); }
        if (r.Text is not null && (r.Verb != "show" || !Seq(r.Text, out text))) { return new(Refused: "text"); }
        if (r.Verb == "ring" && (r.Sender ?? r.Through) is not null) { return new(Refused: "filter"); }
        bool Selected(MailboxEntry e) => e.M <= through && (r.Sender is null || Sender(e) == r.Sender);
        return r.Verb switch
        {
            "show" when r.Text is not null => Body(session, text, Selected),
            "show" => Show(session, Selected),
            "spill" => Spill(session, Selected),
            "purge" => Purge(session, Selected),
            _ => Ring(session),
        };
    }

    static bool Seq(string s, out long m)
    { m = 0; return s.StartsWith('m') && long.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out m) && m > 0; }

    static string Sender(MailboxEntry e) => e.Class == "system" ? "system" : e.Accepted.Mailbox!.SenderId ?? "";

    // A sender id is the sender's own choice, so it is escaped before it reaches a terminal.
    static string Label(string sender) => Uri.EscapeDataString(sender);

    static string State(MailboxEntry e) => (e.State, e.Reason) switch
    {
        ("mailboxed", _) => "unread", ("dropped", "ttl") => "expired", ("dropped", "purged") => "purged",
        ("dropped", "target-ended") => "targetEnded", ("dropped", "account-changed") => "accountChanged", (var s, _) => s,
    };

    // Counts per class and sender, then metadata per message: never a body.
    InboxPersonReply Show(string session, Func<MailboxEntry, bool> selected)
    {
        var entries = journal.Mailbox(session).Where(selected).ToArray();
        var text = new StringBuilder();
        foreach (var g in entries.GroupBy(e => (e.Class, Sender: Sender(e))).OrderBy(g => g.Key.Class, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Sender, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"class={g.Key.Class} sender={Label(g.Key.Sender)}");
            foreach (var s in g.GroupBy(State).OrderBy(s => s.Key, StringComparer.Ordinal)) { text.Append(CultureInfo.InvariantCulture, $" {s.Key}={s.Count()}"); }
            text.Append('\n');
        }
        foreach (var e in entries)
        {
            text.Append(CultureInfo.InvariantCulture, $"m{e.M} class={e.Class} sender={Label(Sender(e))} pri={e.Accepted.Header.Priority} " +
                $"state={State(e)}{(journal.Unrung(e) ? " unrung=width" : "")} size={e.Size} at={e.Accepted.RecordedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\n");
        }
        return Fit(text.Length == 0 ? "no messages\n" : text.ToString());
    }

    // One local pipe reply holds at most 64 KiB, so a longer text is cut, and says so.
    static InboxPersonReply Fit(string text)
    {
        var cut = false;
        for (; JsonSerializer.SerializeToUtf8Bytes(text, ProtocolJson.Options).Length > ReplyBytes; cut = true)
        { var n = text.Length * 3 / 4; text = text[..(char.IsHighSurrogate(text[n - 1]) ? n - 1 : n)]; }
        return new(cut ? text + "\n[truncated at the pipe cap: narrow with --sender or --through, or use inbox spill]\n" : text);
    }

    // One body, even an expired one: its blob is retained 7 days. A purged or trimmed body is gone.
    InboxPersonReply Body(string session, long m, Func<MailboxEntry, bool> selected)
    {
        if (journal.Mailbox(session).FirstOrDefault(e => e.M == m && selected(e)) is not { } e) { return new(Refused: "no-such-message"); }
        return Frame(session, e) is { } frame ? Fit(frame + "\n") : new(Refused: "body-unavailable");
    }

    // As the reader frames it, from a verified blob only; control characters are already stripped.
    string? Frame(string session, MailboxEntry e)
    {
        var item = load(e.Id);
        if (item is null || item.Request != e.Id || journal.SameOffer(item, e.Class) != true)
        { log($"inbox body unavailable: session={session} seq=m{e.M} id={e.Id:D}"); return null; }
        var (h, body) = DeliveryEnvelope.Prepare(e.Accepted.Header, item.Body);
        return string.Create(CultureInfo.InvariantCulture,
            $"[ab:from={h.From}|id={h.Id}|seq={h.Seq}|at={h.At:yyyy-MM-ddTHH:mm:sszzz}|pri={h.Priority}|n={h.N}] {body}");
    }

    // Unread and expired bodies into one new private file, at most 8 MiB cut at a message boundary (the rest counted, never
    // loaded). Spill files go after 7 days and at most 10 are kept; the disk floor is the mailbox's. One spill holds the quota.
    InboxPersonReply Spill(string session, Func<MailboxEntry, bool> selected) { lock (SpillGate) { return SpillOne(session, selected); } }

    // Deletes spill files 7 days old; spill runs it first, and activation (#5865) at start and on a timer.
    internal void Sweep()
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var old in Directory.Exists(spillFolder) ? Directory.GetFiles(spillFolder, "*.txt") : [])
        {
            try { if (now - File.GetLastWriteTimeUtc(old) >= SpillRetention) { File.Delete(old); } }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { log($"inbox spill cleanup failed ({x.GetType().Name})"); }
        }
    }

    InboxPersonReply SpillOne(string session, Func<MailboxEntry, bool> selected)
    {
        var folder = PrivateFolder.Ensure(spillFolder, "the inbox spill folder", "no spill file is written");
        var now = time.GetUtcNow();
        Sweep();
        if (freeDisk() < diskFloor) { log("inbox spill refused: reason=lowDisk"); return new(Refused: "lowDisk"); }
        if (Directory.GetFiles(folder, "*.txt").Length >= SpillFiles) { log("inbox spill refused: reason=spill-quota"); return new(Refused: "spill-quota"); }
        var entries = journal.Mailbox(session).Where(e => State(e) is "unread" or "expired" && selected(e)).ToArray();
        if (entries.Length == 0) { return new("no messages\n"); }
        var path = Path.Combine(folder, $"{session}-{Guid.NewGuid():N}.txt");
        var (written, omitted, gone, bytes, kept) = (0, 0, 0, 0L, false);
        try
        {
            using var file = PrivateFolder.CreateNew(path);
            for (var i = 0; i < entries.Length; i++)
            {
                if (Frame(session, entries[i]) is not { } frame) { gone++; continue; }
                var data = Encoding.UTF8.GetBytes(frame + "\n\n");
                if (bytes + data.Length > SpillBytes - NoteBytes) { omitted = entries.Length - i; break; }
                file.Write(data);
                (bytes, written) = (bytes + data.Length, written + 1);
            }
            file.Write(Encoding.UTF8.GetBytes((omitted > 0 ? $"omitted={omitted} (8 MiB spill cap)\n" : "") + Gone(gone)));
            file.Flush(true); kept = written > 0;
        }
        finally
        {
            // A failed or empty spill leaves no file behind.
            try { if (!kept) { File.Delete(path); } }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { log($"inbox spill cleanup failed ({x.GetType().Name})"); }
        }
        if (!kept) { log("inbox spill refused: reason=body-unavailable"); return new(Refused: "body-unavailable"); }
        File.SetLastWriteTimeUtc(path, now.UtcDateTime);
        log($"inbox spill: session={session} count={written} omitted={omitted} unavailable={gone}");
        return new(path + "\n" + Gone(gone));
    }

    // A body purged or trimmed after the listing was read is named, never silently left out.
    static string Gone(int n) => n > 0 ? $"unavailable={n} (body gone)\n" : "";

    InboxPersonReply Purge(string session, Func<MailboxEntry, bool> selected)
    {
        var (purged, skipped, first, last) = store.Purge(session, selected, () => served(session));
        return new(string.Create(CultureInfo.InvariantCulture, $"purged={purged} skipped={skipped}{(purged > 0 ? $" seq=m{first}-m{last}" : "")}\n"));
    }

    // Skips the backoff only: a pending ring is never typed over, and expiry (sparing served pages) runs under the ring's lock.
    InboxPersonReply Ring(string session) => live(session) is not { } at ? new(Refused: "no-live-session")
        : ringer.Ring(at.Target, at.Position, () => served(session)) switch { "rung" => new("rung\n"), var refused => new(Refused: refused) };
}
