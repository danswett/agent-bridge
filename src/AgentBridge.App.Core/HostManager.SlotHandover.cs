using System.Diagnostics;
using System.Xml.Linq;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public enum SlotHandover { NotThisCase, Done, NeedsYou, HostDown }

// #8338, Dec 17: at the first real slot switch (0.1.14857 to 0.1.15178) the app restarted from its new slot and the host,
// still on the old release, refused it: an old host knows only the app in its own folder. It answered the app as any
// local caller and refused its stop, so the handover (AutoUpdater.HealHostAsync) could not move it and every machine showed it as
// not running until someone ended and ran its sign-in task by hand. #8339 taught the HOST to accept the active slot's
// app, but the refusal is made by the host that is already running, so a host cut before #8339 refuses the next app too.
// This is the app's side: when an OLDER host refuses this app for who it is, the app does what that person did. It ends
// and runs this profile's own sign-in task, which starts the host through the root's stable entry, so from the active
// slot. Keepers outlived that on three machines that day (the same pids after): seen, not promised, so they are counted.
// Nothing here is new power: the task is the person's own, and any program of theirs could end and run it. It is not a
// way round the host's guard against agents (design.md invariant 13) either: only the installed app, running from the
// installation's active slot, does it, and only for a host older than itself that runs from the same installation.
public sealed partial class HostManager
{
    public Func<string?> AppImage { get; set; } = () => Environment.ProcessPath;
    public Func<string?> AppRelease { get; set; } = () =>
        Environment.ProcessPath is { } path && File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null;
    public Func<int, string?> ImageOf { get; set; } = pid => NativeHostProcesses.Running().FirstOrDefault(p => p.Pid == pid)?.Image;
    // Every session keeper on the machine, wherever it runs from (a runtime copy, #8090): looked at before and after.
    public Func<IReadOnlyList<int>> Keepers { get; set; } = () =>
        [.. NativeHostProcesses.Running().Where(p => NativeHostProcesses.IsKeeper(p.Image, p.StartedAt, p.CommandLine)).Select(p => p.Pid)];

    // The host's answer to a caller it does not take for its app (CallerGuard: "<image> (pid N), which is not the <app>
    // beside this host"). The protocol has no code for it, and the hosts that say it are already released, so it is told
    // by those words. A stop refused for anything else (a delivery under way, say) is never handed over.
    internal static bool RefusedTheCaller(string message) =>
        message.Contains("which is not the ", StringComparison.Ordinal) && message.Contains(" beside this host", StringComparison.Ordinal);

    string HandoverRecord => Path.Combine(layout.ProfileFolder, "slot-handover.txt");

    bool Older(string? host, string? app) =>
        ReleaseVersions.TryRun(UpdateVersions.Identity(host), out var hostRun) && ReleaseVersions.TryRun(UpdateVersions.Identity(app), out var appRun) && hostRun < appRun;

    async Task<HostStatus?> AnsweringAsync(CancellationToken ct)
    {
        try
        {
            var read = await ReadUpdateStatusAsync(await connect(ct), connect, ct);
            await read.Channel.DisposeAsync();
            return read.Status;
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or HostBusyException) { return null; }
    }

    // The release of the host that answers on this profile's pipe, when it is older than the app's; null otherwise,
    // or when no host answers. Its status is a read any caller may make, so an old host gives it to the slot's app.
    public async Task<string?> OlderHostAsync(string? app = null, CancellationToken ct = default) =>
        OperatingSystem.IsWindows() && await AnsweringAsync(ct) is { } status && Older(status.Version, app ?? AppRelease()) ? status.Version : null;

    // What the program file of a running host says its release is; null when it cannot be read. A test says it.
    public Func<string, string?> FileRelease { get; set; } = path => File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null;
    // A host that comes back old under a new pid is not ended again for the same release within this, across the app's restarts.
    public static readonly TimeSpan HandoverAgain = TimeSpan.FromHours(1);
    public const int HandoverStarts = 3;
    int handingOver;

    // After a stop the host refused with `refusal`. Done: the host now runs the app's release. NeedsYou: it is this case
    // and the app did not (or may not) move it; Detail says why and what to run. HostDown: its task was ended and it did
    // not start again; Detail says so and how to start it. NotThisCase: nothing was touched, and the refusal stands.
    public async Task<(SlotHandover Outcome, string Detail)> HandOverAsync(string refusal, string? app = null, CancellationToken ct = default)
    {
        app ??= AppRelease();
        if (!OperatingSystem.IsWindows() || !SlotsOn || !RefusedTheCaller(refusal) || await AnsweringAsync(ct) is not { } was || !Older(was.Version, app)) { return (SlotHandover.NotThisCase, refusal); }
        // One at a time: the heal's and a Restart pressed during it. The second is told, not taken for a repeat.
        if (Interlocked.Exchange(ref handingOver, 1) == 1) { return (SlotHandover.NeedsYou, "the host is being moved onto the new release now; try again in a moment"); }
        var run = $"schtasks /Run /TN \"\\{TaskName}\"";
        (SlotHandover, string) Said(SlotHandover outcome, string detail) { Log($"slot handover: {(outcome == SlotHandover.Done ? "" : "needs you: ")}{detail}"); return (outcome, detail); }
        (SlotHandover, string) Needs(string why) => Said(SlotHandover.NeedsYou, $"the host is on an older release ({was.Version}) that does not accept this app ({app}), "
            + $"and it was not moved onto the new release: {why}. To move it by hand, run: schtasks /End /TN \"\\{TaskName}\"   then: {run}   (sessions keep running)");
        try
        {
            Log($"slot handover: the host (pid {was.ProcessId}, {was.Version}) refused this app, which runs {app}: {refusal}");
            if (Unmet(was, app) is { } unmet) { return Needs(unmet); }
            // Remembered across the app's restarts, and only against another END: starting a host that is down is never held by it.
            var at = Time.GetUtcNow();
            if (Looks(() => File.ReadAllText(HandoverRecord).Split('|') is [var a, var pid, var started, var when] && a == app
                && (pid == $"{was.ProcessId}" && started == $"{was.StartedAt.UtcTicks}" || at - new DateTimeOffset(long.Parse(when), TimeSpan.Zero) < HandoverAgain)))
            {
                return Needs("it was already handed over once for this release, and that did not move it");
            }
            Directory.CreateDirectory(layout.ProfileFolder);
            File.WriteAllText(HandoverRecord, $"{app}|{was.ProcessId}|{was.StartedAt.UtcTicks}|{at.UtcTicks}");
            var before = Looked(Keepers);
            var began = Time.GetTimestamp();
            var stopsBefore = Stops;
            tasks.Stop(TaskName);
            Log($"slot handover: ended the sign-in task {TaskName}");
            var deadline = Time.GetUtcNow() + StopTimeout;
            while (processes.IsRunning(was.ProcessId) || tasks.IsRunning(TaskName))
            {
                if (Time.GetUtcNow() > deadline) { return Needs($"the host (pid {was.ProcessId}) was still running {StopTimeout.TotalSeconds:0} s after its sign-in task was ended"); }
                await Task.Delay(Poll, ct);
            }
            // From here the host is down. A Stop someone pressed meanwhile is theirs; otherwise it is started, and started
            // again if that fails, before anything is said.
            for (var attempt = 1; ; attempt++)
            {
                if (Stops != stopsBefore) { return Said(SlotHandover.NeedsYou, $"the host was stopped while it was being moved onto {app}, so it was not started; start it from Settings, or run: {run}"); }
                Log($"slot handover: running the sign-in task {TaskName}");
                try { await StartAsync(stopsBefore, ct); break; }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !ct.IsCancellationRequested)
                {
                    Log($"slot handover: the host did not start ({e.GetType().Name}: {e.Message}), attempt {attempt} of {HandoverStarts}");
                    if (attempt >= HandoverStarts && Stops == stopsBefore)
                    {
                        return Said(SlotHandover.HostDown, $"the host is NOT running: its sign-in task was ended to move it onto {app} and it did not start again ({e.Message}). To start it, run: {run}");
                    }
                }
            }
            var now = await AnsweringAsync(ct);
            if (now is null) { return Said(SlotHandover.HostDown, $"the host is NOT answering after its sign-in task was run to move it onto {app}. To start it, run: {run}"); }
            if (!string.Equals(UpdateVersions.Identity(now.Version), UpdateVersions.Identity(app), StringComparison.OrdinalIgnoreCase)) { return Needs($"the host came back on {now.Version}"); }
            var after = Looked(Keepers);
            var from = Path.GetFileName(Path.GetDirectoryName(ImageOf(now.ProcessId))) ?? "unknown";
            Log($"slot handover: the host is back on {now.Version} (pid {now.ProcessId}, from {from}) in {Time.GetElapsedTime(began).TotalSeconds:0.0} s; "
                + $"session keepers: {before.Count} before, {after.Count} after, {before.Intersect(after).Count()} the same");
            return before.Count > 0 && after.Count == 0
                ? Said(SlotHandover.NeedsYou, $"the host is on {now.Version} now, but none of the {before.Count} session keepers that were running is left: their sessions ended with the old host and need starting again")
                : Said(SlotHandover.Done, $"the host was moved onto {now.Version}");
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or OperationCanceledException)) { return Needs($"{e.GetType().Name}: {e.Message}"); }
        finally { Volatile.Write(ref handingOver, 0); }
    }
    static IReadOnlyList<int> Looked(Func<IReadOnlyList<int>> look)
    {
        try { return look(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return []; }
    }

    // Every one required; the first that does not hold is named, and nothing is ended.
    string? Unmet(HostStatus was, string? app)
    {
        var hostPid = was.ProcessId;
        if (SlotEntry.RootForPayload(layout.AppFolder) is not { } root) { return "this app is not in an installation"; }
        if (SlotLayout.ActiveEntry(layout.AppFolder, "AgentBridge.exe") is not { } active || !SamePath(active, AppImage())) { return "this app is not running from the installation's active slot"; }
        if (ImageOf(hostPid) is not { } image || Path.GetDirectoryName(image) is not { } folder) { return $"the program of the host (pid {hostPid}) could not be read"; }
        if (!string.Equals(Path.GetFileName(image), "agent-bridge-host.exe", StringComparison.OrdinalIgnoreCase) || !SamePath(SlotEntry.RootForPayload(folder), root))
        {
            return $"the host (pid {hostPid}) does not run from this installation";
        }
        // What the host says of itself over the pipe is checked against the file it runs from: the decision to end it rests on both.
        if (FileRelease(image) is not { } file || !string.Equals(UpdateVersions.Identity(file), UpdateVersions.Identity(was.Version), StringComparison.OrdinalIgnoreCase))
        {
            return $"the program of the host (pid {hostPid}) could not be confirmed as the older release it reports ({was.Version})";
        }
        if (!tasks.Exists(TaskName)) { return $"there is no sign-in task {TaskName} for this profile"; }
        // The task is run only if it is exactly this installation's stable entry serving this profile: one changed to run
        // something else is left alone.
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var actions = tasks.Xml(TaskName) is { } xml ? XDocument.Parse(xml).Descendants(ns + "Actions").Elements().ToList() : [];
        return actions is [var exec] && exec.Name == ns + "Exec"
            && SamePath(exec.Element(ns + "Command")?.Value.Trim().Trim('"'), SlotEntry.StablePath(layout.AppFolder, "agent-bridge-hostw.exe"))
            && exec.Element(ns + "Arguments")?.Value.Trim() == string.Join(" ", layout.ServeArguments.Select(LogonTaskXml.Quote))
            ? null : $"the sign-in task {TaskName} does not run this installation's host launcher for this profile";
    }

    static bool SamePath(string? a, string? b) => a is not null && b is not null
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
}
