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
    public sealed record Result(string Transaction, long Generation, string Slot, int HostPid, long HostStarted,
        bool PipeAnswered, bool RelayAccepted, bool Restored, bool Replayed, IReadOnlyList<Listed> Sessions);

    public enum Verdict { Pass, NotThisSwitch, Failed }

    // alive(pid, startTicks): whether that exact process runs now.
    public static (Verdict Verdict, string? Why) Judge(UpdateTransaction.Record transaction, int newHostPid, long newHostStarted,
        Baseline baseline, Result result, Func<int, long, bool> alive)
    {
        if (result.Transaction != transaction.Transaction || result.Generation != transaction.Generation
            || result.Slot != transaction.Next.Slot.RelativePath || result.HostPid != newHostPid || result.HostStarted != newHostStarted)
        {
            return (Verdict.NotThisSwitch, "health result for another switch or host");
        }
        if (baseline.Transaction != transaction.Transaction || baseline.Generation != transaction.Generation)
        {
            return (Verdict.Failed, "baseline for another switch");
        }
        if (!result.PipeAnswered) { return (Verdict.Failed, "pipe"); }
        if (!result.RelayAccepted) { return (Verdict.Failed, "relay"); }
        if (!result.Restored) { return (Verdict.Failed, "restore"); }
        if (!result.Replayed) { return (Verdict.Failed, "replay"); }
        var listed = result.Sessions.GroupBy(s => s.SessionId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var session in baseline.Sessions)
        {
            if (listed.TryGetValue(session.SessionId, out var rows))
            {
                // Listed once, with the instance id it had: a changed or duplicated identity is not the same session re-adopted.
                if (rows.Count != 1 || rows[0].InstanceId != session.InstanceId) { return (Verdict.Failed, $"session {session.SessionId} re-adopted with another identity"); }
                continue;
            }
            if (alive(session.ConsolePid, session.ConsoleStarted)) { return (Verdict.Failed, $"session {session.SessionId} still runs but is not listed"); }
        }
        return (Verdict.Pass, null);
    }
}
