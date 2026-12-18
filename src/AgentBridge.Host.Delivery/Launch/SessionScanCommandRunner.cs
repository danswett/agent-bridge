using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery.Launch;

public sealed class SessionScanCommandRunner(ICommandRunner inner, TimeProvider? time = null, Action<string>? log = null) : ICommandRunner
{
    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly Action<string> log = log ?? (_ => { });
    readonly object gate = new();
    readonly Dictionary<(string Program, string Directory), DateTimeOffset> retryAfter = [];
    internal static readonly TimeSpan Backoff = TimeSpan.FromMinutes(5), Budget = TimeSpan.FromSeconds(20);
    static readonly CommandResult Skipped = new(false, false, -1, "");
    Task<CommandResult>? active, command;
    (string Program, string Directory) activeKey;

    public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(program, arguments, "", timeout, cancellationToken);

    public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsScan(arguments))
        {
            return workingDirectory.Length == 0 ? inner.RunAsync(program, arguments, timeout, cancellationToken)
                : inner.RunAsync(program, arguments, workingDirectory, timeout, cancellationToken);
        }
        var key = (program, workingDirectory);
        var budget = timeout >= TimeSpan.Zero && timeout < Budget ? timeout : Budget;
        lock (gate)
        {
            if (active is { IsCompleted: false })
            { return activeKey == key ? WaitAsync(active, budget, cancellationToken) : Task.FromResult(Skipped); }
            // A runner that ignores cancellation must not accumulate abandoned processes.
            if (command is { IsCompleted: false } || retryAfter.TryGetValue(key, out var after) && time.GetUtcNow() < after)
            { return Task.FromResult(Skipped); }
            activeKey = key;
            active = Task.Run(() => ScanAsync(key, arguments.ToArray(), budget));
            return active.WaitAsync(cancellationToken);
        }
    }

    // The full list, or AgencyCatalog's newest-N form (`--limit N`).
    static bool IsScan(IReadOnlyList<string> a) =>
        a.Count >= 3 && a[0] == "hub" && a[1] == "list-local-sessions" && a[2] == "--json"
        && (a.Count == 3 || a.Count == 5 && a[3] == "--limit" && int.TryParse(a[4], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0);

    async Task<CommandResult> WaitAsync(Task<CommandResult> scan, TimeSpan budget, CancellationToken ct)
    {
        try { return await scan.WaitAsync(budget, time, ct); }
        catch (TimeoutException) { return new(true, true, -1, ""); }
    }

    async Task<CommandResult> ScanAsync((string Program, string Directory) key, string[] arguments, TimeSpan budget)
    {
        using var stop = new CancellationTokenSource(budget, time);
        var work = Task.Run(() => key.Directory.Length == 0
            ? inner.RunAsync(key.Program, arguments, budget, stop.Token)
            : inner.RunAsync(key.Program, arguments, key.Directory, budget, stop.Token));
        lock (gate) { command = work; }
        _ = work.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        CommandResult result;
        try { result = await work.WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = new(true, true, -1, ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log($"launch.options: sessions scan command failed: {e.GetType().Name}");
            result = Skipped;
        }
        var valid = result.Ran && !result.TimedOut && result.ExitCode == 0;
        try { if (valid) { AgencyCatalog.ParseSessions(result.Output); } }
        catch (JsonException) { valid = false; }
        // An Agency without --limit refuses it with a usage error, and the catalog lists in full at once; a backoff would skip that.
        if (arguments.Length > 3 && result.Ran && !result.TimedOut && result.ExitCode == 2) { return result; }
        lock (gate) { if (valid) { retryAfter.Remove(key); } else { retryAfter[key] = time.GetUtcNow() + Backoff; } }
        if (!valid) { log($"launch.options: sessions scan failure backoff for 300 s (command limit {budget.TotalMilliseconds:0} ms); retaining the last good catalog"); }
        return result;
    }
}
