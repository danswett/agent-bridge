using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Transport;

public sealed record RelayRegistrySnapshot(string Generation, long Revision, ImmutableArray<JsonElement> Frames);

// Connection/account-owned process memory; replacement connections must bootstrap a fresh instance.
public sealed class RelayRegistryCache
{
    const int MaxBufferedChanges = 256, MaxBufferedBytes = 16 * RegistryStreamProtocol.MaxFrameBytes;
    readonly object gate = new();
    readonly List<JsonElement> buffered = [];
    Dictionary<string, JsonElement> rows = new(StringComparer.Ordinal);
    RelayRegistrySnapshot? snapshot;
    long lease;
    int bufferedBytes;
    bool pending;
    public RelayRegistrySnapshot? Snapshot => Volatile.Read(ref snapshot);
    public event Action? ResyncNeeded;

    public long BeginBaseline()
    {
        lock (gate) { Clear(); pending = true; return lease; }
    }

    public void Invalidate() { lock (gate) { Clear(); } }

    void Clear()
    {
        lease = checked(lease + 1);
        pending = false;
        buffered.Clear();
        bufferedBytes = 0;
        rows.Clear();
        Volatile.Write(ref snapshot, null);
    }

    public bool CompleteBaseline(long lease, IReadOnlyList<JsonElement> frames) =>
        CompleteBaseline(lease, frames, out _);

    internal bool CompleteBaseline(long lease, IReadOnlyList<JsonElement> frames, out bool interrupted)
    {
        bool valid;
        lock (gate)
        {
            interrupted = false;
            if (!pending || this.lease != lease) { interrupted = true; return false; }
            valid = ReadBaseline(frames, out var next, out var generation, out var revision);
            if (valid)
            {
                foreach (var change in buffered)
                {
                    if (!Apply(next, change, generation, ref revision)) { interrupted = true; valid = false; break; }
                }
            }
            if (!valid) { Clear(); }
            else
            {
                rows = next;
                pending = false;
                buffered.Clear();
                bufferedBytes = 0;
                Publish(generation, revision);
            }
        }
        if (!valid) { ResyncNeeded?.Invoke(); }
        return valid;
    }

    public void ApplyChanged(JsonElement frame)
    {
        var resync = false;
        lock (gate)
        {
            if (!pending && snapshot is null) { return; }
            if (!Changed(frame)) { resync = true; }
            else if (pending)
            {
                var bytes = Encoding.UTF8.GetByteCount(frame.GetRawText());
                if (buffered.Count >= MaxBufferedChanges || bytes > MaxBufferedBytes - bufferedBytes) { resync = true; }
                else { buffered.Add(frame.Clone()); bufferedBytes += bytes; }
            }
            else
            {
                var current = snapshot!;
                var revision = current.Revision;
                if (!Apply(rows, frame, current.Generation, ref revision)) { resync = true; }
                else if (revision != current.Revision) { Publish(current.Generation, revision); }
            }
            if (resync) { Clear(); }
        }
        if (resync) { ResyncNeeded?.Invoke(); }
    }

    void Publish(string generation, long revision) =>
        Volatile.Write(ref snapshot, new(generation, revision, rows.Values.ToImmutableArray()));

    static bool ReadBaseline(IReadOnlyList<JsonElement> frames, out Dictionary<string, JsonElement> next,
        out string generation, out long revision)
    {
        next = new(StringComparer.Ordinal);
        generation = "";
        revision = 0;
        if (frames.Count == 0) { return false; }
        var terminal = frames[^1];
        if (!Watermark(terminal, "registry", out generation, out revision)
            || !terminal.TryGetProperty("known", out var known) || known.ValueKind != JsonValueKind.Array
            || terminal.TryGetProperty("machine", out _) || terminal.TryGetProperty("part", out _) || terminal.TryGetProperty("of", out _)) { return false; }
        foreach (var entry in known.EnumerateArray())
        {
            if (!Machine(entry, out var id) || !Metadata(entry) || !Online(entry)
                || !next.TryAdd(id, Merge(default, entry))) { return false; }
        }
        var parts = new HashSet<int>();
        var machines = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < frames.Count - 1; i++)
        {
            var frame = frames[i];
            if (!Watermark(frame, "registry", out var g, out var r) || g != generation || r != revision
                || frame.TryGetProperty("known", out _) || !Machine(frame, out var id) || !Metadata(frame)
                || !Record(frame) || !Integer(frame, "part", out var part) || part < 1 || part >= frames.Count
                || !Integer(frame, "of", out var total) || total != frames.Count - 1
                || !parts.Add((int)part) || !machines.Add(id)) { return false; }
            next.TryGetValue(id, out var previous);
            next[id] = Merge(previous, frame);
        }
        return true;
    }

    static bool Apply(Dictionary<string, JsonElement> next, JsonElement frame, string generation, ref long revision)
    {
        // Buffered frames were validated on arrival; replay never sorts around a hole.
        if (frame.GetProperty("generation").GetString() != generation) { return false; }
        var incoming = frame.GetProperty("revision").GetInt64();
        if (incoming <= revision) { return true; }
        if (revision == long.MaxValue || incoming != revision + 1) { return false; }
        var id = frame.GetProperty("machine").GetString()!;
        if (frame.TryGetProperty("removed", out _)) { next.Remove(id); }
        else
        {
            next.TryGetValue(id, out var previous);
            next[id] = Merge(previous, frame);
        }
        revision = incoming;
        return true;
    }

    static JsonElement Merge(JsonElement previous, JsonElement frame)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in new[] { "machine", "name", "online", "lastSeen", "record", "stale" })
        {
            if (frame.TryGetProperty(key, out var value)) { fields[key] = value; }
            else if (key != "stale" && previous.ValueKind == JsonValueKind.Object && previous.TryGetProperty(key, out value)) { fields[key] = value; }
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    static bool Changed(JsonElement frame) =>
        Watermark(frame, "registry-changed", out _, out var revision) && revision > 0
        && Machine(frame, out _) && Metadata(frame) && !frame.TryGetProperty("known", out _)
        && (frame.TryGetProperty("removed", out var removed)
            ? removed.ValueKind == JsonValueKind.True && !frame.TryGetProperty("record", out _) && !frame.TryGetProperty("online", out _)
            : Record(frame));

    static bool Record(JsonElement frame) =>
        Online(frame) && frame.TryGetProperty("record", out var record)
        && (frame.GetProperty("online").ValueKind == JsonValueKind.True ? record.ValueKind == JsonValueKind.Object : record.ValueKind == JsonValueKind.Null);

    static bool Online(JsonElement frame) =>
        frame.TryGetProperty("online", out var online) && online.ValueKind is JsonValueKind.True or JsonValueKind.False;

    static bool Machine(JsonElement frame, out string id)
    {
        id = Text(frame, "machine") ?? "";
        return !string.IsNullOrWhiteSpace(id);
    }

    static string? Text(JsonElement frame, string key)
    {
        if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) { return null; }
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; } // Invalid surrogate escapes are malformed wire data.
    }

    static bool Metadata(JsonElement frame) =>
        (!frame.TryGetProperty("stale", out var stale) || stale.ValueKind is JsonValueKind.True or JsonValueKind.False)
        && (!frame.TryGetProperty("name", out var name) || name.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        && (!frame.TryGetProperty("lastSeen", out var seen) || seen.ValueKind == JsonValueKind.Null
            || seen.ValueKind == JsonValueKind.String && seen.TryGetDateTimeOffset(out _));

    static bool Integer(JsonElement frame, string key, out long value)
    {
        value = 0;
        return frame.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out value);
    }

    static bool Watermark(JsonElement frame, string type, out string generation, out long revision)
    {
        generation = "";
        revision = 0;
        if (frame.ValueKind != JsonValueKind.Object || frame.TryGetProperty("error", out _)
            || Text(frame, "t") != type || Text(frame, "generation") is not { Length: 16 } text
            || !text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            || !Integer(frame, "revision", out revision) || revision < 0) { return false; }
        generation = text;
        return true;
    }
}
