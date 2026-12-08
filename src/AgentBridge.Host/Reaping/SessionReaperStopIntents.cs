using System.Text.Json;

namespace AgentBridge.Host.Reaping;

internal sealed record SessionReaperStopHistory(IReadOnlyList<AuditCommands.Row> Rows, bool Complete,
    long? RetainedThrough, bool Adopted);

internal static class SessionReaperStopIntents
{
    internal static IReadOnlyList<string>? Read(AgentAuditLog audit, Action<string> log) =>
        Read(() => Load(audit), () => audit.PendingUnauditedHa, log, DateTimeOffset.UtcNow);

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
        // Keep this optional background scan small: audit-gated writers have a two-second lock deadline.
        if (!WithinReadBudget(folder)) { return new([], false, null, false); }
        using var held = AgentAuditLog.Lock(folder, read: true);
        // A writer may have grown the history between the preflight and lock acquisition.
        if (!WithinReadBudget(folder)) { return new([], false, null, false); }
        // Missing heads, rotation and retention cannot prove that an earlier stop never happened.
        _ = File.GetAttributes(Path.Combine(folder, "agents.head"));
        try
        {
            _ = File.GetAttributes(Path.Combine(folder, "rotation.pending"));
            return new([], false, null, false);
        }
        catch (FileNotFoundException) { }
        var agents = audit.Verify(readOnly: true);
        var launches = audit.Verify(launch: true, readOnly: true);
        var verified = agents.Intact && !agents.LegacyPrefix && launches.Intact && !launches.LegacyPrefix
            && audit.DeviceKey is { } key && AgentAuditLog.Rotation(audit.Profile, key) is null
            && StartsAtGenesis(folder);
        long? retained = null;
        var adopted = true;
        var (rows, complete) = GateAuditProjection.Load(audit.Profile, alreadyLocked: true,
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

    static bool StartsAtGenesis(string folder)
    {
        var first = Directory.EnumerateFiles(folder, "agents-*.jsonl").Order(StringComparer.Ordinal).FirstOrDefault();
        if (first is null) { return false; }
        using var header = JsonDocument.Parse(File.ReadLines(first).First());
        // The gate sequence floor stays zero when retention removes only ungated records.
        return header.RootElement.GetProperty("previousSha256").GetString() == new string('0', 64);
    }
}
