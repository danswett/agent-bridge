using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// Update.exe ends every process in the installation. Identify profiles from running processes,
// never from leftover locks or launcher records; a profile's launcher and host are one profile.
public static partial class PackageProcesses
{
    internal sealed record Observed(int Pid, string Name, string? Image, string? CommandLine)
    {
        public DateTimeOffset? StartedAt { get; init; }
    }

    // A host of this installation proved over its own profile's user-checked pipe, by its process
    // generation: this profile's, or another profile's signed in to the same account (#6497).
    public readonly record struct Participant(DateTimeOffset Started, string Profile);

    // appsJoin: the caller asks a joined profile's app to quit before the hand-over (#7004), so it no longer refuses.
    public static string? Others(string profile, int? ownHost, IReadOnlyDictionary<int, Participant>? proven = null, bool appsJoin = false) =>
        Others(AppContext.BaseDirectory, profile, Environment.ProcessId, ownHost, Running(), proven, appsJoin);

    internal static string? Others(string appFolder, string profile, int ownApp, int? ownHost, IEnumerable<Observed> running,
        IReadOnlyDictionary<int, Participant>? proven = null, bool appsJoin = false)
    {
        proven ??= new Dictionary<int, Participant>();
        var joined = proven.Values.Select(p => p.Profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        // The installation's stable entries beside Update.exe (#6636, D2) run outside the payload too.
        var stable = StableImages(appFolder);
        foreach (var p in running)
        {
            // Only our still-running app has a PID that cannot have been recycled.
            if (p.Pid == ownApp) { continue; }
            var kind = p.Name switch { "AgentBridge" => "app", "agent-bridge-host" => "host", "agent-bridge-hostw" => "launcher", _ => null };
            if (kind is null) { continue; }
            if (p.Image is not null && !p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && !stable.Contains(Path.GetFullPath(p.Image), StringComparer.OrdinalIgnoreCase)) { continue; }
            // A CLI run (send, inbox, fleet, status, mcp, ...) is a client of a host, not a profile's serving host.
            if (kind == "host" && NativeHostProcesses.IsClient(p.Image, p.StartedAt, p.CommandLine)) { continue; }
            // A keeper goes with its host: the host's update stop ends it, and the install waits for it (HostManager.KeepersEndedAsync).
            if (kind == "host" && NativeHostProcesses.IsKeeper(p.Image, p.StartedAt, p.CommandLine)) { continue; }
            // Its pipe, not whether this process may look at it, says whose host it is: the update
            // holds and then restores it as one of the installation's transaction.
            if (kind == "host" && p.StartedAt is { } at && proven.TryGetValue(p.Pid, out var by) && by.Started == at) { continue; }
            var other = Profile(p.CommandLine, kind, out var demo);
            // ownHost is a cached PID, not identity. Only fresh, readable process identity can
            // establish our profile; demo apps have independent instances even with its name.
            if (p.StartedAt is not null && p.Image is not null && !demo && string.Equals(other, profile, StringComparison.OrdinalIgnoreCase)) { continue; }
            // A proved participant's launcher goes with its host; its app, only when it will be asked to quit.
            if (p.StartedAt is not null && p.Image is not null && (kind == "launcher" || appsJoin && kind == "app" && !demo) && other is not null && joined.Contains(other)) { continue; }
            if (demo) { kind = "demo app"; }
            var who = other is null ? "unknown" : $"'{other}'";
            return $"bridge profile {who} {kind} (pid {p.Pid}) "
                + (p.Image is null || p.StartedAt is null ? "runs and cannot be looked at" : "runs from this installation");
        }
        return null;
    }

    // #7990: what keeps the startup files from being updated, or null: a host of this installation that holds a profile's
    // state (by its verb, as the updater tells, #7994), or a launcher, which supervises one. One that cannot be looked at
    // counts (not knowing is not permission); CLI clients and apps do not.
    public static string? StateHolder(string root) => StateHolder(root, Running());

    internal static string? StateHolder(string root, IEnumerable<Observed> running)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        foreach (var p in running)
        {
            var kind = p.Name switch { "agent-bridge-host" => "host", "agent-bridge-hostw" => "launcher", _ => null };
            if (kind is null || p.Image is not null && !p.Image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (kind == "host" && NativeHostProcesses.IsClient(p.Image, p.StartedAt, p.CommandLine)) { continue; }
            return $"a bridge {kind} (pid {p.Pid}) " + (p.Image is null || p.StartedAt is null ? "runs and cannot be looked at" : "runs from this installation");
        }
        return null;
    }

    // CLI runs of this installation other than mcp children (which live as long as their session): a
    // bounded wait for them to end lets a send or inbox read finish; Update.exe ends any that remain before Update.exe ends the package.
    public static async Task ClientsEndedAsync(TimeSpan most, CancellationToken ct = default)
    {
        var until = DateTimeOffset.UtcNow + most;
        while (Clients(AppContext.BaseDirectory, Environment.ProcessId, NativeHostProcesses.Running()).Any() && DateTimeOffset.UtcNow < until)
        { await Task.Delay(TimeSpan.FromMilliseconds(250), ct); }
    }

    internal static IEnumerable<int> Clients(string appFolder, int ownPid, IEnumerable<NativeHostProcesses.Observed> running)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        return running.Where(p => p.Pid != ownPid && p.Image is not null && p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && NativeHostProcesses.IsClient(p.Image, p.StartedAt, p.CommandLine) && NativeHostProcesses.Verb(p.CommandLine) != "mcp")
            .Select(p => p.Pid);
    }

    // #7004: the profiles of this installation's other running apps, by their own command line;
    // null for one that cannot be looked at or is a demo, which no update may ask to quit.
    public static IReadOnlyList<string?> Apps(string appFolder, int ownApp) => Apps(appFolder, ownApp, Running(), Launcher(ownApp));

    // The process that started app, as its ancestry proves it: a parent started no later than its child (ProcessChain).
    static (int Pid, DateTimeOffset Started)? Launcher(int app) =>
        ProcessChain.Of(app) is [_, { StartedAt: { } at } parent, ..] ? (parent.Id, at) : null;

    internal static IReadOnlyList<string?> Apps(string appFolder, int ownApp, IEnumerable<Observed> running, (int Pid, DateTimeOffset Started)? launcher = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        // An app started from the installation's stable root entry (#6636, D2) is one of them too.
        var stable = StableImages(appFolder);
        var apps = new List<string?>();
        foreach (var p in running)
        {
            if (p.Pid == ownApp || p.Name != "AgentBridge") { continue; }
            if (p.Image is not null && !p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && !stable.Contains(Path.GetFullPath(p.Image), StringComparer.OrdinalIgnoreCase)) { continue; }
            // #10773: the root entry that started this app waits on it (StableEntryMode) and ends with it; it is this
            // app's launcher, not another app. Only that generation of that pid, and only from the stable root.
            if (launcher is { } l && p.Pid == l.Pid && p.StartedAt == l.Started && p.Image is not null
                && stable.Contains(Path.GetFullPath(p.Image), StringComparer.OrdinalIgnoreCase)) { continue; }
            var profile = Profile(p.CommandLine, "app", out var demo);
            apps.Add(p.Image is null || p.StartedAt is null || demo ? null : profile);
        }
        return apps;
    }

    static string[] StableImages(string appFolder)
    {
        string? installation;
        // A root that cannot be confirmed safe has no stable entries to count; its payload still does.
        try { installation = SlotEntry.RootForPayload(appFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return []; }
        return installation is null ? [] : [Path.Combine(installation, "AgentBridge.exe"), Path.Combine(installation, "agent-bridge-hostw.exe")];
    }

    internal static string? Profile(string? commandLine, string kind, out bool demo)
    {
        demo = false;
        if (NativeHostProcesses.PlainArguments(commandLine) is not { } args) { return null; }
        demo = kind == "app" && args.Any(a => a is "--demo" or "--self-test" or "--self-test-history-scroll" or "--self-test-live-list");
        if (kind != "app" && args.FirstOrDefault() != "serve") { return null; }
        var options = args.Select((a, i) => (a, i)).Where(x => x.a.StartsWith("--profile", StringComparison.Ordinal)).ToArray();
        if (options.Length == 0) { return "default"; }
        if (options is not [{ a: "--profile", i: var at }] || at + 1 >= args.Length || !ProfileFolders.IsValidProfile(args[at + 1])) { return null; }
        return args[at + 1];
    }

    static IEnumerable<Observed> Running()
    {
        foreach (var name in new[] { "AgentBridge", "agent-bridge-host", "agent-bridge-hostw" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (Observe(p, name) is { } seen) { yield return seen; }
                }
            }
        }
    }

    // One process as the update sees it, read with query-limited access only (#9013); null once it has gone.
    internal static Observed? Observe(Process p, string name) =>
        SystemProcessInspector.Identify(p) is { } seen ? new(p.Id, name, seen.Image, seen.CommandLine) { StartedAt = seen.StartedAt } : null;

    // Only the detector's bounded, path-free identity report may bypass the generic UI wording.
    internal static string? RefusalDetail(string why) => Refusal().IsMatch(why) ? why : null;

    [GeneratedRegex(@"\Abridge profile (?:'[A-Za-z0-9_.-]{1,64}'|unknown) (?:app|demo app|host|launcher) \(pid [1-9][0-9]{0,9}\) runs (?:from this installation|and cannot be looked at)\z")]
    private static partial Regex Refusal();
}
