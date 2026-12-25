using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// #8623: a stopped Claude/Codex handoff's occupied mark (FragmentMark), one file per session and process under <host>\handoff-marks, so a
// restart still refuses replies onto words it could not take out of the same process's box. It holds no message text, only the
// session, process id and start time, so it is not encrypted. Written through a temp file and a move; a mark that cannot be read
// is removed and never restored. Copilot review (#9132): no mark expires by age, since its process may still hold the words; the
// reply service drops one once its process is confirmed gone or replaced.
internal sealed class FragmentMarkStore : IFragmentMarks
{
    const int MaxFileBytes = 4 * 1024;
    readonly string folder;
    readonly Action<string> log;
    sealed record Saved(string Session, int ProcessId, long ProcessStarted);

    internal FragmentMarkStore(string hostFolder, Action<string> log)
    {
        folder = PrivateFolder.Ensure(Path.Combine(hostFolder, "handoff-marks"), "the handoff-marks folder", "no stopped handoff's mark outlives a restart");
        this.log = log;
    }

    // #9132 review: a folder that cannot be opened or made private leaves the marks in memory only, never the host down.
    internal static FragmentMarkStore? Open(string hostFolder, Action<string> log)
    {
        try { return new(hostFolder, log); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"stopped-handoff marks are kept in memory only: {e.Message}"); return null; }
    }

    // Copilot review (#9132): by session and process, so another process's mark for the same session is never overwritten or removed.
    static string NameOf(string session, int processId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{session}\n{processId}")))[..32];
    string FileOf(string session, int processId) => Path.Combine(folder, NameOf(session, processId) + ".json");
    // Copilot review (#9536): the session-only name #9132 saved marks under, recognised so an upgrade keeps them.
    static string LegacyNameOf(string session) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32];

    public void Save(FragmentMark mark)
    {
        var file = FileOf(mark.Session, mark.ProcessId);
        // #9132 review: a fresh private staging file, never an existing path (one that is a reparse point would write through it).
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = PrivateFolder.CreateNew(temp))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(new Saved(mark.Session, mark.ProcessId, mark.ProcessStarted.UtcTicks)));
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        catch { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } throw; }
    }

    public void Drop(string session, int processId) => File.Delete(FileOf(session, processId));

    public IReadOnlyList<FragmentMark> All()
    {
        var kept = new List<FragmentMark>();
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            // #9132 review: one file that cannot be opened or removed costs only itself, never the other marks.
            Saved? saved;
            try { saved = Read(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"stopped-handoff marks: skipped a mark that could not be opened: {e.GetType().Name}"); continue; }
            var name = Path.GetFileNameWithoutExtension(file);
            if (saved is not null && name == LegacyNameOf(saved.Session) && name != NameOf(saved.Session, saved.ProcessId))
            {
                var mark = new FragmentMark(saved.Session, saved.ProcessId, new DateTimeOffset(saved.ProcessStarted, TimeSpan.Zero));
                Migrate(file, mark);
                if (!kept.Exists(k => k.Session == mark.Session && k.ProcessId == mark.ProcessId)) { kept.Add(mark); }
                continue;
            }
            if (saved is null || name != NameOf(saved.Session, saved.ProcessId))
            {
                var why = saved is null ? "could not be read" : "did not match its file";
                try { File.Delete(file); log($"stopped-handoff marks: removed a mark that {why}"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"stopped-handoff marks: could not remove a mark that {why}: {e.GetType().Name}"); }
                continue;
            }
            var current = new FragmentMark(saved.Session, saved.ProcessId, new DateTimeOffset(saved.ProcessStarted, TimeSpan.Zero));
            kept.RemoveAll(k => k.Session == current.Session && k.ProcessId == current.ProcessId);
            kept.Add(current);
        }
        return kept;
    }

    // Copilot review (#9536): a legacy mark is rewritten under its process name, unless a valid one is already there, then its old file
    // goes. If either step fails the mark is still kept for this read and the legacy file stays for the next.
    void Migrate(string legacy, FragmentMark mark)
    {
        try
        {
            // #9536 review: a malformed file under the process name would be pruned after the legacy file went, losing the mark.
            if (Read(FileOf(mark.Session, mark.ProcessId)) is not { } there || there.Session != mark.Session || there.ProcessId != mark.ProcessId) { Save(mark); }
            File.Delete(legacy);
            log("stopped-handoff marks: moved a mark saved under its session name to its process name");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"stopped-handoff marks: could not move a mark saved under its session name: {e.GetType().Name}"); }
    }

    static Saved? Read(string file)
    {
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { return null; }
            // #9132 review: never more than one byte past the limit is read, so an oversized file is pruned, not loaded.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            bytes = ReadCapped(stream);
        }
        catch (FileNotFoundException) { return null; }
        if (bytes.Length is < 1 or > MaxFileBytes) { return null; }
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(bytes);
            return saved is { Session.Length: > 0, ProcessId: > 0 } && Ticks(saved.ProcessStarted) ? saved : null;
        }
        catch (JsonException) { return null; }
    }

    internal static byte[] ReadCapped(Stream stream)
    {
        var buffer = new byte[MaxFileBytes + 1];
        return buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
    }

    static bool Ticks(long ticks) => ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks;
}
