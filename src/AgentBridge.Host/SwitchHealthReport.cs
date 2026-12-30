using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// U4b of #6367 (no-restart-update-architecture.md section 5 step 6): the new host's account of its own health for the
// switch that started it, which the observer judges against the old host's baseline (SwitchHealth). Only a host started
// from a slot (root\slots\<slot>) with a switch baseline in its root, of the profile whose old host wrote that baseline (its
// successor mark, MarkSuccessor; each profile has its own host, the result file is the installation's), reports. It waits, up to its budget, for the relay to
// accept it and for a complete discovery pass after the restored boundaries (RestoreRecorder) and its headless sessions
// (it starts one itself), then writes the result once: its slot, its own pid and start, whether its own pipe answers a request, every
// session with its instance id, and anything it could not settle as unresolved (discovery held, a session whose process
// is unknown or whose transcript was not read, as stop safety counts it, dropped or held a malformed record, or is gone or
// shorter than the baseline recorded; restore not settled). A transcript read only in its tail (the source's bounded cold read
// of a long one) has dropped what it skimmed, so its session is unresolved until #10563. The pipe probe shares the budget. A budget that runs out still
// writes what holds, so the gate fails by name rather than by silence. U4 queues no registrations, so there is nothing to
// replay yet (U5 adds the queue and its replay).
static class SwitchHealthReport
{
    const string SuccessorFile = "switch-successor";

    // The old host, as it writes the baseline: its profile's next host is the switch's successor. Null once marked, else why not.
    public static string? MarkSuccessor(string profile, string transaction, long generation)
    {
        var path = Path.Combine(profile, SuccessorFile);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, $"{transaction} {generation}");
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            return $"the switch's successor could not be marked: {e.Message}";
        }
    }

    static bool Successor(string profile, SwitchHealthFiles.Baseline baseline)
    {
        var file = new FileInfo(Path.Combine(profile, SuccessorFile));
        if (!file.Exists || file.Length > 256) { return false; }
        return File.ReadAllText(file.FullName) == $"{baseline.Transaction} {baseline.Generation}";
    }

    // A pass held to the report's deadline: one that cannot start or finish by then is given up, never left to run later
    // (Q35 R1 DELTA on #10559). Null when there is no complete pass.
    static async Task<SessionStopSafetySnapshot?> FreshPassAsync(ISessionSource sessions, DateTimeOffset until, TimeProvider time, Action<string> log, CancellationToken ct)
    {
        var rest = until - time.GetUtcNow();
        if (rest <= TimeSpan.Zero) { return null; }
        using var limit = new CancellationTokenSource(rest, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await sessions.SearchAfreshAsync(bounded.Token).WaitAsync(rest, time, ct);
            return sessions.CaptureStopSafety();
        }
        catch (Exception e) when (e is TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return null; }
        catch (Exception e) when (e is not OperationCanceledException) { log($"switch health: the discovery pass failed: {e.Message}"); return null; }
        // The wait's own timer can fire before the limit's: a pass still queued behind another is called off, not run later
        // for nothing (Q37 R1 DELTA P3 on #10560).
        finally { limit.Cancel(); }
    }

    public static async Task<SwitchHealthFiles.Result?> RunAsync(string payload, string profile, int pid, long started, string machine, ISessionSource sessions,
        Func<CancellationToken, Task<bool>> pipeAnswers, Func<Task?> relay, Func<string?> restore, TimeProvider time, Action<string> log, TimeSpan budget,
        CancellationToken ct)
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
            if (!Successor(profile, baseline)) { log($"switch health: this profile's host is not generation {baseline.Generation}'s successor; nothing reported"); return null; }
            var until = time.GetUtcNow() + budget;
            // The source's startup pass ran before the host set up its headless sessions (HeadlessSessions), which a resumed
            // keeper's runtime needs to be told apart, so it can hold discovery or leave a session out. This report starts
            // once they are set up: only a pass begun now counts (#10560). Off the caller's thread, since a pass is synchronous work.
            // It searches transcripts afresh too: a cached "no transcript" predates the report and proves nothing now (Q35 R1 on #10559).
            await Task.Yield();
            var pass = await FreshPassAsync(sessions, until, time, log, ct);
            var stale = false;
            while ((pass is null || !Up(relay)) && time.GetUtcNow() < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), time, ct);
                if (pass is null) { pass = await FreshPassAsync(sessions, until, time, log, ct); }
                else { stale = true; }
            }
            // A pass made before the relay wait is stale once the relay is up: a transcript written meanwhile is not in it, so the
            // verdict reads a pass searched after the wait, or none (Q35 R1 DELTA on #10559). A relay never up fails the switch anyway.
            // The relay is read once for both: one that flaps between two reads cannot skip the pass yet count as accepted
            // (Q35 R1 DELTA on #10560). Still up at the end too, as only a live connection counts.
            var accepted = Up(relay);
            if (stale && accepted) { pass = await FreshPassAsync(sessions, until, time, log, ct); }
            var listed = new List<SwitchHealthFiles.Listed>();
            var unresolved = new List<string>();
            if (pass is null) { unresolved.Add("discovery has no complete pass"); }
            // Every input of a session's instance id must be known: none is listed without one.
            else if (string.IsNullOrWhiteSpace(machine)) { unresolved.Add("no machine name"); }
            else
            {
                if (pass.Held is { } held) { unresolved.Add($"discovery held: {held.Reason}"); }
                var cut = baseline.Sessions.Where(s => s.TranscriptLength is not null).DistinctBy(s => s.SessionId).ToDictionary(s => s.SessionId, s => s.TranscriptLength!.Value);
                foreach (var entry in pass.Sessions)
                {
                    var (session, process, transcriptRead, _, _) = entry;
                    if (string.IsNullOrEmpty(session.Id)) { unresolved.Add("a session without an id"); continue; }
                    if (process is not { Id: > 0 } bound || bound.StartedAt is not { UtcTicks: > 0 } at) { unresolved.Add($"session {session.Id}: its process is unknown"); continue; }
                    // Re-adopted only once its transcript was read; listed under its ids either way, so the gate can tell.
                    // One not written yet (no first turn) has nothing to restore: listed, not unresolved.
                    // A transcript gone or shorter than the old host read lost what the session was, however it reads now.
                    if (cut.TryGetValue(session.Id, out var had) && entry.TranscriptMissing) { unresolved.Add($"session {session.Id}: its transcript is gone since the switch"); }
                    else if (cut.TryGetValue(session.Id, out had) && entry.TranscriptLength < had) { unresolved.Add($"session {session.Id}: its transcript is shorter than at the switch"); }
                    else if (!transcriptRead && !entry.TranscriptMissing) { unresolved.Add($"session {session.Id}: its transcript was not read"); }
                    else if (entry.TranscriptDropped) { unresolved.Add($"session {session.Id}: a transcript record was dropped"); }
                    listed.Add(new(session.Id, SessionInstance.Id(machine, session.Id, bound.Id, at.UtcTicks)));
                }
            }
            var unsettled = restore();
            if (unsettled is not null) { unresolved.Add($"restore: {unsettled}"); }
            // The probe has what is left of the budget, so the report keeps its deadline; one past it did not answer, and with none left
            // it is not asked at all, since a probe with an answer ready would return it past an already cancelled token.
            var answers = false;
            if (until - time.GetUtcNow() is var rest && rest > TimeSpan.Zero)
            {
                using var left = new CancellationTokenSource(rest, time);
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, left.Token);
                try { answers = await pipeAnswers(bounded.Token).WaitAsync(bounded.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { answers = false; }
            }
            // WaitAsync hands back a task that had already finished even with ct cancelled, and a cancelled report writes nothing.
            ct.ThrowIfCancellationRequested();
            // An answer the probe returned only once the budget had run out came too late, cancellation or not.
            answers &= time.GetUtcNow() < until;
            var result = new SwitchHealthFiles.Result(baseline.Transaction, baseline.Generation, "slots/" + Path.GetFileName(folder), pid, started,
                answers, accepted && Up(relay), Restored: pass is not null && unsettled is null, Replayed: true, listed, unresolved);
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

    // relay gives the completion of the connection the relay accepted, null while none is: only one that has not ended
    // counts. The host's relay view (HostControl.RelayNow) stays Connected through a normal close and the backoff after it.
    static bool Up(Func<Task?> relay) => relay() is { IsCompleted: false };

    // Whether this host's own pipe takes a connection and answers a request within the wait, connection and answer
    // together: a refusal is an answer too.
    public static async Task<bool> PipeAnswersAsync(string folder, TimeSpan wait, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(wait);
        try
        {
            await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), wait, bounded.Token);
            await channel.CallAsync(HostOps.Status).WaitAsync(bounded.Token);
            return true;
        }
        catch (HostErrorException) { return true; }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return false; }
    }
}
