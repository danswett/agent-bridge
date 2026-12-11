using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal sealed record ReplyMarker(Guid Correlation, string Account, string Sender, SessionProcess Incarnation,
    string AddresseeMachine, string Addressee, DateTimeOffset At);
internal sealed record ReplyEvidence(Guid Request, string Account, string FromMachine, string FromSession,
    string Target, SessionProcess Incarnation);

internal sealed class ReplyExpectations : IDisposable
{
    const int MaxBytes = 4 * 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };
    sealed record Entry(ReplyMarker Marker, Guid[] Delivered,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Claim = null);
    sealed record Snapshot(int Version, Entry[] Entries);
    readonly Lock gate = new();
    readonly string path;
    readonly TimeProvider time;
    readonly FileStream ownership;
    Dictionary<Guid, Entry> entries;
    bool disposed;

    // #6430: a reply wait is one agent turn; a marker still unanswered after a day is abandoned (its addressee ended, or the
    // answer came on an unattributed path). Expiring it frees the bounded file; markers younger than this are never evicted.
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(1);
    readonly TimeSpan ttl;
    readonly int maxBytes;

    internal ReplyExpectations(string profileFolder, TimeProvider time, TimeSpan? ttl = null, int maxBytes = MaxBytes)
    {
        this.time = time;
        this.ttl = ttl ?? DefaultTtl;
        this.maxBytes = Math.Min(maxBytes, MaxBytes);
        var folder = PrivateFolder.Ensure(Path.Combine(profileFolder, "reply-expectations"),
            "the reply marker folder", "no reply marker is accepted or cleared");
        path = Path.Combine(folder, "markers.json");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        ownership = new FileStream(path + ".lock", options);
        try
        {
            // The exclusive lock proves no other writer is mid-commit, so any temp file left here is from a crash.
            foreach (var temp in Directory.EnumerateFiles(folder, "markers.json.*.tmp"))
            {
                var name = Path.GetFileName(temp);
                var guid = name.Length == "markers.json.".Length + 32 + ".tmp".Length ? name["markers.json.".Length..^".tmp".Length] : "";
                if (name.StartsWith("markers.json.", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                    guid.All(char.IsAsciiHexDigitLower) && Guid.TryParseExact(guid, "N", out _)) { File.Delete(temp); }
            }
            entries = Read();
            var live = Live();
            if (live.Count != entries.Count) { Commit(live); }
        }
        catch { ownership.Dispose(); throw; }
    }

    Dictionary<Guid, Entry> Live()
    {
        var now = time.GetUtcNow();
        return entries.Where(e => now - e.Value.Marker.At < ttl).ToDictionary();
    }

    internal ReplyMarker Expect(string account, string sender, SessionProcess incarnation, string machine, string addressee)
    {
        lock (gate)
        {
            Ready();
            var marker = new ReplyMarker(Guid.NewGuid(), account, sender, incarnation, machine, addressee, time.GetUtcNow());
            if (!Valid(marker)) { throw new ArgumentException("A reply marker requires complete account, session and process bindings."); }
            var next = Live();
            next[marker.Correlation] = new(marker, []);
            Commit(next);
            return marker;
        }
    }

    internal ReplyMarker[] All()
    {
        lock (gate) { Ready(); return [.. entries.Values.Select(e => e.Marker)]; }
    }

    internal string? Claim(Guid correlation, Guid request, string account, string fromMachine, string fromSession,
        string target, Func<string, SessionProcess?> process, bool replay = false)
    {
        lock (gate)
        {
            Ready();
            if (!entries.TryGetValue(correlation, out var entry)) { return "replyMarkerUnknown"; }
            var marker = entry.Marker;
            if (marker.Account != account || marker.AddresseeMachine != fromMachine || marker.Addressee != fromSession ||
                FleetSessionId.ForNode(marker.Sender, target) is null || process(marker.Sender) != marker.Incarnation)
            { return "replyMarkerBinding"; }
            if (time.GetUtcNow() - marker.At >= ttl) { return "replyMarkerExpired"; }
            if (entry.Claim is { } held) { return held == request && replay ? null : "replyMarkerUsed"; }
            if (request == Guid.Empty || replay ||
                entries.Any(e => e.Key != correlation && e.Value.Claim == request) ||
                entry.Delivered.Length != 0)
            { return "replyMarkerUsed"; }
            Commit(new(entries) { [correlation] = entry with { Claim = request } });
            return null;
        }
    }

    internal bool? HasOutstanding(string account, string sender, SessionProcess incarnation)
    {
        lock (gate)
        {
            Ready();
            return incarnation is not { Id: > 0, StartedAt: { } start } || start <= DateTimeOffset.UnixEpoch ? null : entries.Values.Any(e =>
                e.Marker.Account == account && e.Marker.Sender == sender && e.Marker.Incarnation == incarnation);
        }
    }

    // Only the verified delivery path supplies evidence. Queue acceptance, keys sent and a
    // generic Working event are not delivery/consumption proofs, including after recovery.
    internal bool Delivered(Guid correlation, ReplyEvidence evidence)
    {
        lock (gate)
        {
            Ready();
            if (Match(correlation, evidence) is not { } entry || entry.Claim is { } claim && claim != evidence.Request) { return false; }
            if (entry.Delivered.Contains(evidence.Request)) { return true; }
            var next = new Dictionary<Guid, Entry>(entries)
                { [correlation] = entry with { Delivered = [.. entry.Delivered, evidence.Request] } };
            Commit(next);
            return true;
        }
    }

    // The caller must attribute this later Working observation to this exact delivered
    // request, not to truncated display text or another turn that happened to be working.
    internal bool Observe(Guid correlation, ReplyEvidence evidence, SessionStatus status)
    {
        lock (gate)
        {
            Ready();
            if (status != SessionStatus.Working || Match(correlation, evidence) is not { } entry ||
                !entry.Delivered.Contains(evidence.Request)) { return false; }
            var next = new Dictionary<Guid, Entry>(entries);
            next.Remove(correlation);
            Commit(next);
            return true;
        }
    }

    // A send proven not to have left withdraws its own fresh marker (S12b); once delivery evidence exists only Observe or a
    // person stop clears it.
    internal bool NotSent(Guid correlation)
    {
        lock (gate)
        {
            Ready();
            if (!entries.TryGetValue(correlation, out var entry) || entry.Delivered.Length != 0 || entry.Claim is not null) { return false; }
            var next = new Dictionary<Guid, Entry>(entries);
            next.Remove(correlation);
            Commit(next);
            return true;
        }
    }

    // Person-only stop integration is deliberately separate from agent delivery evidence.
    internal int PersonStopped(string account, string sender, SessionProcess incarnation)
    {
        lock (gate)
        {
            Ready();
            var next = entries.Where(e => e.Value.Marker.Account != account || e.Value.Marker.Sender != sender ||
                e.Value.Marker.Incarnation != incarnation).ToDictionary();
            var removed = entries.Count - next.Count;
            if (removed > 0) { Commit(next); }
            return removed;
        }
    }

    Entry? Match(Guid correlation, ReplyEvidence e)
    {
        if (e.Request == Guid.Empty || !entries.TryGetValue(correlation, out var found)) { return null; }
        var m = found.Marker;
        return m.Account == e.Account && m.AddresseeMachine == e.FromMachine && m.Addressee == e.FromSession &&
            m.Sender == e.Target && m.Incarnation == e.Incarnation ? found : null;
    }

    static bool Valid(ReplyMarker? m) => m is { Correlation: var id, Account.Length: > 0 and <= 128,
        Incarnation: { Id: > 0, StartedAt: not null } } && id != Guid.Empty &&
        !string.IsNullOrWhiteSpace(m.Account) && FleetSessionId.IsCanonical(m.Sender) &&
        FleetSessionId.IsCanonical(m.Addressee) && TransferProtocol.IsDeviceId(m.AddresseeMachine) &&
        m.Incarnation.StartedAt > DateTimeOffset.UnixEpoch && m.At > DateTimeOffset.UnixEpoch;

    Dictionary<Guid, Entry> Read()
    {
        FileStream stream;
        try { stream = File.OpenRead(path); }
        catch (FileNotFoundException) { return []; }
        using (stream)
        {
            if (stream.Length is < 1 or > MaxBytes) { throw new InvalidDataException("Reply marker state exceeds its size bound."); }
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream, Json);
            if (snapshot is not { Version: 1 or 2, Entries: not null } || snapshot.Entries.Any(e =>
                e is null || !Valid(e.Marker) || e.Delivered is null || e.Delivered.Contains(Guid.Empty) ||
                e.Claim == Guid.Empty || snapshot.Version == 1 && e.Claim is not null ||
                e.Claim is { } claim && e.Delivered.Any(request => request != claim) ||
                e.Delivered.Distinct().Count() != e.Delivered.Length) ||
                snapshot.Version == 2 && snapshot.Entries.All(e => e.Claim is null) ||
                snapshot.Entries.Where(e => e.Claim is not null).Select(e => e.Claim).Distinct().Count() != snapshot.Entries.Count(e => e.Claim is not null) ||
                snapshot.Entries.Select(e => e.Marker.Correlation).Distinct().Count() != snapshot.Entries.Length)
            { throw new InvalidDataException("Reply marker state is damaged; no markers are accepted or cleared."); }
            return snapshot.Entries.ToDictionary(e => e.Marker.Correlation);
        }
    }

    void Commit(Dictionary<Guid, Entry> next)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(next.Values.Any(e => e.Claim is not null) ? 2 : 1, [.. next.Values]), Json);
        if (bytes.Length > maxBytes) { throw new IOException("Reply marker state is full; existing markers are retained."); }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temp, path, overwrite: true);
            entries = next;
        }
        finally { if (File.Exists(temp)) { File.Delete(temp); } }
    }

    void Ready() => ObjectDisposedException.ThrowIf(disposed, this);
    public void Dispose()
    {
        lock (gate) { if (!disposed) { ownership.Dispose(); disposed = true; } }
    }
}
