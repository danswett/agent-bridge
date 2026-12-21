using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// #8623: a stopped Claude/Codex handoff's occupied mark (FragmentMark), one file per session under <host>\handoff-marks, so a
// restart still refuses replies onto words it could not take out of the same process's box. It holds no message text, only the
// session, process id and start time, so it is not encrypted. Written through a temp file and a move; a mark older than Kept, or
// one that cannot be read, is removed and never restored.
internal sealed class FragmentMarkStore : IFragmentMarks
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    const int MaxFileBytes = 4 * 1024;
    readonly string folder;
    readonly TimeProvider time;
    readonly Action<string> log;
    sealed record Saved(string Session, int ProcessId, long ProcessStarted, long At);

    internal FragmentMarkStore(string hostFolder, Action<string> log) : this(hostFolder, TimeProvider.System, log) { }

    internal FragmentMarkStore(string hostFolder, TimeProvider time, Action<string> log)
    {
        folder = PrivateFolder.Ensure(Path.Combine(hostFolder, "handoff-marks"), "the handoff-marks folder", "no stopped handoff's mark outlives a restart");
        (this.time, this.log) = (time, log);
    }

    static string NameOf(string session) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32];
    string FileOf(string session) => Path.Combine(folder, NameOf(session) + ".json");

    public void Save(FragmentMark mark)
    {
        var file = FileOf(mark.Session);
        var temp = file + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(new Saved(mark.Session, mark.ProcessId, mark.ProcessStarted.UtcTicks, time.GetUtcNow().UtcTicks)));
            stream.Flush(true);
        }
        File.Move(temp, file, true);
    }

    public void Drop(string session) => File.Delete(FileOf(session));

    public IReadOnlyList<FragmentMark> All()
    {
        var kept = new List<FragmentMark>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            var saved = Read(file);
            if (saved is null || time.GetUtcNow().UtcTicks - saved.At > Kept.Ticks || Path.GetFileNameWithoutExtension(file) != NameOf(saved.Session))
            {
                log($"stopped-handoff marks: removed a mark that {(saved is null ? "could not be read" : "was stale")}");
                File.Delete(file);
                continue;
            }
            kept.Add(new(saved.Session, saved.ProcessId, new DateTimeOffset(saved.ProcessStarted, TimeSpan.Zero)));
        }
        return kept;
    }

    static Saved? Read(string file)
    {
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { return null; }
            bytes = File.ReadAllBytes(file);
        }
        catch (FileNotFoundException) { return null; }
        if (bytes.Length is < 1 or > MaxFileBytes) { return null; }
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(bytes);
            return saved is { Session.Length: > 0, ProcessId: > 0 } ? saved : null;
        }
        catch (JsonException) { return null; }
    }
}
