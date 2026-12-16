namespace AgentBridge.Host.Delivery;

// Chief (Dec 15): text an end left untyped in a session's input box, kept in the profile's own folder (private to this user) so the person
// can recover it. One file per end, named by when and which session; only the newest Kept are kept. Nothing here is ever submitted.
public static class EndedDrafts
{
    public const int MaxCharacters = 64 * 1024;
    public const int Kept = 100;
    public const string PartialNote = "(The top of this draft was scrolled out of view when the session was ended, so it is not kept.)";

    // Returns the file written.
    public static string Save(string folder, string session, string text, bool partial, DateTimeOffset at)
    {
        Directory.CreateDirectory(folder);
        var id = new string(session.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(64).ToArray());
        var path = Path.Combine(folder, $"{at.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{(id.Length > 0 ? id : "session")}.txt");
        var body = (partial ? PartialNote + "\n" : "") + (text.Length > MaxCharacters ? text[..MaxCharacters] : text);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, body);
        File.Move(temporary, path, overwrite: true);
        foreach (var old in Directory.GetFiles(folder, "*.txt").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(Kept))
        {
            try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return path;
    }
}
