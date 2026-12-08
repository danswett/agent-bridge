using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// A temporary raise of the FLEET caps (#2768). The owner writes `agents.limits.raise` in the host's config at the machine; it is never read from a wire request, and
// the host's commands and pipe do not let an agent session set it. That is a safety rail, not a security boundary (docs/design/agent-principals.md 1.3): the config
// and the stamp are ordinary files of the user, so a same-user process that writes them can change the limits, or delete the stamp and get a new 4 hours.
// The serving host reads the block when it starts, every minute (WatchAsync) and at each fleet launch it checks. The first read stamps it (a digest and the time, in
// the profile folder), and the raise holds for 4 hours from that stamp: the expiry is STORED, so a restart keeps it, repeated reads never extend it, a different
// block gets a new 4 hours, and no expiry is read from the config. Anything that goes wrong (the stamp cannot be read or written, a clock moved back) leaves the base limits.
internal static class LimitRaise
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(4);
    public static readonly TimeSpan ReadEvery = TimeSpan.FromMinutes(1);
    static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);
    const string FileName = "limit-raise.json";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly object Gate = new();

    sealed record Stamp(string Digest, DateTimeOffset StartedAt, bool Lapsed);

    // Starts the 4 hours and records the lapse whether or not a launch is ever asked for. The first read is made before this returns.
    public static async Task WatchAsync(string folder, TimeSpan every, TimeProvider time, AgentAuditLog? audit, Action<string> log, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every, time);
        try
        {
            do
            {
                try { Admission(folder, time.GetUtcNow(), audit); }
                // One failed read must not end the watch.
                catch (Exception e) { log($"the fleet limit raise could not be read: {e.GetType().Name}"); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    // The config as it is now. A fleet launch gets no limits from a config with a problem, but a block that config holds still starts its 4 hours.
    public static FleetLimits? Admission(string folder, DateTimeOffset now, AgentAuditLog? audit)
    {
        lock (Gate) // the watch and a launch never stamp over each other
        {
            var (policy, problem) = HostSettings.CurrentAgents(folder);
            var limits = Effective(folder, policy.Limits.Launch, now, audit);
            return problem is null ? limits : null;
        }
    }

    public static FleetLimits Effective(string folder, AgentLaunchLimits limits, DateTimeOffset now, AgentAuditLog? audit)
    {
        var basis = new FleetLimits(limits.FleetPerHour, limits.LiveFleetWorkers);
        if (!limits.HasRaise) { return basis; }
        var path = Path.Combine(folder, FileName);
        var digest = Digest(limits);
        // A stamp that is there but cannot be read is never replaced: a new one would give a lapsed raise another 4 hours.
        if (!TryRead(path, out var stamp)) { return basis; }
        if (stamp is null || stamp.Digest != digest)
        {
            stamp = new(digest, now, false);
            if (!Write(path, stamp)) { return basis; }
            Audit(audit, "started", $"{Describe(limits)} until {stamp.StartedAt + Lifetime:yyyy-MM-dd HH:mm} UTC");
        }
        // Compared as differences, so a stamp holding an extreme date cannot overflow.
        if (stamp.StartedAt - now > ClockSkew) { return basis; }
        // Lapsed is final: a clock set back inside the 4 hours does not bring the raise back.
        if (stamp.Lapsed || now - stamp.StartedAt >= Lifetime)
        {
            if (!stamp.Lapsed && Write(path, stamp with { Lapsed = true })) { Audit(audit, "lapsed", Describe(limits)); }
            return basis;
        }
        return new(Math.Max(basis.PerHour, limits.FleetPerHourRaise ?? 0), Math.Max(basis.Live, limits.LiveFleetWorkersRaise ?? 0),
            $"temporary raise until {stamp.StartedAt + Lifetime:HH:mm} UTC");
    }

    static string Describe(AgentLaunchLimits l) =>
        string.Join(", ", new[] { l.FleetPerHourRaise is { } h ? $"fleetPerHour {h}" : null, l.LiveFleetWorkersRaise is { } w ? $"liveFleetWorkers {w}" : null }.Where(x => x is not null));

    static string Digest(AgentLaunchLimits l) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{l.FleetPerHourRaise}|{l.LiveFleetWorkersRaise}")));

    static void Audit(AgentAuditLog? audit, string outcome, string reason)
    {
        // Best effort: an unwritable log never widens or narrows the raise (the stamp is the record of when it started); the audit row is the owner's trail.
        try { audit?.Append(new AgentAuditEntry("local", Guid.NewGuid().ToString("D"), "host:config", [], "fleet.limit.raise", "agents.limits.raise", outcome, reason)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    // True with null when there is no stamp; false when there is one that cannot be read or understood.
    static bool TryRead(string path, out Stamp? stamp)
    {
        stamp = null;
        try
        {
            stamp = JsonSerializer.Deserialize<Stamp>(File.ReadAllText(path), Json);
            return stamp?.Digest is not null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    static bool Write(string path, Stamp stamp)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(stamp, Json));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
