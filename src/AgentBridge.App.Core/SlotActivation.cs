using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// C6 of docs/design/update-coordinator.md ("Disabled until the owner turns it on"): the activation setting for the
// slot flow, one per installation (slot-activation.json in the install root that the app, host and launcher share).
// Off when absent, unreadable or damaged. Only a person turns it on or off, by a deliberate action: agents are refused
// exactly as for the host's lifecycle (LifecycleGuard), and no installer, updater, migration, package or release writes
// it. Nothing reads it yet; each gated slice reads IsOn and keeps the legacy path when it is off.
public static class SlotActivation
{
    public const string FileName = "slot-activation.json";

    sealed record State(bool On, DateTimeOffset ChangedAt);

    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
    };

    public static bool IsOn(string root)
    {
        var path = Path.Combine(Path.GetFullPath(root), FileName);
        try
        {
            SlotPointer.NoLinks(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 1024) { return false; }
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return JsonSerializer.Deserialize<State>(bytes, Json) is { On: true } state && state.ChangedAt.Offset == TimeSpan.Zero;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return false; }
    }

    // Null once set; otherwise why it was refused, and nothing changed. guard defaults to the host-lifecycle refusal
    // (a session the host launched, an agent CLI in the ancestry, or ancestry that cannot be read in full).
    public static string? Set(string root, bool on, Func<string?>? guard = null, TimeProvider? time = null)
    {
        if ((guard ?? LifecycleGuard.Refusal)() is { } refused) { return refused; }
        root = Path.GetFullPath(root);
        var path = Path.Combine(root, FileName);
        SlotPointer.NoLinks(path);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new State(on, (time ?? TimeProvider.System).GetUtcNow()), Json);
        var staging = Path.Combine(root, ".slot-activation-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
        return null;
    }
}
