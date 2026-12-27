using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Launch;

public enum LaunchRequestState { Queued, Launching, Launched, Refused, Failed }

// Used: the id finished before and its outcome is past Retention, so there is no record to show;
// it is never launched again.
public enum EnqueueStatus { Added, Existing, Conflict, InvalidId, Used }

// Never the prompt: only its binding hash and bounded launcher metadata.
public sealed record LaunchRequestRecord(string Id, LaunchRequestState State, string TextHash, DateTimeOffset QueuedAt, DateTimeOffset ChangedAt)
{
    public string? Session { get; init; }
    public string? Code { get; init; }
    public string? Claim { get; init; }
    public LaunchAssignment? Assignment { get; init; }
    public bool? EndWhenIdle { get; init; }
    public string? DisplayRole { get; init; }
    public DateTimeOffset? QueueDeadline { get; init; }
    public DateTimeOffset? FollowingDeadline { get; init; }
    // #9062 B2c: the launched process that owns this launch, by pid and exact start; set once, only on a launched record.
    public int? ProcessId { get; init; }
    public DateTimeOffset? ProcessStartedAt { get; init; }
    public bool Finished => State >= LaunchRequestState.Launched;
}

public readonly record struct EnqueueResult(EnqueueStatus Status, LaunchRequestRecord? Record);

// The pending intent (docs/design/native-launcher.md §4.1): who asked, under which grant, and, until the launch starts,
// its prompt and binding, so a queued launch can be resumed exactly. Starting deletes the prompt and binding; the
// authority stays, past the receipt's retention, until Release (a handoff or proof the process exited).
public sealed record LaunchIntent(string Principal)
{
    public string? Prompt { get; init; }
    public string? Binding { get; init; }
    public Guid? Grant { get; init; }
    public long? Generation { get; init; }
    public string? Claim { get; init; }
    public bool? EndWhenIdle { get; init; }
    public string? DisplayRole { get; init; }
    public DateTimeOffset? QueueDeadline { get; init; }
    public DateTimeOffset? FollowingDeadline { get; init; }
}

// Launch requests keyed by the caller's request id (#2743). Home Assistant's one payload slot let
// a second coordinator overwrite the first and lose its launch; here each id has its own record,
// launches at most once, and survives a restart in the profile folder. Retention is only how long
// a finished outcome stays readable; the id itself stays used (#3404 review).
public sealed class LaunchRequestStore
{
    public const string FileName = "launch-requests.json";
    // A file holding intents is version 2: an older host would ignore them and rewrite the file at its start,
    // deleting pending prompts and the authority kept for live processes, so it must refuse the file instead.
    // Without intents it stays version 1, which those hosts still read.
    public const int Version = 2;
    public const int LegacyVersion = 1;
    public const int MaxIdLength = 64;
    public const int MaxRecords = 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    // How long, and how many, used ids are remembered after their outcome expires. 30 days far
    // outlasts any caller's retry of one request, and 4096 ids (under 1 MB of file) is over
    // 130 launches a day for all of it. Owner (Dec 14, 2026): a launch is never refused for the
    // host's own bookkeeping. At a cap the store makes room (MakeRoom) and the launch goes ahead.
    public const int MaxUsedIds = 4096;
    public static readonly TimeSpan UsedKept = TimeSpan.FromDays(30);

    readonly Lock _gate = new();
    readonly string _path;
    readonly TimeProvider _time;
    readonly Action<string>? _log;
    Dictionary<string, LaunchRequestRecord> _records;
    Dictionary<string, UsedId> _used;
    Dictionary<string, LaunchIntent> _intents;
    TaskCompletionSource<bool> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    static readonly JsonSerializerOptions MetadataJson = new() { Converters = { new LaunchDeadlineConverter() } };

    readonly record struct UsedId(string TextHash, DateTimeOffset FinishedAt);

    LaunchRequestStore(string path, TimeProvider time, Action<string>? log, Dictionary<string, LaunchRequestRecord> records, Dictionary<string, UsedId> used,
        Dictionary<string, LaunchIntent> intents) =>
        (_path, _time, _log, _records, _used, _intents) = (path, time, log, records, used, intents);

    // Null with a reason when the file cannot be trusted. It is kept as found, never replaced:
    // an empty store over it would forget which requests already launched and launch them again.
    public static (LaunchRequestStore? Store, string? Problem) Open(string profileFolder, TimeProvider time, Action<string>? log = null)
    {
        var path = Path.Combine(profileFolder, FileName);
        try
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception absent) when (absent is FileNotFoundException or DirectoryNotFoundException)
            {
                return (new LaunchRequestStore(path, time, log, new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)), null);
            }
            if (Parse(bytes) is not ({ } records, { } used, { } intents)) { return (null, $"{path} is damaged; it is kept as found and no launch request is accepted"); }
            var now = time.GetUtcNow();
            // A launch under way when the host stopped may have started a session: it is never
            // tried again unasked.
            foreach (var r in records.Values.Where(r => r.State == LaunchRequestState.Launching).ToList())
            {
                records[r.Id] = r with { State = LaunchRequestState.Failed, Code = "restarted", ChangedAt = now > r.ChangedAt ? now : r.ChangedAt };
            }
            var store = new LaunchRequestStore(path, time, log, records, used, intents);
            store.Prune(now);
            store.Save();
            return (store, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, $"{path} could not be read ({e.Message}); it is kept as found and no launch request is accepted");
        }
    }

    public static bool IsValidId(string? id) => IsToken(id, MaxIdLength);

    public EnqueueResult Enqueue(string id, string launchText, LaunchRequest? metadata = null, LaunchIntent? intent = null)
    {
        if (!IsValidId(id)) { return new(EnqueueStatus.InvalidId, null); }
        if (metadata is not null && LaunchProtocol.Check(metadata) is not null) { throw new ArgumentException("invalid launch metadata", nameof(metadata)); }
        var hash = Hash(launchText);
        var kept = intent is null ? null : intent with
        {
            Binding = launchText, Claim = metadata?.Claim, EndWhenIdle = metadata?.EndWhenIdle, DisplayRole = metadata?.DisplayRole,
            QueueDeadline = metadata?.QueueDeadline, FollowingDeadline = metadata?.FollowingDeadline,
        };
        if (kept is not null && !IntentValid(id, kept, hash, queued: true)) { throw new ArgumentException("invalid launch intent", nameof(intent)); }
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            if (_records.TryGetValue(id, out var existing))
            {
                return new(existing.TextHash == hash ? EnqueueStatus.Existing : EnqueueStatus.Conflict, existing);
            }
            if (_used.TryGetValue(id, out var used)) { return new(used.TextHash == hash ? EnqueueStatus.Used : EnqueueStatus.Conflict, null); }
            var record = new LaunchRequestRecord(id, LaunchRequestState.Queued, hash, now, now)
            {
                Claim = metadata?.Claim, Assignment = metadata?.Assignment, EndWhenIdle = metadata?.EndWhenIdle, DisplayRole = metadata?.DisplayRole,
                QueueDeadline = metadata?.QueueDeadline, FollowingDeadline = metadata?.FollowingDeadline,
            };
            List<string> dropped = [];
            Commit(() =>
            {
                MakeRoom(dropped);
                _records[id] = record;
                if (kept is not null) { _intents[id] = kept; }
            });
            foreach (var line in dropped) { _log?.Invoke(line); }
            return new(EnqueueStatus.Added, record);
        }
    }

    public LaunchIntent? Intent(string id)
    {
        lock (_gate) { return _intents.GetValueOrDefault(id); }
    }

    // True when the id launched or settled before and its outcome is past Retention: it is never launched again.
    public bool Expired(string id)
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            return _used.ContainsKey(id);
        }
    }

    // Drops a kept intent once its launch has an outcome; a queued or launching one is not released.
    public bool Release(string id)
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            if (!_intents.ContainsKey(id) || _records.TryGetValue(id, out var r) && !r.Finished) { return false; }
            Commit(() => _intents.Remove(id));
            return true;
        }
    }

    public LaunchRequestRecord? Get(string id)
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            return _records.GetValueOrDefault(id);
        }
    }

    public IReadOnlyList<LaunchRequestRecord> All()
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            return Ordered();
        }
    }

    public async Task WatchAsync(string id, DateTimeOffset deadline, CancellationToken ct = default)
    {
        while (true)
        {
            Task<bool> changed;
            lock (_gate)
            {
                if (Get(id) is not { Finished: false } || _time.GetUtcNow() >= deadline) { return; }
                changed = _changed.Task;
            }
            try { await LaunchWatch.UntilAsync(changed, deadline, _time, ct); }
            catch (TimeoutException) { return; }
        }
    }

    public bool Begin(string id) => Move(id, LaunchRequestState.Launching, null, null);
    public bool Launched(string id, string session) => Move(id, LaunchRequestState.Launched, Checked(session, nameof(session)), null);
    public bool Refuse(string id, string code) => Move(id, LaunchRequestState.Refused, null, Checked(code, nameof(code)));
    public bool Fail(string id, string code) => Move(id, LaunchRequestState.Failed, null, Checked(code, nameof(code)));
    // #9431: one a restart left failed "restarted" whose audit proves it started is settled launched, the only move out of a failure.
    public bool Recovered(string id, string session) => Move(id, LaunchRequestState.Launched, Checked(session, nameof(session)), null, restarted: true);

    // #9062 B2c: the first process to claim a launched request owns it, saved before it is kept; afterwards only that same
    // process (pid and exact start) does. False for any other process, or a request that is not launched.
    public bool OwnProcess(string id, int pid, DateTimeOffset startedAt)
    {
        if (pid <= 0) { return false; }
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var r) || r.State != LaunchRequestState.Launched) { return false; }
            if (r.ProcessId is { } owner) { return owner == pid && r.ProcessStartedAt == startedAt; }
            Commit(() => _records[r.Id] = r with { ProcessId = pid, ProcessStartedAt = startedAt });
            return true;
        }
    }

    // Forward only: queued to launching or straight to a refusal or failure; launching to an
    // outcome. False, changing nothing, for anything else. Times never go back with a clock set
    // back, since changedAt before queuedAt reads as damage at the next start.
    bool Move(string id, LaunchRequestState to, string? session, string? code, bool restarted = false)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            if (!_records.TryGetValue(id, out var r)) { return false; }
            var allowed = restarted ? r is { State: LaunchRequestState.Failed, Code: "restarted" }
                : r.State == LaunchRequestState.Queued ? to is LaunchRequestState.Launching or LaunchRequestState.Refused or LaunchRequestState.Failed
                : r.State == LaunchRequestState.Launching && to >= LaunchRequestState.Launched;
            if (!allowed) { return false; }
            Commit(() =>
            {
                _records[r.Id] = r with { State = to, Session = session, Code = code, ChangedAt = now > r.ChangedAt ? now : r.ChangedAt };
                // Starting deletes the prompt; a launch that never started has no process to account for.
                if (_intents.TryGetValue(r.Id, out var intent) && r.State == LaunchRequestState.Queued)
                {
                    if (to == LaunchRequestState.Launching) { _intents[r.Id] = intent with { Prompt = null, Binding = null }; }
                    else { _intents.Remove(r.Id); }
                }
            });
            return true;
        }
    }

    // In memory only: the file catches up at its next write, and a reopen prunes again. An
    // expired outcome leaves its id used: pruning it once erased the evidence and let the same id
    // launch again. Queued and launching records are never pruned by age: they have not happened yet.
    void Prune(DateTimeOffset now)
    {
        foreach (var r in _records.Values.Where(r => r.Finished && now - r.ChangedAt >= Retention).ToList())
        {
            _records.Remove(r.Id);
            _used[r.Id] = new(r.TextHash, r.ChangedAt);
        }
        // A kept intent may be a live process, so its id stays used until the intent is released.
        foreach (var id in _used.Where(u => now - u.Value.FinishedAt >= UsedKept && !_intents.ContainsKey(u.Key)).Select(u => u.Key).ToList()) { _used.Remove(id); }
    }

    // Room for one more record (owner, Dec 14, 2026: a launch is never refused for the host's own bookkeeping). Every record
    // becomes a used id, so both count toward the used-id cap. Oldest first: a finished outcome becomes a used id before its
    // 24 hours, then the oldest finished id is forgotten, and a retry of a forgotten id would launch again. A queued or launching
    // record, or an id holding a kept intent (perhaps a live process), is never dropped; with nothing else left, the store
    // runs over its cap rather than refuse.
    void MakeRoom(List<string> dropped)
    {
        var finished = _records.Values.Where(r => r.Finished).OrderBy(r => r.ChangedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        for (var i = 0; _records.Count >= MaxRecords && i < finished.Count; i++)
        {
            var r = finished[i];
            _records.Remove(r.Id);
            _used[r.Id] = new(r.TextHash, r.ChangedAt);
            dropped.Add($"launch request store full: the outcome of {r.Id} ({Name(r.State)}, {r.ChangedAt:o}) is no longer kept; its id stays used");
        }
        if (_records.Count + _used.Count < MaxUsedIds && _records.Count < MaxRecords) { return; }
        var forgettable = _used.Where(u => !_intents.ContainsKey(u.Key)).Select(u => (Id: u.Key, At: u.Value.FinishedAt, Used: true))
            .Concat(_records.Values.Where(r => r.Finished && !_intents.ContainsKey(r.Id)).Select(r => (Id: r.Id, At: r.ChangedAt, Used: false)))
            .OrderBy(f => f.At).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        for (var i = 0; _records.Count + _used.Count >= MaxUsedIds && i < forgettable.Count; i++)
        {
            var (id, at, isUsed) = forgettable[i];
            if (isUsed) { _used.Remove(id); } else { _records.Remove(id); }
            dropped.Add($"launch request store full: {id} (finished {at:o}) is forgotten; a retry of it would launch again");
        }
        if (_records.Count >= MaxRecords || _records.Count + _used.Count >= MaxUsedIds)
        {
            dropped.Add($"launch request store over its cap ({_records.Count} requests, {_used.Count} used ids): the rest are queued, launching or held; launching anyway");
        }
    }

    // The change stands only once it is on disk, so memory never claims what a restart forgets.
    void Commit(Action change)
    {
        var before = (new Dictionary<string, LaunchRequestRecord>(_records, _records.Comparer), new Dictionary<string, UsedId>(_used, _used.Comparer),
            new Dictionary<string, LaunchIntent>(_intents, _intents.Comparer));
        change();
        try { Save(); }
        catch { (_records, _used, _intents) = before; throw; }
        var changed = _changed;
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult(true);
    }

    List<LaunchRequestRecord> Ordered() => [.. _records.Values.OrderBy(r => r.QueuedAt).ThenBy(r => r.Id, StringComparer.Ordinal)];

    void Save()
    {
        if (_intents.Count > 0) { PrivateFolder.Ensure(Path.GetDirectoryName(_path)!, "the launch request folder", "no launch request is saved"); }
        var partial = _path + ".tmp";
        File.Delete(partial);
        var stream = PrivateFolder.CreateNew(partial);
        try
        {
            Write(stream);
            File.Move(partial, _path, overwrite: true);
        }
        finally { File.Delete(partial); }
    }

    void Write(FileStream stream)
    {
        using (stream)
        {
            using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            w.WriteStartObject();
            w.WriteNumber("version", _intents.Count > 0 ? Version : LegacyVersion);
            w.WriteStartArray("requests");
            foreach (var r in Ordered())
            {
                w.WriteStartObject();
                w.WriteString("id", r.Id);
                w.WriteString("state", Name(r.State));
                w.WriteString("textHash", r.TextHash);
                if (r.Session is { } s) { w.WriteString("session", s); }
                if (r.Code is { } c) { w.WriteString("code", c); }
                if (r.Claim is { } claim) { w.WriteString("claim", claim); }
                if (r.Assignment is { } assignment) { w.WritePropertyName("assignment"); JsonSerializer.Serialize(w, assignment, ProtocolJson.Options); }
                if (r.EndWhenIdle is { } end) { w.WriteBoolean("endWhenIdle", end); }
                if (r.DisplayRole is { } role) { w.WriteString("displayRole", role); }
                if (r.QueueDeadline is { } queue) { w.WriteString("queueDeadline", queue); }
                if (r.FollowingDeadline is { } following) { w.WriteString("followingDeadline", following); }
                if (r.ProcessId is { } pid) { w.WriteNumber("processId", pid); }
                if (r.ProcessStartedAt is { } processStarted) { w.WriteString("processStartedAt", processStarted.ToString("o", CultureInfo.InvariantCulture)); }
                w.WriteString("queuedAt", r.QueuedAt.ToString("o", CultureInfo.InvariantCulture));
                w.WriteString("changedAt", r.ChangedAt.ToString("o", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("used");
            foreach (var (id, u) in _used.OrderBy(u => u.Value.FinishedAt).ThenBy(u => u.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject();
                w.WriteString("id", id);
                w.WriteString("textHash", u.TextHash);
                w.WriteString("finishedAt", u.FinishedAt.ToString("o", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // After the receipts in the same file, so an intent is never on disk without its record.
            if (_intents.Count > 0)
            {
                w.WriteStartArray("intents");
                foreach (var (id, i) in _intents.OrderBy(i => i.Key, StringComparer.Ordinal))
                {
                    w.WriteStartObject();
                    w.WriteString("id", id);
                    w.WriteString("principal", i.Principal);
                    if (i.Prompt is { } prompt) { w.WriteString("prompt", prompt); }
                    if (i.Binding is { } binding) { w.WriteString("binding", binding); }
                    if (i.Grant is { } grant) { w.WriteString("grant", grant.ToString("D")); }
                    if (i.Generation is { } generation) { w.WriteNumber("generation", generation); }
                    if (i.Claim is { } claim) { w.WriteString("claim", claim); }
                    if (i.EndWhenIdle is { } end) { w.WriteBoolean("endWhenIdle", end); }
                    if (i.DisplayRole is { } role) { w.WriteString("displayRole", role); }
                    if (i.QueueDeadline is { } queue) { w.WriteString("queueDeadline", queue); }
                    if (i.FollowingDeadline is { } following) { w.WriteString("followingDeadline", following); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.Flush();
            // On the disk before the rename: a power cut never leaves a zero-filled record.
            stream.Flush(flushToDisk: true);
        }
    }

    static string Name(LaunchRequestState state) => state.ToString().ToLowerInvariant();

    // Every record whole or the file is damaged: a record dropped as unreadable could be an id
    // that already launched.
    static (Dictionary<string, LaunchRequestRecord>, Dictionary<string, UsedId>, Dictionary<string, LaunchIntent>)? Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var e = doc.RootElement;
        var version = Json.Int(e, "version");
        if (e.ValueKind != JsonValueKind.Object || version is not (Version or LegacyVersion) || Json.Arr(e, "requests") is not { } list) { return null; }
        var records = new Dictionary<string, LaunchRequestRecord>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            var id = Json.Str(item, "id");
            var hash = Json.Str(item, "textHash");
            var session = Json.Str(item, "session");
            var code = Json.Str(item, "code");
            var stateText = Json.Str(item, "state");
            var pid = Json.Int(item, "processId");
            var processStarted = Time(item, "processStartedAt");
            var processPresent = item.ValueKind == JsonValueKind.Object && (item.TryGetProperty("processId", out _) || item.TryGetProperty("processStartedAt", out _));
            // Older records allowed a claim without a display role; keep their dedupe evidence, not new launch admission.
            var metadata = new LaunchRequest { Request = id ?? "", Claim = Field<string?>(item, "claim"),
                Assignment = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("assignment", out var assigned)
                    ? assigned.Deserialize<LaunchAssignment>(ProtocolJson.Options) : null,
                EndWhenIdle = Field<bool?>(item, "endWhenIdle"), DisplayRole = Field<string?>(item, "displayRole"),
                QueueDeadline = Field<DateTimeOffset?>(item, "queueDeadline"), FollowingDeadline = Field<DateTimeOffset?>(item, "followingDeadline") };
            LaunchRequestState? state = Enum.GetValues<LaunchRequestState>().Where(s => Name(s) == stateText).Select(s => (LaunchRequestState?)s).FirstOrDefault();
            if (!IsValidId(id) || state is not { } known || !IsHash(hash)
                || Time(item, "queuedAt") is not { } queued || Time(item, "changedAt") is not { } changed || changed < queued
                || (session is not null && !IsToken(session, 128)) || (code is not null && !IsToken(code, 128))
                || (known == LaunchRequestState.Launched) != (session is not null)
                || (known is LaunchRequestState.Refused or LaunchRequestState.Failed) != (code is not null)
                || processPresent && (pid is not > 0 || processStarted is null || known != LaunchRequestState.Launched)
                || LaunchProtocol.Check(metadata, requireClaimDisplayRole: false) is not null
                || !records.TryAdd(id!, new(id!, known, hash, queued, changed) { Session = session, Code = code,
                    Claim = metadata.Claim, Assignment = metadata.Assignment, EndWhenIdle = metadata.EndWhenIdle, DisplayRole = metadata.DisplayRole,
                    QueueDeadline = metadata.QueueDeadline, FollowingDeadline = metadata.FollowingDeadline,
                    ProcessId = processPresent ? pid : null, ProcessStartedAt = processPresent ? processStarted : null }))
            {
                return null;
            }
        }
        // A file written before used ids were kept has no list; its finished records become used
        // ids as their outcomes expire. Present, it is read whole like the records.
        var used = new Dictionary<string, UsedId>(StringComparer.Ordinal);
        if (e.TryGetProperty("used", out var spent))
        {
            if (spent.ValueKind != JsonValueKind.Array) { return null; }
            foreach (var item in spent.EnumerateArray())
            {
                var id = Json.Str(item, "id");
                var hash = Json.Str(item, "textHash");
                if (!IsValidId(id) || !IsHash(hash) || Time(item, "finishedAt") is not { } at || records.ContainsKey(id!) || !used.TryAdd(id!, new(hash!, at)))
                {
                    return null;
                }
            }
        }
        // Each intent belongs to a record or used id with the same binding; a queued one holds its prompt, any other none.
        var intents = new Dictionary<string, LaunchIntent>(StringComparer.Ordinal);
        if (e.TryGetProperty("intents", out var kept))
        {
            // A version 1 writer never kept intents.
            if (version == LegacyVersion || kept.ValueKind != JsonValueKind.Array) { return null; }
            foreach (var item in kept.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { return null; }
                var id = Json.Str(item, "id");
                var hash = id is null ? null : records.TryGetValue(id, out var r) ? r.TextHash : used.TryGetValue(id, out var u) ? u.TextHash : null;
                if (!Text(item, "principal", out var principal) || !Text(item, "prompt", out var prompt) || !Text(item, "binding", out var binding)
                    || !Text(item, "grant", out var grant))
                {
                    return null;
                }
                LaunchIntent intent;
                try
                {
                    intent = new(principal ?? "")
                    {
                        Prompt = prompt, Binding = binding,
                        Grant = grant is null ? null : Guid.ParseExact(grant, "D"), Generation = Field<long?>(item, "generation"),
                        Claim = Field<string?>(item, "claim"), EndWhenIdle = Field<bool?>(item, "endWhenIdle"), DisplayRole = Field<string?>(item, "displayRole"),
                        QueueDeadline = Field<DateTimeOffset?>(item, "queueDeadline"), FollowingDeadline = Field<DateTimeOffset?>(item, "followingDeadline"),
                    };
                }
                // A mistyped copy or an escaped lone surrogate in one cannot be read: damage, not a crash at startup.
                catch (Exception bad) when (bad is FormatException or InvalidOperationException or JsonException) { return null; }
                // While its receipt is kept, the intent's copies must be the receipt's own launcher fields.
                var owner = id is null ? null : records.GetValueOrDefault(id);
                if (hash is null || !IntentValid(id!, intent, hash, owner?.State == LaunchRequestState.Queued, requireClaimDisplayRole: false)
                    || owner is not null && (owner.Claim, owner.EndWhenIdle, owner.DisplayRole, owner.QueueDeadline, owner.FollowingDeadline)
                        != (intent.Claim, intent.EndWhenIdle, intent.DisplayRole, intent.QueueDeadline, intent.FollowingDeadline)
                    || !intents.TryAdd(id!, intent))
                {
                    return null;
                }
            }
        }
        if (version == Version && intents.Count == 0) { return null; }
        return (records, used, intents);
    }

    public const int MaxPrincipal = 256;
    public const int MaxBinding = 64 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // A present intent string must be a string: a mistyped one read as absent would silently drop it, and one
    // holding an escaped lone surrogate cannot be read at all.
    static bool Text(JsonElement item, string name, out string? value)
    {
        value = null;
        if (!item.TryGetProperty(name, out var v)) { return true; }
        if (v.ValueKind != JsonValueKind.String) { return false; }
        try { value = v.GetString(); }
        catch (InvalidOperationException) { return false; }
        return true;
    }

    // The file is UTF-8 JSON: a lone surrogate would be written as U+FFFD and no longer match its hash.
    static bool WellFormed(string? s, int maxBytes)
    {
        if (s is null) { return true; }
        try { return StrictUtf8.GetByteCount(s) <= maxBytes; }
        catch (ArgumentException) { return false; }
    }

    static bool IntentValid(string id, LaunchIntent i, string hash, bool queued, bool requireClaimDisplayRole = true) =>
        i.Principal is { Length: > 0 and <= MaxPrincipal } && !i.Principal.Any(char.IsControl) && WellFormed(i.Principal, MaxPrincipal * 4)
        && (i.Prompt is null) == (i.Binding is null) && (i.Binding is not null) == queued
        && (i.Binding is null || i.Binding.Length <= MaxBinding && WellFormed(i.Binding, MaxBinding * 4) && Hash(i.Binding) == hash)
        && WellFormed(i.Prompt, LaunchProtocol.MaxPrompt) && WellFormed(i.Claim, int.MaxValue)
        && (i.Grant is null) == (i.Generation is null) && i.Grant != Guid.Empty && i.Generation is null or > 0
        && LaunchProtocol.Check(new LaunchRequest { Request = id, Claim = i.Claim, EndWhenIdle = i.EndWhenIdle, DisplayRole = i.DisplayRole,
            QueueDeadline = i.QueueDeadline, FollowingDeadline = i.FollowingDeadline }, requireClaimDisplayRole) is null;

    // The UTF-16 units as they are: UTF-8 would read two different lone surrogates as one U+FFFD.
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));

    // Unlike tolerant transcript timestamps, persisted dedupe evidence must name a complete instant.
    static DateTimeOffset? Time(JsonElement item, string name)
    {
        var text = Json.Str(item, name);
        return text is { Length: >= 20 }
            && (text[19] != '.' || text.Length > 20 && char.IsAsciiDigit(text[20]))
            && DateTimeOffset.TryParseExact(text,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                    "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time : null;
    }

    static bool IsHash([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);
    static T? Field<T>(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value.Deserialize<T>(MetadataJson) : default;

    // Ids, session ids and codes are short plain tokens, so nothing else a caller sends can ride
    // into the file or a log line.
    static bool IsToken(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    static string Checked(string value, string name) =>
        IsToken(value, 128) ? value : throw new ArgumentException($"{name} must be 1 to 128 letters, digits, '-', '_' or '.'", name);
}
