using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Host;

public enum AdoptionState { Pending, Loading, Failed, Adopted }

// The process that held the session when the person pressed Adopt: its pid and start time, so a pid the OS reuses is never taken for it.
public sealed record AdoptionHolder(int Pid, DateTimeOffset StartedAt);

// Warning: why a pending or failed adoption needs the person ("exited-mid-turn", "stale", or the load's own refusal).
// HolderExited: the recorded holder's exit was seen (the hand-off happened), so a retry may load; otherwise a retry waits for it again.
public sealed record AdoptionRecord(string Session, AdoptionState State, AdoptionHolder Holder, string By, DateTimeOffset PressedAt,
    DateTimeOffset ChangedAt, string? Warning = null, bool HolderExited = false);

// A1 of session adoption (docs/design/session-adoption.md section 3; press-first flow, owner Dec 13 21:15; Eng's conditions 21:16): one record
// per adopted session, persisted in the host's profile folder (not the inbox store, whose bootstrap budget is pinned), so a host restart
// resumes or rolls back at the step it reached.
// - Press, on the live card: Pending, with the holder's exact pid and start time and who pressed.
// - That exact process's exit is the hand-off: Loading; an exit mid-turn stays Pending with a warning until the person confirms (Eng 2).
// - The keeper's load ends Adopted, or Failed with its reason; Failed can be retried or cancelled.
// - Cancel before loading removes the record; a Pending with no exit within PendingFor fails "stale" (Eng 3), never waiting forever.
// A file that cannot be read refuses rather than forgetting an adoption. INERT: nothing presses yet (A2).
public sealed class AdoptionRecords(string folder, Func<DateTimeOffset> clock)
{
    public const string FileName = "adoptions.json";
    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(30);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    readonly Lock gate = new();
    string Path => System.IO.Path.Combine(folder, FileName);

    public AdoptionRecord? Get(string session)
    {
        lock (gate) { return Load().GetValueOrDefault(session); }
    }

    public string? Press(string session, AdoptionHolder holder, string by) => Change(session, records =>
    {
        if (records.ContainsKey(session)) { return "already-adopting"; }
        var now = clock();
        records[session] = new(session, AdoptionState.Pending, holder, by, now, now);
        return null;
    });

    // True when this was the recorded holder's exit and the adoption moved on (or now waits for the person's confirm).
    public bool Exited(string session, AdoptionHolder process, bool midTurn) => Change(session, records =>
    {
        if (!records.TryGetValue(session, out var r) || r.State != AdoptionState.Pending || r.Warning is not null || r.Holder != process)
        { return "no"; }
        records[session] = midTurn ? r with { Warning = "exited-mid-turn", HolderExited = true, ChangedAt = clock() }
            : r with { State = AdoptionState.Loading, HolderExited = true, ChangedAt = clock() };
        return null;
    }) is null;

    public string? Confirm(string session) => Change(session, records =>
    {
        if (!records.TryGetValue(session, out var r) || r is not { State: AdoptionState.Pending, Warning: "exited-mid-turn" }) { return "not-confirmable"; }
        records[session] = r with { State = AdoptionState.Loading, Warning = null, ChangedAt = clock() };
        return null;
    });

    public string? Loaded(string session) => Move(session, AdoptionState.Loading, r => r with { State = AdoptionState.Adopted, Warning = null });

    // The load's own reason; an empty or reserved one is recorded as "load-failed".
    public string? LoadFailed(string session, string reason) => Move(session, AdoptionState.Loading, r => r with { State = AdoptionState.Failed,
        Warning = reason is { Length: > 0 } and not (MidTurn or Stale) ? reason : "load-failed" });

    // A failed load loads again; an adoption that went stale before its holder exited waits for that exit again, with a new deadline.
    public string? Retry(string session) => Move(session, AdoptionState.Failed, r => r.HolderExited
        ? r with { State = AdoptionState.Loading, Warning = null } : r with { State = AdoptionState.Pending, Warning = null, PressedAt = clock() });

    public string? Cancel(string session) => Change(session, records =>
    {
        if (!records.TryGetValue(session, out var r)) { return "unknown"; }
        if (r.State is AdoptionState.Loading) { return "loading"; }
        if (r.State is AdoptionState.Adopted) { return "adopted"; }
        records.Remove(session);
        return null;
    });

    // Pending adoptions with no exit within PendingFor fail "stale"; returns the sessions that did.
    public IReadOnlyList<string> Expire()
    {
        lock (gate)
        {
            var records = Load();
            // Only adoptions still waiting for the exit: one that exited mid-turn keeps waiting for the person's confirm.
            var stale = records.Values.Where(r => r is { State: AdoptionState.Pending, HolderExited: false } && clock() - r.PressedAt >= PendingFor)
                .Select(r => r.Session).ToArray();
            if (stale.Length == 0) { return []; }
            foreach (var s in stale) { records[s] = records[s] with { State = AdoptionState.Failed, Warning = "stale", ChangedAt = clock() }; }
            Save(records);
            return stale;
        }
    }

    string? Move(string session, AdoptionState from, Func<AdoptionRecord, AdoptionRecord> to) => Change(session, records =>
    {
        if (!records.TryGetValue(session, out var r) || r.State != from) { return $"not-{from.ToString().ToLowerInvariant()}"; }
        records[session] = to(r) with { ChangedAt = clock() };
        return null;
    });

    string? Change(string session, Func<Dictionary<string, AdoptionRecord>, string?> change)
    {
        lock (gate)
        {
            Dictionary<string, AdoptionRecord> records;
            try { records = Load(); }
            catch (InvalidDataException) { return "records-unreadable"; }
            if (change(records) is { } refused) { return refused; }
            Save(records);
            return null;
        }
    }

    Dictionary<string, AdoptionRecord> Load()
    {
        if (!File.Exists(Path)) { return new(StringComparer.Ordinal); }
        try
        {
            var list = JsonSerializer.Deserialize<List<AdoptionRecord?>>(File.ReadAllText(Path), Json) ?? throw new InvalidDataException("adoptions.json is empty");
            // Every record whole and coherent, or none is trusted: a half-read adoption could load without its hand-off.
            if (list.Any(r => r is not { Session.Length: > 0, Holder: { Pid: > 0 }, By.Length: > 0 } || !Coherent(r))
                || list.Select(r => r!.Session).Distinct(StringComparer.Ordinal).Count() != list.Count)
            { throw new InvalidDataException("adoptions.json holds an incomplete or incoherent record"); }
            return list.ToDictionary(r => r!.Session, r => r!, StringComparer.Ordinal);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException)
        { throw new InvalidDataException("adoptions.json cannot be read", e); }
    }

    const string MidTurn = "exited-mid-turn", Stale = "stale";

    // The whole state matrix: Pending waits for the exit (no warning) or, after a mid-turn exit, for the confirm; Loading and Adopted follow
    // an exit and carry nothing; Failed is a stale wait for an exit that never came, or a load that failed after one, with its reason.
    static bool Coherent(AdoptionRecord r) => r.State switch
    {
        AdoptionState.Pending => r.HolderExited ? r.Warning == MidTurn : r.Warning is null,
        AdoptionState.Loading or AdoptionState.Adopted => r.HolderExited && r.Warning is null,
        AdoptionState.Failed => r.HolderExited ? r.Warning is { Length: > 0 } reason && reason is not (MidTurn or Stale) : r.Warning == Stale,
        _ => false,
    };

    // Written whole to a temporary file and moved over the old one, so a crash leaves the old records or the new, never half of either.
    void Save(Dictionary<string, AdoptionRecord> records)
    {
        Directory.CreateDirectory(folder);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(records.Values.OrderBy(r => r.Session, StringComparer.Ordinal).ToList(), Json));
        File.Move(temp, Path, overwrite: true);
    }
}
