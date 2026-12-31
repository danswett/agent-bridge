using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Local;

// U4b of #6367 (no-restart-update-architecture.md section 5 steps 1 and 6): the switch's two health files, in the install
// root, shared by the host that writes them and the observer that judges them (App.Core SwitchHealth). The baseline is the
// old host's snapshot of its live sessions at the cut; the result is the new host's account of its own health. Written
// atomically (a same-folder temporary file, then a rename); read strictly: an unknown or repeated member, a missing one, a
// null entry or an oversized file is damaged, and absent is null. Neither follows a reparse point, as the other update
// records do not.
public static class SwitchHealthFiles
{
    public const string BaselineFile = "switch-baseline.json", ResultFile = "switch-health.json";
    const int MaxBytes = 256 * 1024;

    // TranscriptLength: how much of its transcript the old host had read at the cut; null when there was none to read.
    public sealed record Session(string SessionId, string InstanceId, int ConsolePid, long ConsoleStarted)
    {
        public long? TranscriptLength { get; init; }
    }
    public sealed record Baseline(string Transaction, long Generation, IReadOnlyList<Session> Sessions);
    public sealed record Listed(string SessionId, string InstanceId);
    // Unresolved: each re-adoption or discovery the new host could not settle (failed, partial or unresolved).
    public sealed record Result(string Transaction, long Generation, string Slot, int HostPid, long HostStarted,
        bool PipeAnswered, bool RelayAccepted, bool Restored, bool Replayed, IReadOnlyList<Listed> Sessions, IReadOnlyList<string> Unresolved);

    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    };

    public static void Write<T>(string root, string name, T value) where T : class
    {
        var path = Path.Combine(Path.GetFullPath(root), name);
        Check(value);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaxBytes) { throw new InvalidDataException("Switch health file exceeds its limit."); }
        var staging = Path.Combine(Path.GetDirectoryName(path)!, "." + name + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        NoLinks(staging);
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(flushToDisk: true); }
            NoLinks(path);
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Null when absent; InvalidDataException when damaged.
    public static T? Read<T>(string root, string name) where T : class
    {
        var path = Path.Combine(Path.GetFullPath(root), name);
        byte[] bytes;
        NoLinks(path);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxBytes) { throw new InvalidDataException("Invalid switch health file size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        T value;
        try { value = JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Empty switch health file."); }
        catch (JsonException e) { throw new InvalidDataException("Damaged switch health file.", e); }
        Check(value);
        return value;
    }

    // Nullable annotations do not reach collection entries: a null one is damage.
    static void Check(object value)
    {
        var damaged = value switch
        {
            Baseline b => b.Sessions.Any(s => s is null),
            Result r => r.Sessions.Any(s => s is null) || r.Unresolved.Any(u => u is null),
            _ => false,
        };
        if (damaged) { throw new InvalidDataException("Damaged switch health file: a null entry."); }
    }

    static void NoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException($"Switch health files refuse reparse points: {current}"); }
        }
    }
}
