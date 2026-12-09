using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// The consumer side of the ack boundary (#6400, docs/design/doorbell-mailbox-delivery.md). A reader door records each
// frame whole and durably (ingested) before it prints it (emitted) and before it commits the page (the host's claim ends);
// what the model then does with it (processed) is never claimed. A frame already ingested and emitted is dropped from
// later pages, so a page served again before its commit landed shows each body once; a frame ingested but never emitted
// stays on its uncommitted page and is emitted when the host serves it again. One reader of a session holds the log at a
// time, from loading it until its emission is recorded. Private to the user, kept for 7 days.
internal sealed class InboxIngestLog : IDisposable
{
    const string Empty = "No unread messages.\n\n";
    static readonly string[] Classes = ["owner", "system", "agent"];
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    readonly string path;
    readonly TimeProvider time;
    readonly Dictionary<string, (long At, string Class, string Frame)> ingested = new(StringComparer.Ordinal);
    readonly HashSet<string> emitted = new(StringComparer.Ordinal);
    readonly FileStream held;

    // profile: the profile folder; one log per session there. Throws IOException when the log cannot be kept private.
    internal InboxIngestLog(string profile, string session, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        var folder = PrivateFolder.Ensure(Path.Combine(profile, "inbox-ingest"), "the inbox ingest folder", "no message is ingested or committed");
        path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32] + ".log");
        held = Hold(path + ".lock");
        try { Load(); Sweep(folder); } catch { held.Dispose(); throw; }
    }

    public void Dispose() => held.Dispose();

    // A session never read again never reopens its log, so each reader deletes other sessions' logs, and temps a crash left mid-compaction,
    // idle past retention, under their own lock and only if still idle once it is held. Their empty lock files stay: deleting one could split a session's lock.
    void Sweep(string folder)
    {
        var cutoff = time.GetUtcNow().Subtract(Retention).UtcDateTime;
        foreach (var other in new[] { "*.log", "*.log.tmp" }.SelectMany(p => Directory.EnumerateFiles(folder, p)).Where(f => f != path && File.GetLastWriteTimeUtc(f) < cutoff))
        {
            try { using var _ = new FileStream((other.EndsWith(".tmp", StringComparison.Ordinal) ? other[..^4] : other) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); if (File.GetLastWriteTimeUtc(other) < cutoff) { File.Delete(other); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Waits about a second for another reader of the session, then gives up with an IOException.
    static FileStream Hold(string file)
    {
        for (var tries = 0; ; tries++)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (tries < 20) { Thread.Sleep(50); }
        }
    }

    // The page as it may be emitted, and the keys of its frames: frames already emitted (whole, or the whole message a part
    // belongs to) are dropped and new ones are made durable first. The summary and end line stay.
    internal (string Text, string[] Keys) Admit(string page)
    {
        var cut = page.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (cut < 0) { return (page, []); }
        var (cls, held) = ((string?)null, "");
        var (now, changed) = (time.GetUtcNow().ToUnixTimeMilliseconds(), false);
        var (shown, records) = (new List<(string Class, string Key, string Frame)>(), new StringBuilder());
        foreach (var line in page[..cut].Split('\n'))
        {
            if (line.StartsWith("[ab:section=", StringComparison.Ordinal) && line.EndsWith(']')) { cls = line[12..^1]; continue; }
            if (line.StartsWith("[ab:held=", StringComparison.Ordinal)) { held = line + "\n\n"; continue; }
            if (!line.StartsWith("[ab:from=", StringComparison.Ordinal)) { continue; }
            // Never expected; this page is then emitted as served rather than blocking every later read.
            if (!Classes.Contains(cls) || Key(line) is not { } key) { return (page, []); }
            if (emitted.Contains(key) || emitted.Contains(key.Split('|')[0]) || shown.Any(s => s.Key == key)) { changed = true; continue; }
            if (ingested.TryAdd(key, (now, cls!, line))) { records.Append(Record("i", now.ToString(CultureInfo.InvariantCulture), cls!, key, line)); }
            shown.Add((cls!, key, line));
        }
        Append(records.ToString());
        if (!changed) { return (page, shown.Select(s => s.Key).ToArray()); }
        var text = new StringBuilder();
        foreach (var c in Classes.Where(c => shown.Any(s => s.Class == c)))
        {
            text.Append(MailboxReader.Heading(c));
            foreach (var s in shown.Where(s => s.Class == c)) { text.Append(s.Frame).Append("\n\n"); }
        }
        // The held line stays where MailboxReader put it; a page of only held ones starts with it, never "No unread messages."
        return ((shown.Count == 0 && held.Length == 0 ? Empty : text.Append(held).ToString()) + page[(cut + 2)..], shown.Select(s => s.Key).ToArray());
    }

    // Called once the emitted text was flushed, before the commit.
    internal void MarkEmitted(IEnumerable<string> keys)
    {
        var records = new StringBuilder();
        foreach (var key in keys.Where(emitted.Add)) { records.Append(Record("e", key)); }
        Append(records.ToString());
    }

    // The head's id, and its part for a part frame; a body never holds "[ab:" or a line break (DeliveryEnvelope.NormalizeBody).
    static string? Key(string frame)
    {
        var end = frame.IndexOf("] ", StringComparison.Ordinal);
        if (end < 0) { return null; }
        var fields = frame[4..end].Split('|');
        var id = fields.FirstOrDefault(f => f.StartsWith("id=", StringComparison.Ordinal));
        var part = fields.FirstOrDefault(f => f.StartsWith("part=", StringComparison.Ordinal));
        return id is null ? null : part is null ? id[3..] : $"{id[3..]}|{part}";
    }

    // Tab-separated with a closing tab, so a record torn by a crash never parses; frames hold no tab.
    static string Record(params string[] fields) => "\n" + string.Join('\t', fields) + "\t";

    void Append(string records)
    {
        if (records.Length == 0) { return; }
        using var stream = File.Exists(path) ? new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read) : PrivateFolder.CreateNew(path);
        stream.Write(Encoding.UTF8.GetBytes(records));
        stream.Flush(flushToDisk: true);
    }

    void Load()
    {
        if (!File.Exists(path)) { return; }
        var cutoff = time.GetUtcNow().Subtract(Retention).ToUnixTimeMilliseconds();
        var stale = false;
        foreach (var line in File.ReadAllLines(path))
        {
            var f = line.Split('\t');
            if (f is ["i", var ms, var cls, var key, var frame, ""] && long.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
            {
                if (at < cutoff) { stale = true; } else { ingested.TryAdd(key, (at, cls, frame)); }
            }
            else if (f is ["e", var done, ""]) { emitted.Add(done); }
        }
        emitted.IntersectWith(ingested.Keys);
        if (!stale) { return; }
        var temp = path + ".tmp";
        File.Delete(temp);
        using (var stream = PrivateFolder.CreateNew(temp))
        {
            var kept = string.Concat(ingested.Select(e => Record("i", e.Value.At.ToString(CultureInfo.InvariantCulture), e.Value.Class, e.Key, e.Value.Frame))
                .Concat(emitted.Select(k => Record("e", k))));
            stream.Write(Encoding.UTF8.GetBytes(kept));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
