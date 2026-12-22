using System.Diagnostics;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.HostLauncher;

// U4 N1 of #6367 (no-restart-update-architecture.md section 5 step 1, "Gates", and steps 3-7): the launcher image's update
// watchdog and root observer modes. --update-watchdog-v1 keeps the observer running (UpdateWatchdog: started again at
// once when it ends, its readiness published while it runs); --update-observer-v1 takes the per-user singleton
// (UpdateObserver.Take), or leaves at once when another holds it, then runs UpdateObserverLoop with this machine's
// adapters. Each takes only --profile; the installation is the one this image belongs to, never an argument.
// --update-switch-v1 is the switch's trigger (N5b): it prepares a slot from a package checked against its SHA-256, then
// asks for one host-only switch to it (SwitchRequester, which starts the watchdog when none is ready). The app is left
// running. U7a: its trigger says whether a person asked (explicit, the default) or the install window started it (window,
// held by the window and the person's hold at admission); with slot activation off it stages nothing and exits Off, so its
// caller (the host's or the app's install) keeps the legacy path.
internal static class ObserverMode
{
    internal const string Watchdog = "--update-watchdog-v1", Observer = "--update-observer-v1", Commit = "--update-commit-v1",
        Switch = "--update-switch-v1";

    // The trigger's exit when slot activation is off: nothing staged or asked; the caller installs the legacy way.
    internal const int Off = 3;

    // The trigger's exit when a window trigger is not eligible now (outside the install window, or the person's hold):
    // nothing staged or asked; the caller waits for the window rather than counting a failure. Admission still decides.
    internal const int NotNow = 4;

    internal static bool Requested(string[] args) => args is [Watchdog or Observer or Commit or Switch, ..];

    // The installation and profile, or null: exactly [mode, --profile, name] with a name the host accepts, from the
    // installation's root image only (beside Update.exe): never a slot's or legacy current's, whose processes a switch or
    // its recovery may end.
    internal static (string Root, string Profile)? Parse(string[] args, string imageFolder)
    {
        if (args is not [Watchdog or Observer, "--profile", var profile] || !ProfileFolders.IsValidProfile(profile)) { return null; }
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(imageFolder));
            return File.Exists(Path.Combine(folder, "Update.exe")) && SlotEntry.RootForPayload(folder) is null ? (folder, profile) : null;
        }
        // A folder that cannot be told (a link where none may be, an unreadable one) is no installation's.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }

    // The committer helper's arguments: [--update-commit-v1, --profile, name, --ask, encoded], from the root image only.
    internal static (string Root, string Profile, CommitHelper.Ask Ask)? ParseCommit(string[] args, string imageFolder) =>
        args is [Commit, "--profile", var profile, "--ask", var encoded] && Parse([Observer, "--profile", profile], imageFolder) is { } where
            && CommitHelper.Decode(encoded) is { } ask ? (where.Root, where.Profile, ask) : null;

    // The trigger's arguments: [--update-switch-v1, --profile, name, --package, full path, --version, release, --sha256, hex],
    // then optionally [--trigger, explicit or window] (explicit when absent), from the root image only.
    internal static (string Root, string Profile, string Package, string Version, PackageDigest Digest, string Trigger)? ParseSwitch(string[] args, string imageFolder) =>
        args is [Switch, "--profile", var profile, "--package", var package, "--version", var version, "--sha256", var hex, .. var rest]
            && TriggerOf(rest) is { } trigger
            && Path.IsPathFullyQualified(package) && UpdateVersions.Identity(version) is not null
            && hex.Length == 64 && hex.All(Uri.IsHexDigit)
            && Parse([Observer, "--profile", profile], imageFolder) is { } where
            ? (where.Root, where.Profile, package, version, new(PackageDigest.Sha256, hex), trigger) : null;

    static string? TriggerOf(string[] rest) => rest switch
    {
        [] => UpdateRequest.Explicit,
        ["--trigger", UpdateRequest.Explicit or UpdateRequest.Window] => rest[1],
        _ => null,
    };

    // The trigger: the slot staged, then the switch asked for; 0 once the pointer moved (the observer completes the switch
    // from there), 1 when either refused or failed, each said in the profile's log.
    internal static async Task<int> SwitchAsync(Func<bool> activated, Func<SlotPointer.Target> stage, Func<SlotPointer.Target, Task<string?>> request, Action<string> log,
        Func<string?>? eligible = null)
    {
        bool on;
        try { on = activated(); }
        catch (Exception e) when (Operational(e)) { on = false; }
        if (!on)
        {
            log("update switch: slot activation is off; nothing staged");
            return Off;
        }
        // Only the window and the hold are "not now"; any other answer goes on to admission, which refuses it.
        if (eligible?.Invoke() is { } notNow && notNow is "outside-install-window" or "updates-held")
        {
            log($"update switch: not now: {notNow}; nothing staged");
            return NotNow;
        }
        SlotPointer.Target next;
        try { next = stage(); }
        catch (Exception e) when (Operational(e))
        {
            log($"update switch: no slot prepared: {e.GetType().Name}: {e.Message}");
            return 1;
        }
        string? refused;
        try { refused = await request(next).ConfigureAwait(false); }
        catch (Exception e) when (Operational(e)) { refused = $"{e.GetType().Name}: {e.Message}"; }
        log(refused is null ? $"update switch: {next.Slot.Version} published" : $"update switch: {next.Slot.Version} not published: {refused}");
        return refused is null ? 0 : 1;
    }

    // The trigger is its own process: whatever a package or the request throws is said and is a failure, never an unlogged
    // crash (a manifest missing a member throws KeyNotFoundException, say).
    static bool Operational(Exception e) => e is not OutOfMemoryException;

    // The update's own processes on the root image, by pid and exact start: this observer, and the watchdog its readiness
    // names. Readiness that cannot be read names none (the process then counts as a root alias, and recovery waits).
    internal static Func<int, long, bool> ControlOf(UpdateObserver.Identity self, Func<UpdateObserver.Readiness?> readiness) => (pid, started) =>
    {
        if (pid == self.Pid && started == self.Started) { return true; }
        UpdateObserver.Readiness? ready;
        try { ready = readiness(); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
        return ready is { Watchdog: { } watchdog } && watchdog.Pid == pid && watchdog.Started == started;
    };

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is [Switch, ..])
        {
            if (ParseSwitch(args, AppContext.BaseDirectory) is not { } trigger) { Console.Error.WriteLine("update-mode-arguments-refused"); return 2; }
            return await SwitchAsync(
                () => SlotActivation.IsOn(trigger.Root),
                () => new SlotMigration(trigger.Root, CoordinatorHandoff.RuntimeTarget).Stage(trigger.Package, trigger.Version, trigger.Digest, TimeSpan.FromSeconds(5)),
                next => new SwitchRequester(trigger.Root, trigger.Profile, SwitchRequester.Launch).RequestAsync(next, trigger: trigger.Trigger),
                LauncherLog.For(Path.Combine(ProfileFolders.DefaultRoot, trigger.Profile)),
                () => AdmissionGates.Window(trigger.Trigger, SettingsOf(Path.Combine(ProfileFolders.DefaultRoot, trigger.Profile), trigger.Profile), TimeProvider.System));
        }
        if (args is [Commit, ..])
        {
            if (ParseCommit(args, AppContext.BaseDirectory) is not { } commit) { Console.Error.WriteLine("update-mode-arguments-refused"); return 2; }
            var commitLog = LauncherLog.For(Path.Combine(ProfileFolders.DefaultRoot, commit.Profile));
            UpdateObserver.Identity me;
            using (var self = Process.GetCurrentProcess()) { me = new(self.Id, self.StartTime.ToUniversalTime().Ticks); }
            string? refused;
            // Whatever the files did, it is said and the exit is a failure; the durable records are the observer's to reconcile.
            var release = commit.Ask.Next.Slot.Version;
            var commitProfile = Path.Combine(ProfileFolders.DefaultRoot, commit.Profile);
            // The release's gates again at publication (U5): its halt and its lockout; and no in-place install under way (U7e).
            try { refused = await new CommitHelper(commit.Root, InstallProcesses.ForThisMachine(commit.Root)).RunAsync(commit.Ask, me,
                gates: () => HaltOf(commitProfile, release) ?? AdmissionGates.Lockout(commit.Root, release)
                    ?? SwitchFence.InPlaceUnderWay(commit.Root)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                refused = $"{e.GetType().Name}: {e.Message}";
            }
            commitLog(refused is null ? $"update commit: generation {commit.Ask.Generation} published" : $"update commit: not published: {refused}");
            return refused is null ? 0 : 1;
        }
        if (Parse(args, AppContext.BaseDirectory) is not { } where) { Console.Error.WriteLine("update-mode-arguments-refused"); return 2; }
        var profileFolder = Path.Combine(ProfileFolders.DefaultRoot, where.Profile);
        var log = LauncherLog.For(profileFolder);
        if (args[0] == Watchdog)
        {
            var image = Environment.ProcessPath ?? throw new InvalidOperationException("Missing launcher image path.");
            return await WatchAsync(where.Root, log, CancellationToken.None,
                () => new Observed(ProcessLaunch.Start(ObserverStart(image, where.Profile)) ?? throw new InvalidOperationException("the update observer did not start")));
        }
        return await ObserveAsync(where.Root, profileFolder, where.Profile, log, CancellationToken.None);
    }

    // The watchdog: its own singleton (one watchdog per user root; a second leaves at once, 0), then it keeps the observer
    // running until cancelled (or the process ends). On a thread of its own, which takes the singleton and lets it go.
    internal static Task<int> WatchAsync(string root, Action<string> log, CancellationToken ct, Func<IObservedProcess> start)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                using var singleton = new UpdateObserver(root).TakeWatchdog(TimeSpan.FromSeconds(2));
                if (singleton is null) { log("update watchdog: another watchdog runs"); done.SetResult(0); return; }
                UpdateObserver.Identity self;
                using (var me = Process.GetCurrentProcess()) { self = new(me.Id, me.StartTime.ToUniversalTime().Ticks); }
                try { UpdateWatchdog.WatchAsync(new UpdateObserver(root), self, start, ct).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                done.SetResult(0);
            }
            catch (Exception e) { done.SetException(e); }
        }) { Name = "update watchdog" }.Start();
        return done.Task;
    }

    // The root observer: the singleton, then the loop until cancelled (or the process ends). 0 when another holds it. On a
    // thread of its own, which takes the singleton, waits on the loop and lets the singleton go: it is that thread's.
    internal static Task<int> ObserveAsync(string root, string profileFolder, string profile, Action<string> log, CancellationToken ct,
        Func<UpdateObserverLoop.Adapters>? adapters = null)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { done.SetResult(Observe(root, profileFolder, profile, log, ct, adapters)); }
            catch (Exception e) { done.SetException(e); }
        }) { Name = "update observer" }.Start();
        return done.Task;
    }

    static int Observe(string root, string profileFolder, string profile, Action<string> log, CancellationToken ct, Func<UpdateObserverLoop.Adapters>? adapters)
    {
        using var singleton = new UpdateObserver(root).Take(TimeSpan.FromSeconds(2));
        if (singleton is null) { log("update observer: another observer runs"); return 0; }
        var install = InstallProcesses.ForThisMachine(root);
        var hosts = new ObserverHosts(root, profileFolder, profile, install);
        // This observer and its watchdog run the root image too; recovery counts neither as a root alias.
        UpdateObserver.Identity self;
        using (var me = Process.GetCurrentProcess()) { self = new(me.Id, me.StartTime.ToUniversalTime().Ticks); }
        var recovery = new ObserverRecovery(root, profileFolder, profile, install, control: ControlOf(self, new UpdateObserver(root).Read))
        { Log = log, RollbackAnswers = ObserverRecovery.PipeAnswers(profileFolder, TimeSpan.FromSeconds(3)) };
        try
        {
            Loop(root, profileFolder, self, log)
                .RunAsync(adapters?.Invoke() ?? new(hosts.For, WriterIntent.Alive, recovery.Actions, install.LauncherPassesSwitch, WriterIntent.Alive), ct)
                .GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return 0;
    }

    // The observer's loop as this machine runs it.
    internal static UpdateObserverLoop Loop(string root, string profileFolder, UpdateObserver.Identity self, Action<string> log) =>
        new(root, profileFolder, TimeProvider.System, log) { Self = self, Halt = release => HaltOf(profileFolder, release),
            // No effect is fenced on the old host yet (effect fencing is its own slice), so it has nothing to restore
            // for an abort: acknowledged. Once fencing lands, this is the old host's own acknowledgment.
            AbortAcknowledged = _ => true,
            Trigger = (trigger, requester) => AdmissionGates.Window(trigger, SettingsOf(profileFolder, requester), TimeProvider.System) };

    // The halt gate on the policy as this machine's hosts last renewed it: the shared release-discovery file beside the
    // profiles (the host's own ReleaseDiscovery folder), read with no request.
    internal static string? HaltOf(string profileFolder, string release)
    {
        using var discovery = new AgentBridge.Host.Core.Updates.ReleaseDiscovery(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(profileFolder))!, "app"));
        return AdmissionGates.Halt(discovery.CachedHaltPolicy(), release);
    }

    // The profile's app settings (its install window and hold), where the app keeps them: the app folder beside the profiles.
    internal static string SettingsOf(string profileFolder, string profile) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(profileFolder))!, "app", $"{profile}-settings.json");

    // The observer, from this same image, for the watchdog to keep running.
    internal static ProcessStartInfo ObserverStart(string image, string profile)
    {
        var info = new ProcessStartInfo(image) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(image)! };
        foreach (var arg in new[] { Observer, "--profile", profile }) { info.ArgumentList.Add(arg); }
        return info;
    }

    sealed class Observed(Process process) : IObservedProcess
    {
        public UpdateObserver.Identity Identity { get; } = new(process.Id, process.StartTime.ToUniversalTime().Ticks);
        public Task WaitForExitAsync(CancellationToken cancel) => process.WaitForExitAsync(cancel);
        public void Dispose() => process.Dispose();
    }
}
