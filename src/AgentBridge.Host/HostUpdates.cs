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
sealed class VelopackHostUpdates(string dataRoot, string profile, Action stop, Action<string> log, IVelopackLocator? locator = null, ReleaseDiscovery? discovery = null,
    Func<CancellationToken, Task<string?>>? ready = null, Func<Task<IDisposable?>>? prepareStop = null, IFileDownloader? downloader = null) : IHostUpdates
{
    public const string Repository = "https://github.com/danswett/agent-bridge";
    readonly object gate = new();
    // Shared with the app and every other profile's host through the app's folder (#530).
    readonly ReleaseDiscovery discovery = discovery ?? new ReleaseDiscovery(Path.Combine(dataRoot, "app"), log: log);
    UpdateManager? manager;
    string? source;

    // A release as a check found it, carried in the UpdateRelease the check returned: the install
    // downloads and applies exactly that, from the manager (and so the feed) that found it, never a
    // same-numbered release another check found since.
    sealed class Found(UpdateManager manager, UpdateInfo info)
    {
        public UpdateManager Manager { get; } = manager;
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

    UpdateManager Manager()
    {
        lock (gate)
        {
            var feed = Feed();
            var prereleases = Prereleases();
            var key = $"{feed}|{prereleases}";
            if (manager is not null && source == key) { return manager; }
            IUpdateSource from = feed.Length == 0
                ? new DiscoveredGithubSource(Repository, prereleases, discovery, downloader, installed: () => Installed)
                : Uri.TryCreate(feed, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
                    ? new SimpleWebSource(feed)
                    : new SimpleFileSource(new DirectoryInfo(feed));
            source = key;
            // The platform's own locator rather than VelopackLocator.Current, which only
            // VelopackApp.Build().Run() sets: that is the app's entry point, and the host has none.
            return manager = new UpdateManager(from, null, Locator());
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
        var m = Manager();
        var info = await m.CheckForUpdatesAsync().WaitAsync(cancellationToken);
        if (info is null) { return null; }
        var target = info.TargetFullRelease;
        return new UpdateRelease(target.Version.ToString(), target.NotesMarkdown, ReleasesUrl) { Handle = new Found(m, info) };
    }

    public async Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken)
    {
        // Refused before the download, not only at the install it is for: Velopack's download deletes every other *.nupkg
        // in its folder, an active slot's cached package among them (Dec 18, 2026), and under slots the app does the installing.
        RefuseNativeApplyUnderSlots();
        var found = Of(release);
        await found.Manager.DownloadUpdatesAsync(found.Info, progress, cancellationToken);
        found.Downloaded = true;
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
        RefuseNativeApplyUnderSlots();
        var found = Of(release);
        if (!found.Downloaded) { throw new InvalidOperationException($"{release.Version} has not been downloaded here"); }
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

    // Another profile's host, or a keeper, running anywhere under this installation's root (Velopack's apply ends every
    // process under it, #10505), or one that cannot be looked at (not knowing is not permission), as the app's PackageProcesses sees them.
    public static string? OtherHosts() => OtherHostsUnderRoot(AppContext.BaseDirectory, Environment.ProcessId, NativeHostProcesses.Running(), InstallRoot.For);

    internal static string? OtherHostsUnderRoot(string payload, int ownPid, IEnumerable<NativeHostProcesses.Observed> running, Func<string, string?> rootOf)
    {
        string scope;
        try { scope = rootOf(payload) ?? payload; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"the installation folder cannot be looked at ({e.Message})"; }
        return OtherHosts(scope, ownPid, running);
    }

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
