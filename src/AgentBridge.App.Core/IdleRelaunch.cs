using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// #8272 app half (#8397, D3a/D4): once the hosts serve a newer slot, the app quits and starts again from the stable
// entry so it runs that slot too. Nothing here decides THAT the app moves; the supervisor slice (#8401) does, and calls
// Due for WHEN, Lands off the UI thread for WHETHER the start would reach another folder, then Carry and Store.Save
// on the UI thread just before it quits. Nothing blocks a relaunch: what a restart cannot keep is recorded and listed
// to the person afterwards in plain words.
public static class IdleRelaunch
{
    public const string FileName = "relaunch-drafts.json";
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Latest = TimeSpan.FromMinutes(10);
    const long MostBytes = 4 * 1024 * 1024;

    public enum Why { NotInFront, NoInput, Latest }

    // D4, "when I'm not using it": at once when the window is not in front; otherwise 30 s after the last input; in any
    // case 10 minutes after `since` (when the newer slot became the hosts'). These are the only waits: every call
    // returns a time, never "not now". A time not after `now` is now. An input stamped later than now counts as now.
    public static (DateTimeOffset At, Why Why) Due(DateTimeOffset now, bool windowInFront, DateTimeOffset lastInput, DateTimeOffset since)
    {
        if (!windowInFront) { return (now, Why.NotInFront); }
        var quiet = (lastInput > now ? now : lastInput) + Quiet;
        var latest = since + Latest;
        var (at, why) = quiet <= latest ? (quiet, Why.NoInput) : (latest, Why.Latest);
        return (at > now ? at : now, why);
    }

    // Whether the stable entry would start a folder other than the app's own: the pointer's current slot, pinned and
    // verified by the strict read, with no repair and no fallback (a slot that needs either is not landed on). Reads
    // and hashes the slot's files, so it is called off the UI thread. False without a pointer.
    public static bool Lands(string root, string appFolder)
    {
        try
        {
            using var snapshot = new SlotPointer(root).Read();
            return snapshot is not null && !string.Equals(Folder(snapshot.Directory), Folder(appFolder), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (SlotPointer.Damaged(e)) { return false; }
    }

    static string Folder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // What a restart keeps (each card's reply words, by session) and what it cannot, each in plain words. `open` names
    // the app's other unsaved surfaces (the Launch form, Settings, a dialog) in the caller's words.
    public static Carried Carry(IEnumerable<SessionCardViewModel> cards, IEnumerable<Deliveries> deliveries, IEnumerable<string>? open = null)
    {
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        var lost = new List<string>();
        foreach (var card in cards)
        {
            var title = $"\u201C{card.Title}\u201D";
            if (card.Reply is { } reply)
            {
                if (reply.Text.Length > 0) { kept[card.Id] = reply.Text; }
                if (reply.Attachments.Count > 0) { lost.Add($"{Count(reply.Attachments.Count, "file")} attached to your reply in {title}"); }
                if (reply.Preparing) { lost.Add($"a file still being added to your reply in {title}"); }
                if (reply.Failed) { lost.Add($"a reply in {title} that had failed to send"); }
            }
            if (card.HasParkedDraft) { lost.Add($"a reply set aside in {title}"); }
            if (card.Question?.HasDraft == true) { lost.Add($"an answer you were writing in {title}"); }
            if (card.OrphanText is not null) { lost.Add($"words kept from a question that had gone in {title}"); }
            if (card.FleetName?.HasDraft == true) { lost.Add($"a fleet name you were typing in {title}"); }
        }
        if (deliveries.Any(d => d.AnyOnItsWay)) { lost.Add("an answer or reply still on its way; check that it arrived"); }
        lost.AddRange(open ?? []);
        return new(kept, lost);
    }

    public sealed record Carried(IReadOnlyDictionary<string, string> Drafts, IReadOnlyList<string> Lost);

    static string Count(int n, string what) => n == 1 ? $"a {what}" : $"{n} {what}s";

    // The words shown after a restart, within `most` characters (a tray balloon holds 255); the log has the whole list.
    public static string Sentence(IReadOnlyList<string> lost, int most = 255)
    {
        const string head = "The app restarted for an update and could not keep: ";
        for (var shown = lost.Count; shown > 0; shown--)
        {
            var more = lost.Count - shown;
            var text = head + string.Join("; ", lost.Take(shown)) + (more > 0 ? $"; and {more} more (see the app's log)." : ".");
            if (text.Length <= most) { return text; }
        }
        var all = $"The app restarted for an update and could not keep {Count(lost.Count, "thing")} (see the app's log).";
        return all.Length <= most ? all : all[..most];
    }

    // The profile's saved file: written whole before the app quits; on the next start its words go back into their
    // cards' empty reply boxes and what was lost is said once. A damaged file never blocks: it is said, and replaced.
    public sealed class Store
    {
        readonly string path;
        readonly Dictionary<string, string> pending = new(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, string> Pending => pending;
        // What the last restart could not keep, still to be said; and whether the file was found damaged.
        public IReadOnlyList<string> Lost { get; private set; } = [];
        public bool Damaged { get; }

        public Store(string folder)
        {
            path = Path.Combine(folder, FileName);
            try
            {
                if (Read(path) is { } saved)
                {
                    foreach (var (id, text) in saved.Drafts) { pending[id] = text; }
                    Lost = saved.Lost;
                }
            }
            catch (Exception e) when (e is JsonException || SlotPointer.Damaged(e)) { Damaged = true; }
        }

        sealed record File_(
            [property: JsonPropertyName("drafts")] Dictionary<string, string>? Drafts,
            [property: JsonPropertyName("lost")] List<string>? Lost);

        static (Dictionary<string, string> Drafts, List<string> Lost)? Read(string path)
        {
            SlotPointer.NoLinks(path);
            if (!File.Exists(path)) { return null; }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MostBytes) { throw new InvalidDataException("Saved drafts are too large."); }
            var saved = JsonSerializer.Deserialize<File_>(file) ?? throw new InvalidDataException("Saved drafts are missing.");
            var drafts = saved.Drafts ?? [];
            var lost = saved.Lost ?? [];
            if (drafts.Any(d => d.Key is null || d.Value is null) || lost.Any(l => l is null)) { throw new InvalidDataException("A saved draft is missing."); }
            return (drafts, lost);
        }

        // Just before the quit, on the UI thread: this restart's words over any still waiting from an earlier one, and
        // what it could not keep added to any not yet said. A damaged file is replaced.
        public void Save(Carried carried)
        {
            var drafts = new Dictionary<string, string>(pending, StringComparer.Ordinal);
            foreach (var (id, text) in carried.Drafts) { drafts[id] = text; }
            Write(drafts, [.. Lost, .. carried.Lost]);
        }

        // The lost list, to say once after the start; null when there is nothing to say. Cleared from the file first,
        // so it is said at most once. A damaged file is said as such.
        public string? TakeLost()
        {
            if (Damaged)
            {
                Kept(pending, []);
                return "The app restarted for an update, but what it saved before the restart could not be read, so any reply you were writing was not put back.";
            }
            if (Lost.Count == 0) { return null; }
            var words = Sentence(Lost);
            Lost = [];
            Kept(pending, []);
            return words;
        }

        // Into a card's empty reply box only: words typed since are never replaced, and what is not put back stays
        // saved for a later look. Returns how many were put back.
        public int Restore(IEnumerable<SessionCardViewModel> cards)
        {
            if (pending.Count == 0) { return 0; }
            var restored = 0;
            foreach (var card in cards)
            {
                if (card.Reply is not { Text.Length: 0 } reply || !pending.TryGetValue(card.Id, out var text)) { continue; }
                reply.Text = text;
                pending.Remove(card.Id);
                restored++;
            }
            if (restored > 0) { Kept(pending, [.. Lost]); }
            return restored;
        }

        // After the start the file is only tidied: a write that fails leaves it as it was, to be tidied next time.
        void Kept(Dictionary<string, string> drafts, List<string> lost)
        {
            try { Write(drafts, lost); }
            catch (Exception e) when (SlotPointer.Damaged(e)) { }
        }

        void Write(Dictionary<string, string> drafts, List<string> lost)
        {
            SlotPointer.NoLinks(path);
            if (drafts.Count == 0 && lost.Count == 0) { File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new File_(drafts, lost)));
            File.Move(temp, path, overwrite: true);
        }
    }
}
