using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// The host's config.json from the command line, at the machine (docs/host-config.md). This is
// how a workspace is approved for launching until the app has a screen for it: a person at the
// machine runs it, and nothing another device sends can change this file.
//
//   agent-bridge-host workspace list
//   agent-bridge-host workspace add <folder> [--label <label>] [--isolate]
//   agent-bridge-host workspace remove <label or folder>
//   agent-bridge-host config show
//   agent-bridge-host config set <key> <value>     e.g. launch.defaultAgent copilot
//   agent-bridge-host config unset <key>
//
// A <value> is read as JSON when it is JSON (true, 12, ["a","b"]), and as text otherwise.
// Every change is checked by reading the whole file back as serve would; one that would leave
// it with a problem is not written. The file is replaced in one step, so serve never reads half
// of it. serve reads it when it starts: restart it to apply a change.
public static class ConfigCommands
{
    internal static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Settable keys, by dotted path. Anything else is refused, so a typo is never written.
    static readonly string[] Keys =
    [
        "permissions.remoteApproval", "permissions.trustedPeers", "permissions.remoteManage", "permissions.escapedApproval", "permissions.escapedApprovalDevices", "permissions.phoneSignIn", "push.enabled", "delivery.readOnly",
        "sessions.restoreOnStart", "fleet.share", "fleet.machineRole", "load.enabled",
        "agents.fleetRoleLaunch", "agents.headless.copilot", "agents.headless.claude", "agents.headless.forms", "agents.headless.cancelStuckTurns", "agents.roster.shareMetadata", "agents.chiefWake",
        "launch.enabled", "launch.hiddenConsole", "launch.defaultWorkspace", "launch.defaultAgent", "launch.permissions",
        "launch.worktrees.root", "launch.worktrees.limit", "launch.worktrees.idleHours",
        "launch.profiles", "launch.defaultProfile", "launch.resumeCount", "launch.resumableKeep", "launch.resumableMinAgeDays", "launch.remoteFolderTrust", "launch.remoteFolderTrustDevices",
        "launch.queue.maxQueued", "launch.queue.waitSeconds",
        "usage.publish", "usage.intervalSeconds", "usage.idleIntervalSeconds", "usage.copilotAccounts",
        "devBox.keepAwake", "devBox.intervalMinutes", "mcp.shim",
        "agentMessaging.remote", "agentMessaging.scope", "agentMessaging.allowAllTargets", "agentMessaging.allowAllTargetSessions", "agentMessaging.allowAllLaunchedTargets", "agentMessaging.laneDelivery", "agentMessaging.claudeBusyQueue", "agentMessaging.copilotBusyQueue", "security.roster", "messageDelivery.mailbox", "messageDelivery.ttlMinutes",
    ];

    static readonly string[] AgentKeys = ["path", "model", "effort", "context", "models", "efforts", "contexts", "extraArgs", "account"];

    // Whether these arguments would change the file, rather than only show it.
    public static bool Writes(IReadOnlyList<string> args) =>
        (args.ElementAtOrDefault(0), args.ElementAtOrDefault(1)) is ("workspace", "add" or "remove") or ("config", "set" or "unset");

    public static int Run(IReadOnlyList<string> args, string folder, TextWriter output, TextWriter error, Func<string, bool>? isSystemDirectory = null)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try
        {
            return (args.ElementAtOrDefault(0), args.ElementAtOrDefault(1)) switch
            {
                ("workspace", "list") => List(path, output),
                ("workspace", "add") when args.Count > 2 => Add(path, args[2], Option(args, "--label"), args.Contains("--isolate"), isSystemDirectory ?? Folders.IsSystemDirectory, output, error),
                ("workspace", "remove") when args.Count > 2 => Remove(path, args[2], output, error),
                ("config", "show") => Show(path, output),
                ("config", "set") when args.Count > 3 => Set(path, args[2], args[3], output, error),
                ("config", "unset") when args.Count > 2 => Set(path, args[2], null, output, error),
                _ => Usage(error),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            error.WriteLine($"{path}: {e.Message}");
            return 1;
        }
    }

    internal static int SetAuditedHaConnection(string folder, bool enabled, TextWriter output, TextWriter error)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try { return Set(path, "homeAssistant.enabled", enabled ? "true" : "false", output, error, connectionControl: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            error.WriteLine($"{path}: {e.Message}");
            return 1;
        }
    }

    static int Usage(TextWriter error)
    {
        error.WriteLine("usage: agent-bridge-host workspace list | workspace add <folder> [--label <label>] [--isolate] | workspace remove <label or folder>");
        error.WriteLine("       agent-bridge-host config show | config set <key> <value> | config unset <key>   [--profile <name>]");
        return 2;
    }

    static string? Option(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++) { if (args[i] == name) { return args[i + 1]; } }
        return null;
    }

    static int List(string path, TextWriter output)
    {
        var (settings, problem) = HostSettings.Load(Path.GetDirectoryName(path)!);
        if (problem is not null) { output.WriteLine(problem); }
        foreach (var p in settings.LaunchProblems) { output.WriteLine(p); }
        if (settings.Launch.Workspaces.Count == 0)
        {
            output.WriteLine("No workspace is approved for launching. Approve one with: agent-bridge-host workspace add <folder>");
            return 0;
        }
        foreach (var w in settings.Launch.Workspaces)
        {
            var state = Folders.Physical(w.Path) is null ? "  (missing: not offered)" : "";
            output.WriteLine($"{w.Label}\t{w.Path}{(w.Isolate ? "\tisolated (a git worktree per session)" : "")}{state}");
        }
        if (!settings.Launch.Enabled) { output.WriteLine("Launching is turned off (launch.enabled)."); }
        return 0;
    }

    static int Show(string path, TextWriter output)
    {
        output.WriteLine(path);
        output.WriteLine(File.Exists(path) ? File.ReadAllText(path) : "(no file: every setting is its default, and no workspace is approved)");
        var (settings, problem) = HostSettings.Load(Path.GetDirectoryName(path)!);
        if (problem is not null) { output.WriteLine(problem); }
        foreach (var p in settings.SectionProblems.Concat(settings.Launch.RetentionWarnings).Concat(settings.Agents.ChiefWakeProblem is { } wake ? [wake] : [])) { output.WriteLine(p); }
        output.WriteLine(settings.LoadStatus);
        return 0;
    }

    static int Add(string path, string folder, string? label, bool isolate, Func<string, bool> isSystemDirectory, TextWriter output, TextWriter error)
    {
        // The command line may be given a path relative to where it was run; the shared check takes an absolute one only.
        var given = folder;
        try { if (Folders.Expand(folder) is null) { given = Path.GetFullPath(folder); } } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        var added = WorkspaceApproval.Add(Path.GetDirectoryName(path)!, given, label, isolate, isSystemDirectory);
        var refusal = added.Code switch
        {
            WorkspaceApproval.Added => null,
            WorkspaceApproval.NotAPath => $"{folder} is not a folder path",
            WorkspaceApproval.Missing => $"{added.Path} does not exist",
            WorkspaceApproval.SystemFolder => $"{added.Path} is a system folder (Windows, Program Files, ProgramData, temp or a drive root); no session should be launched there",
            WorkspaceApproval.NotGit => $"{added.Path} is not in a git repository, so its sessions cannot have worktrees of their own; add it without --isolate",
            WorkspaceApproval.AlreadyApproved => $"{added.Path} is already approved, as '{added.Label}'",
            WorkspaceApproval.LabelInUse => $"another workspace is already labelled '{added.Label}'; choose one with --label",
            WorkspaceApproval.NotLocal => $"{added.Path} is not on a fixed drive of this machine; only folders on its own drives can be approved",
            WorkspaceApproval.Busy => "config.json is being changed by another process; try again",
            WorkspaceApproval.TooMany => $"at most {AgentBridge.Protocol.LaunchProtocol.MaxWorkspaces} workspaces can be approved; remove one first",
            _ => added.Detail,
        };
        if (refusal is not null) { error.WriteLine(refusal); return 1; }
        output.WriteLine($"Approved {added.Path} as '{added.Label}' for launching sessions from your devices{(isolate ? "; each new session starts in a git worktree of its own" : "")}.");
        output.WriteLine("The running host applies it to the next launch.");
        return 0;
    }

    static int Remove(string path, string which, TextWriter output, TextWriter error)
    {
        using var held = HostConfigFile.Lock(Path.GetDirectoryName(path)!);
        var root = Read(path);
        if (root["launch"]?["workspaces"] is not JsonArray workspaces) { error.WriteLine("no workspace is approved"); return 1; }
        var full = Folders.Expand(which) ?? (Path.IsPathRooted(which) ? which : null);
        var removed = 0;
        for (var i = workspaces.Count - 1; i >= 0; i--)
        {
            var node = workspaces[i];
            static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var entryPath = node is JsonObject o ? Text(o["path"]) : Text(node);
            var entryLabel = node is JsonObject o2 ? Text(o2["label"]) : null;
            var expanded = entryPath is null ? null : Folders.Expand(entryPath);
            var labelled = entryLabel ?? (expanded is null ? null : Folders.DefaultLabel(expanded));
            if (labelled == which || (full is not null && expanded is not null && Folders.Same(expanded, full)))
            {
                workspaces.RemoveAt(i);
                removed++;
            }
        }
        if (removed == 0) { error.WriteLine($"no approved workspace is labelled or found at '{which}'"); return 1; }
        if (!Save(path, root, error, "launch.workspaces")) { return 1; }
        output.WriteLine($"Removed {removed} workspace(s). The running host applies it to the next launch.");
        return 0;
    }

    static int Set(string path, string key, string? value, TextWriter output, TextWriter error, bool connectionControl = false)
    {
        var parts = key.Split('.');
        var known = connectionControl && key == "homeAssistant.enabled" || Keys.Contains(key, StringComparer.Ordinal)
            || (parts.Length == 4 && parts[0] == "launch" && parts[1] == "agents" && Delivery.Launch.Launchers.Find(parts[2]) is not null && AgentKeys.Contains(parts[3]));
        if (!known)
        {
            error.WriteLine($"'{key}' is not a setting. Settings: {string.Join(", ", Keys)}, launch.agents.<agency|copilot|claude|codex>.<{string.Join("|", AgentKeys)}>; workspaces are changed with agent-bridge-host workspace");
            return 2;
        }
        using var held = HostConfigFile.Lock(Path.GetDirectoryName(path)!);
        var root = Read(path);
        var parent = root;
        // agents: null is a person turning agents off; a set under it would quietly replace that with a
        // section that reads as on (restrictions unstated), so it is refused like any malformed section.
        if (parts[0] == "agents" && root.ContainsKey("agents") && root["agents"] is null)
        {
            error.WriteLine("agents is stated null (agents off); remove or fix it first");
            return 1;
        }
        foreach (var p in parts[..^1]) { parent = Object(parent, p); }
        if (value is null) { parent.Remove(parts[^1]); }
        else
        {
            JsonNode? node;
            try { node = JsonNode.Parse(value); }
            catch (JsonException) { node = JsonValue.Create(value); }
            parent[parts[^1]] = node;
        }
        if (!Save(path, root, error, key)) { return 1; }
        output.WriteLine($"{(value is null ? "Unset" : "Set")} {key}." + (key.StartsWith("agentMessaging.", StringComparison.Ordinal) ? " It applies from the next message; no restart is needed."
            : key is "agents.headless.copilot" or "agents.headless.claude" or "agents.headless.forms" ? " It applies from the next launch; no restart is needed."
            : key == "agents.headless.cancelStuckTurns" ? " It applies from the host's next check; no restart is needed."
            : key == "agents.roster.shareMetadata" ? " It applies from the next roster publish; no restart is needed."
            : key == "agents.chiefWake" ? " It takes effect within a minute; no restart is needed." : " Restart agent-bridge-host serve to apply it."));
        return 0;
    }

    internal static JsonObject Read(string path)
    {
        if (!File.Exists(path)) { return new JsonObject { ["version"] = HostSettings.Version }; }
        var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: HostSettings.Options) as JsonObject
            ?? throw new JsonException("the file is not a JSON object; fix or remove it first");
        return node;
    }

    internal static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject o) { return o; }
        if (parent[name] is not null) { throw new JsonException($"{name} is not an object; fix it first"); }
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    // The file's new text when serve would read it without a problem; else null, having said why. Nothing is written.
    internal static string? Check(string path, JsonObject root, TextWriter error) => Check(path, root, error, null, out _);

    // key: as Save's. kept: the retention warnings already in the file that this change leaves as they were, to warn about once written.
    static string? Check(string path, JsonObject root, TextWriter error, string? key, out IReadOnlyList<string> kept)
    {
        root["version"] ??= HostSettings.Version;
        var text = root.ToJsonString(Pretty) + Environment.NewLine;
        var (settings, problem) = HostSettings.Parse(text, path);
        // A bad agents.chiefWake turns only the wake off, so it refuses only a change to that key, never an unrelated one (#10771).
        // #8629: a retention value already invalid in the file (serve ignores it, as before) is warned about, not a reason to refuse an
        // unrelated change; one this change introduces, or one under the key it sets, is refused.
        var already = key is not null && File.Exists(path) ? Retention(File.ReadAllText(path)) : [];
        kept = settings.Launch.RetentionWarnings
            .Where(w => already.Contains(w) && !w.StartsWith(key + " ", StringComparison.Ordinal)).ToList();
        var problems = (problem is null ? [] : new[] { problem }).Concat(settings.SectionProblems).Concat(settings.Launch.RetentionWarnings.Except(kept)).Concat(key == "agents.chiefWake" && settings.Agents.ChiefWakeProblem is { } wake ? [wake] : []).ToList();
        if (problems.Count == 0) { return text; }
        error.WriteLine("Not written: " + string.Join("; ", problems));
        return null;
    }

    // Checked as serve would read it, in memory, so a change that is refused is never written
    // anywhere; then written in one step.
    // key: the setting this change sets; null for a writer with no way to show a warning (an app's workspace approval), which
    // keeps refusing over every invalid retention value (#8632 review).
    internal static bool Save(string path, JsonObject root, TextWriter error, string? key = null)
    {
        if (Check(path, root, error, key, out var kept) is not { } text) { return false; }
        var folder = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(folder, $".{HostSettings.FileName}.{Guid.NewGuid():N}.tmp");
        try { DurableText.Replace(temp, path, text); }
        finally { File.Delete(temp); }
        foreach (var w in kept) { error.WriteLine("Warning: " + w); }
        return true;
    }

    // The file's retention values read on their own: a problem anywhere else (another section, or the launch section past them)
    // leaves the whole parse with no retention warnings, which would take one already there for one this change introduces.
    static IReadOnlyList<string> Retention(string text)
    {
        try
        {
            if (JsonNode.Parse(text, documentOptions: HostSettings.Options) is not JsonObject { } root || root["launch"] is not JsonObject launch) { return []; }
            var only = new JsonObject();
            foreach (var name in new[] { "resumableKeep", "resumableMinAgeDays" }) { if (launch[name] is { } v) { only[name] = v.DeepClone(); } }
            return AgentBridge.Host.Delivery.Launch.LaunchConfig.Read(JsonSerializer.SerializeToElement(only)).Config.RetentionWarnings;
        }
        catch (JsonException) { return []; }
    }
}
