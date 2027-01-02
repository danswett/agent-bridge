using System.Text.Json;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace AgentBridge.Host;

// The host's release check, for the session watch's update notice (R5, UpdateChecks). The host is
// published inside the app's Velopack package (docs/app-windows.md), so its release is the app's:
// the same feed and the same rule for pre-releases as the app's Settings use (VelopackUpdater in
// AgentBridge.App), read from the app's files beside the profiles. A copy Velopack did not install
// (a build folder) has no Installed.
//
// It installs nothing (#8411): this also served Home Assistant's Install button, which is
// removed, and the app installs every update. Download and apply get one answer.
sealed class VelopackHostUpdates(string dataRoot, string profile, Action<string> log, IVelopackLocator? locator = null, ReleaseDiscovery? discovery = null,
    IFileDownloader? downloader = null) : IHostUpdates
{
    public const string InstallsNothing = $"this host installs no update itself; the {Product.App} installs it";
    public const string Repository = "https://github.com/danswett/agent-bridge";
    readonly object gate = new();
    // Shared with the app and every other profile's host through the app's folder (#530).
    readonly ReleaseDiscovery discovery = discovery ?? new ReleaseDiscovery(Path.Combine(dataRoot, "app"), log: log);
    UpdateManager? manager;
    string? source;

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

    // The app's feed.txt: a folder or URL holding releases.<channel>.json, for a test VM or a private
    // channel. Absent is GitHub; one that is there but cannot be read is an error, as in the app,
    // never GitHub: a check must not report another channel's release than the one configured.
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
    // problem, not the version's.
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
        // whatever Velopack does before its first await, would otherwise run on the caller's pass,
        // where no timeout reaches it.
        await Task.Yield();
        // Flows into this check alone: set inside this async method, it is undone when it returns.
        DiscoveredGithubSource.Pressed.Value = pressed;
        var m = Manager();
        var info = await m.CheckForUpdatesAsync().WaitAsync(cancellationToken);
        if (info is null) { return null; }
        var target = info.TargetFullRelease;
        return new UpdateRelease(target.Version.ToString(), target.NotesMarkdown, ReleasesUrl);
    }

    public Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException(InstallsNothing));

    public void ApplyAndRestart(UpdateRelease release) => throw new InvalidOperationException(InstallsNothing);

    public Task ApplyAndRestartAsync(UpdateRelease release) => Task.FromException(new InvalidOperationException(InstallsNothing));

    // The updater serve checks with: none on a read-only host, which acts on nothing from another
    // device, nor where nothing packages the host.
    internal static IHostUpdates? For(string? readOnlyReason, bool windows, Func<IHostUpdates> make) =>
        readOnlyReason is null && windows ? make() : null;
}

// What else runs from this installation, which an update or a restart asked for from another device must not cut off
// (ManageService's OtherProfileHosts). Velopack ends every process in the package, and another profile's host cannot
// be asked from here: its pipe takes management only from the app. This also gated the host's own install for Home
// Assistant's Install button (#238), which is removed (#8411) with that wait for usage probes.
static class HostUpdateGate
{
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
        // Only the app waits for keepers to exit after their hosts' update stop (HostManager.KeepersEndedAsync); nothing here would.
        foreach (var p in NativeHostProcesses.Keepers(appFolder, running))
        {
            return $"a headless session's keeper (pid {p.Pid}) runs from this installation";
        }
        return null;
    }
}
