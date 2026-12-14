namespace AgentBridge.App.Core;

// U4b of #6367 (no-restart-update-architecture.md section 5 step 6, "Health gate"): whether the new host passes. Its
// result binds the transaction, its generation and slot, and the new host's own pid and start; one that does not match all
// of them is not this switch's and is ignored. It passes only when its pipe answered, the relay accepted it, restore
// finished, every registration and discovery queued from the baseline cut was replayed, and every baseline session still
// alive is listed with unchanged session and instance ids. A baseline session may be missing only with verified
// termination: no process matches its console pid and start time. Anything failed, partial or unresolved fails: a reason
// is never a pass. Pure; no caller yet (U4c's observer loop reads the files).
public static class SwitchHealth
{
    public sealed record Session(string SessionId, string InstanceId, int ConsolePid, long ConsoleStarted);
    public sealed record Baseline(string Transaction, long Generation, IReadOnlyList<Session> Sessions);
    public sealed record Listed(string SessionId, string InstanceId);
    // Unresolved: each re-adoption or discovery the new host could not settle (failed, partial or unresolved); any fails health.
    public sealed record Result(string Transaction, long Generation, string Slot, int HostPid, long HostStarted,
        bool PipeAnswered, bool RelayAccepted, bool Restored, bool Replayed, IReadOnlyList<Listed> Sessions, IReadOnlyList<string> Unresolved);

    public enum Verdict { Pass, NotThisSwitch, Failed }

    // alive(pid, startTicks): whether that exact process runs now; one that cannot be told leaves termination unverified.
    public static (Verdict Verdict, string? Why) Judge(UpdateTransaction.Record transaction, int newHostPid, long newHostStarted,
        Baseline baseline, Result result, Func<int, long, bool> alive)
    {
        if (result is null || baseline is null) { return (Verdict.Failed, "malformed"); }
        if (result.Transaction != transaction.Transaction || result.Generation != transaction.Generation
            || !SameSlot(result.Slot, transaction.Next.Slot.RelativePath) || result.HostPid != newHostPid || result.HostStarted != newHostStarted)
        {
            return (Verdict.NotThisSwitch, "health result for another switch or host");
        }
        if (baseline.Transaction != transaction.Transaction || baseline.Generation != transaction.Generation) { return (Verdict.Failed, "baseline for another switch"); }
        if (result.Sessions is null || result.Unresolved is null || baseline.Sessions is null
            || result.Sessions.Any(s => s is null) || baseline.Sessions.Any(s => s is null || string.IsNullOrEmpty(s.SessionId))
            || result.Unresolved.Any(u => u is null))
        {
            return (Verdict.Failed, "malformed");
        }
        if (!result.PipeAnswered) { return (Verdict.Failed, "pipe"); }
        if (!result.RelayAccepted) { return (Verdict.Failed, "relay"); }
        if (!result.Restored) { return (Verdict.Failed, "restore"); }
        if (!result.Replayed) { return (Verdict.Failed, "replay"); }
        if (result.Unresolved.Count > 0) { return (Verdict.Failed, $"unresolved: {result.Unresolved[0]}"); }
        // The whole roster, not only the baseline's part: every listed session named once, with an instance id.
        if (result.Sessions.Any(s => string.IsNullOrEmpty(s.SessionId) || string.IsNullOrEmpty(s.InstanceId))
            || result.Sessions.Select(s => s.SessionId).Distinct(StringComparer.Ordinal).Count() != result.Sessions.Count)
        {
            return (Verdict.Failed, "roster");
        }
        var listed = result.Sessions.ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        foreach (var session in baseline.Sessions)
        {
            if (listed.TryGetValue(session.SessionId, out var row))
            {
                if (row.InstanceId != session.InstanceId) { return (Verdict.Failed, $"session {session.SessionId} re-adopted with another identity"); }
                continue;
            }
            bool running;
            try { running = alive(session.ConsolePid, session.ConsoleStarted); }
            catch (Exception e) when (e is not OutOfMemoryException) { return (Verdict.Failed, $"session {session.SessionId}: termination unverified ({e.GetType().Name})"); }
            if (running) { return (Verdict.Failed, $"session {session.SessionId} still runs but is not listed"); }
        }
        return (Verdict.Pass, null);
    }

    // The same slot whichever separator names it; case as the platform's paths have it.
    static bool SameSlot(string? a, string b) => a is not null && string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
