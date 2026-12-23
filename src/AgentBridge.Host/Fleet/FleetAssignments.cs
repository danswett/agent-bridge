using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Migration;

namespace AgentBridge.Host.Fleet;

// Ids only (roster-contract.md `assignment` row): a project and an owner/name repository, plus at most four
// work item and PR numbers between them (roster-anchor.md). No titles, branches or other free text.
public sealed record FleetAssignment(string Project, string Repository, IReadOnlyList<int> WorkItems, IReadOnlyList<int> Prs);

// Assignment null is an explicit release; By is the writing activation or Person. No record at all is unknown.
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
    const string Schema = "agent-bridge.fleet-assignments/v1";
    const int MaxReferences = 4;
    const long MaxRevision = long.MaxValue / 2;
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed record Entry(FleetAssignment? Assignment, string By, long Revision, string WrittenAt);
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
        lock (gate) { return Usable && entries.TryGetValue(activationId, out var e) ? new(e.Assignment, e.By, e.Revision) : null; }
    }

    // The committed claim at launch: once per activation, never over a claim or release already recorded.
    public AssignmentWrite Bind(string activationId, FleetAssignment assignment)
    {
        Check(activationId, assignment);
        lock (gate)
        {
            if (!Usable) { return AssignmentWrite.Unusable; }
            return entries.ContainsKey(activationId) ? AssignmentWrite.AlreadyBound : Write(activationId, assignment, activationId);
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

    AssignmentWrite Write(string activationId, FleetAssignment? assignment, string by)
    {
        var now = time.GetUtcNow();
        var revision = checked(Math.Max(entries.Values.Select(e => e.Revision).DefaultIfEmpty(0).Max() + 1, now.ToUnixTimeMilliseconds() * 1000));
        var next = new Dictionary<string, Entry>(entries, StringComparer.Ordinal)
        { [activationId] = new(Copy(assignment), by, revision, now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)) };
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
        Name(a.Project) && a.Repository?.Split('/') is [var owner, var name] && Name(owner) && Name(name)
        && a.WorkItems is not null && a.Prs is not null && a.WorkItems.Count + a.Prs.Count <= MaxReferences
        && Numbers(a.WorkItems) && Numbers(a.Prs);

    static bool Name(string? s) => s is { Length: > 0 and <= 100 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    static bool Numbers(IReadOnlyList<int> n) => n.All(i => i > 0) && n.Distinct().Count() == n.Count;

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
            if (!Activation(key) || e is null || e.Revision is <= 0 or > MaxRevision || (e.By != Person && !Activation(e.By))
                || (e.Assignment is not null && !Valid(e.Assignment))
                || !DateTimeOffset.TryParseExact(e.WrittenAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                || at > now + Skew)
            { return null; }
        }
        return (new(loaded, StringComparer.Ordinal), saved.Dropped);
    }
}
