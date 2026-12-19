using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// #8272 app half (#8397, D3a/D4): once the hosts serve a newer slot, the app quits and starts again from the stable
// entry so it runs that slot too. Nothing here decides THAT the app moves; the supervisor slice (#8401) does: it calls
// Lands off the UI thread once per pointer generation for WHETHER the start would reach another folder, Attempt so a
// generation is never tried twice, Due for WHEN, then Carry and Store.Save on the UI thread just before it quits.
// Nothing blocks a relaunch: what a restart cannot keep is recorded and shown in the window afterwards in plain words.
public static class IdleRelaunch
{
    public const string FileName = "relaunch-drafts.json";
    public const string AttemptFileName = "relaunch-attempt";
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Latest = TimeSpan.FromMinutes(10);
    const long MostBytes = 4 * 1024 * 1024;

    // Now: the time worked out had already passed.
    public enum Why { NotInFront, NoInput, Latest, Now }

    // D4, "when I'm not using it": at once when the window is not in front; otherwise 30 s after the last input; in any
    // case 10 minutes after `since` (when the newer slot became the hosts'). These are the only waits: every call
    // returns a time, never "not now". A time not after `now` is now. A stamp later than now (the clock went back)
    // counts as now, so the bound never moves past now + 10 minutes.
    // In front: on screen, and the foreground window is this app's (its own pickers and dialogs included); a locked
    // or disconnected session is not in front. lastInput: this app's own keys and pointer, not the machine's.
    // The caller keeps the first time returned for an unchanged (lastInput, since) instead of asking again each look.
    public static (DateTimeOffset At, Why Why) Due(DateTimeOffset now, bool windowInFront, DateTimeOffset lastInput, DateTimeOffset since)
    {
        if (!windowInFront) { return (now, Why.NotInFront); }
        var quiet = Plus(lastInput > now ? now : lastInput, Quiet);
        var latest = Plus(since > now ? now : since, Latest);
        var (at, why) = quiet <= latest ? (quiet, Why.NoInput) : (latest, Why.Latest);
        return at > now ? (at, why) : (now, Why.Now);
    }

    static DateTimeOffset Plus(DateTimeOffset at, TimeSpan by)
    {
        try { return at + by; }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.MaxValue; }
    }

    public enum Landing { NoPointer, Same, Elsewhere, Unusable }

    // What a start from the stable entry would reach, with the pointer's generation; Reason says why a pointer could
    // not be used, for the supervisor to say and report (a hold is never silent).
    public sealed record Look(Landing Kind, long? Generation = null, string? Reason = null);

    // Whether the stable entry would start a folder other than the app's own: the pointer's current slot, pinned and
    // verified by the strict read, with no repair and no fallback (a slot that needs either is Unusable). It reads and
    // hashes the slot's files and may write the slot's <slot>.verified.json: call it off the UI thread, once per
    // pointer generation, never per look.
    public static Look Lands(string root, string appFolder)
    {
        try
        {
            using var snapshot = new SlotPointer(root).Read();
            if (snapshot is null) { return new(Landing.NoPointer); }
            var same = string.Equals(Folder(snapshot.Directory), Folder(appFolder), StringComparison.OrdinalIgnoreCase);
            return new(same ? Landing.Same : Landing.Elsewhere, snapshot.Generation);
        }
        catch (Exception e) when (e is JsonException || SlotPointer.Damaged(e)) { return new(Landing.Unusable, null, $"{e.GetType().Name}: {e.Message}"); }
    }

    static string Folder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // A relaunch is tried at most once per pointer generation (a start that lands back on the same folder, as one from
    // a transaction record's last-healthy slot does, would otherwise swap the window at every look). True records the
    // generation and lets this one go; false when it was tried already, or the record cannot be read or written.
    public static bool Attempt(string folder, long generation)
    {
        var path = Path.Combine(folder, AttemptFileName);
        try
        {
            SlotPointer.NoLinks(path);
            if (File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var tried)
                && tried >= generation) { return false; }
            WriteWhole(path, System.Text.Encoding.UTF8.GetBytes(generation.ToString(CultureInfo.InvariantCulture)));
            return true;
        }
        catch (Exception e) when (SlotPointer.Damaged(e)) { return false; }
    }

    public sealed record Draft([property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("text")] string Text);

    // What a restart keeps (each card's reply words, by session) and what it cannot, each in plain words. `open` names
    // the app's other unsaved surfaces (the Launch form, Settings, a dialog) in the caller's words.
    // The same session id can live on two hosts, so a draft is keyed by both.
    public static string Key(string host, string id) => host + "/" + id;

    static string Key(SessionCardViewModel card) => Key(card.HostKey, card.Id);

    public static Carried Carry(IEnumerable<SessionCardViewModel> cards, IEnumerable<Deliveries> deliveries, IEnumerable<string>? open = null)
    {
        var kept = new Dictionary<string, Draft>(StringComparer.Ordinal);
        var lost = new List<string>();
        var named = 0;
        foreach (var card in cards)
        {
            var title = $"\u201C{card.Title}\u201D";
            var words = "";
            if (card.Reply is { } reply)
            {
                words = reply.Text;
                if (reply.Pending)
                {
                    // Its words may already be with the host: only what was typed beyond them goes back.
                    named++;
                    if (reply.SentText is { } sent && words.StartsWith(sent, StringComparison.Ordinal)) { words = words[sent.Length..].TrimStart(); }
                    lost.Add($"a reply on its way in {title}; check that it arrived");
                }
                else if (reply.Failed)
                {
                    if (reply.SentText is { } sent && !words.StartsWith(sent, StringComparison.Ordinal)) { words = words.Length > 0 ? sent + "\n\n" + words : sent; }
                    lost.Add(reply.SentFiles > 0
                        ? $"a reply in {title} that had failed to send: its words are back, its files are not"
                        : $"a reply in {title} that had failed to send: its words are back; send it again");
                }
                if (reply.Attachments.Count > 0) { lost.Add($"{Count(reply.Attachments.Count, "file")} attached to your reply in {title}"); }
                if (reply.Preparing) { lost.Add($"a file still being added to your reply in {title}"); }
            }
            // A reply set aside while the host could not take replies: its words are kept when nothing else is.
            if (card.Parked is { HasDraft: true } parked)
            {
                if (words.Length == 0 && parked.Text.Length > 0 && parked.Attachments.Count == 0) { words = parked.Text; }
                else { lost.Add($"a reply set aside in {title}"); }
            }
            if (words.Length > 0) { kept[Key(card)] = new(card.Title, words); }
            if (card.Question?.InFlight == true) { named++; lost.Add($"an answer on its way in {title}; check that it arrived"); }
            if (card.Question?.HasDraft == true) { lost.Add($"an answer you were writing in {title}"); }
            if (card.OrphanText is not null) { lost.Add($"words kept from a question that had gone in {title}"); }
            if (card.FleetName?.HasDraft == true) { lost.Add($"a fleet name you were typing in {title}"); }
        }
        if (deliveries.Sum(d => d.OnItsWay) > named) { lost.Add("an answer, reply or stop still on its way; check that it arrived"); }
        lost.AddRange(open ?? []);
        return new(kept, lost);
    }

    public sealed record Carried(IReadOnlyDictionary<string, Draft> Drafts, IReadOnlyList<string> Lost);

    static string Count(int n, string what) => n == 1 ? $"a {what}" : $"{n} {what}s";

    // The words shown after a restart, within `most` characters (a tray balloon holds 255); the window has the whole list.
    public static string Sentence(IReadOnlyList<string> lost, int most = 255)
    {
        const string head = "The app restarted for an update and could not keep: ";
        for (var shown = lost.Count; shown > 0; shown--)
        {
            var more = lost.Count - shown;
            var text = head + string.Join("; ", lost.Take(shown)) + (more > 0 ? $"; and {more} more (open the window to see them)." : ".");
            if (text.Length <= most) { return text; }
        }
        var all = $"The app restarted for an update and could not keep {Count(lost.Count, "thing")} (open the window to see them).";
        return all.Length <= most ? all : all[..most];
    }

    public const string DamagedSentence = "The app restarted for an update, but what it saved before the restart could not be read, so any reply you were writing was not put back.";

    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Replaced whole: a unique temporary file, flushed to disk, then moved over; the temporary file never stays.
    static void WriteWhole(string path, byte[] bytes)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public enum Reading
    {
        None,     // no file
        Kept,     // drafts saved for this start, waiting for their boxes
        Stale,    // drafts saved for another start: listed as lost by session, their words removed
        Refused,  // a link in the path: not read and not touched
        Unread,   // the file could not be opened this time: not touched
        Damaged,  // the content could not be used: removed
    }

    // The profile's saved file, written whole before the app quits. Only the start that follows the save (it carries
    // the save's token in --relaunched) puts its words back, into empty reply boxes; when the restore window ends,
    // what was not put back is listed as lost and its words removed, so no draft text stays at rest past that. What
    // was lost is shown until the person dismisses it; the file is cleared then. The constructor reads the disk: call
    // it off the UI thread.
    public sealed class Store
    {
        readonly string path;
        readonly string? token;
        readonly Dictionary<string, Draft> pending = new(StringComparer.Ordinal);
        List<string> lost = [];
        bool damaged;

        public IReadOnlyDictionary<string, Draft> Pending => pending;
        public IReadOnlyList<string> Lost => lost;
        public Reading Outcome { get; }

        // What to show: the damaged sentence (only on the start that follows a save), else the lost list; null when
        // there is nothing to say.
        public string? Notice => damaged ? DamagedSentence : lost.Count > 0 ? Sentence(lost, int.MaxValue) : null;
        // The same within a tray balloon.
        public string? Balloon => damaged ? DamagedSentence : lost.Count > 0 ? Sentence(lost) : null;

        public Store(string folder, string? token = null)
        {
            path = Path.Combine(folder, FileName);
            this.token = token;
            Outcome = Load(folder);
        }

        sealed record Saved(
            [property: JsonPropertyName("token")] string? Token,
            [property: JsonPropertyName("drafts")] Dictionary<string, Draft>? Drafts,
            [property: JsonPropertyName("lost")] List<string>? Lost);

        Reading Load(string folder)
        {
            try
            {
                SlotPointer.NoLinks(path);
                foreach (var leftover in Directory.EnumerateFiles(folder, FileName + ".*.tmp")) { File.Delete(leftover); }
            }
            catch (InvalidDataException) { return Reading.Refused; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Saved? saved;
            for (var tries = 1; ; tries++)
            {
                try
                {
                    saved = Read();
                    break;
                }
                catch (FileNotFoundException) { return Reading.None; }
                catch (DirectoryNotFoundException) { return Reading.None; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (tries == 3) { return Reading.Unread; }
                    Thread.Sleep(200);
                }
                catch (Exception e) when (e is JsonException or InvalidDataException)
                {
                    try { File.Delete(path); }
                    catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
                    damaged = token is not null;
                    return Reading.Damaged;
                }
            }
            if (saved is null) { return Reading.None; }
            lost = saved.Lost!;
            if (token is not null && saved.Token == token)
            {
                foreach (var (id, draft) in saved.Drafts!) { pending[id] = draft; }
                return Reading.Kept;
            }
            if (saved.Drafts!.Count == 0) { return Reading.Kept; }
            lost.AddRange(saved.Drafts.Values.Select(NotPutBack));
            Tidy();
            return Reading.Stale;
        }

        Saved? Read()
        {
            if (!File.Exists(path)) { return null; }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MostBytes) { throw new InvalidDataException("Saved drafts are too large."); }
            var saved = JsonSerializer.Deserialize<Saved>(file, Json) ?? throw new InvalidDataException("Saved drafts are missing.");
            if (saved.Drafts?.Any(d => d.Key is null || d.Value?.Title is null || d.Value.Text is null) == true || saved.Lost?.Any(l => l is null) == true)
            { throw new InvalidDataException("A saved draft is missing."); }
            return saved with { Drafts = saved.Drafts ?? [], Lost = saved.Lost ?? [] };
        }

        static string NotPutBack(Draft draft) => $"words you were writing in \u201C{draft.Title}\u201D";

        // Just before the quit, on the UI thread: this restart's words over any still waiting from an earlier one, and
        // what it could not keep added to any not yet seen; within the reader's bound (the largest drafts go first,
        // listed). False when the file could not be written: nothing is kept then, and the caller still relaunches.
        public bool Save(Carried carried, string saveToken)
        {
            var drafts = new Dictionary<string, Draft>(pending, StringComparer.Ordinal);
            foreach (var (id, draft) in carried.Drafts) { drafts[id] = draft; }
            List<string> all = [.. lost, .. carried.Lost];
            try
            {
                Write(saveToken, drafts, all);
                return true;
            }
            catch (Exception e) when (SlotPointer.Damaged(e)) { return false; }
        }

        // Into a card's empty reply box only: words typed since are never replaced. Returns how many were put back.
        public int Restore(IEnumerable<SessionCardViewModel> cards)
        {
            if (pending.Count == 0) { return 0; }
            var restored = 0;
            foreach (var card in cards)
            {
                if (card.Reply is not { Text.Length: 0 } reply || !pending.TryGetValue(Key(card), out var draft)) { continue; }
                reply.Text = draft.Text;
                pending.Remove(Key(card));
                restored++;
            }
            if (restored > 0) { Tidy(); }
            return restored;
        }

        // The restore window has closed: what was not put back is listed, by session, and its words removed.
        // True when anything was added to the list.
        public bool EndRestore()
        {
            if (pending.Count == 0) { return false; }
            lost.AddRange(pending.Values.Select(NotPutBack));
            pending.Clear();
            Tidy();
            return true;
        }

        // The person has seen the notice: it is not said again, and the file goes.
        public void Dismiss()
        {
            damaged = false;
            lost = [];
            Tidy();
        }

        // After the start the file is only tidied: a write that fails leaves it, to be tidied by a later start.
        void Tidy()
        {
            try { Write(token, pending, lost); }
            catch (Exception e) when (SlotPointer.Damaged(e)) { }
        }

        void Write(string? writeToken, Dictionary<string, Draft> drafts, List<string> lines)
        {
            SlotPointer.NoLinks(path);
            if (drafts.Count == 0 && lines.Count == 0) { File.Delete(path); return; }
            drafts = new(drafts, StringComparer.Ordinal);
            lines = [.. lines];
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(writeToken, drafts, lines), Json);
            while (bytes.Length > MostBytes && (drafts.Count > 0 || lines.Count > 1))
            {
                if (drafts.Count > 0)
                {
                    var largest = drafts.MaxBy(d => d.Value.Text.Length);
                    drafts.Remove(largest.Key);
                    lines.Add(NotPutBack(largest.Value) + " (too long to keep)");
                }
                else { lines.RemoveAt(lines.Count - 1); }
                bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(writeToken, drafts, lines), Json);
            }
            WriteWhole(path, bytes);
        }
    }
}
