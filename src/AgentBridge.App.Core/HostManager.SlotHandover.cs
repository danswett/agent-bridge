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
// Dec 18, a third machine: the host had not been started by the task, so the task's end reached nothing, the one recorded try
// refused every retry, and the lines to run by hand were the same thing. Now the launcher on the profile's record is ended
// when the task's end leaves the host running, then the host itself, each as the very process checked. The same judgement
// holds: ending a process of one's own is the person's right under Windows, which the host's guard never limited (that guard
// is on what the host does when asked over its pipe). No pipe, op or command reaches this: it runs in the installed app's
// own process, on a person's Restart or the app's heal, so anything that could make it run could already end the host.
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
    // by those words. A stop refused for anything else (a delivery under way, say) is never handed over. The first op
    // such a host refuses in a stop is the usage-probe hold (host.probes.hold), before any marker is written or host.stop
    // is sent; host.stop is refused the same way when no hold is asked for.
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
        // By hand, the steps that worked on Dec 18: ending the task did nothing for a host the task had not started, so the processes are named.
        // again: an attempt was made, did not stop the host, and another is allowed.
        (SlotHandover, string) Needs(string why, bool again = false) => Said(SlotHandover.NeedsYou, $"the host is on an older release ({was.Version}) that does not accept this app ({app}), "
            + $"and it was not moved onto the new release: {why}. {(again ? "Press Restart to try again, or to" : "To")} move it by hand: in Task Manager end "
            + $"{(Looks(() => CurrentLauncher() is not null) ? $"agent-bridge-hostw.exe (pid {CurrentLauncher()}) and " : "")}agent-bridge-host.exe (pid {was.ProcessId}), then press Start in Settings (sessions keep running)");
        try
        {
            Log($"slot handover: the host (pid {was.ProcessId}, {was.Version}) refused this app, which runs {app}: {refusal}");
            if (Unmet(was, app) is { } unmet) { return Needs(unmet); }
            // Remembered across the app's restarts, and only against another END: starting a host that is down is never held by it.
            var at = Time.GetUtcNow();
            var tried = 0;
            if (ReadHandover() is { } prior && prior.App == app)
            {
                var same = prior.Pid == was.ProcessId && prior.Started == was.StartedAt.UtcTicks;
                // Bounded for a release, whatever came of each try, and said with what the last one came to.
                if (prior.Attempts >= HandoverAttempts) { return Needs($"it was tried {prior.Attempts} times for this release and that did not move it (the last: {prior.Outcome})"); }
                // A host that came back old under another pid was stopped and started: ending it again would loop. The same host
                // still running is the other case (Dec 18): the try demonstrably did not stop it, so it is tried again, as far as the bound.
                if (!same && at - prior.When < HandoverAgain) { return Needs("it was already handed over once for this release, and the host came back on the older release"); }
                tried = prior.Attempts;
            }
            void Record(string outcome) => Looks(() =>
            {
                Directory.CreateDirectory(layout.ProfileFolder);
                File.WriteAllText(HandoverRecord, $"{app}|{was.ProcessId}|{was.StartedAt.UtcTicks}|{at.UtcTicks}|{tried + 1}|{outcome}");
                return true;
            });
            Record("interrupted before the host was seen to stop");
            var before = Looked(Keepers);
            var began = Time.GetTimestamp();
            var stopsBefore = Stops;
            // The task first, as before; then what the task's end does not reach. A host started by the app, or by anything
            // but the task, is not in the task's job: its launcher is the one on this profile's record (whoever started it),
            // and ending that ends the host in its job. Last, the host itself, only as the very process the checks were made of.
            var did = new List<string>();
            async Task<bool> GoneAsync()
            {
                var deadline = Time.GetUtcNow() + StopTimeout;
                while (processes.IsRunning(was.ProcessId) || tasks.IsRunning(TaskName))
                {
                    if (Time.GetUtcNow() > deadline) { return false; }
                    await Task.Delay(Poll, ct);
                }
                return true;
            }
            tasks.Stop(TaskName);
            did.Add("its sign-in task was ended");
            Log($"slot handover: ended the sign-in task {TaskName}");
            var gone = await GoneAsync();
            if (!gone && CurrentLauncher() is { } recorded)
            {
                processes.Kill(recorded);
                did.Add($"its launcher (pid {recorded}) was ended");
                Log($"slot handover: the host (pid {was.ProcessId}) outlived its sign-in task's end, so it was not started by it; ended the launcher on this profile's record (pid {recorded})");
                gone = await GoneAsync();
            }
            if (!gone && processes.IsRunning(was.ProcessId))
            {
                if (NotThisHost(was.ProcessId) is { } unsure) { did.Add($"the host itself was not ended ({unsure})"); }
                else
                {
                    processes.Kill(was.ProcessId);
                    did.Add($"the host (pid {was.ProcessId}) was ended itself");
                    Log($"slot handover: ended the host process itself (pid {was.ProcessId}): no task or recorded launcher held it");
                    gone = await GoneAsync();
                }
            }
            if (!gone)
            {
                var what = processes.IsRunning(was.ProcessId) ? $"the host (pid {was.ProcessId}) was still running" : $"the sign-in task {TaskName} was still running";
                Record($"{what} after {string.Join(", ", did)}");
                return Needs($"{what} {StopTimeout.TotalSeconds:0} s after {string.Join(", then ", did)}", again: tried + 1 < HandoverAttempts);
            }
            Record($"the host was stopped ({string.Join(", ", did)})");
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
    // At most this many ends of a host for one release of the app, across the app's restarts.
    public const int HandoverAttempts = 3;

    // The record of the last try: "app|pid|started|when|attempts|outcome". One written before this (four fields) counts as one try.
    (string App, int Pid, long Started, DateTimeOffset When, int Attempts, string Outcome)? ReadHandover()
    {
        try
        {
            var parts = File.ReadAllText(HandoverRecord).Split('|', 6);
            if (parts.Length is not (4 or 6)) { return null; }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return (parts[0], int.Parse(parts[1], inv), long.Parse(parts[2], inv), new DateTimeOffset(long.Parse(parts[3], inv), TimeSpan.Zero),
                parts.Length == 6 ? int.Parse(parts[4], inv) : 1, parts.Length == 6 ? parts[5] : "not recorded");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentOutOfRangeException) { return null; }
    }

    // The command line and start time of a running host process; nothing when it cannot be read. A test says it.
    public Func<int, (string? CommandLine, DateTimeOffset? Started)> HostProcessOf { get; set; } = pid =>
        NativeHostProcesses.Running().FirstOrDefault(p => p.Pid == pid) is { } p ? (p.CommandLine, p.StartedAt) : (null, null);

    // Before the host process itself is ended (Unmet has already tied its program file to this installation and its release):
    // it serves THIS profile, by its own command line, and it is taken on by pid and start time, so what is ended is that
    // process and never another that has its pid by then. Null when both hold; otherwise why it is left alone.
    string? NotThisHost(int pid)
    {
        var (line, started) = HostProcessOf(pid);
        if (NativeHostProcesses.PlainArguments(line) is not { } arguments || !arguments.SequenceEqual(layout.ServeArguments, StringComparer.OrdinalIgnoreCase))
        {
            return $"its command line could not be confirmed as this profile's host (serve --profile {layout.Profile})";
        }
        return started is { } at && processes.Adopt(pid, at.UtcTicks) ? null : "it could not be held by its pid and start time";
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
