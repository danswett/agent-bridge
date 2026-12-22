using System.Diagnostics;
using System.Security.Cryptography;

namespace AgentBridge.App.Core;

// U4 N5a of #6367 (no-restart-update-architecture.md section 5 step 1): asks for one host-only switch to a prepared slot.
// The root watchdog must run (it keeps the root observer); unless it is ready, it is started from the root image and
// waited for. The committer helper is started from the root image with its ask (a new transaction, the generation after
// every one used, the pointer's current generation as the old one); then the root observer is asked to admit it
// (UpdateRequest, naming the helper's pid and exact start). The helper's exit says whether the pointer moved; the observer
// completes the switch from there (exit, health gate, commit or recovery). Null when the pointer moved; otherwise why not.
// The launcher's --update-switch-v1 calls it (ObserverMode.SwitchAsync).
public sealed class SwitchRequester(string root, string profile, Func<ProcessStartInfo, SwitchRequester.Started> start, TimeProvider? time = null)
{
    // A process this requester started: its identity, its exit code once it has ended, and Release, which lets go of its
    // handle without ending it (the watchdog is never waited for).
    public sealed record Started(int Pid, long StartedTicks, Func<CancellationToken, Task<int>> Exited, Action Release);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    public TimeSpan ReadinessWait { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(200);
    // The helper's whole run is bounded by the update budget its intent carries; a little more for its exit.
    public TimeSpan HelperWait { get; init; } = WriterIntent.UpdateBudget + TimeSpan.FromSeconds(10);

    string Image => Path.Combine(root, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw");

    public async Task<string?> RequestAsync(SlotPointer.Target next, CancellationToken ct = default)
    {
        long? pointer, mark;
        try { (pointer, mark) = (new SlotPointer(root).Generation(), new SlotPointer(root).HighWater()); }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return "pointer-unreadable"; }
        if (pointer == long.MaxValue || mark == long.MaxValue) { return "generation-exhausted"; }
        var generation = Math.Max(pointer ?? 0, mark ?? 0) + 1;
        var transaction = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        ct.ThrowIfCancellationRequested();
        if (new UpdateObserver(root).Refusal(profile: profile) is { } refused)
        {
            // A live watchdog keeping another profile's observer is the root's singleton: ours would leave at once.
            if (refused == UpdateObserver.ProfileMismatch) { return refused; }
            // A second requester's watchdog leaves at once: watchdogs are singletons too.
            start(Start("--update-watchdog-v1")).Release();
            var until = time.GetUtcNow() + ReadinessWait;
            while (new UpdateObserver(root).Refusal(profile: profile) is { } notReady)
            {
                if (time.GetUtcNow() >= until) { return $"watchdog-not-ready: {notReady}"; }
                await Task.Delay(Poll, time, ct).ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();
        var helper = start(Start("--update-commit-v1", "--ask", CommitHelper.Encode(new(transaction, generation, pointer, next))));
        // Unasked, the helper is never admitted and leaves by itself.
        try
        {
            ct.ThrowIfCancellationRequested();
            new UpdateRequest(root).Write(new(transaction, generation, pointer, next, helper.Pid, helper.StartedTicks));
        }
        catch { helper.Release(); throw; }
        // The deadline runs on the injected clock.
        using var deadline = new CancellationTokenSource(HelperWait, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var code = await helper.Exited(bounded.Token).ConfigureAwait(false);
            return code == 0 ? null : $"not-committed: helper exited {code}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "helper-did-not-end"; }
    }

    // This machine's start: the process, its identity, and its exit code once it ends (the watchdog is never waited for).
    public static Started Launch(ProcessStartInfo info)
    {
        var process = AgentBridge.Host.Core.Processes.ProcessLaunch.Start(info) ?? throw new InvalidOperationException($"{info.ArgumentList[0]} did not start");
        try
        {
            return new(process.Id, process.StartTime.ToUniversalTime().Ticks, async ct =>
            {
                try
                {
                    await process.WaitForExitAsync(ct).ConfigureAwait(false);
                    return process.ExitCode;
                }
                finally { process.Dispose(); }
            }, process.Dispose);
        }
        catch { process.Dispose(); throw; }
    }

    // The root image, in a mode of its own, for this profile.
    ProcessStartInfo Start(string mode, params string[] more)
    {
        var info = new ProcessStartInfo(Image) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        foreach (var arg in new[] { mode, "--profile", profile }.Concat(more)) { info.ArgumentList.Add(arg); }
        return info;
    }
}
