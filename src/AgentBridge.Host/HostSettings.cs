using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// What this host may do on this machine, set by the person who runs it: config.json in the
// profile's folder, beside the device key. Read when serve starts; a change takes a restart.
// The schema is docs/host-config.md:
//
//   { "version": 1,
//     "permissions": { "remoteApproval": true },
//     "launch": { "workspaces": [ { "path": "C:\\repos\\app", "isolate": true } ], ... } }
//
// permissions.remoteApproval: whether Copilot's permission prompts may be approved or denied
// from another device (docs/host-answers.md). On when the file or the setting is absent. A
// file that cannot be read, or a setting that is not true or false, turns it off: a setting
// the person may have meant as off is never read as on.
//
// launch: where sessions may be launched from another device, and the machine's defaults
// (LaunchConfig, docs/host-launch.md). Nothing is approved until a person adds it here at the
// machine (agent-bridge-host workspace add). A file that cannot be read turns launching off.
//
// homeAssistant: the Home Assistant connector (HaSettings, docs/ha-connector.md). Off unless
// turned on; a file that cannot be read leaves it off.
//
// delivery.readOnly: a host that only shows sessions, and takes no answer, reply, stop, launch,
// approval or transfer from another device, whatever agent-ha-bridge is doing (ReadOnlyGate). Off
// when absent; on for the shadow host (docs/host-shadow.md). A value that is not true or false,
// or a file that cannot be read, turns it on.
//
// push.enabled: whether this machine sends Web Push notifications to the account's phones (on
// when absent). Off for a machine that should be seen but never heard from, as the shadow host
// beside agent-ha-bridge is (docs/host-shadow.md). A value that is not true or false, or a file
// that cannot be read, turns it off.
//
// usage: how agents' allowances are read (UsageSettings): whether at all, the pace, and further
// Copilot accounts. What is wrong is said, and read in the direction that does least.
//
// devBox: keeping a Microsoft Dev Box from hibernating on disconnect (DevBoxSettings,
// KeepAwakeService). Off unless turned on; a file that cannot be read leaves it off.
//
// agentMessaging (#728): the temporary AP5-lite mode (AgentMessagingSettings). remote "own-account"
// (the default for an absent key, owner decision Nov 19, 2026) or "off"; allowAllTargets false (the default) or true, with allow-all sessions
// also requiring an exact id in allowAllTargetSessions; allowAllLaunchedTargets separately grants live host launches; laneDelivery (true when absent, #6160) is the lane delivery flag. Invalid values, unknown keys, a misspelt section name and unreadable files fail closed. Read afresh by
// CurrentAgentMessaging: no restart needed.
//
// agents (#1295): the agents policy (AgentPolicy, docs/host-config.md). Absent means agents are off;
// a section that cannot be read turns that policy off and is said. Agent.send and non-fleet Home Assistant launches
// carry on; HA fleet launches require readable policy. A bad key takes its default.
//
// sessions.restoreOnStart: whether sessions a reboot or a crash took are kept offered to resume,
// and later (#780) resumed, idle, when the host starts again (docs/host-launch.md). On when absent.
// A value that is not true or false, or a file that cannot be read, turns it off: nothing is started.
// What was owed is kept all the same (RestoreKept): the person may have meant it on, and a file broken
// for a while, or written by a newer host, must not drop the sessions a reboot took.
//
// permissions.escapedApproval and escapedApprovalDevices (#803): how Approve is given for an
// approval the host escaped anything in. "confirm" (the default): a two-step confirmation from a
// person's device approved here, the devices listed, or launch.remoteFolderTrustDevices while the
// list is absent. "machine": Approve only at the machine; Deny still goes from anywhere. A value
// that cannot be read is "machine", and a list that cannot be read approves no device; each is said.
//
// permissions.phoneSignIn (#972): whether a person's pinned device may run an agent's own
// device-code sign-in on this machine (sessions.signin, docs/protocol/v1-sessions.md). Off when
// absent. A value that is not true or false turns everything off, as remoteApproval's does.
//
// security.roster: what is done with the account's signed device roster (SecuritySettings,
// HostRoster, HostRosterObserve). "off" (default) verifies and logs; "observe" also feeds the pinned
// reader, read-only; enforce nothing either way; anything else is said and read as off.
//
// version: the schema's. A file from a newer schema is not guessed at: both are off.
public sealed record HostSettings(bool RemoteApproval)
{
    public const string FileName = "config.json";
    public const int Version = 1;

    // No config.json: Phase 1's agents default too (agents and launch on, owner Dec 13).
    public static readonly HostSettings Default = new(RemoteApproval: true) { Agents = AgentPolicy.Default };

    public LaunchConfig Launch { get; init; } = LaunchConfig.Default;

    // What was wrong with the launch section, entry by entry; launching stays on for what was right.
    public IReadOnlyList<string> LaunchProblems { get; init; } = [];

    // The Home Assistant connector (docs/ha-connector.md): off unless turned on here. What was
    // wrong with its section turns it off and is said, without touching anything else.
    public HaSettings HomeAssistant { get; init; } = HaSettings.Default;

    public IReadOnlyList<string> HomeAssistantProblems { get; init; } = [];

    // Agent usage (docs/host-config.md): on at agent-ha-bridge's pace with no further account,
    // unless this section says otherwise.
    public UsageSettings Usage { get; init; } = UsageSettings.Default;

    public IReadOnlyList<string> UsageProblems { get; init; } = [];

    // The Dev Box keep-awake (docs/host-config.md): off unless turned on here.
    public DevBoxSettings DevBox { get; init; } = DevBoxSettings.Default;

    public IReadOnlyList<string> DevBoxProblems { get; init; } = [];
    public SecuritySettings Security { get; init; } = SecuritySettings.Default;
    public IReadOnlyList<string> SecurityProblems { get; init; } = [];

    // The temporary AP5-lite messaging mode (#728): on for an absent key, and off whenever the
    // file cannot be read (Off sets Closed).
    public AgentMessagingSettings AgentMessaging { get; init; } = AgentMessagingSettings.Default;

    public IReadOnlyList<string> AgentMessagingProblems { get; init; } = [];

    // messageDelivery.mailbox (#5865): all when absent (#6344), but an unreadable file may have said off,
    // so Off uses Closed rather than Default.
    public MessageDeliverySettings MessageDelivery { get; init; } = MessageDeliverySettings.Default;

    public IReadOnlyList<string> MessageDeliveryProblems { get; init; } = [];

    // The AP5-lite settings as config.json says now, for a caller that must not need a restart:
    // read afresh on each call, and off for anything that cannot be read with confidence.
    // Restrictions read as an agent launch reads them (#6840): a typo never turns the Phase-2 gates back on.
    public static AgentMessagingSettings CurrentAgentMessaging(string folder)
    {
        var (settings, problem) = Load(folder);
        return settings.AgentMessaging with { RestrictionsOff = ReadRestrictionsOff(folder, settings, problem) };
    }

    // #6840 done-when 2: an unreadable file or a fatal agents problem keeps the last valid restrictions setting read for this folder, and
    // with none yet the Phase-1 default "off": a parse problem never flips to restricted. The kill switches fail closed on their own.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> LastRestrictionsOff = new(StringComparer.OrdinalIgnoreCase);

    static bool ReadRestrictionsOff(string folder, HostSettings settings, string? problem) =>
        problem is not null || settings.AgentsProblems.Any(AgentPolicy.Fatal)
            ? LastRestrictionsOff.GetValueOrDefault(Path.GetFullPath(folder), true)
            : !settings.Agents.Restrictions;

    // What agents may do on this machine (#1295, design/agent-principals.md 5.1): off unless
    // turned on here, and off whenever the section or the file cannot be read, for what reads it: a broken section stops
    // neither agent.send nor non-fleet Home Assistant launches; HA fleet launches require readable policy.
    // Changed only at the machine; agent launch policy reads it afresh before each check.
    public AgentPolicy Agents { get; init; } = AgentPolicy.Off;

    public IReadOnlyList<string> AgentsProblems { get; init; } = [];

    // Keep settings and their diagnostics from one read, so no policy error can become a grant.
    public static (AgentPolicy Policy, string? Problem) CurrentAgents(string folder)
    {
        var (settings, problem) = Load(folder);
        return (settings.Agents, problem ?? (settings.AgentsProblems.Count == 0 ? null : string.Join("; ", settings.AgentsProblems)));
    }

    // The agents policy as an agent launch reads it (#9067): CurrentAgents, but with restrictions off only a problem that turns agents or
    // agent launch off (AgentPolicy.Fatal) refuses; an unknown key or a value read the narrower way is said in config show and launches.
    public static (AgentPolicy Policy, string? Problem) CurrentLaunchAgents(string folder)
    {
        var (settings, problem) = Load(folder);
        var blocking = Blocking(settings);
        return (settings.Agents, problem ?? (blocking.Count == 0 ? null : string.Join("; ", blocking)));
    }

    // Phase 1 (#6382, #6840): true unless agents.restrictions is "on". An unknown key, a value read the narrower way or a bad restrictions
    // value is said, and leaves them off; an unreadable file or a fatal agents problem keeps the last valid setting.
    public static bool RestrictionsOff(string folder) => CurrentAgentMessaging(folder).RestrictionsOff;

    // #9075: restrictions off as an agent launch reads them; since #6840 the same read as RestrictionsOff. A launch an unreadable or fatal
    // agents section refuses is still refused "settings" (CurrentLaunchAgents).
    public static bool LaunchRestrictionsOff(string folder) => RestrictionsOff(folder);

    // The problems that refuse an agent launch (#9067, owner u74): with restrictions on, every section's; with them off, only one that turns
    // agents, agent launch or the launch section off, or (#9075 review) drops a workspace entry while an exclusion is set, since a path left
    // out of launch.workspaces can't be matched to the excluded label. The refusal's code is "settings", never "policy".
    public IEnumerable<string> LaunchProblemsBlocking => Agents.Restrictions ? SectionProblems
        : Blocking(this).Concat(LaunchProblems.Where(p => p.EndsWith(LaunchConfig.SectionOff, StringComparison.Ordinal)
            || Agents.ExcludedWorkspaces.Count > 0 && p.StartsWith("launch.workspaces", StringComparison.Ordinal)));

    // A fatal problem carries every other agents problem with it, so the refusal still names the key that turned the policy off.
    static IReadOnlyList<string> Blocking(HostSettings s) =>
        s.Agents.Restrictions || s.AgentsProblems.Any(AgentPolicy.Fatal) ? s.AgentsProblems : [];

    // Every problem a section reported, for the log, config show, and config set's check.
    public IEnumerable<string> SectionProblems => LaunchProblems.Concat(HomeAssistantProblems).Concat(UsageProblems).Concat(DevBoxProblems).Concat(AgentMessagingProblems).Concat(AgentsProblems).Concat(PermissionProblems).Concat(SecurityProblems).Concat(MessageDeliveryProblems);

    public bool Push { get; init; } = true;
    public bool SessionWatch { get; init; } = true;
    // sessionWatch.ownerRules (#6584): R2 (idle with work) and R3 (missing) for sessions with a durable owner record. Off until the owner says.
    public bool SessionWatchOwnerRules { get; init; }
    public bool FleetShare { get; init; } = true;
    public bool FleetRosterSnapshot { get; init; }
    public string? FleetMachineRole { get; init; }
    public string FleetLaunchRule { get; init; } = "on";
    public bool LoadEnabled { get; init; } = true;
    // mcp.shim (#7455): true registers every agent's MCP server as the shim (McpShimStage); otherwise the host itself. Off unless exactly
    // true: the shim ships off until it is proven on a fleet machine (Eng's release gate for #7559), and pre-releases reach outside testers.
    public bool McpShim { get; init; }
    // relayMessages.enabled (#5671, X2): composes the relay message sender route, lane and socket. Off unless exactly true.
    public bool RelayMessages { get; init; }
    public string LoadStatus => $"relay load sharing is {(LoadEnabled ? "on" : "off")} (load.enabled); machine totals and per-session numbers only";

    public bool ReadOnly { get; init; }
    public SessionReaperSettings Reaper { get; init; } = SessionReaperSettings.Default;
    public bool TrustedPeers { get; init; }
    // permissions.remoteManage: a person's device may restart this host and repair its hooks
    // through the relay (docs/protocol/v1-sessions.md, "Managing a machine"; #801). On unless turned off here; the one
    // switch that takes the whole feature back.
    public bool RemoteManage { get; init; } = true;

    public bool RestoreOnStart { get; init; } = true;
    // permissions.phoneSignIn: off unless set true.
    public bool PhoneSignIn { get; init; }
    // permissions.claudeApproval (#1003 C1): a person's device answers a Claude permission prompt the host holds itself. Off unless set true.
    public bool ClaudeApproval { get; init; }
    // replies.clearAndSend (#804): ReplyClear.Confirm or .Off. Off unless it is exactly confirm.
    public string ClearAndSend { get; init; } = AgentBridge.Protocol.ReplyClear.Off;
    // permissions.escapedApproval: EscapedApproval.Confirm or .Machine.
    public string EscapedApproval { get; init; } = AgentBridge.Protocol.EscapedApproval.Confirm;

    // permissions.escapedApprovalDevices: null while absent, when launch.remoteFolderTrustDevices
    // is used; a list, even an empty one, replaces it.
    public IReadOnlyList<string>? EscapedApprovalDevices { get; init; }

    public IReadOnlyList<string> PermissionProblems { get; init; } = [];

    // Off only because the file could not be read: what a reboot or a crash took is kept to offer.
    public bool RestoreKept { get; init; }

    // Why a read-only host takes nothing, said to devices; and why one whose file has a problem doesn't.
    public const string ReadOnlyReason = "this is a read-only comparison host (delivery.readOnly in its config); answer at the machine";
    public const string ProblemReason = "this host's config.json has a problem, so it takes nothing from other devices; answer at the machine";

    // Usage too: a file that cannot be read may have said usage.publish false, and asking vendors
    // anyway would read a setting meant as off as on.
    static HostSettings Off => Default with
    {
        RemoteApproval = false, Launch = LaunchConfig.Default with { Enabled = false, Unread = true }, Agents = AgentPolicy.Off, Push = false, SessionWatch = false, FleetShare = false, FleetLaunchRule = "off", LoadEnabled = false, ReadOnly = true,
        Usage = UsageSettings.Default with { Publish = false }, TrustedPeers = true, RemoteManage = false, RestoreOnStart = false, RestoreKept = true,
        EscapedApproval = AgentBridge.Protocol.EscapedApproval.Machine, EscapedApprovalDevices = [],
        AgentMessaging = AgentMessagingSettings.Closed, MessageDelivery = MessageDeliverySettings.Closed,
    };

    // Test only: runs after a folder's file is read and before what it says is recorded, with the folder's full path.
    internal static Action<string>? AfterReadForTest;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> ReadLocks = new(StringComparer.OrdinalIgnoreCase);

    // Every successful read of the folder's file is recorded as its last valid restrictions setting, whichever reader made it (#9679 review).
    // The read and its record are one step per folder, so two readers never record in the reverse of the order they read in.
    public static (HostSettings Settings, string? Problem) Load(string folder)
    {
        var key = Path.GetFullPath(folder);
        lock (ReadLocks.GetOrAdd(key, _ => new object()))
        {
            var read = ReadFile(folder);
            AfterReadForTest?.Invoke(key);
            if (read.Problem is null && !read.Settings.AgentsProblems.Any(AgentPolicy.Fatal)) { LastRestrictionsOff[key] = !read.Settings.Agents.Restrictions; }
            return read;
        }
    }

    static (HostSettings Settings, string? Problem) ReadFile(string folder)
    {
        var path = Path.Combine(folder, FileName);
        string text;
        // Only "not found" is absent. File.Exists also said false for a config.json that is a folder
        // or whose metadata could not be read, which read as no settings at all: everything on.
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (Default, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (Off, $"{path} could not be read ({e.Message}); remote approval of permission prompts, launching, notifications and agent usage are off, and the host is read-only");
        }
        return Parse(text, path);
    }

    // The file's text as Load reads it, path only naming it in what is said: config set checks a
    // change with this before anything is written, so a value it refuses (a token pasted where a
    // login belongs) never reaches the disk.
    public static (HostSettings Settings, string? Problem) Parse(string text, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, Options);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { throw new JsonException("not an object"); }
            if (root.TryGetProperty("version", out var version) && version.ValueKind != JsonValueKind.Null)
            {
                if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v < 1) { throw new JsonException("version is not a whole number from 1"); }
                if (v > Version)
                {
                    return (Off, $"{path} is version {v}, written by a newer {Product.Name} than this host (version {Version}); remote approval of permission prompts, launching, notifications and agent usage are off, and the host is read-only, until the host is updated");
                }
            }
            var (launch, launchProblems) = root.EnumerateObject().Count(p => p.Name == "launch") > 1
                ? (LaunchConfig.Default with { Enabled = false, Unread = true }, (IReadOnlyList<string>)["config.json names launch twice" + LaunchConfig.SectionOff])
                : LaunchConfig.Read(root.TryGetProperty("launch", out var l) ? l : null);
            var (homeAssistant, homeAssistantProblems) = HaSettings.Read(root.TryGetProperty("homeAssistant", out var h) ? h : null);
            var (usage, usageProblems) = UsageSettings.Read(root.TryGetProperty("usage", out var u) ? u : null);
            var (devBox, devBoxProblems) = DevBoxSettings.Read(root.TryGetProperty("devBox", out var d) ? d : null);
            var (agentMessaging, agentMessagingProblems) = AgentMessagingSettings.ReadRoot(root);
            var (agents, agentsProblems) = AgentPolicy.Read(root.TryGetProperty("agents", out var ag) ? ag : null);
            var (security, securityProblems) = SecuritySettings.Read(root.TryGetProperty("security", out var sec) ? sec : null);
            var (messageDelivery, messageDeliveryProblems) = MessageDeliverySettings.Read(root.TryGetProperty("messageDelivery", out var md) ? md : null);
            var settings = Default with
            {
                Reaper = SessionReaperSettings.Read(root),
                FleetLaunchRule = ReadFleetLaunchRule(root),
                Agents = agents,
                AgentsProblems = agentsProblems.Count == 0 ? [] : agentsProblems,
                AgentMessaging = agentMessaging,
                AgentMessagingProblems = agentMessagingProblems.Count == 0 ? [] : agentMessagingProblems,
                Launch = launch,
                LaunchProblems = launchProblems.Count == 0 ? [] : launchProblems,
                HomeAssistant = homeAssistant,
                HomeAssistantProblems = homeAssistantProblems.Count == 0 ? [] : homeAssistantProblems,
                Usage = usage,
                UsageProblems = usageProblems.Count == 0 ? [] : usageProblems,
                DevBox = devBox,
                DevBoxProblems = devBoxProblems.Count == 0 ? [] : devBoxProblems,
                Security = security,
                SecurityProblems = securityProblems.Count == 0 ? [] : securityProblems,
                MessageDelivery = messageDelivery,
                MessageDeliveryProblems = messageDeliveryProblems.Count == 0 ? [] : messageDeliveryProblems,
            };
            if (root.TryGetProperty("load", out var load) && load.ValueKind != JsonValueKind.Null)
            {
                if (load.ValueKind != JsonValueKind.Object) { throw new JsonException("load is not an object"); }
                if (load.TryGetProperty("enabled", out var loadEnabled) && loadEnabled.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with
                    {
                        LoadEnabled = loadEnabled.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => throw new JsonException("load.enabled is not true or false"),
                        },
                    };
                }
            }
            if (root.TryGetProperty("mcp", out var mcp) && mcp.ValueKind != JsonValueKind.Null)
            {
                if (mcp.ValueKind != JsonValueKind.Object) { throw new JsonException("mcp is not an object"); }
                if (mcp.TryGetProperty("shim", out var shim) && shim.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with
                    {
                        McpShim = shim.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => throw new JsonException("mcp.shim is not true or false"),
                        },
                    };
                }
            }
            if (root.TryGetProperty("delivery", out var delivery) && delivery.ValueKind != JsonValueKind.Null)
            {
                if (delivery.ValueKind != JsonValueKind.Object) { throw new JsonException("delivery is not an object"); }
                if (delivery.TryGetProperty("readOnly", out var readOnly) && readOnly.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with
                    {
                        ReadOnly = readOnly.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => throw new JsonException("delivery.readOnly is not true or false"),
                        },
                    };
                }
            }
            if (root.TryGetProperty("push", out var push) && push.ValueKind != JsonValueKind.Null)
            {
                if (push.ValueKind != JsonValueKind.Object) { throw new JsonException("push is not an object"); }
                if (push.TryGetProperty("enabled", out var enabled) && enabled.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with
                    {
                        Push = enabled.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => throw new JsonException("push.enabled is not true or false"),
                        },
                    };
                }
            }
            if (root.TryGetProperty("sessionWatch", out var sessionWatch) && sessionWatch.ValueKind != JsonValueKind.Null)
            {
                if (sessionWatch.ValueKind != JsonValueKind.Object) { throw new JsonException("sessionWatch is not an object"); }
                if (sessionWatch.TryGetProperty("enabled", out var watchEnabled) && watchEnabled.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with { SessionWatch = watchEnabled.ValueKind switch
                    {
                        JsonValueKind.True => true, JsonValueKind.False => false,
                        _ => throw new JsonException("sessionWatch.enabled is not true or false"),
                    } };
                }
                if (sessionWatch.TryGetProperty("ownerRules", out var ownerRules) && ownerRules.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with { SessionWatchOwnerRules = ownerRules.ValueKind switch
                    {
                        JsonValueKind.True => true, JsonValueKind.False => false,
                        _ => throw new JsonException("sessionWatch.ownerRules is not true or false"),
                    } };
                }
            }
            if (root.TryGetProperty("sessions", out var sessions) && sessions.ValueKind != JsonValueKind.Null)
            {
                if (sessions.ValueKind != JsonValueKind.Object) { throw new JsonException("sessions is not an object"); }
                if (sessions.TryGetProperty("restoreOnStart", out var restore) && restore.ValueKind != JsonValueKind.Null)
                {
                    settings = settings with
                    {
                        RestoreOnStart = restore.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => throw new JsonException("sessions.restoreOnStart is not true or false"),
                        },
                    };
                }
            }
            if (root.TryGetProperty("fleet", out var fleet))
            {
                if (fleet.ValueKind != JsonValueKind.Object) { throw new JsonException("fleet is not an object"); }
                if (fleet.TryGetProperty("rosterSnapshot", out var snapshot))
                {
                    settings = settings with { FleetRosterSnapshot = snapshot.ValueKind switch
                    {
                        JsonValueKind.True => true, JsonValueKind.False => false,
                        _ => throw new JsonException("fleet.rosterSnapshot is not true or false"),
                    } };
                }
                if (fleet.TryGetProperty("share", out var share))
                {
                    settings = settings with { FleetShare = share.ValueKind switch
                    {
                        JsonValueKind.True => true, JsonValueKind.False => false,
                        _ => throw new JsonException("fleet.share is not true or false"),
                    } };
                }
                // fleet.machineRole (#4974): unset or null is unknown; any other value than the five roles is a config problem.
                if (fleet.TryGetProperty("machineRole", out var machineRole) && machineRole.ValueKind != JsonValueKind.Null)
                {
                    var role = machineRole.ValueKind == JsonValueKind.String ? AgentBridge.Host.Fleet.FleetMachineMetadata.Role(machineRole.GetString()) : null;
                    settings = settings with { FleetMachineRole = role ?? throw new JsonException("fleet.machineRole is not one of general, agents, coordinators, ci-only or control-plane") };
                }
            }
            if (root.TryGetProperty("replies", out var replies) && replies.ValueKind == JsonValueKind.Object && replies.TryGetProperty("clearAndSend", out var clear))
            {
                // Read in the direction that does least: anything but the exact word confirm is off.
                settings = settings with { ClearAndSend = clear.ValueKind == JsonValueKind.String && clear.GetString() == AgentBridge.Protocol.ReplyClear.Confirm ? AgentBridge.Protocol.ReplyClear.Confirm : AgentBridge.Protocol.ReplyClear.Off };
            }
            if (root.TryGetProperty("relayMessages", out var relayMessages) && relayMessages.ValueKind == JsonValueKind.Object
                && relayMessages.TryGetProperty("enabled", out var relayOn))
            {
                settings = settings with { RelayMessages = relayOn.ValueKind == JsonValueKind.True };
            }
            if (!root.TryGetProperty("permissions", out var permissions)) { return (settings, null); }
            if (permissions.ValueKind != JsonValueKind.Object) { throw new JsonException("permissions is not an object"); }
            settings = Escaped(settings, permissions);
            if (permissions.TryGetProperty("trustedPeers", out var trusted))
            {
                settings = settings with
                {
                    TrustedPeers = trusted.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new JsonException("permissions.trustedPeers is not true or false"),
                    },
                };
            }
            if (permissions.TryGetProperty("remoteManage", out var manage) && manage.ValueKind != JsonValueKind.Null)
            {
                settings = settings with
                {
                    RemoteManage = manage.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new JsonException("permissions.remoteManage is not true or false"),
                    },
                };
            }
            if (permissions.TryGetProperty("phoneSignIn", out var phone) && phone.ValueKind != JsonValueKind.Null)
            {
                settings = settings with
                {
                    PhoneSignIn = phone.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new JsonException("permissions.phoneSignIn is not true or false"),
                    },
                };
            }
            if (permissions.TryGetProperty("claudeApproval", out var claude) && claude.ValueKind != JsonValueKind.Null)
            {
                settings = settings with
                {
                    ClaudeApproval = claude.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new JsonException("permissions.claudeApproval is not true or false"),
                    },
                };
            }
            if (!permissions.TryGetProperty("remoteApproval", out var remote)) { return (settings, null); }
            return remote.ValueKind switch
            {
                JsonValueKind.True => (settings, null),
                JsonValueKind.False => (settings with { RemoteApproval = false }, null),
                _ => throw new JsonException("permissions.remoteApproval is not true or false"),
            };
        }
        catch (JsonException e)
        {
            return (Off, $"{path} is not valid ({e.Message}); remote approval of permission prompts, launching, notifications and agent usage are off, and the host is read-only");
        }
    }

    // permissions.escapedApproval and escapedApprovalDevices, read in the direction that does least:
    // what is wrong with either is said, and never turns on more than was meant.
    static HostSettings Escaped(HostSettings settings, JsonElement permissions)
    {
        var problems = new List<string>();
        if (permissions.TryGetProperty("escapedApproval", out var policy) && policy.ValueKind != JsonValueKind.Null)
        {
            var value = policy.ValueKind == JsonValueKind.String ? policy.GetString() : null;
            if (value is AgentBridge.Protocol.EscapedApproval.Confirm or AgentBridge.Protocol.EscapedApproval.Machine) { settings = settings with { EscapedApproval = value }; }
            else
            {
                settings = settings with { EscapedApproval = AgentBridge.Protocol.EscapedApproval.Machine };
                problems.Add($"permissions.escapedApproval is not \"{AgentBridge.Protocol.EscapedApproval.Confirm}\" or \"{AgentBridge.Protocol.EscapedApproval.Machine}\"; an approval with escaped characters is approved only at the machine");
            }
        }
        if (permissions.TryGetProperty("escapedApprovalDevices", out var devices) && devices.ValueKind != JsonValueKind.Null)
        {
            if (devices.ValueKind != JsonValueKind.Array)
            {
                settings = settings with { EscapedApprovalDevices = [] };
                problems.Add("permissions.escapedApprovalDevices is not a list of device ids; no device may approve one with escaped characters");
            }
            else
            {
                var ids = new List<string>();
                foreach (var e in devices.EnumerateArray())
                {
                    var id = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (TransferProtocol.IsDeviceId(id)) { if (!ids.Contains(id!) && ids.Count < 64) { ids.Add(id!); } }
                    else { problems.Add($"permissions.escapedApprovalDevices: '{Limits.KeepStart(id ?? e.ValueKind.ToString(), 40)}' is not a device id; ignored"); }
                }
                settings = settings with { EscapedApprovalDevices = ids };
            }
        }
        return problems.Count == 0 ? settings : settings with { PermissionProblems = problems };
    }

    internal static string ReadFleetLaunchRule(JsonElement root)
    {
        if (!root.TryGetProperty("fleetNames", out var section)) { return "on"; }
        if (section.ValueKind != JsonValueKind.Object) { throw new JsonException("fleetNames is not an object"); }
        if (!section.TryGetProperty("launchRule", out var value)) { return "on"; }
        var rule = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (rule is not ("on" or "off")) { throw new JsonException("fleetNames.launchRule is not on or off"); }
        return rule;
    }

    internal static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
}
