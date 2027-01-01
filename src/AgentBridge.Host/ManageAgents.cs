using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// manage.agents.set's change (Phase 1, #6382; docs/protocol/v1-sessions.md, "Managing a machine"): the person's agent switches, sent
// to every host from a phone, browser or another machine's app so that none needs a hand edit. Only these keys, each only if named:
//   enabled        -> agents.enabled
//   launch         -> agents.launch.enabled
//   endWhenIdle    -> agents.endWhenIdle.enabled
//   allowAllLaunch -> agents.inbound.local.launch.allowAllLaunch (an absent grant is made as { workspaces "approved", permissions "ask" })
//   chiefRole      -> agents.chiefRole (null removes it)
//   chiefSession   -> the Chief seat (ChiefSeat, #10503 S2): Make Chief, the session that is Chief for agents.chiefRole (null clears it)
//   rolesSha256    -> fleet.roles, the whole role catalog: the catalog travels beside the command as JSON text, and this signed
//                     SHA-256 of its UTF-8 bytes (64 lowercase hex) binds it to the press (Bind)
// Written only while the agents section reads cleanly and agents.restrictions is off; with restrictions on they stay at the machine.
internal sealed record AgentsChange(bool? Enabled, bool? Launch, bool? EndWhenIdle, bool? AllowAllLaunch, bool ChiefRoleNamed, string? ChiefRole,
    string? RolesSha256 = null, JsonNode? Roles = null, bool ChiefSessionNamed = false, string? ChiefSession = null);

internal static class ManageAgents
{
    public const string Usage = "agent settings take one or more of enabled, launch, endWhenIdle, allowAllLaunch (each true or false), chiefRole (a role name, or null to remove it), chiefSession (the session to seat as Chief, or null to clear the seat) and rolesSha256 (the SHA-256 of the role catalog sent beside it)";
    static readonly string[] Names = ["enabled", "launch", "endWhenIdle", "allowAllLaunch", "chiefRole", "chiefSession", "rolesSha256"];
    // The catalog's text beside the command: well inside one channel message.
    public const int MaxRoles = 48 * 1024;
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static (AgentsChange? Change, string? Reason, string? Detail) Parse(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } given) { return (null, ManageReason.BadArgs, Usage); }
        var named = given.EnumerateObject().Select(p => p.Name).ToArray();
        if (named.Length == 0 || named.Any(n => !Names.Contains(n, StringComparer.Ordinal)) || named.Distinct(StringComparer.Ordinal).Count() != named.Length)
        { return (null, ManageReason.BadArgs, Usage); }
        bool? Switch(string name, ref bool bad)
        {
            if (!given.TryGetProperty(name, out var v)) { return null; }
            if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) { return v.GetBoolean(); }
            bad = true;
            return null;
        }
        var invalid = false;
        var change = new AgentsChange(Switch("enabled", ref invalid), Switch("launch", ref invalid), Switch("endWhenIdle", ref invalid),
            Switch("allowAllLaunch", ref invalid), given.TryGetProperty("chiefRole", out var role), null);
        if (change.ChiefRoleNamed)
        {
            if (role.ValueKind == JsonValueKind.String && LaunchProtocol.IsRole(role.GetString())) { change = change with { ChiefRole = role.GetString() }; }
            else if (role.ValueKind != JsonValueKind.Null) { invalid = true; }
        }
        if (given.TryGetProperty("chiefSession", out var seat))
        {
            if (seat.ValueKind == JsonValueKind.String && FleetSessionId.IsCanonical(seat.GetString())) { change = change with { ChiefSessionNamed = true, ChiefSession = seat.GetString() }; }
            else if (seat.ValueKind == JsonValueKind.Null) { change = change with { ChiefSessionNamed = true }; }
            else { invalid = true; }
        }
        if (given.TryGetProperty("rolesSha256", out var sha))
        {
            if (sha.ValueKind == JsonValueKind.String && sha.GetString() is { Length: 64 } hex && hex.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f'))
            { change = change with { RolesSha256 = hex }; }
            else { invalid = true; }
        }
        return invalid ? (null, ManageReason.InvalidValue, Usage) : (change, null, null);
    }

    // The catalog sent beside the command (data.roles), taken only when the signed rolesSha256 names it exactly and it would load as
    // FleetRoleCatalog reads it; a catalog sent without a signed hash, or a hash with no catalog, is not this press.
    public static (AgentsChange? Change, string? Reason, string? Detail) Bind(AgentsChange change, JsonElement data)
    {
        var sent = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("roles", out var r) ? r : (JsonElement?)null;
        if (change.RolesSha256 is null) { return sent is null ? (change, null, null) : (null, ManageReason.BadArgs, "a role catalog was sent without its signed rolesSha256"); }
        if (sent is not { ValueKind: JsonValueKind.String } text || text.GetString() is not { Length: > 0 and <= MaxRoles } catalog)
        { return (null, ManageReason.BadArgs, $"rolesSha256 needs the role catalog beside it as JSON text of at most {MaxRoles} characters"); }
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(catalog))) != change.RolesSha256)
        { return (null, ManageReason.BadArgs, "the role catalog sent is not the one the press signed"); }
        try
        {
            using var doc = JsonDocument.Parse(catalog);
            if (FleetRoleCatalog.Problem(doc.RootElement) is { } problem) { return (null, ManageReason.InvalidValue, problem); }
            var roles = JsonNode.Parse(catalog)!;
            // Materialized here, so a repeated name is refused now, not found while the file is being written.
            _ = roles.ToJsonString();
            return (change with { Roles = roles }, null, null);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        { return (null, ManageReason.InvalidValue, "the role catalog is not valid JSON or repeats a name"); }
    }

    // #10503 S2: what a Make Chief press needs from the host: the launch-recorded incarnation it seats, and its durable audit row (target,
    // outcome), written before the seat is (Q39); false when that row could not be written.
    internal sealed record SeatAccess(Func<string, SessionProcess?> Process, Func<string, string, bool> Audit, Func<string, SessionProcess, bool>? Record = null,
        Func<string, SessionProcess, bool>? Unrecorded = null);

    public static (ManageOutcome Outcome, string? Reason, string Detail) Apply(string folder, AgentsChange change) => Apply(folder, change, null);

    internal static (ManageOutcome Outcome, string? Reason, string Detail) Apply(string folder, AgentsChange change, SeatAccess? access)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try
        {
            using var held = HostConfigFile.Lock(folder);
            IEnumerable<string> already = [];
            if (File.Exists(path))
            {
                // Under the lock, from the file about to be changed: a section with a problem, or restrictions on, is the machine's to change.
                var (current, problem) = HostSettings.Parse(File.ReadAllText(path), path);
                if (problem is not null || current.AgentsProblems.Count != 0)
                { return (ManageOutcome.Refused, ManageReason.Unavailable, "this machine's agent settings have a problem; fix them at the machine first; nothing was changed"); }
                if (current.Agents.Restrictions)
                { return (ManageOutcome.Refused, ManageReason.NeedsRoster, "agents.restrictions is on here, so its agent settings are changed only at the machine; nothing was changed"); }
                already = current.SectionProblems;
            }
            var root = ConfigCommands.Read(path);
            var before = root.DeepClone();
            // Containers are made only for a value written, so turning off or removing what is absent leaves the file as it is.
            JsonObject Agents() => ConfigCommands.Object(root, "agents");
            if (change.Enabled is { } enabled) { Agents()["enabled"] = enabled; }
            if (change.Launch is { } launch) { ConfigCommands.Object(Agents(), "launch")["enabled"] = launch; }
            if (change.EndWhenIdle is { } endWhenIdle) { ConfigCommands.Object(Agents(), "endWhenIdle")["enabled"] = endWhenIdle; }
            if (change.AllowAllLaunch is true)
            {
                var local = ConfigCommands.Object(ConfigCommands.Object(Agents(), "inbound"), "local");
                if (local["launch"] is JsonObject grant) { grant["allowAllLaunch"] = true; }
                else { local["launch"] = new JsonObject { ["workspaces"] = "approved", ["permissions"] = "ask", ["allowAllLaunch"] = true }; }
            }
            else if (change.AllowAllLaunch is false && root["agents"]?["inbound"]?["local"]?["launch"] is JsonObject granted) { granted["allowAllLaunch"] = false; }
            if (change.ChiefRoleNamed)
            {
                if (change.ChiefRole is { } chief) { Agents()["chiefRole"] = chief; }
                else if (root["agents"] is JsonObject present) { present.Remove("chiefRole"); }
            }
            if (change.Roles is { } roles) { ConfigCommands.Object(root, "fleet")["roles"] = roles.DeepClone(); }
            // The seat is for the role agents.chiefRole names once this press is applied; with none, there is no one to seat.
            var seatRole = (root["agents"]?["chiefRole"] as JsonValue)?.TryGetValue<string>(out var named) == true ? named : null;
            if (change.ChiefSession is not null && seatRole is null)
            { return (ManageOutcome.Refused, ManageReason.InvalidValue, "a Chief seat needs agents.chiefRole set; nothing was changed"); }
            var (seated, seatReadable) = ChiefSeat.Read(folder);
            var process = change.ChiefSession is { } seatSession ? access?.Process(seatSession) : null;
            var seatSame = !change.ChiefSessionNamed || (change.ChiefSession is null
                ? seated is null && seatReadable
                : seated is { } s && s.Role == seatRole && string.Equals(s.Session, change.ChiefSession, StringComparison.OrdinalIgnoreCase)
                    && process is { StartedAt: { } at } && process.Is(s.Pid, s.Started.UtcTicks)
                    // S59: a seat whose launch record here was lost is pressed again in full, so its record is restored, audited.
                    && access?.Unrecorded?.Invoke(change.ChiefSession, process) != true);
            // A seat press is checked whole before anything is written (r5080631033): a seat it cannot replace, or a session this host
            // holds no launch-recorded process for, refuses it with config.json untouched; then its audit row, which must be written (Q39).
            if (!seatSame)
            {
                if (access is null) { return (ManageOutcome.Refused, ManageReason.Unavailable, "this host cannot seat a Chief; nothing was changed"); }
                if (change.ChiefSession is not null && !seatReadable)
                { return (ManageOutcome.Refused, ManageReason.Unavailable, "the Chief seat here is unreadable; clear it (chiefSession null) first; nothing was changed"); }
                if (change.ChiefSession is not null && process is not { Id: > 0, StartedAt: not null })
                { return (ManageOutcome.Refused, ManageReason.InvalidValue, "that session is not running here as a session that can be the Chief (a one-shot, a non-lead role, or outside an approved workspace); nothing was changed"); }
                if (!access.Audit(change.ChiefSession ?? "clear", "attempted"))
                { return (ManageOutcome.Refused, ManageReason.Unavailable, "the Chief seat's audit could not be written; nothing was changed"); }
            }
            if (JsonNode.DeepEquals(before, root))
            { return seatSame ? (ManageOutcome.Unchanged, null, "already set; nothing was changed") : Seat(folder, change, seatRole, process, access!, configWritten: false); }
            // Read back as serve would; written only if it adds no problem (another section's own problem stays the machine's), in one step.
            var text = root.ToJsonString(Indented) + Environment.NewLine;
            var (after, broken) = HostSettings.Parse(text, path);
            var added = (broken is null ? after.SectionProblems : after.SectionProblems.Prepend(broken)).Except(already, StringComparer.Ordinal).ToList();
            // Past the seat's attempted row, every exit that seats no one records that outcome (Q37).
            void Unseated() { if (!seatSame) { access!.Audit(change.ChiefSession ?? "clear", "failed"); } }
            if (added.Count != 0) { Unseated(); return (ManageOutcome.Refused, ManageReason.InvalidValue, "not written: " + string.Join("; ", added)); }
            if (change.Roles is not null && FleetRoleCatalog.Parse(text).Problem is { } unread) { Unseated(); return (ManageOutcome.Refused, ManageReason.InvalidValue, "not written: " + unread); }
            var temp = Path.Combine(folder, $".{HostSettings.FileName}.{Guid.NewGuid():N}.tmp");
            try { DurableText.Replace(temp, path, text); }
            catch { Unseated(); throw; }
            finally { File.Delete(temp); }
            return seatSame ? (ManageOutcome.Done, null, Summary(change)) : Seat(folder, change, seatRole, process, access!, configWritten: true);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        { return (ManageOutcome.Refused, ManageReason.Unavailable, $"this machine's config.json cannot be changed from another device ({e.Message}); nothing was changed"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (ManageOutcome.Failed, ManageReason.Unavailable, "config.json is being changed elsewhere or could not be written; nothing was changed"); }
    }

    // Written after config.json and the seat's audit row, under the config's lock; a seat that still cannot be written fails the press,
    // audited, and says what was written.
    static (ManageOutcome Outcome, string? Reason, string Detail) Seat(string folder, AgentsChange change, string? role, SessionProcess? process,
        SeatAccess access, bool configWritten)
    {
        bool done, recorded = true;
        try
        {
            // S59: a person's seat of a session whose launch record was lost records that incarnation first (SessionService.RecordSeat).
            done = change.ChiefSession is null ? ChiefSeat.Clear(folder) || true
                : (recorded = access.Record?.Invoke(change.ChiefSession, process!) != false)
                    && ChiefSeat.Write(folder, new(ChiefSeat.Version, role!, change.ChiefSession, DateTimeOffset.UtcNow, "person", process!.Id, process.StartedAt!.Value));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { done = false; }
        access.Audit(change.ChiefSession ?? "clear", done ? "done" : "failed");
        return done ? (ManageOutcome.Done, null, Summary(change))
            : (ManageOutcome.Failed, ManageReason.Unavailable, $"{(recorded ? "the Chief seat could not be written" : "that session is still being recovered, or its launch record could not be restored here; try again")}{(configWritten ? "; the other agent settings were" : "; nothing was changed")}");
    }

    static string Summary(AgentsChange c) => string.Join(", ", new[]
    {
        c.Enabled is { } e ? $"agents {On(e)}" : null,
        c.Launch is { } l ? $"agent launch {On(l)}" : null,
        c.EndWhenIdle is { } w ? $"end when idle {On(w)}" : null,
        c.AllowAllLaunch is { } a ? $"allow-all launch {On(a)}" : null,
        c.ChiefRoleNamed ? c.ChiefRole is { } r ? $"chief role {r}" : "no chief role" : null,
        c.ChiefSessionNamed ? c.ChiefSession is { } seat ? $"chief seat {seat}" : "no chief seat" : null,
        c.Roles is JsonObject roles ? $"role catalog of {roles.Count} role{(roles.Count == 1 ? "" : "s")}" : null,
    }.OfType<string>());

    static string On(bool on) => on ? "on" : "off";
}
