using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Local.Supervisor;

// The app<->supervisor contract (docs/protocol/v1-supervisor.md, #8401): one supervisor per user and installation
// root, reached over the same local frames as the host's pipe (local-pipe.md). Names, the status the supervisor
// reports, and who may ask it what. Nothing here starts or serves anything.
public static class SupervisorContract
{
    public const int Version = 1;

    // Anyone of the user's may read.
    public const string Status = "status";
    public const string Watch = "watch";
    // The event a watch receives, carrying a whole status each time it changes.
    public const string Changed = "supervisor.changed";

    // Control: the installed app, or this root's host relaying a press it has gated (SupervisorCallers).
    public const string WhenSet = "when.set";
    public const string InstallNow = "install.now";
    public const string CheckNow = "check.now";
    public const string HostStop = "host.stop";
    public const string HostStart = "host.start";
    public const string HostRestart = "host.restart";
    public const string AppHere = "app.here";

    public static readonly IReadOnlySet<string> ReadOps = new HashSet<string>(StringComparer.Ordinal) { Status, Watch };
    public static readonly IReadOnlySet<string> ControlOps = new HashSet<string>(StringComparer.Ordinal)
        { WhenSet, InstallNow, CheckNow, HostStop, HostStart, HostRestart, AppHere };

    // The supervisor's pipe for this user and root; a socket in the root off Windows. Never a host's name.
    public static LocalEndpoint Endpoint(string root, string? userSid = null)
    {
        var folder = Folder(root);
        var hash = Hash(userSid, folder);
        return OperatingSystem.IsWindows()
            ? new(folder, $"AgentBridge.Supervisor.{hash}")
            : new(folder, Path.Combine(folder, $"supervisor-{hash}.sock"));
    }

    // Held by the running supervisor: a second one started for the same user and root finds it held and exits.
    // In the session namespace, so another person's session on the machine has their own.
    public static string MutexName(string root, string? userSid = null) =>
        $@"Local\AgentBridge.Supervisor.{User(userSid)}.{Hash(userSid, Folder(root))}";

    // The supervisor runs as the root's stable launcher (#8401 S3).
    public const string Launcher = "agent-bridge-hostw.exe";

    // Who a host running from payload (root\current or root\slots\<name>) takes for its supervisor: the root's stable
    // launcher, and only while the root's update-owner.json names the supervisor; otherwise no one.
    public static string? Image(string payload) =>
        SlotLayout.Root(payload) is { } root && Updates.UpdateOwner.Supervisor(root) ? Path.Combine(root, Launcher) : null;

    // The status the supervisor sent, or null when it is not one: no "v" of 1 or more, or a member of a known name
    // with the wrong shape. Members it does not know are ignored, and so is a host that names no profile; a phase or
    // a state it does not know reads as Unknown, so a later supervisor's words never break an earlier app.
    public static SupervisorStatus? ReadStatus(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number
            || !v.TryGetInt32(out var version) || version < Version) { return null; }
        try
        {
            var status = json.Deserialize<SupervisorStatus>(ProtocolJson.Options);
            return status is null ? null : status with { Hosts = [.. (status.Hosts ?? []).Where(h => h is { Profile.Length: > 0 })] };
        }
        // A malformed time throws FormatException from the protocol's date converter (#8752 review).
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or NotSupportedException) { return null; }
    }

    static string Folder(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    static string User(string? userSid) =>
        userSid ?? (OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User?.Value : null) ?? Environment.UserName;

    // As the host's pipe name (LocalEndpoint): keeps names apart, and is not a secret.
    static string Hash(string? userSid, string folder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"supervisor|{User(userSid)}|{folder.ToLowerInvariant()}")), 0, 8).ToLowerInvariant();
}

[UnknownAs(Unknown)]
public enum SupervisorPhase { Unknown, UpToDate, Downloading, Preparing, Ready, Switching, Updated, CouldNotSwitch }

[UnknownAs(Unknown)]
public enum SupervisorHostState { Unknown, Running, Starting, Stopped, NotRunning, Crashed }

// One snapshot of the installation as the supervisor sees it. Every field but v may be absent; what S2 fills is
// hosts, phase and when, and the update fields come with the loop (#8401 S5).
public sealed record SupervisorStatus
{
    [JsonPropertyName("v")] public int V { get; init; } = SupervisorContract.Version;
    public string? Current { get; init; }
    public string? Previous { get; init; }
    public string? Pending { get; init; }
    public string? Hold { get; init; }
    public SupervisorPhase Phase { get; init; }
    // Downloading's progress, 0 to 100.
    public int? Percent { get; init; }
    // Names the thing (#8408); never "unexpected error".
    public string? Reason { get; init; }
    public DateTimeOffset? NextAt { get; init; }
    // "now", or "window HH:MM-HH:MM" (#8409).
    public string? When { get; init; }
    public IReadOnlyList<SupervisorHost> Hosts { get; init; } = [];
    public SupervisorAppDue? AppDue { get; init; }
}

public sealed record SupervisorHost(string Profile, SupervisorHostState State)
{
    public int? Pid { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? Version { get; init; }
    // Who stopped it ("app", "remote", "update"), while it stays stopped.
    public string? StoppedBy { get; init; }
}

// A newer app folder than the app said it runs (app.here): the app restarts into it (#8404 C).
public sealed record SupervisorAppDue(string Version, string Folder);

// Who may ask the supervisor what (#8405). The pipe itself admits only the user's own processes at the
// supervisor's elevation (LocalServer, PeerPolicy); this is the rule on top, per operation.
public static class SupervisorCallers
{
    static readonly string[] Images = ["AgentBridge.exe", "agent-bridge-host.exe", "AgentBridge", "agent-bridge-host"];

    // Null when the peer may; otherwise why not, said for a person. Reads are for any of the user's processes, its
    // agents too. Control is for the app or the host of this root's named folders (InstallStateFile.NamedFolders),
    // and never from inside an agent session or a tree that could not be traced in full (AgentAncestry.Inside).
    public static string? Refusal(string op, PipePeer peer, string root, IReadOnlyList<string> namedFolders, Func<IReadOnlyList<KnownProcess>> agents)
    {
        if (SupervisorContract.ReadOps.Contains(op)) { return null; }
        if (!SupervisorContract.ControlOps.Contains(op)) { return $"the supervisor does not know '{op}'"; }
        if (AgentAncestry.Inside(null, peer.Ancestry, agents) is { } inside) { return $"{op} is refused: this is running {inside}"; }
        var image = peer.Chain.Count > 0 ? peer.Chain[0].Image : null;
        var folder = image is null ? null : Path.GetDirectoryName(Path.GetFullPath(image));
        var installed = folder is not null && Images.Contains(Path.GetFileName(image), StringComparer.OrdinalIgnoreCase)
            && (Same(folder, root) || namedFolders.Any(f => Same(folder, f)));
        return installed ? null : $"{op} is for only the {DesignBrand.Name} app or host installed in {root}";
    }

    static bool Same(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
