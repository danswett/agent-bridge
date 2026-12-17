using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Delivery.Control;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// Durably ingest complete frames before output, record emission after output flush, then commit (#6400).
// The session lock serializes readers; unconfirmed emit intents replay flagged, emitted frames dedupe. Neither proves processing.
internal sealed class InboxIngestLog : IDisposable
{
    internal static readonly AsyncLocal<Action<string>?> SyncDirectory = new();
    const string Empty = "No unread messages.\n\n";
    static readonly string[] Classes = ["owner", "system", "agent"];
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    readonly string path;
    readonly string? ancestor;
    readonly TimeProvider time;
    readonly HashSet<string> ingested = new(StringComparer.Ordinal), intended = new(StringComparer.Ordinal), emitted = new(StringComparer.Ordinal), paged = new(StringComparer.Ordinal);
    readonly FileStream held;

    internal InboxIngestLog(string profile, string session, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        var folder = Path.GetFullPath(Path.Combine(profile, "inbox-ingest"));
        ancestor = OperatingSystem.IsWindows() ? Path.GetDirectoryName(folder) : null;
        while (ancestor is not null && !Directory.Exists(ancestor)) { ancestor = Path.GetDirectoryName(ancestor); }
        PrivateFolder.Ensure(folder, "the inbox ingest folder", "no message is ingested or committed");
        // Keyed by the short id, so a read by the full id and one by its short id share one lock and one ledger.
        var key = AgentBridge.Protocol.FleetSessionId.Short(session) ?? session;
        path = Path.Combine(folder, Name(key));
        held = Hold(path + ".lock");
        try { Adopt(Path.Combine(folder, Name(session))); Load(); Sweep(folder); } catch { held.Dispose(); throw; }
    }

    static string Name(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".log";

    // A ledger from before the short-id key moves over under both locks, so what it saw printed still dedupes.
    void Adopt(string legacy)
    {
        if (legacy == path || !File.Exists(legacy) || File.Exists(path)) { return; }
        using var _ = Hold(legacy + ".lock");
        if (File.Exists(legacy) && !File.Exists(path)) { File.Move(legacy, path); Publish(); }
    }

    public void Dispose() => held.Dispose();

    // Sweep idle logs and crash-left temps under their locks. Keep lock files: deleting one could split a session's lock.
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
        { try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException) when (tries < 20) { Thread.Sleep(50); } }
    }

    // Drop emitted frames (including parts of emitted wholes), sync ingestion, and retain the summary and end line.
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
            paged.Add(key);
            if (emitted.Contains(key) || emitted.Contains(key.Split('|')[0]) || shown.Any(s => s.Key == key)) { changed = true; continue; }
            if (ingested.Add(key)) { records.Append(Record("i", now.ToString(CultureInfo.InvariantCulture), cls!, key, line)); }
            var replay = intended.Contains(key) || intended.Contains(key.Split('|')[0]);
            if (intended.Add(key)) { records.Append(Record("o", key)); } // emit intent must be durable before any output
            changed |= replay;
            shown.Add((cls!, key, replay ? line.Insert(line.IndexOf("] ", StringComparison.Ordinal), "|replay=true") : line));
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

    internal void MarkEmitted(IEnumerable<string> keys) => Append(string.Concat(keys.Where(emitted.Add).Select(key => Record("e", key))));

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
        // Even complete recovered records may still be only in the OS cache after a crash.
        if (records.Length == 0 && ingested.All(emitted.Contains)) { return; }
        using var stream = File.Exists(path) ? new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read) : PrivateFolder.CreateNew(path);
        stream.Write(Encoding.UTF8.GetBytes(records));
        stream.Flush(flushToDisk: true);
        Publish();
    }

    void Publish()
    {
        for (var dir = Path.GetDirectoryName(path); dir is not null; dir = dir == ancestor ? null : Path.GetDirectoryName(dir))
        { (SyncDirectory.Value ?? ControlJournal.SyncDirectory)(dir); }
    }

    void Load()
    {
        if (!File.Exists(path)) { return; }
        var (cutoff, expired) = (time.GetUtcNow().Subtract(Retention).ToUnixTimeMilliseconds(), false);
        foreach (var f in File.ReadLines(path).Select(line => line.Split('\t')))
        {
            if (f is ["i", var ms, _, var key, _, ""] && long.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out var at)) { if (at >= cutoff) { ingested.Add(key); } else { expired = true; } }
            else if (f is ["o", var intent, ""]) { intended.Add(intent); }
            else if (f is ["e", var done, ""]) { emitted.Add(done); }
        }
        intended.IntersectWith(ingested); emitted.IntersectWith(ingested); if (expired) { Compact(); } // keys only, streamed; expired bodies go even if no commit lands
    }

    // Called with this read's page only after its commit is confirmed: the host never serves those messages again, so the log is
    // rewritten, streaming, without their records or expired ones. A whole message the host later split keeps its record until it
    // expires, so parts still uncommitted stay deduped. A failed rewrite keeps the old log; a crash-left temp is swept.
    internal void Compact()
    {
        try
        {
            if (!File.Exists(path)) { return; }
            File.Delete(path + ".tmp");
            using (var stream = PrivateFolder.CreateNew(path + ".tmp"))
            {
                foreach (var line in File.ReadLines(path).Where(l => (l.Split('\t') is ["i", _, _, var k, _, ""] ? k : l.Split('\t') is ["e" or "o", var d, ""] ? d : null) is { } key
                    && ingested.Contains(key) && !paged.Contains(key))) { stream.Write(Encoding.UTF8.GetBytes("\n" + line)); }
                stream.Flush(flushToDisk: true);
            }
            File.Move(path + ".tmp", path, overwrite: true);
            Publish();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
