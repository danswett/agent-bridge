using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// U4 N4b of #6367 (no-restart-update-architecture.md section 5 step 1, "Serialize before admission"): a requester's ask
// that the root observer admit one inert committer helper for one transaction. The requester has staged the slot and
// started the helper, which waits; the observer, under the package lock, rechecks the gates and durably registers the
// helper's writer intent (WriterIntent.Register), and only then is the helper admitted: it finds itself named there.
// The request is consumed either way. update-request.json, written whole and read strictly. No caller yet.
public sealed class UpdateRequest(string root)
{
    public const string FileName = "update-request.json";
    public sealed record Request(string Transaction, long Generation, long? OldGeneration, SlotPointer.Target Next, int HelperPid, long HelperStarted);

    readonly string root = Path.GetFullPath(root);
    string RequestFile => Path.Combine(root, FileName);
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };

    public void Write(Request request)
    {
        var staging = RequestFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(request, Json));
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, RequestFile, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Null when absent; a damaged one is consumed (it can name no helper) and reads as absent.
    public Request? Take()
    {
        if (!File.Exists(RequestFile)) { return null; }
        Request? request = null;
        try
        {
            request = JsonSerializer.Deserialize<Request>(File.ReadAllBytes(RequestFile), Json) is { Transaction.Length: > 0, Generation: > 0, Next: not null, HelperPid: > 0, HelperStarted: > 0 } read
                ? read : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        File.Delete(RequestFile);
        return request;
    }

    // Under the package lock: the request's gates, then the helper's durable intent. Null when admitted; otherwise why not.
    public static string? Admit(string root, WriterIntent.PackageLock held, Request request, Func<int, long, bool> running, TimeProvider? time = null)
    {
        string? Gates()
        {
            if (!running(request.HelperPid, request.HelperStarted)) { return "helper-not-running"; }
            long? pointer;
            try { pointer = new SlotPointer(root).Generation(); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "pointer-unreadable"; }
            if (request.OldGeneration != pointer) { return "pointer-changed"; }
            if (request.Generation <= (pointer ?? 0)) { return "generation-not-newer"; }
            if (!Directory.Exists(Path.Combine(root, request.Next.Slot.RelativePath))) { return "slot-missing"; }
            return null;
        }
        try
        {
            new WriterIntent(root, time).Register(held, request.HelperPid, request.HelperStarted, request.Transaction, request.Generation, Gates);
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ArgumentException) { return e.Message; }
    }
}
