using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Local.Updates;

namespace AgentBridge.Host;

// What ProofReport reads of the running host. Each is something the host already holds or does: the report opens nothing
// of its own but one connection to the host's own pipe.
sealed record ProofInputs
{
    public required string Version { get; init; }
    public required string Payload { get; init; }
    public required string Profile { get; init; }
    // The host has opened everything it opens before it serves, and serves (HostStartGate): before that it has either
    // not got there yet or has exited.
    public required Func<bool> Serving { get; init; }
    public required Func<CancellationToken, Task<bool>> PipeAnswers { get; init; }
    // One whole discovery pass (ISessionSource.CaptureStopSafety): the sessions that were running are listed again.
    public required Func<SessionStopSafetySnapshot?> Pass { get; init; }
    public required Func<string, bool> Headless { get; init; }
    // The sessions whose keeper has registered with this host.
    public required Func<IReadOnlyCollection<string>> KeeperSessions { get; init; }
    public required Func<RelayState> Relay { get; init; }
    public Func<string?> StoreFault { get; init; } = () => null;
    public Task<IReadOnlyList<CutSend>> Cut { get; init; } = Task.FromResult<IReadOnlyList<CutSend>>([]);
    public Func<(int Pid, long Started)> Self { get; init; } = () =>
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return (self.Id, self.StartTime.ToUniversalTime().Ticks);
    };
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

// #8403 (epic #8397): the host's proof that it serves, said on every start (HostProof says what each member means and
// why #7279's report was reshaped). It runs beside the start, never in its way: nothing waits for it, it reads what the
// host already holds, and the host never reads its own report back to decide anything.
//
// It looks every Poll until the report is final: the pipe answers, a whole discovery pass has listed the sessions, and
// every headless session's keeper has registered; or ProofWithin is over, and then whatever is still missing is said by
// name. The relay is read at each look and never waited for. A keeper that is not back is named, not failed on: keepers
// come back on their own clock (11 to 23 s measured), which is outside what a new host controls.
sealed class ProofReport(ProofInputs host, Action<string> log)
{
    public static readonly TimeSpan Within = HostSwitcher.ProofWithin;
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan PipeWait = TimeSpan.FromSeconds(5);

    // Names this process from the first answer, so host.proof never says pid 0 to a caller that binds on it.
    HostProof current = First(host);

    static HostProof First(ProofInputs host)
    {
        var (pid, started) = host.Self();
        return new(host.Version, InstallStateFile.FolderOf(host.Payload), host.Profile, pid, started, host.Time.GetUtcNow(), false,
            false, false, false, RelayState.Off, 0, 0, [], []);
    }

    // host.proof: what is known now, with the relay as it is this moment. Asked on the pipe, the answer is itself the
    // pipe answering, so the caller is not told "not yet" by the very thing that proves otherwise.
    public HostProof Now(bool onThePipe = false)
    {
        var said = Volatile.Read(ref current);
        return said with { Relay = host.Relay(), PipeAnswered = said.PipeAnswered || onThePipe };
    }

    public static ProofReport Start(ProofInputs host, Action<string> log, CancellationToken stopping)
    {
        var report = new ProofReport(host, log);
        _ = Task.Run(() => report.RunAsync(stopping), CancellationToken.None);
        return report;
    }

    // Never throws: a report that fails says so in the log and leaves the last one standing.
    internal async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            var time = host.Time;
            var began = time.GetTimestamp();
            // Dark: the file is written only where the supervisor owns updates. The pipe answers everywhere.
            var root = UpdateOwner.RootOf(host.Payload) is { } installation && UpdateOwner.Supervisor(installation) ? installation : null;
            var (pid, started) = (current.Pid, current.Started);
            // Whether each session of the last whole pass is headless, as far as that could be read: reconciled with every
            // pass, so a session a later pass adds is asked about and one it drops is forgotten.
            Dictionary<string, bool> kinds = [];
            // Asked off the look, one batch at a time: a store that blocks leaves its sessions unread, never the report late.
            Task<(string Id, bool? Headless)[]>? reading = null;
            SessionStopSafetySnapshot? seen = null;
            // last is what was last said; written is what the file holds. A write that fails is tried again at every look
            // until the file holds what was said, so one locked moment never leaves the supervisor an earlier report.
            string? last = null, written = null;
            var failing = false;
            void Write(HostProof proof, string said)
            {
                if (root is null || written == said) { return; }
                if (InstallStateFile.WriteProof(root, proof))
                {
                    written = said;
                    if (failing) { log("proof: the report beside the record is written again"); }
                    failing = false;
                }
                else if (!failing)
                {
                    failing = true;
                    log("proof: the report beside the record could not be written; it is tried again at each look, and the pipe still answers it");
                }
            }
            var pipe = false;
            while (true)
            {
                var left = Within - time.GetElapsedTime(began);
                var serving = host.Serving();
                if (serving && !pipe && left > TimeSpan.Zero) { pipe = await AnswersAsync(left < PipeWait ? left : PipeWait, stopping).ConfigureAwait(false); }
                // A pass under way says nothing new: the last whole one stands.
                var pass = serving ? (seen = host.Pass() ?? seen) : null;
                string[] ids = [.. (pass?.Sessions ?? []).Select(s => s.Session.Id)];
                if (reading is { IsCompleted: true })
                {
                    foreach (var (id, known) in reading.IsCompletedSuccessfully ? reading.Result : []) { if (known is { } k) { kinds[id] = k; } }
                    reading = null;
                }
                foreach (var gone in kinds.Keys.Except(ids).ToArray()) { kinds.Remove(gone); }
                string[] unsure = [.. ids.Where(id => !kinds.ContainsKey(id))];
                if (reading is null && unsure.Length > 0) { reading = Task.Run(() => unsure.Select(id => (id, IsHeadless(id))).ToArray(), CancellationToken.None); }
                var headless = ids.Where(id => kinds.GetValueOrDefault(id));
                var back = Back();
                var awaited = headless.Where(id => !back.Contains(id)).ToArray();
                List<string> unresolved = [];
                if (pass?.Held is { } held) { unresolved.Add($"discovery held: {held.Reason}"); }
                if (host.StoreFault() is { } fault) { unresolved.Add($"inbox store: {fault}"); }
                unresolved.AddRange((pass?.Sessions ?? []).Where(s => s.Process is not { Id: > 0 }).Select(s => $"session {s.Session.Id}: its process is unknown"));
                unresolved.AddRange(awaited.Select(id => $"session {id}: its keeper has not registered"));
                unresolved.AddRange(unsure.Select(id => $"session {id}: whether it is headless could not be read"));
                if (unresolved.Count > HostProof.MostUnresolved)
                { unresolved = [.. unresolved.Take(HostProof.MostUnresolved - 1), $"and {unresolved.Count - HostProof.MostUnresolved + 1} more"]; }
                left = Within - time.GetElapsedTime(began);
                var final = left <= TimeSpan.Zero || (pipe && pass is not null && awaited.Length == 0 && unsure.Length == 0 && host.Cut.IsCompleted);
                var proof = new HostProof(host.Version, current.Folder, host.Profile, pid, started, time.GetUtcNow(), final, pipe, serving, pass is not null,
                    host.Relay(), pass?.Sessions.Count ?? 0, back.Count, unresolved, host.Cut.IsCompletedSuccessfully ? host.Cut.Result : []);
                // Written only when something in it changed, so a start writes a handful of times and then never again.
                var now = $"{final}{pipe}{serving}{proof.Reattached}{proof.Relay}{proof.Sessions}{proof.Keepers}{proof.CutSends.Count}|{string.Join('|', unresolved)}";
                if (now != last)
                {
                    last = now;
                    Volatile.Write(ref current, proof);
                }
                Write(Volatile.Read(ref current), last);
                if (final)
                {
                    var served = proof.ToProof();
                    log($"proof: {(served.Serving ? "serving" : $"not serving ({served.Missing})")} {time.GetElapsedTime(began).TotalSeconds:0.0} s after it began: {proof.Sessions} session(s), "
                        + $"{proof.Keepers} keeper(s), relay {proof.Relay.ToString().ToLowerInvariant()}{(unresolved.Count == 0 ? "" : $"; unresolved: {string.Join("; ", unresolved)}")}");
                    // The final report is what a supervisor decides on: its write is tried again for as long again, then given up.
                    var retrying = time.GetTimestamp();
                    while (root is not null && written != last && time.GetElapsedTime(retrying) < Within)
                    {
                        await Task.Delay(Poll, time, stopping).ConfigureAwait(false);
                        Write(Volatile.Read(ref current), last!);
                    }
                    if (root is not null && written != last) { log("proof: the final report beside the record could not be written; the pipe still answers it"); }
                    return;
                }
                await Task.Delay(Poll, time, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"proof: the report stopped ({e.GetType().Name}); what it last said stands"); }
    }

    // A session whose input is its inbox is a headless one. A store that cannot be read is said by StoreFault, not here.
    // One that cannot be read is null: asked again at the next look, never taken as typed.
    bool? IsHeadless(string session)
    {
        try { return host.Headless(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // The store that names a keeper's session may be unreadable for a moment: then none is counted back at this look.
    IReadOnlyCollection<string> Back()
    {
        try { return host.KeeperSessions(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; }
    }

    // One bounded try: no answer in the wait, or a failure, is "not yet", and the next look tries again.
    async Task<bool> AnswersAsync(TimeSpan wait, CancellationToken stopping)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try { return await host.PipeAnswers(bound.Token).WaitAsync(wait, host.Time, stopping).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException && !stopping.IsCancellationRequested) { return false; }
        finally { bound.Cancel(); }
    }

    // Whether this host's own pipe takes a connection and answers a request, as a client would find it (#7279's probe).
    // A refusal is an answer too.
    public static async Task<bool> PipeAnswersAsync(string profileFolder, CancellationToken ct)
    {
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(profileFolder), PipeWait, ct).ConfigureAwait(false);
        try { await channel.CallAsync(HostOps.Status, timeout: PipeWait, ct: ct).ConfigureAwait(false); }
        catch (HostErrorException) { }
        return true;
    }
}
