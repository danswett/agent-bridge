using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// U4 N4b of #6367 (no-restart-update-architecture.md section 5 step 1, "Serialize before admission"): a requester's ask
// that the root observer admit one inert committer helper for one transaction. The requester has staged the slot and
// started the helper, which waits; the observer, under the package lock, rechecks the gates and durably registers the
// helper's writer intent (WriterIntent.Register), and only then is the helper admitted: it finds itself named there.
// The request is consumed either way: claimed by a rename before it is read, so one written meanwhile waits for the
// next look rather than being lost. update-request.json, written whole and read strictly (its slot reference too).
// The halt policy is among the gates (U5, AdmissionGates.Halt). Not yet among them: the kill switch and the trigger's
// eligibility (an install window).
public sealed class UpdateRequest(string root, Action? claimed = null)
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

    // Null when absent; a damaged one is consumed (it can name no helper) and reads as absent. The file is claimed first
    // (renamed aside), so only the request read is ever removed.
    public Request? Take()
    {
        var claim = RequestFile + ".claimed-" + Guid.NewGuid().ToString("N");
        try { File.Move(RequestFile, claim); }
        catch (FileNotFoundException) { return null; }
        claimed?.Invoke();
        try
        {
            byte[] bytes;
            using (var file = new FileStream(claim, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Bounded before it is loaded, as WriterIntent and UpdateAcknowledgment are: a damaged large one is damage.
                if (file.Length is <= 0 or > 4096) { return null; }
                bytes = new byte[file.Length];
                file.ReadExactly(bytes);
            }
            if (JsonSerializer.Deserialize<Request>(bytes, Json) is not { Transaction.Length: > 0, Generation: > 0, Next: { } next, HelperPid: > 0, HelperStarted: > 0 } read)
            {
                return null;
            }
            SlotPointer.CheckReference(next);
            return read;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
        finally
        {
            // The request read stands even if its claim can't be removed now; the claim names no live request.
            try { File.Delete(claim); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Under the package lock: the request's gates, then the helper's durable intent. Null when admitted; otherwise why not.
    public static string? Admit(string root, WriterIntent.PackageLock held, Request request, Func<int, long, bool> running,
        Func<string, string?> halt, TimeProvider? time = null)
    {
        string? Gates()
        {
            if (!running(request.HelperPid, request.HelperStarted)) { return "helper-not-running"; }
            long? pointer, mark;
            try { (pointer, mark) = (new SlotPointer(root).Generation(), new SlotPointer(root).HighWater()); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "pointer-unreadable"; }
            if (request.OldGeneration != pointer) { return "pointer-changed"; }
            // Newer than every generation used, a legacy restoration's durable mark included.
            if (request.Generation <= Math.Max(pointer ?? 0, mark ?? 0)) { return "generation-not-newer"; }
            if (!Directory.Exists(Path.Combine(root, request.Next.Slot.RelativePath))) { return "slot-missing"; }
            // The release itself, as late as possible: a halt published while the request waited still refuses it.
            return halt(request.Next.Slot.Version);
        }
        try
        {
            new WriterIntent(root, time).Register(held, request.HelperPid, request.HelperStarted, request.Transaction, request.Generation, Gates);
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ArgumentException) { return e.Message; }
    }
}
