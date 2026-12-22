using System.Text.Json;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace AgentBridge.Host;

// The host's own updates, for the Home Assistant connector's Install and Check buttons (stage 6,
// docs/ha-connector.md). The host is published inside the app's Velopack package
// (docs/app-windows.md), so updating it is updating the app: the same feed and the same rule for
// pre-releases as the app's Settings use (VelopackUpdater in AgentBridge.App), read from the app's
// files beside the profiles. A copy Velopack did not install (a build folder) has no Installed,
// and the connector serves no buttons for it.
//
// Applying: Velopack's Update.exe waits for this process to exit, stops whatever else runs from
// the package (the app, whose update hook stops the host it manages), replaces the version, and
// starts the app again in the background for this host's profile, which starts this host. So
// handing the release over is followed by this host stopping, as serve does on Ctrl+C.
//
// U7c of #6367: an install goes through the host-only switch first: the installation's root launcher stages the
// downloaded package in a slot and asks for the switch (--update-switch-v1, a person's press, so explicit). Published,
// this host stays: the update observer restarts it into the new slot. With slot activation off (the trigger's exit 3) a
// host run from legacy current goes on to the in-place install (C5 still refuses it once slots are in use); one run from
// a slot refuses. Any other answer is a refusal.
sealed class VelopackHostUpdates(string dataRoot, string profile, Action stop, Action<string> log, IVelopackLocator? locator = null, ReleaseDiscovery? discovery = null,
    Func<CancellationToken, Task<string?>>? ready = null, Func<Task<IDisposable?>>? prepareStop = null, IFileDownloader? downloader = null,
    Func<string, string[], Task<int>>? runSwitch = null, string? image = null, TimeProvider? time = null) : IHostUpdates
{
    // For tests: what a download does, in place of Velopack's.
    internal Func<Found, Action<int>, CancellationToken, Task>? download;
    public const string Repository = "https://github.com/danswett/agent-bridge";
    readonly object gate = new();
    // Shared with the app and every other profile's host through the app's folder (#530).
    readonly ReleaseDiscovery discovery = discovery ?? new ReleaseDiscovery(Path.Combine(dataRoot, "app"), log: log);
    UpdateManager? manager;
    IUpdateSource? from;
    string? source;
    // The last host-only switch this host started: while it runs, even past its budget, no other install starts.
    Task<int>? switching;

    // A release as a check found it, carried in the UpdateRelease the check returned: the install
    // downloads and applies exactly that, from the manager (and so the feed) that found it, never a
    // same-numbered release another check found since.
    internal sealed class Found(UpdateManager manager, IUpdateSource source, UpdateInfo info)
    {
        public UpdateManager Manager { get; } = manager;
        public IUpdateSource Source { get; } = source;
        public UpdateInfo Info { get; } = info;
        public volatile bool Downloaded;
    }

    static Found Of(UpdateRelease release) =>
        release.Handle as Found ?? throw new InvalidOperationException($"{release.Version} was not found by a check here");

    string AppFolder => Path.Combine(dataRoot, "app");

    // The installed package decides the channel, and so the feed (releases.<channel>.json) a check
    // reads: x64's `win` or Arm64's `win-arm64` (build/app-channels.ps1). Nothing here names one,
    // so a copy is only ever offered its own architecture. A test hands in the package's place.
    IVelopackLocator Locator() => locator ?? (OperatingSystem.IsWindows() && RunsFromSlot(Environment.ProcessPath)
        ? SlotVelopackLocator.Create() : VelopackLocator.CreateDefaultForPlatform());

    // D3b: a host running from an immutable slot reports that slot's own version (SlotVelopackLocator); anywhere else,
    // as before, Velopack's own locator. Legacy current never counts, even in an installation whose root is named slots.
    internal static bool RunsFromSlot(string? image) => image is not null
        && Path.GetDirectoryName(Path.GetFullPath(image)) is { } folder
        && !string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "slots", StringComparison.OrdinalIgnoreCase);

    // The root launcher's answer when slot activation is off (ObserverMode.Off): nothing staged.
    internal const int SwitchOff = 3;

    // Its answer to a window trigger outside the install window or under the person's hold (ObserverMode.NotNow).
    internal const int SwitchNotNow = 4;

    internal sealed class SwitchNotNowException() : InvalidOperationException("the install window is closed or updates are held");

    // True once the switch published the release (this host stays; the observer restarts it); false when it may go on to
    // the in-place install (no root launcher here, or slot activation off on a host run from legacy current). Throws why
    // not otherwise. The package is the one downloaded into the installation's packages, named by its SHA-256 (the
    // feed's, or the file's when the feed gave none: the download checked it).
    // Unasked (HeadlessInstall, U7d): the window's trigger, and never in place: no root launcher, or activation off, is
    // false with nothing installed.
    internal static async Task<bool> SwitchedAsync(string? root, string? packages, VelopackAsset target, string profile, bool fromSlot,
        Func<string, string[], Task<int>> run, Action<string> log, bool unasked = false)
    {
        var launcher = root is { Length: > 0 } ? Path.Combine(root, "agent-bridge-hostw.exe") : null;
        if (launcher is null || !File.Exists(launcher))
        {
            return fromSlot && !unasked ? throw new InvalidOperationException("this host runs from an update slot, but its installation has no launcher to switch with") : false;
        }
        if (packages is not { Length: > 0 } || target.FileName is not { Length: > 0 } name || Path.GetFileName(name) != name)
        {
            throw new InvalidOperationException($"{target.Version} has no downloaded package to switch to");
        }
        var package = Path.Combine(packages, name);
        var sha = target.SHA256 is { Length: 64 } given && given.All(Uri.IsHexDigit) ? given.ToLowerInvariant() : await HashAsync(package);
        var code = await run(launcher, ["--update-switch-v1", "--profile", profile, "--package", package, "--version", target.Version.ToString(), "--sha256", sha, "--trigger", unasked ? "window" : "explicit"]);
        if (code == 0)
        {
            log($"updating to {target.Version}: the host-only switch published it; the update observer restarts this host into it");
            return true;
        }
        if (code == SwitchOff && unasked) { return false; }
        if (code == SwitchNotNow && unasked) { throw new SwitchNotNowException(); }
        if (code == SwitchOff && !fromSlot)
        {
            log($"updating to {target.Version}: slot activation is off, so it goes to the in-place install");
            return false;
        }
        throw new InvalidOperationException(code == SwitchOff
            ? "this host runs from an update slot but slot activation is off; install from the app"
            : $"the host-only switch to {target.Version} did not publish it (exit {code}); the launcher's log says why");
    }

    // HeadlessInstall's switch: a release a check here found and downloaded, asked for unasked. Null once published;
    // otherwise why nothing was installed (no root launcher, activation off, or not now). Throws on a refusal.
    public async Task<string?> SwitchUnaskedAsync(UpdateRelease release)
    {
        var found = Of(release);
        if (!found.Downloaded) { throw new InvalidOperationException($"{release.Version} has not been downloaded here"); }
        var located = Locator();
        if (located.RootAppDir is not { Length: > 0 } root || !File.Exists(Path.Combine(root, "agent-bridge-hostw.exe"))) { return "no-root-launcher"; }
        try
        {
            return await SwitchedAsync(root, located.PackagesDir, found.Info.TargetFullRelease, profile,
                RunsFromSlot(image ?? Environment.ProcessPath), runSwitch ?? RunSwitchAsync, log, unasked: true) ? null : "slot-activation-off";
        }
        catch (SwitchNotNowException) { return "outside-install-window-or-held"; }
    }

    static async Task<string> HashAsync(string package)
    {
        await using var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file)).ToLowerInvariant();
    }

    // The root launcher run once, no window, waited on to its end. Bounded() gives the install its 3-minute answer;
    // a launcher still running past it is never killed (it may be committing) and blocks any other install until it ends.
    static async Task<int> RunSwitchAsync(string launcher, string[] arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo(launcher) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(launcher)! };
        foreach (var a in arguments) { info.ArgumentList.Add(a); }
        using var process = AgentBridge.Host.Core.Processes.ProcessLaunch.Start(info) ?? throw new InvalidOperationException("the update launcher did not start");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    internal static async Task<int> Bounded(Task<int> run, TimeSpan budget, TimeProvider time)
    {
        try { return await run.WaitAsync(budget, time); }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("the host-only switch did not finish in 3 minutes; it is left to finish (it may be committing) and no other install starts until it has");
        }
    }

    // C5: a native install replaces root\current, so it is refused once slots are in use or the setting is on; the
    // app installs then (SlotLayout.RefusesNativeApply). Never keyed to the [slot-apply-v1] marker alone.
    void RefuseNativeApplyUnderSlots()
    {
        if (Locator().RootAppDir is { Length: > 0 } root && SlotLayout.RefusesNativeApply(root))
        {
            throw new InvalidOperationException("this installation updates through the app's slots; install from the app");
        }
    }

    // The app's feed.txt: a folder or URL holding releases.<channel>.json, for a test VM or a private
    // channel. Absent is GitHub; one that is there but cannot be read is an error, as in the app,
    // never GitHub: a press must not install from another channel than the one configured.
    string Feed()
    {
        var file = Path.Combine(AppFolder, "feed.txt");
        return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
    }

    // The app's "Include pre-releases" for this profile, read as the app reads it
    // (AppPreferences.Load: web defaults, so any case; on unless turned off, and the defaults when
    // the file cannot be read).
    internal bool Prereleases()
    {
        var file = Path.Combine(AppFolder, $"{profile}-settings.json");
        try
        {
            if (!File.Exists(file)) { return true; }
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { return true; }
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "prereleases", StringComparison.OrdinalIgnoreCase)) { return p.Value.ValueKind != JsonValueKind.False; }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    (UpdateManager Manager, IUpdateSource Source) Manager()
    {
        lock (gate)
        {
            var feed = Feed();
            var prereleases = Prereleases();
            var key = $"{feed}|{prereleases}";
            if (manager is not null && from is not null && source == key) { return (manager, from); }
            from = feed.Length == 0
                ? new DiscoveredGithubSource(Repository, prereleases, discovery, downloader, installed: () => Installed)
                : Uri.TryCreate(feed, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
                    ? new SimpleWebSource(feed)
                    : new SimpleFileSource(new DirectoryInfo(feed));
            source = key;
            // The platform's own locator rather than VelopackLocator.Current, which only
            // VelopackApp.Build().Run() sets: that is the app's entry point, and the host has none.
            return (manager = new UpdateManager(from, null, Locator()), from);
        }
    }

    // From the package alone, whatever the feed: a feed that cannot be read now is a check's
    // problem, not a reason to stop serving the buttons.
    public string? Installed
    {
        get
        {
            try
            {
                var m = new UpdateManager(new SimpleFileSource(new DirectoryInfo(AppFolder)), null, Locator());
                return m.IsInstalled ? m.CurrentVersion?.ToString() : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }
    }

    public string? ReleasesUrl
    {
        get
        {
            try { return Feed().Length == 0 ? $"{Repository}/releases" : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken) => CheckAsync(cancellationToken, pressed: false);

    public async Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken, bool pressed)
    {
        // Off the caller's thread before anything else: reading the feed and the preferences, and
        // whatever Velopack does before its first await, would otherwise run on the connector's
        // pass, where the heartbeat waits for it and no timeout reaches it.
        await Task.Yield();
        // Flows into this check alone: set inside this async method, it is undone when it returns.
        DiscoveredGithubSource.Pressed.Value = pressed;
        var (m, from) = Manager();
        var info = await m.CheckForUpdatesAsync().WaitAsync(cancellationToken);
        if (info is null) { return null; }
        var target = info.TargetFullRelease;
        return new UpdateRelease(target.Version.ToString(), target.NotesMarkdown, ReleasesUrl) { Handle = new Found(m, from, info) };
    }

    // One download at a time on this host (Home Assistant's Install and the unasked install, U7d, share it): Velopack takes
    // the packages folder alone, so a second at once would fail rather than wait.
    readonly SemaphoreSlim downloading = new(1, 1);

    public async Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken)
    {
        // Velopack's download deletes every other *.nupkg in its folder, an active slot's cached package among them
        // (Dec 18, 2026). Under slots it is never used: with the root launcher here the full package is fetched beside the
        // others, and nothing else is touched, for the switch to install; without one, refused as the install would be.
        var located = Locator();
        string? beside = null;
        if (located.RootAppDir is { Length: > 0 } at && SlotLayout.RefusesNativeApply(at))
        {
            if (!File.Exists(Path.Combine(at, "agent-bridge-hostw.exe")) || located.PackagesDir is not { Length: > 0 } packages) { RefuseNativeApplyUnderSlots(); return; }
            beside = packages;
        }
        var found = Of(release);
        await downloading.WaitAsync(cancellationToken);
        try
        {
            await (download ?? (beside is null
                ? (f, p, ct) => f.Manager.DownloadUpdatesAsync(f.Info, p, ct)
                : (f, p, ct) => DownloadBesideAsync(f, beside, p, ct)))(found, progress, cancellationToken);
        }
        finally { downloading.Release(); }
        found.Downloaded = true;
    }

    // The release's full package into packages\ under its own name, by way of a partial file that only a matching
    // SHA-256 (SHA-1 where the feed gives none) moves into place.
    static async Task DownloadBesideAsync(Found found, string packages, Action<int> progress, CancellationToken cancellationToken)
    {
        var target = found.Info.TargetFullRelease;
        var package = Path.Combine(packages, Path.GetFileName(target.FileName));
        var partial = package + ".partial";
        Directory.CreateDirectory(packages);
        try
        {
            await found.Source.DownloadReleaseEntry(Velopack.Logging.NullVelopackLogger.Instance, target, partial, progress, cancellationToken);
            await using (var file = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var (expected, actual) = target.SHA256 is { Length: > 0 } sha256
                    ? (sha256, Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, cancellationToken)))
                    : (target.SHA1, Convert.ToHexString(await System.Security.Cryptography.SHA1.HashDataAsync(file, cancellationToken)));
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"the {target.Version} package downloaded does not match its feed's digest");
                }
            }
            File.Move(partial, package, overwrite: true);
        }
        finally { File.Delete(partial); }
    }

    // The updater serve hands the connector: none on a read-only host, which may be driven from no
    // other device (an update would restart it, and every other profile's host in the package),
    // nor where nothing packages the host.
    internal static IHostUpdates? For(string? readOnlyReason, bool windows, Func<IHostUpdates> make) =>
        readOnlyReason is null && windows ? make() : null;

    // What the app is started with after the update: in the background, for this host's profile
    // (the app starts the host of the profile it opens, and defaults to "default").
    internal static string[] RestartArguments(string profile) => ["--background", "--profile", profile];

    internal static Action StopForUpdate(Action abandon, Action stop) => () => { abandon(); stop(); };

    // Whatever the update would end is safe to end, or why not (HostUpdateGate).
    public async Task ReadyAsync(CancellationToken cancellationToken)
    {
        if (ready is not null && await ready(cancellationToken) is { } why) { throw new InvalidOperationException(why); }
    }

    public void ApplyAndRestart(UpdateRelease release)
    {
        RefuseNativeApplyUnderSlots();
        if (prepareStop is not null) { throw new InvalidOperationException("this update must acquire the delivery stop fence asynchronously"); }
        var found = Of(release);
        if (!found.Downloaded) { throw new InvalidOperationException($"{release.Version} has not been downloaded here"); }
        found.Manager.WaitExitThenApplyUpdates(found.Info.TargetFullRelease, silent: true, restart: true, RestartArguments(profile));
        log($"updating to {release.Version}: Velopack applies it once this host has exited, and starts the app again, which starts the host");
        stop();
    }

    public async Task ApplyAndRestartAsync(UpdateRelease release)
    {
        var located = Locator();
        // Nothing to switch with: C5 answers first, as before the switch existed.
        if (located.RootAppDir is not { Length: > 0 } at || !File.Exists(Path.Combine(at, "agent-bridge-hostw.exe"))) { RefuseNativeApplyUnderSlots(); }
        var found = Of(release);
        if (!found.Downloaded) { throw new InvalidOperationException($"{release.Version} has not been downloaded here"); }
        if (switching is { IsCompleted: false })
        {
            throw new InvalidOperationException("an earlier host-only switch is still running; it may yet publish, so no other install starts until it ends");
        }
        if (await SwitchedAsync(located.RootAppDir, located.PackagesDir, found.Info.TargetFullRelease, profile,
            RunsFromSlot(image ?? Environment.ProcessPath), (launcher, arguments) =>
            {
                var run = (runSwitch ?? RunSwitchAsync)(launcher, arguments);
                switching = run;
                return Bounded(run, TimeSpan.FromMinutes(3), time ?? TimeProvider.System);
            }, log))
        {
            return;
        }
        RefuseNativeApplyUnderSlots();
        var prepared = prepareStop is not null ? await prepareStop() : null;
        if (prepareStop is not null && prepared is null)
        {
            throw new InvalidOperationException("a delivery or typing is still in progress; the update was not started");
        }
        try { found.Manager.WaitExitThenApplyUpdates(found.Info.TargetFullRelease, silent: true, restart: true, RestartArguments(profile)); }
        catch
        {
            prepared?.Dispose();
            throw;
        }
        log($"updating to {release.Version}: Velopack applies it once this host has exited, and starts the app again, which starts the host");
        stop();
    }
}

// Before the host hands an update to Velopack from Home Assistant's Install (#238). Velopack ends
// every process in the package. Another profile's host cannot be asked from here: its pipe takes
// management only from the app, so one running from the package remains a refusal. This host's
// verified allowance probes do not gate readiness; unverified owners retain the live hold.
static class HostUpdateGate
{
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(11);

    public static bool OwnsProbes(string dataRoot, string profileFolder, Action<string> log)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return InstallationProbeOwnership.Profile(dataRoot, AppContext.BaseDirectory, process.Id, process.StartTime, log) is { } owner
            && InstallationProbeOwnership.MatchesProfile(owner, profileFolder);
    }

    public static async Task<string?> ReadyAsync(Func<string?> otherHosts, Func<TimeSpan, CancellationToken, Task<bool>>? settle, CancellationToken cancellationToken, bool ownsProbes = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Others(otherHosts) is { } before) { return before; }
        if (!ownsProbes && settle is not null && !await settle(Wait, cancellationToken))
        {
            return $"Codex's app-server, started to read its allowance, was still finishing after {Wait.TotalMinutes:0} minutes; try again later";
        }
        return Others(otherHosts);
    }

    static string? Others(Func<string?> otherHosts) => otherHosts() is { } others
        ? $"{others}, which cannot be stopped from here; install from the {Product.App} on this machine"
        : null;

    // Another profile's host running from this installation, or one that cannot be looked at
    // (not knowing is not permission), as the app's PackageProcesses sees them.
    public static string? OtherHosts() => OtherHosts(AppContext.BaseDirectory, Environment.ProcessId, NativeHostProcesses.Running());

    internal static string? OtherHosts(string appFolder, int ownPid, IEnumerable<NativeHostProcesses.Observed> running)
    {
        foreach (var p in NativeHostProcesses.Serving(appFolder, running))
        {
            if (p.Pid == ownPid) { continue; }
            return p.Image is null ? $"agent-bridge-host (pid {p.Pid}) runs and cannot be looked at"
                : $"another profile's host (pid {p.Pid}) runs from this installation";
        }
        // Only the app waits for keepers to exit after their hosts' update stop (HostManager.KeepersEndedAsync); this install would not.
        foreach (var p in NativeHostProcesses.Keepers(appFolder, running))
        {
            return $"a headless session's keeper (pid {p.Pid}) runs from this installation";
        }
        return null;
    }
}
