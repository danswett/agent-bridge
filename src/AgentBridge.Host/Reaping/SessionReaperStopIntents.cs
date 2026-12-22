using System.Text.Json;

namespace AgentBridge.Host.Reaping;

internal sealed record SessionReaperStopHistory(IReadOnlyList<AuditCommands.Row> Rows, bool Complete,
    long? RetainedThrough, bool Adopted);

internal static class SessionReaperStopIntents
{
    internal static IReadOnlyList<string>? Read(AgentAuditLog audit, Action<string> log) =>
        Read(() => Load(audit), () => audit.PendingUnaudited, log, DateTimeOffset.UtcNow);

    internal static IReadOnlyList<string>? Read(Func<SessionReaperStopHistory> read, Func<int> pendingUnaudited,
        Action<string> log, DateTimeOffset now)
    {
        var pending = pendingUnaudited();
        var history = read();
        if (pending != 0 || pendingUnaudited() != 0 || !history.Complete
            || history.RetainedThrough != 0 || history.Adopted
            || history.Rows.Any(row => row.Action == "audit_write_failed"
                || row.Action == "session.stop" && (row.Gate is null
                    || !row.Gate.Valid(row.Action, row.Target, row.Outcome)
                    || row.At.Offset != TimeSpan.Zero || row.At > now)))
        {
            log("session reaper stop intent evidence unavailable; all sessions kept");
            return null;
        }
        // A terminal result never releases a reservation. Old incarnations may overprotect, never authorize a retry.
        return history.Rows.Where(row => row.Action == "session.stop").Select(row => row.Target!)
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
        var verified = agents.Intact && !agents.LegacyPrefix && launches.Intact && !launches.LegacyPrefix
            && audit.DeviceKey is { } key && AgentAuditLog.Within(snapshot, () => AgentAuditLog.Rotation(audit.Profile, key)) is null
            && StartsAtGenesis(snapshot);
        long? retained = null;
        var adopted = true;
        var (rows, complete) = GateAuditProjection.Load(audit.Profile, snapshot: snapshot,
            boundary: (floor, unproven) => { retained = floor; adopted = unproven; });
        // Per-stream verification cannot detect one stream and its head being rolled back together.
        var continuous = !rows.Where(row => row.Gate is not null).Select(row => row.Gate!.Sequence)
            .Order().Where((sequence, index) => sequence != index + 1L).Any();
        return new(rows, complete && verified && continuous, retained, adopted);
    }

    static bool WithinReadBudget(string folder)
    {
        long remaining = 256 * 1024;
        var count = 0;
        // Rotation verification hashes retired streams as well as the active files.
        var retired = new DirectoryInfo(Path.Combine(folder, "retired"));
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles()
            .Concat(retired.Exists ? retired.EnumerateFiles() : []))
        {
            if (++count > 64 || (remaining -= file.Length) < 0) { return false; }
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
