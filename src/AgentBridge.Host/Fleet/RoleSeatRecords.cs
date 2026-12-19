using System.Text.Json;

namespace AgentBridge.Host.Fleet;

// A seat this host's launch claimed (#8601): the binding (role, session, activation, the claiming host device and the epoch it was
// claimed at) and the exact process that holds it (pid and start time, so a reused pid is never taken for it).
public sealed record RoleSeatRecord(string Role, string Class, string Session, string Activation, string Device, int Epoch, int Pid, DateTimeOffset StartedAt);

// The seats this host's launches hold, persisted in the host's profile folder (identity.Folder, which no agent writes) so a restarted host
// restores the renewal and the exit watch (RoleSeatLaunchHook.RestoreAsync). A record is removed once its end is confirmed or its claim
// refused for good. A file that cannot be read is kept as found and never overwritten: nothing is restored from it, and no end inferred.
public sealed class RoleSeatRecords(string folder, Action<string> log)
{
    public const string FileName = "role-seats.json";
    // One per lead seat; bounded so records that are never confirmed cannot grow the file.
    const int Max = 64;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly Lock gate = new();
    string Path => System.IO.Path.Combine(folder, FileName);

    public IReadOnlyList<RoleSeatRecord> All() { lock (gate) { return Load() ?? []; } }

    public void Put(RoleSeatRecord record) => Change(list =>
    {
        list.RemoveAll(r => Same(r, record.Role, record.Session, record.Activation));
        if (list.Count >= Max)
        {
            log($"role seat: {FileName} full ({Max}); the oldest record (role={list[0].Role}) is dropped and will not be restored");
            list.RemoveAt(0);
        }
        list.Add(record);
        return true;
    });

    public void Remove(string role, string session, string activation) => Change(list => list.RemoveAll(r => Same(r, role, session, activation)) > 0);

    static bool Same(RoleSeatRecord r, string role, string session, string activation) => r.Role == role && r.Session == session && r.Activation == activation;

    // change answers whether it changed the list; an unchanged list is not written.
    void Change(Func<List<RoleSeatRecord>, bool> change)
    {
        lock (gate)
        {
            if (Load() is not { } list || !change(list)) { return; }
            try
            {
                Directory.CreateDirectory(folder);
                // Written whole and moved over the old file, so a crash leaves the old records or the new, never half of either.
                File.WriteAllText(Path + ".tmp", JsonSerializer.Serialize(list, Json));
                File.Move(Path + ".tmp", Path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"role seat: {FileName} not saved ({e.GetType().Name})"); }
        }
    }

    List<RoleSeatRecord>? Load()
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<RoleSeatRecord?>>(File.ReadAllText(Path), Json);
            // Every field is required, the process's exact start time included: a record without it (JSON's default, year 0001) would
            // name no process, so a live one would read as ended and its seat be falsely ended.
            if (list is null || list.Any(r => r is not { Role.Length: > 0, Class.Length: > 0, Session.Length: > 0, Activation.Length: > 0, Device.Length: > 0, Pid: > 0 }
                || r.StartedAt == default))
            { log($"role seat: {FileName} holds an incomplete record; kept as found, nothing restored"); return null; }
            return list!;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        { log($"role seat: {FileName} cannot be read ({e.GetType().Name}); kept as found, nothing restored"); return null; }
    }
}
