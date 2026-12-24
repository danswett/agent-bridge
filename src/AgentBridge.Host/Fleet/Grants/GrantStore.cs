using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet.Grants;

public enum GrantStoreProblem { None, Missing, Unreadable, Oversize, BadMac, Version, Malformed, AuditIncomplete, Generation, WriteFailed, NotFound, Revoked, NotYetValid, Expired, RotationRequired }
public sealed record GrantStoreResult(GrantStoreProblem Problem, GrantDocument? Grant = null, bool Rotated = false)
{
    public bool Usable => Problem == GrantStoreProblem.None;
    public string? Diagnostic { get; init; }
}
public sealed record GrantListResult(GrantStoreProblem Problem, GrantDocument[] Grants)
{
    public string? Diagnostic { get; init; }
}

// Inputs are already person-authenticated by the receiver. No ingress or acting authority is enabled here.
public sealed class GrantStore
{
    public const string FileName = "fleet-grants.bin";
    public const int MaxBytes = 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, MaxDepth = 16
    };
    internal sealed record Intent(Guid Operation, Guid Grant, long Generation, string Action);
    internal sealed record State(int Version, long Generation, GrantDocument[] Grants, Guid[] Tombstones, Intent[] Intents,
        GrantCounterState? Counters = null);
    readonly string folder, path;
    readonly P256KeyPair key;
    readonly AgentAuditLog audit;
    readonly GrantScope knownOptions;
    readonly TimeProvider time;
    readonly Action<string, byte[]> write;
    readonly int maxBytes;
    GrantStoreProblem failure;
    string? failureDiagnostic;

    public GrantStore(string profileFolder, P256KeyPair key, AgentAuditLog audit, GrantScope knownOptions, TimeProvider? time = null)
        : this(profileFolder, key, audit, knownOptions, time, null) { }
    internal GrantStore(string profileFolder, P256KeyPair key, AgentAuditLog audit, GrantScope knownOptions, TimeProvider? time,
        Action<string, byte[]>? write, int maxBytes = MaxBytes)
    {
        if (maxBytes is < 32 or > MaxBytes) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
        this.maxBytes = maxBytes;
        folder = Path.GetFullPath(profileFolder); path = Path.Combine(folder, FileName);
        if (folder != Path.GetFullPath(audit.Profile)) { throw new ArgumentException("audit profile mismatch", nameof(audit)); }
        this.key = key; this.audit = audit; this.time = time ?? TimeProvider.System;
        this.knownOptions = knownOptions;
        this.write = write ?? ((file, bytes) => DeviceMacFile.Write(file, bytes, message => throw new IOException(message)));
    }

    public GrantStoreResult Issue(GrantDocument acceptedGrant) => Transaction(state =>
    {
        var valid = GrantValidator.Validate(acceptedGrant, knownOptions);
        if (!valid.Valid) { return (null, new(GrantStoreProblem.Malformed)); }
        var grant = valid.Grant!;
        if (state.Tombstones.Contains(grant.Id)) { return (null, new(GrantStoreProblem.Revoked)); }
        if (state.Grants.Any(g => g.Id == grant.Id)) { return (null, new(GrantStoreProblem.Generation)); }
        grant = grant with { ExpiresAt = GrantValidator.Expiry(grant), Roles = grant.Roles.IsDefault ? [] : grant.Roles,
            StopTargets = grant.StopTargets.IsDefault ? [] : grant.StopTargets };
        return (Next(state with { Grants = [.. state.Grants, grant] }, grant.Id, "grant.issue"), new(GrantStoreProblem.None, grant));
    }, firstGrant: acceptedGrant.Id);

    public GrantStoreResult Revoke(Guid id, long generation) => Transaction(state =>
    {
        if (state.Tombstones.Contains(id)) { return (null, new(GrantStoreProblem.None)); }
        var result = Find(state, id, generation, checkTime: false);
        if (!result.Usable) { return (null, result); }
        return (Next(state with { Grants = state.Grants.Where(g => g.Id != id).ToArray(),
            Tombstones = [.. state.Tombstones, id] }, id, "grant.revoke"), new(GrantStoreProblem.None));
    });

    public GrantStoreResult TryGetUsable(Guid id, long generation) =>
        Transaction(state => (null, Find(state, id, generation, checkTime: true)), allowNew: false);
    public GrantStoreResult TryGetUsable(Guid id) => Transaction(state =>
        (null, Find(state, id, state.Grants.SingleOrDefault(g => g.Id == id)?.Generation ?? 1, checkTime: true)), allowNew: false);

    public GrantListResult List()
    {
        GrantDocument[] grants = [];
        var result = Transaction(state => { grants = state.Grants; return (null, new(GrantStoreProblem.None)); },
            allowNew: false, readOnly: true);
        return new(result.Problem, grants) { Diagnostic = result.Diagnostic };
    }

    internal static State Next(State state, Guid id, string action) => state with { Generation = state.Generation + 1,
        Intents = [.. state.Intents, new(Guid.NewGuid(), id, state.Generation + 1, action)] };
    internal GrantStoreResult Find(State state, Guid id, long generation, bool checkTime, DateTimeOffset? observedAt = null)
    {
        if (state.Tombstones.Contains(id)) { return new(GrantStoreProblem.Revoked); }
        var grant = state.Grants.SingleOrDefault(g => g.Id == id);
        if (grant is null) { return new(GrantStoreProblem.NotFound); }
        if (grant.Generation != generation) { return new(GrantStoreProblem.Generation); }
        var now = observedAt ?? time.GetUtcNow();
        return checkTime && (now < grant.NotBefore || state.Counters is { } counters && now < counters.ObservedAt)
            ? new(GrantStoreProblem.NotYetValid)
            : checkTime && GrantValidator.Expiry(grant) is { } expiry && now >= expiry
                ? new(GrantStoreProblem.Expired) : new(GrantStoreProblem.None, grant);
    }

    internal GrantStoreResult Transaction(Func<State, (State? Next, GrantStoreResult Result)> change, bool allowNew = true, bool readOnly = false, Guid? firstGrant = null,
        bool priorEffects = false)
    {
        using var transaction = FleetEndGates.EnterAsync(folder, "grant-transaction").GetAwaiter().GetResult();
        GrantStoreResult Failed(GrantStoreProblem problem, string? diagnostic)
        {
            failure = problem; failureDiagnostic = diagnostic;
            return new(problem) { Diagnostic = diagnostic };
        }
        var step = "profile-privacy";
        void Step(string name) => step = name;
        if (failure != GrantStoreProblem.None) { return new(failure) { Diagnostic = failureDiagnostic }; }
        try
        {
            if (!readOnly) { PrivateFolder.Ensure(folder); }
            Step("grant-lock");
            using var held = AgentAuditLog.Lock(path, read: readOnly);
            if (failure != GrantStoreProblem.None) { return new(failure) { Diagnostic = failureDiagnostic }; }
            State state;
            var rotated = false;
            try { state = Load(allowNew, readOnly, Step, out var resumed); rotated = resumed && firstGrant is not null; }
            catch (StoreFault e) when (e.Problem == GrantStoreProblem.RotationRequired && firstGrant is { } id)
            {
                // Only a person-confirmed issue retires a pre-grant audit, as part of this issuance and only once it
                // would succeed: with no grant history, the store after rotation is exactly this empty state.
                var trial = change(new(1, 0, [], [], []));
                if (trial.Next is null) { return trial.Result; }
                Step("audit-first-grant-rotation");
                if (audit.RotateForFirstGrant(key, id) is { } reason)
                { return new(GrantStoreProblem.RotationRequired) { Diagnostic = $"{step}: {reason}" }; }
                (state, rotated) = (Load(allowNew, readOnly, Step, out _), true);
            }
            Step("grant-change");
            var (next, result) = change(state);
            // HoldTree replaces this array even for an idempotent hold/release: provenance may already be durable.
            priorEffects |= next is not null && next.Counters?.RecoveryTargets != state.Counters?.RecoveryTargets;
            result = result with { Rotated = rotated };
            if (next is null) { return result; }
            var body = JsonSerializer.SerializeToUtf8Bytes(next, Json);
            // Revoke must never be refused by the lifetime cap; each needs a live grant, so Load's 512 bounds them.
            if (body.Length > maxBytes - 32 || next.Intents.Length > 256 && next.Intents[^1].Action != "grant.revoke")
            { return priorEffects ? Failed(GrantStoreProblem.WriteFailed, "grant-change: Oversize") : new(GrantStoreProblem.Oversize); }
            var intent = next.Intents[^1];
            var metadata = new GateAuditMetadata(1, intent.Operation, Guid.Empty, 0, "intent", "local",
                "person-client", intent.Grant, "none", GrantBinding: Convert.ToHexString(SHA256.HashData(body)));
            var entry = new AgentAuditEntry("local", intent.Operation.ToString(), "person:local", [], intent.Action,
                intent.Grant.ToString(), "reserved", Gate: metadata) { Grant = intent.Grant.ToString() };
            Step("audit-intent");
            if (!audit.Append(entry, retryableLock: true)) { return Failed(GrantStoreProblem.WriteFailed, $"{step}: AppendFailed"); }
            Step("grant-write");
            try { write(path, [.. Mac(body), .. body]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException)
            { return Failed(GrantStoreProblem.WriteFailed, $"{step}: {e.GetType().Name}"); }
            Step("audit-terminal");
            return audit.Append(entry with { Outcome = GateAuditProjection.SuccessFor(intent.Action)!,
                Gate = metadata with { Phase = "terminal" } }) ? result : Failed(GrantStoreProblem.WriteFailed, $"{step}: AppendFailed");
        }
        // A read must not create its missing lock, nor latch a first-use read failure into a later person issue.
        catch (Exception e) when (readOnly && step == "grant-lock" && e is FileNotFoundException or DirectoryNotFoundException)
        { return new(GrantStoreProblem.Missing) { Diagnostic = $"{step}: {e.GetType().Name}" }; }
        // A verified lock collision can be retried only before effects.
        catch (IOException e) when ((step is "grant-lock" or "audit-lock" or "audit-intent")
            && (OperatingSystem.IsWindows() ? (e.HResult & 0xffff) is 32 or 33 : e.HResult is 11 or 35))
        { return priorEffects ? Failed(GrantStoreProblem.WriteFailed, $"{step}: LockContention")
            : new(GrantStoreProblem.Unreadable) { Diagnostic = $"{step}: LockContention" }; }
        catch (StoreFault e) when (e.Problem == GrantStoreProblem.RotationRequired && !priorEffects) { return new(e.Problem) { Diagnostic = e.Diagnostic }; }
        catch (StoreFault e) { return Failed(e.Problem, e.Diagnostic ?? step); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return Failed(GrantStoreProblem.Unreadable, $"{step}: {e.GetType().Name}"); }
        catch (CryptographicException e) { return Failed(GrantStoreProblem.BadMac, $"{step}: {e.GetType().Name}"); }
        catch (JsonException e) { return Failed(GrantStoreProblem.Malformed, $"{step}: {e.GetType().Name}"); }
    }

    State Load(bool allowNew, bool readOnly, Action<string> step, out bool resumed)
    {
        byte[]? body = null;
        State state;
        try
        {
            step("grant-file");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { throw new StoreFault(GrantStoreProblem.Unreadable, "grant-file: ReparsePoint"); }
            using var stream = File.OpenRead(path);
            step("grant-file-privacy");
            if (!DeviceMacFile.IsPrivate(path)) { throw new StoreFault(GrantStoreProblem.Unreadable, "grant-file-privacy: NotPrivate"); }
            if (stream.Length > maxBytes) { throw new StoreFault(GrantStoreProblem.Oversize); }
            if (stream.Length < 32) { throw new StoreFault(GrantStoreProblem.BadMac); }
            step("grant-file-read");
            var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); body = bytes[32..];
            step("grant-mac");
            if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32), Mac(body))) { throw new StoreFault(GrantStoreProblem.BadMac); }
            step("grant-json");
            state = JsonSerializer.Deserialize<State>(body, Json) ?? throw new StoreFault(GrantStoreProblem.Malformed);
            if (state.Version != 1) { throw new StoreFault(GrantStoreProblem.Version); }
            if (state.Generation <= 0 || state.Grants is null || state.Tombstones is null || state.Intents is null
                || state.Intents.Length is 0 or > 512 || state.Generation != state.Intents.Length
                || state.Grants.Any(g => !GrantValidator.ValidateShape(g).Valid)
                || state.Grants.Select(g => g.Id).Distinct().Count() != state.Grants.Length
                || state.Tombstones.Any(id => id == Guid.Empty || state.Grants.Any(g => g.Id == id))
                || state.Tombstones.Distinct().Count() != state.Tombstones.Length || !GrantCounters.Valid(state.Counters))
            { throw new StoreFault(GrantStoreProblem.Malformed); }
        }
        catch (FileNotFoundException) { state = new(1, 0, [], [], []); }
        step("audit-rotation-resume");
        resumed = !readOnly && audit.FinishRotation(key);
        // Grant-file authentication needs only the grant lock, not the shared audit lock.
        step("audit-lock");
        using var auditHeld = AgentAuditLog.Lock(readOnly ? Path.Combine(folder, "audit") :
            PrivateFolder.Ensure(Path.Combine(folder, "audit"), "the agent audit folder", "agent actions are not recorded"), read: true, audit.LockTiming);
        long retained = 0;
        var adopted = false;
        string? rotation = null;
        // Rotation is read under the same audit lock as the rows, so a concurrent write never makes it look absent.
        step("audit-projection");
        var (rows, complete) = GateAuditProjection.Load(folder, alreadyLocked: true, boundary: (floor, unproven) =>
        { retained = floor; adopted = unproven; step("audit-rotation-read"); rotation = AgentAuditLog.Rotation(folder, key); step("audit-projection"); });
        // Heads never prove a cutoff: grants need both streams to start with one verified rotation genesis. Only a
        // profile with no grant history can still rotate; for any other, a lost genesis is lost evidence.
        if (rotation is null) { throw new StoreFault(body is null && retained == 0
            && !rows.Any(r => r.Action is "grant.issue" or "grant.revoke") ? GrantStoreProblem.RotationRequired : GrantStoreProblem.AuditIncomplete); }
        // Adopted history is unproven, and per-stream chains cannot see a rollback of one stream: require one global gated sequence.
        step("audit-verification");
        if (!complete || adopted || retained > 0 || !audit.Verify(readOnly: true, key: key).Intact || !audit.Verify(launch: true, readOnly: true, key: key).Intact
            || rows.Where(r => r.Gate is not null).Select(r => r.Gate!.Sequence).Order().Where((s, i) => s != i + 1L).Any())
        { throw new StoreFault(GrantStoreProblem.AuditIncomplete); }
        var history = rows.Where(r => r.Action is "grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update").ToArray();
        if (body is not null && history.Length == 0) { throw new StoreFault(GrantStoreProblem.AuditIncomplete); }
        var operations = history.GroupBy(r => r.Gate?.Operation).OrderBy(g => g.First().Gate?.Sequence).ToArray();
        if (operations.Any(g => g.Count() != 2 || g.First().Gate is not { Phase: "intent" }
            || g.Last().Gate is not { Phase: "terminal" } || g.Last().Gate!.Sequence <= g.First().Gate!.Sequence || g.Last().Outcome != GateAuditProjection.SuccessFor(g.First().Action)
            || g.First().Gate!.GrantBinding != g.Last().Gate!.GrantBinding))
        { throw new StoreFault(GrantStoreProblem.AuditIncomplete); }
        if (body is null && operations.Length > 0) { throw new StoreFault(GrantStoreProblem.Missing); }
        var revisionProblem = adopted ? GrantStoreProblem.AuditIncomplete : GrantStoreProblem.Generation;
        if (operations.Length != state.Generation) { throw new StoreFault(revisionProblem); }
        for (var i = 0; i < operations.Length; i++)
        {
            var intent = state.Intents[i];
            if (intent is null || intent.Generation != i + 1 || operations[i].Any(r => r.Gate!.Operation != intent.Operation
                || r.Request != intent.Operation.ToString() || r.Target != intent.Grant.ToString() || r.Action != intent.Action
                || r.Gate.Incarnation != intent.Grant || r.Principal != "person:local"))
            { throw new StoreFault(revisionProblem); }
        }
        if (body is not null && operations[^1].First().Gate!.GrantBinding != Convert.ToHexString(SHA256.HashData(body)))
        { throw new StoreFault(revisionProblem); }
        if (body is null && !allowNew) { throw new StoreFault(GrantStoreProblem.Missing); }
        return state;
    }
    byte[] Mac(byte[] body) => DeviceMacFile.Mac(body, key, "agent-bridge fleet grant store v1"u8);
    sealed class StoreFault(GrantStoreProblem problem, string? diagnostic = null) : Exception
    {
        internal GrantStoreProblem Problem => problem;
        internal string? Diagnostic => diagnostic;
    }
}
