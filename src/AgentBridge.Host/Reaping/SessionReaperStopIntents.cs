using System.Text.Json;

namespace AgentBridge.Host.Reaping;

// Retired: the stop targets that retention carried out of the live files (the device-key-bound stop index), or null when none
// were retired.
internal sealed record SessionReaperStopHistory(IReadOnlyList<AuditCommands.Row> Rows, bool Complete,
    long? RetainedThrough, bool Adopted, IReadOnlyList<string>? Retired = null);

internal static class SessionReaperStopIntents
{
    // The read is incremental and holds no lock (Eng audit-cost slices A and B), so the budget is the audit's own quota, with
    // room for the retired first-grant streams, not a scan size: a full-size audit stays readable.
    internal const long ReadBudget = AgentAuditLog.MaxBytes + AgentAuditLog.MaxLaunchBytes + 16L * 1024 * 1024;
    internal const int ReadFiles = 4 * AgentAuditLog.KeepDays + 16;

    internal static IReadOnlyList<string>? Read(AgentAuditLog audit, Action<string> log) =>
        Read(() => Load(audit), () => audit.PendingUnaudited, log, DateTimeOffset.UtcNow);

    // A row that leaves the stop history unprovable; retention carries the same verdict into the stop index.
    internal static bool Untrusted(AuditCommands.Row row, DateTimeOffset now) => row.Action == "audit_write_failed"
        || row.Action == "session.stop" && (row.Gate is null || !row.Gate.Valid(row.Action, row.Target, row.Outcome)
            || row.At.Offset != TimeSpan.Zero || row.At > now);

    internal static IReadOnlyList<string>? Read(Func<SessionReaperStopHistory> read, Func<int> pendingUnaudited,
        Action<string> log, DateTimeOffset now)
    {
        var pending = pendingUnaudited();
        var history = read();
        if (pending != 0 || pendingUnaudited() != 0 || !history.Complete
            || history.RetainedThrough != 0 && history.Retired is null || history.Adopted
            || history.Rows.Any(row => Untrusted(row, now)))
        {
            log("session reaper stop intent evidence unavailable; all sessions kept");
            return null;
        }
        // A terminal result never releases a reservation. Old incarnations may overprotect, never authorize a retry.
        return history.Rows.Where(row => row.Action == "session.stop").Select(row => row.Target!).Concat(history.Retired ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static SessionReaperStopHistory Load(AgentAuditLog audit)
    {
        var folder = Path.Combine(audit.Profile, AgentAuditLog.FolderName);
        // Keep this optional background scan small.
        if (!WithinReadBudget(folder)) { return new([], false, null, false); }
        // One snapshot, taken under the shared lock and read once it is released: the rows, their verification and the
        // markers are one state, as they were under the lock, and this scan never delays a writer (Eng audit-cost slice B).
        using var snapshot = AuditSnapshot.Capture(folder, shared: true);
        // A writer may have grown the history between the preflight and the snapshot.
        if (!WithinReadBudget(folder)) { return new([], false, null, false); }
        // Missing heads, rotation and retention cannot prove that an earlier stop never happened.
        if (!snapshot.Exists("agents.head")) { throw new FileNotFoundException("missing audit head", Path.Combine(folder, "agents.head")); }
        if (snapshot.Exists("rotation.pending")) { return new([], false, null, false); }
        // The full verify is the host's verified state plus this snapshot's tail, never a full verify here.
        var agents = audit.VerifyForAction(false, snapshot: snapshot);
        var launches = audit.VerifyForAction(true, snapshot: snapshot);
        AgentAuditLog.StopIndex? index = null;
        var verified = agents.Intact && !agents.LegacyPrefix && launches.Intact && !launches.LegacyPrefix
            && audit.DeviceKey is { } key && AgentAuditLog.Within(snapshot, () => AgentAuditLog.Rotation(audit.Profile, key)) is null
            // History starts at genesis, or a stop index vouches for every day retention took from its start.
            && ((index = AgentAuditLog.Within(snapshot, () => AgentAuditLog.RetiredStops(folder, key))) is not null || StartsAtGenesis(snapshot));
        long? retained = null;
        var adopted = true;
        var (rows, complete) = GateAuditProjection.Load(audit.Profile, snapshot: snapshot,
            boundary: (floor, unproven) => { retained = floor; adopted = unproven; });
        // Per-stream verification cannot detect one stream and its head being rolled back together. Above the retained floor
        // every gate sequence is still live; below it only retired days, which the stop index covers, are missing.
        var start = index is null ? 0 : retained ?? 0;
        var continuous = !rows.Where(row => row.Gate is not null).Select(row => row.Gate!.Sequence).Where(sequence => sequence > start)
            .Order().Where((sequence, position) => sequence != start + position + 1L).Any();
        return new(rows, complete && verified && continuous, retained, adopted, index?.Stops.Select(stop => stop.Target).ToArray());
    }

    static bool WithinReadBudget(string folder)
    {
        var remaining = ReadBudget;
        var count = 0;
        // Rotation verification hashes retired streams as well as the active files.
        var retired = new DirectoryInfo(Path.Combine(folder, "retired"));
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles()
            .Concat(retired.Exists ? retired.EnumerateFiles() : []))
        {
            if (++count > ReadFiles || (remaining -= file.Length) < 0) { return false; }
        }
        return true;
    }

    static bool StartsAtGenesis(AuditSnapshot snapshot)
    {
        var first = snapshot.Days.Where(name => name.StartsWith("agents-", AuditSnapshot.Names)).Order(StringComparer.Ordinal).FirstOrDefault();
        if (first is null) { return false; }
        using var reader = new StreamReader(snapshot.Open(first), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var header = JsonDocument.Parse(reader.ReadLine() ?? throw new InvalidOperationException("Sequence contains no elements"));
        // The gate sequence floor stays zero when retention removes only ungated records.
        return header.RootElement.GetProperty("previousSha256").GetString() == new string('0', 64);
    }
}
