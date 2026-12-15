using System.Security.Cryptography;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// u69: a send over agent.send's 4096 characters to a session on this machine. The text is saved whole in the user's own data folder,
// which the receiving agent (this user, this machine) can read, and a short note naming the file is what is sent. Files older than
// a week go whenever another is saved. Another machine cannot read the file, so a long send there is refused, never cut.
public static class LongMessages
{
    public const string Folder = "long-messages";
    public const int MaxChars = 100 * 1024 * 1024;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    // The name is the hash of the target and the text, so a retry of the same send (same --request-id) carries the same note
    // and finds the same file, never a second copy.
    public static string Stage(string folder, string target, string text, DateTimeOffset now)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(folder); }
        else { Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Sweep(folder, now);
        var bytes = new UTF8Encoding(false).GetBytes(text);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target + "\n").Concat(bytes).ToArray()))[..32];
        var path = Path.GetFullPath(Path.Combine(folder, name + ".md"));
        if (File.Exists(path) && new FileInfo(path).Length == bytes.Length) { File.SetLastWriteTimeUtc(path, now.UtcDateTime); return path; }
        // Written aside and moved in, so a reader never sees half a file; off Windows created owner-only, as Identity's files are.
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        using (var file = new FileStream(part, OperatingSystem.IsWindows() ? new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write }
            : new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
        { file.Write(bytes); }
        File.Move(part, path, overwrite: true);
        return path;
    }

    // Delivery normalizes text (DeliveryEnvelope.NormalizeBody: NFKC, whitespace runs), which would change a path holding either;
    // such a path goes as its file URI, which is ASCII.
    public static string Note(string path, int length)
    {
        var name = DeliveryEnvelope.NormalizeBody(path) == path ? path : new Uri(path).AbsoluteUri;
        return $"This message is {length} characters, too long to send as text, so it is saved whole in {name}. Read that file in full.";
    }

    public static void Forget(string? path)
    {
        if (path is null) { return; }
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Sweep(string folder, DateTimeOffset now)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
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