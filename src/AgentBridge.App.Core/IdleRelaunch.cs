using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// U8c (#6841, D3a): once a switch has committed, a hidden, idle app quits and starts again from the
// stable entry, so it runs the slot its hosts now serve. Nothing typed is lost: the only drafts it may
// carry are words in a reply box, saved first (Store) and put back into that box when its card comes
// again; anything else being written, an editor open, a reply or answer on its way, or a turn running
// keeps it where it is until the next look.
public static class IdleRelaunch
{
    public const string FileName = "relaunch-drafts.json";
    const long MostBytes = 16 * 1024 * 1024;

    // Whether the pointer's slot is not the app's own folder, and no transaction pins the app where it is
    // (a switch still settling starts the app from its last-healthy slot, SlotEntry.Resolve). Metadata only.
    public static bool Moved(string root, string appFolder)
    {
        if (new UpdateTransaction(root).Read() is not null) { return false; }
        return new SlotPointer(root).CurrentDirectory() is { } current
            && !string.Equals(Folder(current), Folder(appFolder), StringComparison.OrdinalIgnoreCase);
    }

    // Whether the stable entry would really start another folder: its launch read falls back to the previous
    // slot when the pointer's slot cannot be used, and relaunching into the same folder would only loop.
    public static bool Lands(string root, string appFolder, Action<string>? log)
    {
        using var snapshot = new SlotPointer(root).Read(log);
        return snapshot is not null
            && !string.Equals(Folder(snapshot.Directory), Folder(appFolder), StringComparison.OrdinalIgnoreCase);
    }

    static string Folder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // Why not now, in plain words, or null when the app may relaunch.
    public static string? Refusal(IEnumerable<SessionCardViewModel> cards, IEnumerable<Deliveries> deliveries, bool windowOpen, bool editing)
    {
        if (windowOpen) { return "its window is open"; }
        if (editing) { return "something is being edited in it"; }
        if (deliveries.Any(d => d.AnyOnItsWay)) { return "an answer or reply in it is still on its way"; }
        foreach (var card in cards)
        {
            if (card.Session.Status == SessionStatus.Working) { return "a turn is running in it"; }
            if (card.Session.Status == SessionStatus.Waiting || card.Session.Question is not null) { return "a question in it is waiting for an answer"; }
            if (card.HasDraft && card.RelaunchDraft is null) { return "something written in it could not be kept across a restart"; }
        }
        return null;
    }

    // What a relaunch saves: each card's reply words, by session.
    public static Dictionary<string, string> Drafts(IEnumerable<SessionCardViewModel> cards) =>
        cards.Where(c => c.RelaunchDraft is not null).ToDictionary(c => c.Id, c => c.RelaunchDraft!);

    // The saved words, in the profile's folder: written whole before the app quits, and each put back once.
    // A damaged file is never overwritten, so a relaunch is refused while it stays.
    public sealed class Store
    {
        readonly string path;
        readonly Dictionary<string, string> pending = [];
        public IReadOnlyDictionary<string, string> Pending => pending;
        public bool Damaged { get; }

        public Store(string folder)
        {
            path = Path.Combine(folder, FileName);
            try { pending = Read(path) ?? []; }
            catch (Exception e) when (e is InvalidDataException or JsonException) { Damaged = true; }
        }

        static Dictionary<string, string>? Read(string path)
        {
            SlotPointer.NoLinks(path);
            if (!File.Exists(path)) { return null; }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MostBytes) { throw new InvalidDataException("Saved drafts are too large."); }
            var drafts = JsonSerializer.Deserialize<Dictionary<string, string>>(file)
                ?? throw new InvalidDataException("Saved drafts are missing.");
            return drafts.Values.Any(v => v is null) ? throw new InvalidDataException("A saved draft is missing.") : drafts;
        }

        public void Save(IReadOnlyDictionary<string, string> drafts)
        {
            if (Damaged) { throw new InvalidDataException("Saved drafts are damaged, so nothing is saved over them."); }
            if (drafts.Count == 0) { return; }
            var merged = new Dictionary<string, string>(pending);
            foreach (var (id, text) in drafts) { merged[id] = text; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SlotFloor.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(merged));
            foreach (var (id, text) in drafts) { pending[id] = text; }
        }

        // Into a card's empty reply box only: words typed since are never replaced, and what is not put back
        // stays saved for a later look. Returns how many were put back.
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
            if (restored == 0) { return 0; }
            if (pending.Count == 0) { File.Delete(path); }
            else { SlotFloor.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(pending)); }
            return restored;
        }
    }
}
