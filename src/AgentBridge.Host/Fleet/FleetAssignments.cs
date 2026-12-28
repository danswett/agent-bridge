using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Migration;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Ids only (roster-contract.md `assignment` row): a project and an owner/name repository, plus at most four
// work item and PR numbers between them (roster-anchor.md). No titles, branches or other free text.
public sealed record FleetAssignment(string Project, string Repository, IReadOnlyList<int> WorkItems, IReadOnlyList<int> Prs);

// Assignment null is an explicit release; By is the writing activation, Person, or Launch for the bind at launch. On disk a
// launch bind keeps its activation in `by` and marks `launched`, which a store from before the marker ignores and reads as the
// session's own (#10104 review). No record at all is unknown.
public sealed record AssignmentRecord(FleetAssignment? Assignment, string By, long Revision);

public enum AssignmentWrite { Written, AlreadyBound, NotAllowed, Unusable }

// Host-local committed assignments keyed by activation (#9062, Roster B2). Bound once from the committed work
// claim; changed only by an explicit claim or release from the same activation or a person. Each write is saved
// before it is kept. An unusable file makes every assignment unknown and is never overwritten. At most MaxEntries
// records, the oldest written dropped and counted. Publishes and enforces nothing: R4b reads it, dark.
public sealed class FleetAssignments
{
    public const string FileName = "fleet-assignments.json";
    public const int MaxEntries = 4096;
    public const string Person = "person";
    // #4972 R4b: Read's By for a launch bind, so a published source can tell the launcher's claim from the session's own.
    public const string Launch = "launch";
    const string Schema = "agent-bridge.fleet-assignments/v1";
    const long MaxRevision = long.MaxValue / 2;
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed record Entry(FleetAssignment? Assignment, string By, long Revision, string WrittenAt,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Launched = null);
    sealed record Saved(string? Schema, long Dropped, Dictionary<string, Entry>? Entries);

    readonly string path;
    readonly TimeProvider time;
    readonly int bound;
    readonly object gate = new();
    Dictionary<string, Entry> entries;
    long dropped;

    public FleetAssignments(string folder, TimeProvider time, Action<string>? log = null, int bound = MaxEntries)
    {
        path = Path.Combine(folder, FileName);
        this.time = time;
        this.bound = bound;
        var loaded = Load(path, time.GetUtcNow());
        if (loaded is null) { log?.Invoke(FileName + " was not usable; every assignment is unknown and the file is kept"); }
        Usable = loaded is not null;
        (entries, dropped) = loaded ?? (new(StringComparer.Ordinal), 0);
    }

    public bool Usable { get; }

    public long Dropped { get { lock (gate) { return dropped; } } }

    public AssignmentRecord? Read(string activationId)
    {
        lock (gate) { return Usable && entries.TryGetValue(activationId, out var e) ? new(e.Assignment, e.Launched == true ? Launch : e.By, e.Revision) : null; }
    }

    // The committed claim at launch: once per activation, never over a claim or release already recorded.
    public AssignmentWrite Bind(string activationId, FleetAssignment assignment)
    {
        Check(activationId, assignment);
        lock (gate)
        {
            if (!Usable) { return AssignmentWrite.Unusable; }
            return entries.ContainsKey(activationId) ? AssignmentWrite.AlreadyBound : Write(activationId, assignment, activationId, launched: true);
        }
    }

    public AssignmentWrite Claim(string activationId, FleetAssignment assignment, string by)
    {
        Check(activationId, assignment);
        return Change(activationId, assignment, by);
    }

    public AssignmentWrite Release(string activationId, string by)
    {
        Check(activationId, null);
        return Change(activationId, null, by);
    }

    AssignmentWrite Change(string activationId, FleetAssignment? assignment, string by)
    {
        if (by != Person && !Activation(by)) { throw new ArgumentException("not an activation id or a person", nameof(by)); }
        lock (gate)
        {
            if (!Usable) { return AssignmentWrite.Unusable; }
            return by == Person || by == activationId ? Write(activationId, assignment, by) : AssignmentWrite.NotAllowed;
        }
    }

    AssignmentWrite Write(string activationId, FleetAssignment? assignment, string by, bool launched = false)
    {
        var now = time.GetUtcNow();
        var revision = checked(Math.Max(entries.Values.Select(e => e.Revision).DefaultIfEmpty(0).Max() + 1, now.ToUnixTimeMilliseconds() * 1000));
        var next = new Dictionary<string, Entry>(entries, StringComparer.Ordinal)
        { [activationId] = new(Copy(assignment), by, revision, now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), launched ? true : null) };
        var old = next.Where(e => e.Key != activationId).OrderBy(e => e.Value.WrittenAt, StringComparer.Ordinal).Take(next.Count - bound).ToList();
        foreach (var e in old) { next.Remove(e.Key); }
        var nextDropped = dropped + old.Count;
        // Saved before it is kept: an assignment the file does not hold is never handed out.
        DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(new Saved(Schema, nextDropped, next), Json));
        (entries, dropped) = (next, nextDropped);
        return AssignmentWrite.Written;
    }

    static FleetAssignment? Copy(FleetAssignment? a) => a is null ? null : a with { WorkItems = [.. a.WorkItems], Prs = [.. a.Prs] };

    static void Check(string activationId, FleetAssignment? assignment)
    {
        if (!Activation(activationId)) { throw new ArgumentException("not an activation id", nameof(activationId)); }
        if (assignment is not null && !Valid(assignment)) { throw new ArgumentException("an assignment holds ids only", nameof(assignment)); }
    }

    // FleetActivations mints 32 lowercase hex digits.
    static bool Activation(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    static bool Valid(FleetAssignment a) =>
        a.WorkItems is not null && a.Prs is not null && LaunchProtocol.IsAssignment(a.Project, a.Repository, a.WorkItems, a.Prs);

    // Null when unreadable, malformed, another schema or written in the future: unknown, never no assignment.
    static (Dictionary<string, Entry>, long)? Load(string path, DateTimeOffset now)
    {
        Saved? saved;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Json); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (new(StringComparer.Ordinal), 0); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (saved is not { Schema: Schema, Dropped: >= 0, Entries: { } loaded }) { return null; }
        foreach (var (key, e) in loaded)
        {
            // The write paths' own rules: a session writes only its own entry, and a launch mark is only on a bind (#10104 review).
            if (!Activation(key) || e is null || e.Revision is <= 0 or > MaxRevision || (e.By != Person && e.By != key)
                || (e.Launched is { } launched && (!launched || e.Assignment is null || e.By != key))
                || (e.Assignment is not null && !Valid(e.Assignment))
                || !DateTimeOffset.TryParseExact(e.WrittenAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                || at > now + Skew)
            { return null; }
        }
        return (new(loaded, StringComparer.Ordinal), saved.Dropped);
    }
}
