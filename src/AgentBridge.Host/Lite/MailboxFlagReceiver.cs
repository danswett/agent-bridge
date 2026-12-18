using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// HOLD plan B1a (docs/design/doorbell-mailbox-delivery.md, "The stuck flag across hosts"; Chief S53, Dec 14): serves agent.mailbox.flag,
// another host's word that one of its own sessions holds stuck mail, for the Chief this host runs. The host composes it beside the sender
// (MailboxFlagSender, HOLD plan B1b). Checks run in a fixed order, each with its own code, and the caps come before any registry or seat read,
// so a faulty sender floods neither. The text is written here from the checked fields and the channel's authenticated machine id (never a
// roster name, which the sender chooses) and offered to the Chief as the local flag is. Nothing here changes delivery state.
public sealed class MailboxFlagReceiver(Func<bool> on, Func<string?> chiefRole, IRoleSeatClient seats, Func<string, string, CancellationToken, Task<bool>> listed,
    Func<string, bool> live, Action<string, string> offer, TimeProvider? time = null, Action<string>? log = null)
{
    public const string Op = "agent.mailbox.flag";
    public const string Applied = "applied", Off = "off", Untrusted = "untrusted", Malformed = "malformed", Limited = "limited",
        NotChief = "not-chief", NotYours = "not-yours", NotHolder = "not-holder", Unavailable = "unavailable";
    internal const int PerMachinePerHour = 20, MaxHeld = 10000, MaxMachines = 64;
    static readonly TimeSpan Ahead = TimeSpan.FromMinutes(5), Hour = TimeSpan.FromHours(1);
    static readonly HashSet<string> Fields = ["v", "session", "reason", "held", "since", "chief", "roleId", "epoch"];
    static readonly HashSet<string> Reasons = ["reader-unproven", "probe-unfit", "mailbox-unfiled"];

    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly object gate = new();
    readonly Dictionary<string, Queue<DateTimeOffset>> machines = new(StringComparer.Ordinal);
    readonly Dictionary<(string Machine, string Session), DateTimeOffset> pairs = [];

    sealed record Flag(string Session, string Reason, int Held, DateTimeOffset Since, string Chief, Guid RoleId, int Epoch);

    // Answers { applied, code }; the sender logs a refusal and tries again at its next retry.
    public async Task<object> ReceiveAsync(LiteChannel from, JsonElement data, CancellationToken ct)
    {
        var code = await Check(from, data, ct);
        return new { applied = code == Applied, code };
    }

    async Task<string> Check(LiteChannel from, JsonElement data, CancellationToken ct)
    {
        // Off while FleetMode is off or this host is read-only (the composition's on); own account only (Untrusted).
        if (!on()) { return Off; }
        if (from.Untrusted is not null) { return Untrusted; }
        var now = time.GetUtcNow();
        if (Strict(data, now) is not { } flag) { return Malformed; }
        if (!Admit(from.PeerId, flag.Session, now)) { return Limited; }
        var code = await Holder(from.PeerId, flag, ct);
        // The switch is read again after the awaited reads: an off that lands meanwhile still wins.
        if (code == Applied && !on()) { code = Off; }
        if (code == Applied)
        {
            try { offer(flag.Chief, DeliveryLaneScheduler.StuckText(flag.Session, flag.Reason, flag.Held, flag.Since, from.PeerId)); }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"mailbox flag: not offered to the Chief ({e.GetType().Name})"); return Unavailable; }
        }
        log?.Invoke($"mailbox flag: {code} from {from.PeerId[..Math.Min(8, from.PeerId.Length)]} session={flag.Session}");
        return code;
    }

    // (4) this host's Chief role is the one flagged, (5) the session runs on the sending machine, (6) a fresh read shows the Chief holding.
    async Task<string> Holder(string machine, Flag flag, CancellationToken ct)
    {
        if (chiefRole() is not { } role || !LaunchProtocol.IsRole(role) || Guid.Parse(RoleSeatId.For(role)) != flag.RoleId) { return NotChief; }
        try
        {
            if (!await listed(machine, flag.Session, ct)) { return NotYours; }
            var seat = await seats.ReadAsync(role, ct);
            if (seat.Error is not null) { return Unavailable; }
            return seat.HolderSessionId == flag.Chief && seat.Epoch == flag.Epoch && live(flag.Chief) ? Applied : NotHolder;
        }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { return Unavailable; }
    }

    // (3) at most one per (sending machine, session) per FlagEvery and PerMachinePerHour per sending machine, counted per attempt that
    // passed (1) and (2). Old entries are dropped as they age out, and at most MaxMachines sending machines are tracked at once (a new
    // one beyond that is limited until one ages out), so memory stays bounded however many machine ids a sender churns through.
    bool Admit(string machine, string session, DateTimeOffset now)
    {
        lock (gate)
        {
            foreach (var old in pairs.Where(p => now - p.Value >= DeliveryLaneScheduler.FlagEvery).Select(p => p.Key).ToList()) { pairs.Remove(old); }
            foreach (var (id, times) in machines.ToList())
            {
                while (times.Count > 0 && now - times.Peek() >= Hour) { times.Dequeue(); }
                if (times.Count == 0) { machines.Remove(id); }
            }
            var mine = machines.GetValueOrDefault(machine);
            if (mine?.Count >= PerMachinePerHour || pairs.ContainsKey((machine, session))) { return false; }
            if (mine is null && machines.Count >= MaxMachines) { return false; }
            if (mine is null) { machines[machine] = mine = new(); }
            mine.Enqueue(now);
            pairs[(machine, session)] = now;
            return true;
        }
    }

    // A string the parser accepted but cannot decode (a lone surrogate escape) is malformed, not a fault.
    static Flag? Strict(JsonElement d, DateTimeOffset now)
    {
        try { return Parse(d, now); }
        catch (InvalidOperationException) { return null; }
    }

    // (2) strict: exactly the v1 fields, each once; an old since is a long hold, not a stale flag.
    static Flag? Parse(JsonElement d, DateTimeOffset now)
    {
        if (d.ValueKind != JsonValueKind.Object) { return null; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in d.EnumerateObject()) { if (!Fields.Contains(p.Name) || !seen.Add(p.Name)) { return null; } }
        if (seen.Count != Fields.Count) { return null; }
        var (v, held, epoch) = (Int(d, "v"), Int(d, "held"), Int(d, "epoch"));
        if (v != 1 || held is not (>= 1 and <= MaxHeld) || epoch is not >= 1) { return null; }
        var (session, reason, chief, role) = (Text(d, "session"), Text(d, "reason"), Text(d, "chief"), Text(d, "roleId"));
        var since = d.GetProperty("since");
        if (!FleetSessionId.IsCanonical(session) || reason is null || !Reasons.Contains(reason) || !FleetSessionMatch.IsId(chief)
            || !Guid.TryParseExact(role, "D", out var roleId) || since.ValueKind != JsonValueKind.String || !since.TryGetDateTimeOffset(out var at)
            || at.Offset != TimeSpan.Zero || at > now + Ahead) { return null; }
        return new(session!, reason, held.Value, at, chief!, roleId, epoch.Value);
    }

    static int? Int(JsonElement d, string name) => d.GetProperty(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var i) ? i : null;
    static string? Text(JsonElement d, string name) => d.GetProperty(name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
}
