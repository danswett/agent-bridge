using System.Text.Json;
using AgentBridge.Protocol;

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
        if (Verified(read, pendingUnaudited, now) is not { } history)
        {
            log("session reaper stop intent evidence unavailable; all sessions kept");
            return null;
        }
        // A terminal result never releases a reservation. Old incarnations may overprotect, never authorize a retry.
        return history.Rows.Where(row => row.Action == "session.stop").Select(row => row.Target!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Roster cut 16a (#5743): each session's stop intent from the same verified journal the reaper reads, by its latest stop row
    // (journal sequence): the stop operation's id, its state and that sequence. Null when the journal cannot be verified, so the
    // roster says unknown; a session with no stop row is absent from the map and published as known none. A refused or busy stop
    // stays reserved, as the reaper keeps it: a reservation is never released. A fleet end (an agent row) refused before its target was
    // bound names the caller's own request UUID as its target (FleetStopCommands), so a caller could pick another session's id as its
    // request: such a refusal never publishes that session as reserved. A host before that check let a bound fleet end's request equal
    // its session, so the same row may be that session's real refusal: the session is unknown (a null value), never known none. Any
    // other fleet row naming its request is bound, as only a refusal is written unbound; person and Home Assistant rows always name
    // their session.
    internal static IReadOnlyDictionary<string, RosterStopIntentValue?>? Project(Func<SessionReaperStopHistory> read, Func<int> pendingUnaudited,
        DateTimeOffset now)
    {
        if (Verified(read, pendingUnaudited, now) is not { } history) { return null; }
        return history.Rows.Where(row => row.Action == "session.stop")
            .GroupBy(row => row.Target!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Any(MaybeUnbound) ? null : g.MaxBy(row => row.Gate!.Sequence)! is var last
                ? new RosterStopIntentValue(StateOf(last.Outcome), last.Gate!.Operation.ToString("D"), last.Gate.Sequence) : RosterStopIntent.None,
                StringComparer.OrdinalIgnoreCase);

        static bool MaybeUnbound(AuditCommands.Row row) => row.Gate!.ActorKind == "agent" && row.Outcome == "refused"
            && string.Equals(row.Target, row.Request, StringComparison.OrdinalIgnoreCase);
    }

    // The journal's stop outcomes on the contract's states: ended applied; an intent written or awaiting confirmation reserved; a
    // started attempt attempted; a failed or unconfirmed one unconfirmed; refused and busy keep their reservation.
    internal static string StateOf(string outcome) => outcome switch
    {
        "ended" => "ended",
        "attempted" => "attempted",
        "failed" or "unconfirmed" => "unconfirmed",
        _ => "reserved",
    };

    // The projection for publication, read at most every 30 s (the journal check hashes the audit history under its lock), with the
    // time it was verified: a cached reading is published with that time as its observation, never the publish time.
    internal static Func<(IReadOnlyDictionary<string, RosterStopIntentValue?> Rows, DateTimeOffset At)?> Cached(AgentAuditLog audit, TimeProvider time)
    {
        var gate = new Lock();
        ((IReadOnlyDictionary<string, RosterStopIntentValue?> Rows, DateTimeOffset At)? Value, long At)? last = null;
        return () =>
        {
            lock (gate)
            {
                var at = time.GetTimestamp();
                if (last is { } held && time.GetElapsedTime(held.At, at) < TimeSpan.FromSeconds(30)) { return held.Value; }
                (IReadOnlyDictionary<string, RosterStopIntentValue?> Rows, DateTimeOffset At)? value = null;
                var now = time.GetUtcNow();
                try { value = Project(() => Load(audit), () => audit.PendingUnaudited, now) is { } rows ? (rows, now) : null; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException) { }
                last = (value, at);
                return value;
            }
        };
    }

    // The journal as evidence: nothing pending, complete, from genesis, not adopted, and every stop row a valid gate row in the past.
    static SessionReaperStopHistory? Verified(Func<SessionReaperStopHistory> read, Func<int> pendingUnaudited, DateTimeOffset now)
    {
        var pending = pendingUnaudited();
        var history = read();
        return pending != 0 || pendingUnaudited() != 0 || !history.Complete
            || history.RetainedThrough != 0 || history.Adopted
            || history.Rows.Any(row => row.Action == "audit_write_failed"
                || row.Action == "session.stop" && (row.Gate is null
                    || !row.Gate.Valid(row.Action, row.Target, row.Outcome)
                    || row.At.Offset != TimeSpan.Zero || row.At > now))
            ? null : history;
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
