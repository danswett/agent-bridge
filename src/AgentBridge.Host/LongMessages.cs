using System.Text;

namespace AgentBridge.Host;

// u69: a send over agent.send's 4096 characters to a session on this machine. The text is saved whole in the user's own data folder,
// which the receiving agent (this user, this machine) can read, and a short note naming the file is what is sent. Files older than
// a week go whenever another is saved. Another machine cannot read the file, so a long send there is refused, never cut.
public static class LongMessages
{
    public const string Folder = "long-messages";
    public const int MaxChars = 100 * 1024 * 1024;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    public static string Stage(string folder, string text, DateTimeOffset now)
    {
        Directory.CreateDirectory(folder);
        Sweep(folder, now);
        var path = Path.GetFullPath(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".md"));
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public static string Note(string path, int length) =>
        $"This message is {length} characters, too long to send as text, so it is saved whole in {path}. Read that file in full.";

    public static void Forget(string? path)
    {
        if (path is null) { return; }
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Sweep(string folder, DateTimeOffset now)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.md"))
        {
            try { if (File.GetLastWriteTimeUtc(file) < (now - Keep).UtcDateTime) { File.Delete(file); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Reads at most one character past the cap, so an over-long input is known without holding all of it.
    public static async Task<string> ReadAsync(TextReader reader, int cap = MaxChars)
    {
        var text = new StringBuilder();
        var buffer = new char[64 * 1024];
        int n;
        while (text.Length <= cap && (n = await reader.ReadAsync(buffer, 0, Math.Min(buffer.Length, cap + 1 - text.Length))) > 0) { text.Append(buffer, 0, n); }
        return text.ToString();
    }
}
