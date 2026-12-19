using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// #8623: ReplyService's fragment marks, one file per session under <host>\fragment-marks, so a reply after a host restart is still
// refused while a stopped handoff's words may be in that process's box. A mark holds only the session and its process (id and start
// time), never words. Written through a temp file and a move; a file that cannot be read is removed and never restored.
internal sealed class FragmentMarkStore(string hostFolder, Action<string> log) : IFragmentMarks
{
    const int MaxFileBytes = 4 * 1024;
    readonly string folder = PrivateFolder.Ensure(Path.Combine(hostFolder, "fragment-marks"), "the fragment-marks folder", "no fragment mark outlives a restart");
    sealed record Saved(string Session, int ProcessId, long ProcessStarted);

    string FileOf(string session) => Path.Combine(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32] + ".json");

    public void Save(FragmentMark mark)
    {
        var file = FileOf(mark.Session);
        var temp = file + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(new Saved(mark.Session, mark.ProcessId, mark.ProcessStarted.UtcTicks)));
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
            if (Read(file) is { } saved && FileOf(saved.Session) == file)
            {
                kept.Add(new(saved.Session, saved.ProcessId, new DateTimeOffset(saved.ProcessStarted, TimeSpan.Zero)));
                continue;
            }
            log("fragment marks: removed a kept mark that could not be read");
            File.Delete(file);
        }
        return kept;
    }

    static Saved? Read(string file)
    {
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { return null; }
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length is < 1 or > MaxFileBytes) { return null; }
            // Ticks past DateTimeOffset.MaxValue would throw when restored, losing every other mark and keeping this file (#8627).
            return JsonSerializer.Deserialize<Saved>(bytes) is { Session.Length: > 0, ProcessId: > 0, ProcessStarted: > 0 } saved
                && saved.ProcessStarted <= DateTimeOffset.MaxValue.UtcTicks ? saved : null;
        }
        catch (Exception e) when (e is FileNotFoundException or JsonException) { return null; }
    }
}
