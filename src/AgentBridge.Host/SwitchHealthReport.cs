using AgentBridge.Host.Core;
using AgentBridge.Local;

namespace AgentBridge.Host;

// U4b of #6367 (no-restart-update-architecture.md section 5 step 6): the new host's account of its own health for the
// switch that started it, which the observer judges against the old host's baseline (SwitchHealth). Only a host started
// from a slot (root\slots\<slot>) with a switch baseline in its root reports. It waits, up to its budget, for the relay to
// accept it and for a complete discovery pass after the restored boundaries (RestoreRecorder, then the source's first
// pass), then writes the result once: its slot, its own pid and start, every session with its instance id, and anything
// it could not settle as unresolved (discovery held, a session whose process is unknown). A budget that runs out still
// writes what holds, so the gate fails by name rather than by silence. U4 queues no registrations, so there is nothing to
// replay yet (U5 adds the queue and its replay).
static class SwitchHealthReport
{
    public static async Task<SwitchHealthFiles.Result?> RunAsync(string payload, int pid, long started, string machine, ISessionSource sessions,
        Func<bool> pipeAnswered, Func<RelayState> relay, TimeProvider time, Action<string> log, TimeSpan budget, CancellationToken ct)
    {
        try
        {
            if (SwitchBaseline.InstallRoot(payload) is not { } root) { return null; }
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
            if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "slots", StringComparison.OrdinalIgnoreCase)) { return null; }
            SwitchHealthFiles.Baseline? baseline;
            try { baseline = SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile); }
            catch (InvalidDataException) { log("switch health: the baseline is damaged; nothing reported"); return null; }
            if (baseline is null) { return null; }
            var until = time.GetUtcNow() + budget;
            SessionStopSafetySnapshot? pass;
            while (((pass = sessions.CaptureStopSafety()) is null || relay() != RelayState.Connected) && time.GetUtcNow() < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), time, ct);
            }
            var listed = new List<SwitchHealthFiles.Listed>();
            var unresolved = new List<string>();
            if (pass is null) { unresolved.Add("discovery has no complete pass"); }
            else
            {
                if (pass.Held is { } held) { unresolved.Add($"discovery held: {held.Reason}"); }
                foreach (var (session, process, _, _) in pass.Sessions)
                {
                    if (process is { Id: > 0 } bound && bound.StartedAt is { } at)
                    {
                        listed.Add(new(session.Id, SessionInstance.Id(machine, session.Id, bound.Id, at.UtcTicks)));
                    }
                    else { unresolved.Add($"session {session.Id}: its process is unknown"); }
                }
            }
            var result = new SwitchHealthFiles.Result(baseline.Transaction, baseline.Generation, "slots/" + Path.GetFileName(folder), pid, started,
                pipeAnswered(), relay() == RelayState.Connected, Restored: pass is not null, Replayed: true, listed, unresolved);
            SwitchHealthFiles.Write(root, SwitchHealthFiles.ResultFile, result);
            log($"switch health: reported for generation {baseline.Generation} ({unresolved.Count} unresolved)");
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log($"switch health: not reported: {e.Message}");
            return null;
        }
    }
}
