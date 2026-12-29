using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// U4 N3b of #6367 (no-restart-update-architecture.md section 5 steps 3-4): how the root observer asks, finds and starts
// this machine's processes for one switch. The old host is asked over its profile's pipe for host.restart naming the
// switch (it writes the baseline before it leaves, or refuses and stays); the root alias is started as a switch's
// (AGENT_BRIDGE_STABLE_ENTRY=switch, so its first slot launcher leaves the stop marker standing); the new pair is the one
// running from the transaction's slot (InstallProcesses); a process is alive unless its exit is proven. No caller yet.
public sealed class ObserverHosts(string root, string profileFolder, string profile, InstallProcesses install, Action<ProcessStartInfo>? start = null)
{
    public TimeSpan AskWait { get; init; } = TimeSpan.FromSeconds(5);
    // The observer loop's: the old host is never asked past the switch's cutoff (its deadline less this).
    public TimeSpan RollbackReserve { get; init; } = TimeSpan.FromSeconds(20);
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public SwitchCompletion.Hosts For(UpdateTransaction.Record record) => new(
        ct => AskSwitchAsync(profileFolder, record, AskWait, record.UpdateDeadline - RollbackReserve, Time, ct),
        WriterIntent.Alive,
        () => (start ?? Start)(RootAliasStart(root, profile)),
        () => install.PairIn(record.Next.Slot.RelativePath));

    // host.restart for this switch: {"switch":{"transaction","generation"}}. A refusal (no baseline) is the host's error.
    public static Task AskSwitchAsync(string profileFolder, UpdateTransaction.Record record, TimeSpan wait, DateTimeOffset askBy,
        TimeProvider time, CancellationToken ct) => AskAsync(
            c => LocalClient.ConnectAsync(LocalEndpoint.For(profileFolder), wait, c),
            (channel, body, c) => channel.CallAsync(HostOps.Restart, body, wait, c), record, askBy, time, ct);

    // The ask's bounds, apart from the pipe: askBy is the switch's cutoff. Nothing is sent past it (checked again once
    // connected), and waiting stops there. The cutoff passing is a timeout, which the exit step treats as an ask that
    // failed (it then waits for the pair, and recovery follows); only the caller's own cancellation is a cancellation.
    public static async Task AskAsync<TChannel>(Func<CancellationToken, Task<TChannel>> connect, Func<TChannel, JsonElement, CancellationToken, Task> send,
        UpdateTransaction.Record record, DateTimeOffset askBy, TimeProvider time, CancellationToken ct) where TChannel : IAsyncDisposable
    {
        if (askBy - time.GetUtcNow() is var left && left <= TimeSpan.Zero) { throw new TimeoutException("past the switch's cutoff: the old host was not asked"); }
        using var cutoff = new CancellationTokenSource(left, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, cutoff.Token);
        try
        {
            await using var channel = await connect(bounded.Token);
            if (time.GetUtcNow() >= askBy) { throw new TimeoutException("past the switch's cutoff: the old host was not asked"); }
            using var body = JsonSerializer.SerializeToDocument(new { @switch = new { transaction = record.Transaction, generation = record.Generation } });
            await send(channel, body.RootElement, bounded.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("the switch's cutoff passed while the old host was being asked");
        }
    }

    // The root alias as a logon task starts it (serve --profile), marked as started for a switch (its first launcher leaves
    // a stop marker standing): the switch's own start, and recovery's start of the previous pair.
    public static ProcessStartInfo RootAliasStart(string root, string profile)
    {
        var info = new ProcessStartInfo(Path.Combine(Path.GetFullPath(root), OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetFullPath(root),
        };
        foreach (var arg in new[] { "serve", "--profile", profile }) { info.ArgumentList.Add(arg); }
        info.Environment[HostLauncherContract.StableEntryVariable] = "switch";
        HostEnvironment.Scrub(info.Environment);
        return info;
    }

    internal static void Start(ProcessStartInfo info)
    {
        using var started = ProcessLaunch.Start(info) ?? throw new InvalidOperationException("the root alias did not start");
    }
}
