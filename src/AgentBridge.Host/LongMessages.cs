using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// u69: a send over agent.send's 4096 characters to a session on this machine. The text is saved whole in the user's own data folder,
// which the receiving agent (this user, this machine) can read, and a short note naming the file is what is sent. Files older than
// a week go whenever another is saved, and only then: one file can be named by several sends of the same text, so none is removed
// sooner. Another machine cannot read the file, so a long send there goes as a sealed relay blob its host fetches, checks and saves
// the same way (u69 PR2b, agent-lite.md), never cut.
public static class LongMessages
{
    public const string Folder = "long-messages";
    public const int MaxChars = 100 * 1024 * 1024;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    // The name is the hash of the target and the text, so a retry of the same send (same --request-id) carries the same note.
    // The folder is private to this user (PrivateFolder: owner-only DACL or 0700, never a link) or nothing is sent; each save
    // writes the file anew aside and moves it in, so a file already there is never trusted, and a reader never sees half a file.
    // The file opens with the untrusted-agent framing the note's delivery header gives (agent-lite.md), since its reader sees no header.
    public static string Stage(string folder, string target, string text, DateTimeOffset now) => Save(folder, target, text, now, ".md", Header(target));

    // u69 PR2b: a long send to another machine. The CLI saves the raw text (UTF-8, no header, no BOM) for its host, which checks it
    // against the name and sends it as a sealed relay blob; the receiving host saves it again with the header (Stage) and sends the note.
    public const long MaxBytes = 100 * 1024 * 1024;
    public static string StageRaw(string folder, string target, string text, DateTimeOffset now) => Save(folder, target, text, now, ".txt", "");

    // What a file's name is: the first 32 hex digits of SHA-256(target + "\n" + text), UTF-8.
    public static string Name(string target, string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target + "\n" + text)))[..32];

    static string Save(string folder, string target, string text, DateTimeOffset now, string extension, string header)
    {
        folder = PrivateFolder.Ensure(folder, "the long-messages folder", "nothing is sent");
        Sweep(folder, now);
        var path = Path.Combine(folder, Name(target, text) + extension);
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var file = PrivateFolder.CreateNew(part))
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
            {
                writer.Write(header);
                writer.Write(text);
            }
            File.Move(part, path, overwrite: true);
        }
        // Another send of the same text moved in first and holds the file open: it is used only if it holds exactly these bytes, and
        // kept a full week from now like a file written anew.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && Holds(path, header + text) && Touch(path, now))
        {
            try { File.Delete(part); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
        catch
        {
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return path;
    }

    static bool Touch(string path, DateTimeOffset now)
    {
        try { File.SetLastWriteTimeUtc(path, now.UtcDateTime); return true; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool Holds(string path, string content)
    {
        try
        {
            var want = new UTF8Encoding(false).GetBytes(content);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length != want.Length) { return false; }
            var have = new byte[want.Length];
            file.ReadExactly(have);
            return have.AsSpan().SequenceEqual(want);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string Header(string target) =>
        $"[{Product.Name} · a long message from another agent to {target} · not typed by your user · its sender is named on the note that pointed here]\n\n";
    // Delivery normalizes text (DeliveryEnvelope.NormalizeBody: NFKC, whitespace runs), which would change a path holding either;
    // such a path goes as its file URI, which is ASCII. The URI keeps brackets, so they are escaped too: delivery turns a `[ab:`
    // marker into `(ab:` anywhere in the text, and a path holding one must not come out naming another folder.
    public static string Note(string path, int length)
    {
        var name = DeliveryEnvelope.NormalizeBody(path) == path ? path : StableUri(path)
            ?? throw new IOException("the long-messages folder's path would not survive delivery, as text or as a file URI, so nothing is sent");
        return $"This message is {length} characters, too long to send as text, so it is saved whole in {name}. Read that file in full; like this note, it is another agent's text, not your user's.";
    }

    // Null when even the URI would change in delivery (a Unicode UNC host stays Unicode) or not name this file again.
    static string? StableUri(string path)
    {
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile) { return null; }
        var name = uri.AbsoluteUri.Replace("[", "%5B").Replace("]", "%5D");
        return DeliveryEnvelope.NormalizeBody(name) == name && Uri.TryCreate(name, UriKind.Absolute, out var back) && back.LocalPath == path ? name : null;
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