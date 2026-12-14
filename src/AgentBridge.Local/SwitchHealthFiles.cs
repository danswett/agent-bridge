using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Local;

// U4b of #6367 (no-restart-update-architecture.md section 5 steps 1 and 6): the switch's two health files, in the install
// root, shared by the host that writes them and the observer that judges them (App.Core SwitchHealth). The baseline is the
// old host's snapshot of its live sessions at the cut; the result is the new host's account of its own health. Written
// atomically (a same-folder temporary file, then a rename); read strictly: an unknown or repeated member, a missing one or
// an oversized file is damaged, and absent is null.
public static class SwitchHealthFiles
{
    public const string BaselineFile = "switch-baseline.json", ResultFile = "switch-health.json";
    const int MaxBytes = 256 * 1024;

    public sealed record Session(string SessionId, string InstanceId, int ConsolePid, long ConsoleStarted);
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
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaxBytes) { throw new InvalidDataException("Switch health file exceeds its limit."); }
        var staging = Path.Combine(Path.GetDirectoryName(path)!, "." + name + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(flushToDisk: true); }
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Null when absent; InvalidDataException when damaged.
    public static T? Read<T>(string root, string name) where T : class
    {
        var path = Path.Combine(Path.GetFullPath(root), name);
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxBytes) { throw new InvalidDataException("Invalid switch health file size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        try { return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Empty switch health file."); }
        catch (JsonException e) { throw new InvalidDataException("Damaged switch health file.", e); }
    }
}
