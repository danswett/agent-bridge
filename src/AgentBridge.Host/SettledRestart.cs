namespace AgentBridge.Host;

// How this host restarts itself, whoever asked: the app (host.restart), the committed-departure
// watchdog (#805 N1) or a person's device (manage.restart, #801). First it is done with any usage
// probe tied to it, so a standalone Codex app-server is not cut mid-refresh (#238); then the
// replacement waits for this host to have fully stopped (HostHandover, #239). A remote restart
// once went straight to the handover, past the probes.
//
// A stop wins over a restart (docs/host-lifecycle.md): the settle can take 90 s, and a stop asked
// for meanwhile (the app's Stop, a shutdown, a sign-out) used to be turned into a restart by the
// handover that followed. Now the wait ends when the stop arrives, and nothing is handed over.
public sealed class SettledRestart(Func<TimeSpan, CancellationToken, Task>? settleProbes, Action handover, Action stop, CancellationToken stopping,
    Func<CancellationToken, Task<IDisposable?>>? prepareStop = null,
    Func<CancellationToken, Action, bool>? commitHandover = null, Action<string>? log = null, Func<TimeSpan, CancellationToken, Task>? wait = null)
{
    public static readonly TimeSpan SettleFor = TimeSpan.FromSeconds(90);
    // #7794: the stop fence refuses while a delivery is still typing or waiting to be confirmed (up to a minute). The restart
    // then returned without a word: the app had already been answered `restarting`, asked only once per release, and stayed on
    // a different version from its host. It is asked for again a few times, with deliveries let through in between, and says so
    // either way. A refusal that cannot clear (an injector whose end is unproven) still ends with nothing handed over.
    public const int Attempts = 4;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(20);

    public async Task RunAsync(CancellationToken interrupted = default)
    {
        using var linked = interrupted.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(stopping, interrupted) : null;
        var ending = linked?.Token ?? stopping;
        if (ending.IsCancellationRequested) { return; }
        if (settleProbes is not null)
        {
            // WaitAsync too, so a settle that ignores the token still lets the stop through at once.
            try { await settleProbes(SettleFor, ending).WaitAsync(ending); }
            catch (OperationCanceledException) when (ending.IsCancellationRequested) { return; }
        }
        if (ending.IsCancellationRequested) { return; }
        IDisposable? prepared = null;
        for (var attempt = 1; prepareStop is not null; attempt++)
        {
            try { prepared = await prepareStop(ending); }
            catch (OperationCanceledException) when (ending.IsCancellationRequested) { return; }
            if (prepared is not null) { break; }
            if (attempt == Attempts)
            {
                log?.Invoke($"restart not done: deliveries did not come to rest in {Attempts} tries; the host keeps running, and a restart must be asked for again");
                return;
            }
            log?.Invoke($"restart waiting: a delivery is still in flight; trying again in {RetryAfter.TotalSeconds:0} s (try {attempt} of {Attempts})");
            try { await (wait ?? Task.Delay)(RetryAfter, ending); }
            catch (OperationCanceledException) when (ending.IsCancellationRequested) { return; }
        }
        try
        {
            if (commitHandover is not null)
            {
                if (!commitHandover(ending, handover)) { prepared?.Dispose(); return; }
            }
            else
            {
                if (ending.IsCancellationRequested) { prepared?.Dispose(); return; }
                handover();
            }
        }
        catch { prepared?.Dispose(); throw; }
        stop();
    }
}
