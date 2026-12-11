using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record FleetRoleReservation(Guid Request, string Principal, string SubjectBinding, string Binding,
    string CallerRole, string[] Chain, string Role, DateTimeOffset AdmittedAt, string State, StopTarget? Target = null);
internal sealed record FleetRoleAccountingResult(string Problem, FleetRoleReservation? Reservation = null);

// Receiver-owned evidence only; no ingress, dispatch, process inspection or permission activation.
internal sealed class FleetRoleAccounting(AgentAuditLog audit, TimeProvider? time = null)
{
    sealed record State(int Version, DateTimeOffset ObservedAt, FleetRoleReservation[] Reservations);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, MaxDepth = 12 };
    readonly TimeProvider clock = time ?? TimeProvider.System;
    internal Action<int>? Step { get; init; }
    internal int MaxBytes { get; init; } = 4 * 1024 * 1024;
    const int MaxRequests = 4096;
    string PathFor(string suffix) => Path.Combine(audit.Profile, "fleet-role-accounting." + suffix);
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    static bool Target(StopTarget? value) => value is not null && GrantValidator.Target(value) && FleetSessionId.IsCanonical(value.Session);

    internal FleetRoleAccountingResult Reserve(FleetRoleCaller caller, FleetRoleRequest request, string binding, FleetRoleLaunchPolicy policy)
    {
        if (!policy.Enabled || !FleetRoleAuthorization.Valid(policy)
            || !policy.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal)) { return new("policy"); }
        if (!GrantValidator.Subject(caller.Subject) || !FleetSessionId.IsCanonical(caller.Subject.Session)
            || request.Request == Guid.Empty || !Digest(binding)
            || request.Action != LaunchProtocol.Launch || request.Role is not ("builder" or "reviewer")
            || request.Session is not null || request.Seat is not null || request.Predecessor is not null
            || caller.Chain.Length > AgentAuditLog.MaxChain
            || caller.Chain.Any(c => c is null || c.Length > AgentAuditLog.MaxField)) { return new("bad-argument"); }
        var principal = AgentProtocol.Principal(caller.Subject.SourceHost, caller.Subject.Session);
        var subject = Hash(JsonSerializer.SerializeToUtf8Bytes(caller.Subject, Json));
        var candidate = new FleetRoleReservation(request.Request, principal, subject, binding,
            caller.RecordedCoordinatorRole, caller.Chain.ToArray(), request.Role, default, "pending");
        return Run((state, now) =>
        {
            var previous = state.Reservations.SingleOrDefault(r => r.Request == request.Request);
            if (previous is not null && previous.Principal == principal && previous.SubjectBinding == subject
                && previous.Binding == binding && previous.Role == request.Role
                && previous.CallerRole == caller.RecordedCoordinatorRole) { return (state, new("duplicate", previous)); }
            // Refusals record the clock high-water mark at most once a minute; exact replays stay write-free.
            if (previous is not null) { return (Observe(state, now), new("binding")); }
            if (state.Reservations.Length >= MaxRequests) { return (Observe(state, now), new("full")); }
            if (state.Reservations.Count(r => r.State is "pending" or "started") >= policy.LivePerMachine
                || state.Reservations.Count(r => r.Principal == principal && r.State != "no-start"
                    && now - r.AdmittedAt < TimeSpan.FromHours(1)) >= policy.LaunchesPerCallerPerHour)
            { return (Observe(state, now), new("cap")); }
            var row = candidate with { AdmittedAt = now };
            var next = state with { ObservedAt = now, Reservations = [.. state.Reservations, row] };
            // Each pending row keeps room for its own Confirm or NoStart (a target adds about 140 bytes).
            return JsonSerializer.SerializeToUtf8Bytes(next, Json).Length
                + 256L * next.Reservations.Count(r => r.State == "pending") > MaxBytes
                ? (Observe(state, now), new("full")) : (next, new("none", row));
        }, candidate);
    }

    static State Observe(State state, DateTimeOffset now) => now - state.ObservedAt >= TimeSpan.FromMinutes(1) ? state with { ObservedAt = now } : state;

    internal FleetRoleReservation[]? Active()
    {
        FleetRoleReservation[]? rows = null;
        var result = Run((state, _) =>
        {
            rows = state.Reservations.Where(r => r.State is "pending" or "started").ToArray();
            return (state, new("none"));
        });
        return result.Problem == "none" ? rows : null;
    }

    internal FleetRoleAccountingResult Confirm(Guid request, StopTarget target) => Change(request, row =>
        !Target(target) || row.State is not ("pending" or "started")
            || row.Target is { } old && old != target ? null : row with { State = "started", Target = target });
    // The trusted adapter must supply proven no-start or exact-process exit, never a caller's assertion.
    internal FleetRoleAccountingResult NoStart(Guid request) => Change(request, row =>
        row.State is "pending" or "no-start" && row.Target is null ? row with { State = "no-start" } : null);
    internal FleetRoleAccountingResult Failed(Guid request) => Change(request, row =>
        row.State is "pending" or "failed" && row.Target is null ? row with { State = "failed" } : null);
    internal FleetRoleAccountingResult Exited(Guid request, StopTarget target) => Change(request, row =>
        row.State is "started" or "exited" && row.Target == target ? row with { State = "exited" } : null);

    FleetRoleAccountingResult Change(Guid request, Func<FleetRoleReservation, FleetRoleReservation?> change) =>
        Run((state, now) =>
        {
            var row = state.Reservations.SingleOrDefault(r => r.Request == request);
            if (row is null) { return (state, new("not-found")); }
            var next = change(row);
            if (next is null) { return (state, new("binding")); }
            if (next.Target is { } target && state.Reservations.Any(r => r.Request != request && r.Target is { } other
                && (other.Session == target.Session || other.ProcessInstance == target.ProcessInstance)))
            { return (state, new("binding")); }
            return next == row ? (state, new("none", row))
                : (state with { ObservedAt = now,
                    Reservations = state.Reservations.Select(r => r.Request == request ? next : r).ToArray() }, new("none", next));
        });

    FleetRoleAccountingResult Run(Func<State, DateTimeOffset, (State State, FleetRoleAccountingResult Result)> change,
        FleetRoleReservation? refused = null)
    {
        try
        {
            PrivateFolder.Ensure(audit.Profile);
            Plain(PathFor("lock"));
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
            using var held = new FileStream(PathFor("lock"), options);
            if (!audit.Bootstrap() || !audit.Verify().Intact || !audit.Verify(launch: true).Intact) { throw new IOException("audit unavailable"); }
            var now = clock.GetUtcNow();
            var state = Load(now);
            if (now < state.ObservedAt) { return new("clock"); }
            var (next, result) = change(state, now);
            if (ReferenceEquals(next, state)) { return result; }
            var row = result.Reservation ?? refused ?? throw new IOException("missing accounting attribution");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
            if (bytes.Length > MaxBytes) { return new("full"); }
            DeviceMacFile.Write(PathFor("pending"), bytes, audit.Say);
            Step?.Invoke(1);
            // The audit digest is the commit point: a crash afterwards must recover this snapshot.
            if (!audit.Append(new("local", row.Request.ToString("D"), row.Principal, row.Chain,
                "fleet.role.accounting", Hash(bytes), result.Problem == "none" ? row.State : result.Problem)
                { RoleAuthorization = new(LaunchProtocol.Launch, row.CallerRole, "unknown", row.Role,
                    row.Target?.Session, null, null) }) || !audit.Verify().Intact || !audit.Verify(launch: true).Intact)
            { throw new IOException("accounting audit unavailable"); }
            Step?.Invoke(2);
            File.Move(PathFor("pending"), PathFor("bin"), overwrite: true);
            Step?.Invoke(3);
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            audit.Say($"fleet role accounting refused: {e.GetType().Name}");
            return new("accounting-unavailable");
        }
    }

    State Load(DateTimeOffset now)
    {
        long retained = 0; bool adopted = false, anchored = false;
        // Adopted history is unproven and per-stream chains miss a one-stream rollback: require the launch anchor and one gated sequence.
        // Presence suffices here: Run's preceding Verify(launch: true) already rejected an invalid or mismatched launches.head.
        var (rows, complete) = GateAuditProjection.Load(audit.Profile, boundary: (floor, unproven) => (retained, adopted, anchored) =
            (floor, unproven, File.Exists(Path.Combine(audit.Profile, AgentAuditLog.FolderName, "launches.head"))));
        var latest = rows.LastOrDefault(r => r.Action == "fleet.role.accounting");
        var gated = rows.Where(r => r.Gate is not null).Select(r => r.Gate!.Sequence).Order().ToArray();
        if (!complete || adopted || latest is not null && !anchored || gated.Distinct().Count() != gated.Length
            || gated.Where(s => s > retained).Where((s, i) => s != retained + i + 1L).Any()) { throw new IOException("accounting audit incomplete"); }
        var saved = Read(PathFor("bin"));
        var pending = Read(PathFor("pending"));
        if (latest is null)
        {
            if (saved is not null) { throw new IOException("unbound accounting"); }
            if (pending is not null) { File.Delete(PathFor("pending")); }
            return new(1, now, []);
        }
        if (!Digest(latest.Target)) { throw new IOException("invalid accounting digest"); }
        if (pending is not null && Hash(pending) == latest.Target)
        { File.Move(PathFor("pending"), PathFor("bin"), overwrite: true); (saved, pending) = (pending, null); }
        if (saved is null || Hash(saved) != latest.Target) { throw new IOException("accounting binding mismatch"); }
        var state = JsonSerializer.Deserialize<State>(saved, Json);
        if (state is null || !Valid(state)) { throw new IOException("invalid accounting state"); }
        // An unaudited staged update cannot have dispatched; discard it only after proving the current state.
        if (pending is not null) { File.Delete(PathFor("pending")); }
        return state;
    }

    byte[]? Read(string path)
    {
        Plain(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes) { throw new IOException("accounting state full"); }
            var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
    }

    static void Plain(string path)
    {
        try { if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { throw new IOException("accounting path is not a regular file"); } }
        catch (FileNotFoundException) { }
    }

    static bool Valid(State state) => state.Version == 1 && state.ObservedAt != default
        && state.Reservations is { Length: <= MaxRequests } rows
        && rows.Select(r => r?.Request).Distinct().Count() == rows.Length
        && rows.All(r => r is not null && r.Request != Guid.Empty
            && r.Principal is { Length: > 0 and <= AgentAuditLog.MaxField }
            && Digest(r.SubjectBinding) && Digest(r.Binding) && LaunchProtocol.IsRole(r.CallerRole)
            && r.Chain is { Length: <= AgentAuditLog.MaxChain } && r.Chain.All(c => c is not null && c.Length <= AgentAuditLog.MaxField)
            && r.Role is "builder" or "reviewer" && r.AdmittedAt != default && r.AdmittedAt <= state.ObservedAt
            && (r.State is "pending" or "no-start" or "failed" ? r.Target is null : r.State is "started" or "exited" && Target(r.Target)))
        && rows.Where(r => r.Target is not null).Select(r => r.Target!.Session).Distinct().Count() == rows.Count(r => r.Target is not null)
        && rows.Where(r => r.Target is not null).Select(r => r.Target!.ProcessInstance).Distinct().Count() == rows.Count(r => r.Target is not null);
}
