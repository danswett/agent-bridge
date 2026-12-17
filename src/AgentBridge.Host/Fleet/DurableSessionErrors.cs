using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Migration;

namespace AgentBridge.Host.Fleet;

// kind/category/code are the closed enums of roster-contract.md's `error` row (:172); code is
// deterministic (:226-228): the kind itself, or for kind error its category. No detail text.
public sealed record DurableSessionError(string Kind, string Category, string Code, DateTimeOffset Since);

// Error null is an explicit cleared (no error known) record; no record at all is unknown.
public sealed record DurableErrorRecord(DurableSessionError? Error, long Revision);

// Host-local durable errors keyed by activation (roster-contract.md:234-250). Each write is saved
// before it is kept, at a revision above any it handed out and the clock (ms); only Clear (explicit
// recovery) clears, and a new activation has no record, so inherits nothing. The publisher fills
// these under rosterDurableErrorV1, dark in production.
public sealed class DurableSessionErrors
{
    public const string FileName = "fleet-session-errors.json";
    public const int MaxEntries = 4096;
    const string Schema = "agent-bridge.fleet-session-errors/v1";
    const long MaxRevision = long.MaxValue / 2;
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed record Entry(string? Kind, string? Category, string? Code, string? Since, long Revision, string WrittenAt);
    sealed record Saved(string? Schema, long HighWater, Dictionary<string, Entry>? Entries, string? Generation = null);

    readonly string path;
    readonly TimeProvider time;
    readonly int bound;
    readonly object gate = new();
    Dictionary<string, Entry> entries;
    long highWater;
    bool generationSaved;

    // Fresh whenever the file is missing, unusable or has none (#6398): an activation minted under another generation may have
    // had a record this store lost, so its no-error-known is never committed (the publisher checks), and it stays unknown.
    public string Generation { get; }

    public DurableSessionErrors(string folder, TimeProvider time, Action<string>? log = null, int bound = MaxEntries)
    {
        path = Path.Combine(folder, FileName);
        this.time = time;
        this.bound = bound;
        var loaded = Load(path, time.GetUtcNow());
        if (loaded is null) { log?.Invoke(FileName + " was not usable; every activation's error is unknown"); }
        (entries, highWater, var generation) = loaded ?? (new(StringComparer.Ordinal), 0, null);
        generationSaved = generation is not null;
        Generation = generation ?? Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    }

    public int Count { get { lock (gate) { return entries.Count; } } }

    public DurableErrorRecord? Read(string activationId)
    {
        lock (gate) { return entries.TryGetValue(activationId, out var e) ? ToRecord(e) : null; }
    }

    // A repeat of the current error keeps its record: restart or replay cannot reset since (:224).
    public DurableErrorRecord Record(string activationId, string kind, string category, string code, DateTimeOffset since)
    {
        Check(activationId);
        if (!Valid(kind, category, code)) { throw new ArgumentException("not a closed error kind/category/code"); }
        var now = time.GetUtcNow();
        if (since > now) { throw new ArgumentException("an error cannot start in the future", nameof(since)); }
        lock (gate)
        {
            if (entries.TryGetValue(activationId, out var known) && known.Kind == kind && known.Category == category && known.Code == code)
            { return ToRecord(known); }
            return Write(activationId, new Entry(kind, category, code, Stamp(since), Next(known), Stamp(now)));
        }
    }

    // Explicit recovery only: a cleared record at a higher revision.
    public DurableErrorRecord Clear(string activationId)
    {
        Check(activationId);
        lock (gate)
        {
            entries.TryGetValue(activationId, out var known);
            return Write(activationId, new Entry(null, null, null, null, Next(known), Stamp(time.GetUtcNow())));
        }
    }

    // Saves the generation before any activation is minted under it, so one that a restart cannot find again is never relied on.
    public void EnsureGeneration()
    {
        lock (gate)
        {
            if (generationSaved) { return; }
            Save(entries, highWater);
        }
    }

    // Drops the records of activations that are no longer current.
    public void Retain(IReadOnlySet<string> currentActivations)
    {
        lock (gate)
        {
            var next = entries.Where(e => currentActivations.Contains(e.Key)).ToDictionary(StringComparer.Ordinal);
            if (next.Count == entries.Count) { return; }
            Save(next, highWater);
            entries = next;
        }
    }

    // Never below a revision this store handed out, even one since pruned, nor below the clock (Unix
    // ms x 1000, room for 1000 writes per ms), so a fence still rises after its record is evicted or
    // the file is lost or rejected (:245-248). Limit: once the file is lost, the fence is only as good as
    // the clock: a reopen in the same millisecond as the last writes, or a clock moved backwards, can
    // still regress it; a later slice binds the fence to a store generation. Overflow throws
    // before anything is saved or returned.
    long Next(Entry? known) => checked(Math.Max(Math.Max((known?.Revision ?? 0) + 1, highWater + 1),
        time.GetUtcNow().ToUnixTimeMilliseconds() * 1000));

    DurableErrorRecord Write(string activationId, Entry entry)
    {
        var next = new Dictionary<string, Entry>(entries, StringComparer.Ordinal) { [activationId] = entry };
        foreach (var old in next.Where(e => e.Key != activationId).OrderBy(e => e.Value.WrittenAt, StringComparer.Ordinal)
            .Take(next.Count - bound).ToList())
        { next.Remove(old.Key); }
        // Saved before it is kept: a record the file does not hold is never handed out as durable.
        Save(next, entry.Revision);
        entries = next;
        highWater = entry.Revision;
        return ToRecord(entry);
    }

    void Save(Dictionary<string, Entry> next, long water)
    {
        DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(new Saved(Schema, water, next, Generation), Json));
        generationSaved = true;
    }

    static DurableErrorRecord ToRecord(Entry e) => new(
        e.Kind is null ? null : new DurableSessionError(e.Kind, e.Category!, e.Code!, Parse(e.Since)), e.Revision);

    static void Check(string activationId)
    {
        if (!Activation(activationId)) { throw new ArgumentException("not an activation id", nameof(activationId)); }
    }

    // FleetActivations mints 32 lowercase hex digits.
    static bool Activation(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    static bool Valid(string? kind, string? category, string? code) =>
        category is "other" or "auth" or "rate" or "quota" or "model" or "network"
        && kind switch { "error" => category, "sign-in-needed" or "not-responding" => kind, _ => null } is { } expected && code == expected;

    static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static DateTimeOffset Parse(string? text) =>
        DateTimeOffset.ParseExact(text!, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    static bool Parses(string? text, out DateTimeOffset at) =>
        DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at);

    // Null when the file is malformed, another schema, or written in the future: unknown, never no error.
    static (Dictionary<string, Entry>, long, string?)? Load(string path, DateTimeOffset now)
    {
        Saved? saved;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Json); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (new(StringComparer.Ordinal), 0, null); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (saved is not { Schema: Schema, HighWater: >= 0 and <= MaxRevision, Entries: { } loaded }) { return null; }
        foreach (var (key, e) in loaded)
        {
            if (!Activation(key) || e is null || e.Revision is <= 0 or > MaxRevision || !Parses(e.WrittenAt, out var written) || written > now + Skew) { return null; }
            var cleared = e is { Kind: null, Category: null, Code: null, Since: null };
            if (!cleared && (!Valid(e.Kind, e.Category, e.Code) || !Parses(e.Since, out var since) || since > written)) { return null; }
        }
        var generation = saved.Generation is { Length: 32 } g && g.All(char.IsAsciiHexDigitLower) ? g : null;
        return (new(loaded, StringComparer.Ordinal), Math.Max(saved.HighWater, loaded.Values.Select(e => e.Revision).DefaultIfEmpty(0).Max()), generation);
    }
}
