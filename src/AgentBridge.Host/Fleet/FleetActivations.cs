using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Migration;

namespace AgentBridge.Host.Fleet;

// Host-local activation ids (roster-contract.md, "Closed state, error recovery"). An activation is
// one process of one session: the same live process (pid and a start within SessionProcess.StartSlack) keeps its id across a
// host restart; a new process, or one whose start is unknown, gets a new id that inherits nothing.
// The publisher fills these under rosterDurableErrorV1, dark in production. At most MaxEntries records, the oldest minted dropped.
public sealed class FleetActivations
{
    public const string FileName = "fleet-activations.json";
    public const int MaxEntries = 4096;
    const string Schema = "agent-bridge.fleet-activations/v1";
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ErrorGeneration: the durable-error store generation the activation was minted under (#6398); absent is none known.
    sealed record Entry(string ActivationId, int Pid, string StartedAt, string MintedAt, string? ErrorGeneration = null);
    sealed record Saved(string? Schema, Dictionary<string, Entry>? Entries);

    readonly string path;
    readonly TimeProvider time;
    readonly int bound;
    readonly object gate = new();
    Dictionary<string, Entry> entries;
    readonly Dictionary<(string, int), string> uncertain = new();
    readonly Queue<(string, int)> uncertainOrder = new();

    public FleetActivations(string folder, TimeProvider time, Action<string>? log = null, int bound = MaxEntries)
    {
        path = Path.Combine(folder, FileName);
        this.time = time;
        this.bound = bound;
        var loaded = Load(path, time.GetUtcNow());
        if (loaded is null) { log?.Invoke(FileName + " was not usable; every session gets a new activation"); }
        entries = loaded ?? new(StringComparer.Ordinal);
    }

    public int Count { get { lock (gate) { return entries.Count; } } }

    public string Get(string sessionId, SessionProcess? process, string? errorGeneration = null) => Get(sessionId, process, errorGeneration, out _);

    // Saved: this call minted and saved the activation; a reused one (this process seen before, perhaps by an earlier host
    // run) is false, so whatever is done once per activation (#9062 B2c: binding its launch) is never redone after a restart.
    public string Get(string sessionId, SessionProcess? process, string? errorGeneration, out bool saved)
    {
        saved = false;
        if (process is not { Id: > 0 }) { return Mint(); }
        if (process.StartedAt is not { } started) { return Uncertain(sessionId, process.Id); }
        var start = Stamp(started);
        lock (gate)
        {
            // #8927: a restarted Linux host re-estimates the same start up to SessionProcess.StartSlack off; the stored start stands.
            if (entries.TryGetValue(sessionId, out var known) && Parses(known.StartedAt, out var stored) && process.Is(known.Pid, stored.UtcTicks))
            { return known.ActivationId; }
            var minted = new Entry(Mint(), process.Id, start, Stamp(time.GetUtcNow()), errorGeneration);
            var next = new Dictionary<string, Entry>(entries, StringComparer.Ordinal) { [sessionId] = minted };
            foreach (var old in next.OrderBy(e => e.Value.MintedAt, StringComparer.Ordinal).Take(next.Count - bound).ToList())
            { next.Remove(old.Key); }
            // Saved before it is kept: an id the file does not hold is never handed out as one that survives a restart.
            Save(next);
            entries = next;
            saved = true;
            return minted.ActivationId;
        }
    }

    // A known pid with an unknown start keeps one id for this host run only: never saved, so a
    // restart mints fresh. Bounded as the file is, the oldest dropped first.
    string Uncertain(string sessionId, int pid)
    {
        lock (gate)
        {
            if (uncertain.TryGetValue((sessionId, pid), out var id)) { return id; }
            uncertain[(sessionId, pid)] = id = Mint();
            uncertainOrder.Enqueue((sessionId, pid));
            while (uncertain.Count > bound) { uncertain.Remove(uncertainOrder.Dequeue()); }
            return id;
        }
    }

    // The start this saved activation was minted with, so a re-estimate inside StartSlack never moves it (#8927); null when not saved.
    public DateTimeOffset? StartedAtOf(string sessionId, string activationId)
    {
        lock (gate)
        {
            return entries.TryGetValue(sessionId, out var e) && e.ActivationId == activationId && Parses(e.StartedAt, out var at) ? at : null;
        }
    }

    // The durable-error store generation this saved activation was minted under, or null when none is known: an uncertain or
    // replaced activation, or one minted before the store had a saved generation (#6398).
    public string? ErrorGenerationOf(string sessionId, string activationId)
    {
        lock (gate) { return entries.TryGetValue(sessionId, out var e) && e.ActivationId == activationId ? e.ErrorGeneration : null; }
    }

    // #9062 B2d: the saved activation of this session for this process (pid, and a start within StartSlack as Get allows); never mints.
    public string? Current(string sessionId, SessionProcess process)
    {
        if (process is not { Id: > 0, StartedAt: not null }) { return null; }
        lock (gate)
        {
            return entries.TryGetValue(sessionId, out var e) && Parses(e.StartedAt, out var stored) && process.Is(e.Pid, stored.UtcTicks) ? e.ActivationId : null;
        }
    }

    // Drops the records of sessions the host no longer lists.
    public void Retain(IReadOnlySet<string> present)
    {
        lock (gate)
        {
            var next = entries.Where(e => present.Contains(e.Key)).ToDictionary(StringComparer.Ordinal);
            if (next.Count == entries.Count) { return; }
            Save(next);
            entries = next;
        }
    }

    void Save(Dictionary<string, Entry> next) => DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(new Saved(Schema, next), Json));

    static string Mint() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    // Null when the file is malformed, another schema, or minted in the future.
    static Dictionary<string, Entry>? Load(string path, DateTimeOffset now)
    {
        Saved? saved;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Json); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(StringComparer.Ordinal); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (saved is not { Schema: Schema, Entries: { } loaded }) { return null; }
        foreach (var (key, e) in loaded)
        {
            if (key.Length == 0 || e is null || e.Pid <= 0 || e.ActivationId is not { Length: 32 } id || !id.All(char.IsAsciiHexDigitLower)
                || !Parses(e.StartedAt, out _) || !Parses(e.MintedAt, out var minted) || minted > now + Skew
                || e.ErrorGeneration is { } generation && !(generation.Length == 32 && generation.All(char.IsAsciiHexDigitLower)))
            { return null; }
        }
        return new(loaded, StringComparer.Ordinal);
    }

    static bool Parses(string? text, out DateTimeOffset at) =>
        DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at);
}
