using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.AgentMessaging;

// config.json's agentMessaging section (docs/host-config.md): the temporary "AP5-lite" mode (#728),
// in which the owner's own agents message each other host to host over the relay before the signed
// roster (#55) exists. On by default since the owner's decision of Nov 19, 2026, 22:07 PT, but only
// as far as LiteChannel.Untrusted lets it: a host with no signed-in account, or no present
// same-account peer, still sends and receives nothing. This holds only the settings; nothing here
// sends, receives or signs.
//
//   remote           "own-account" (the default when the key is absent or null) or "off"
//   scope            "same-person" (the default when absent or null) or "off": the same switch under the name a person sees
//                    (docs/design/beta-messaging.md). Off from either key wins; an unknown value is off and reported. An explicit
//                    "same-person" is an explicit on for the flags below, but after a recorded kill only remote "own-account" turns
//                    messaging back on (RemoteKeyOn; LiteKill.On). If a key appears twice in the file, the last one wins, as for
//                    every setting here (MessagingScopeTests); a null scope reads as absent.
//   allowAllTargets  false (the default) or true: whether own-agent text may enter an allow-all
//                    session. Counts only while messaging is explicitly on (remote "own-account" or scope "same-person"), so the
//                    default never opens one; otherwise such a target falls back to Home Assistant.
//   allowAllTargetSessions [] (default): exact session ids allowed with allowAllTargets on; names and wildcards grant nothing.
//   allowAllLaunchedTargets true when absent (#5884), false when set false or invalid: all live allow-all launches here, independently
//                    of the list path. Counts only while messaging is explicitly on, like the flags around it.
//   laneDelivery     true when absent (#6160), false when set false or invalid: the lane delivery path (docs/message-delivery.md).
//                    Counts only while messaging is on (not "off" from remote or scope, and no problem in a section without either);
//                    unlike the flags above it needs no explicit on, so fresh and upgraded hosts match. A consumer must also AND it
//                    with liteKill.On. The Scope property has no consumer yet: PR4's Settings control (docs/design/beta-messaging.md).
//
// Only a clean absent key is on. An explicit "off" (which the kill writes), an unknown value, a
// section that is not an object, any problem in a section without remote or scope, or a file that cannot
// be read (Closed) is off. So is a key the section does not have, whatever else it says, and a top-level
// name that reads as this section misspelt (ReadRoot): either may have been meant as off. Invalid list
// entries are ignored. Installs/upgrades never write these keys.
//
// A change needs no restart: HostSettings.CurrentAgentMessaging(folder) is called per message, which reads
// the file afresh, so switching to off holds from the next message and loses none (a message
// that is not sent over the relay goes over Home Assistant).
public sealed record AgentMessagingSettings
{
    public const string Off = "off";
    public const string OwnAccount = "own-account";
    public const string SamePerson = "same-person";
    public const string Section = "agentMessaging";

    // Every key Read knows: a new one is added here too, or a file that has it turns messaging off.
    static readonly string[] Keys = ["remote", "scope", "allowAllTargets", "allowAllTargetSessions", "allowAllLaunchedTargets", "laneDelivery", "claudeBusyQueue", "copilotBusyQueue"];

    public static readonly AgentMessagingSettings Default = new() { Remote = OwnAccount, LaneDelivery = true };

    // What a section or a config.json that cannot be read means.
    public static readonly AgentMessagingSettings Closed = new();

    public string Remote { get; init; } = Off;
    // Whether config.json names remote itself. After a kill, the default alone never turns the mode back on.
    public bool RemoteSet { get; init; }
    // Whether the remote key itself says "own-account". The one thing that turns messaging back on after a recorded kill: a scope of
    // same-person never does, and neither does unsetting the "off" a kill wrote (docs/design/beta-messaging.md section 3).
    public bool RemoteKeyOn { get; init; }
    public bool AllowAllTargets { get; init; }
    public bool AllowAllLaunchedTargets { get; init; }
    public bool LaneDelivery { get; init; }
    public bool ClaudeBusyQueue { get; init; }
    // #6154: a busy Copilot gets agent messages and doorbell rings queued with Ctrl+Q, and urgent ones steer at most once a minute.
    public bool CopilotBusyQueue { get; init; }
    public IReadOnlyList<string> AllowAllTargetSessions { get; init; } = [];
    // Phase 1 (#6382): agents.restrictions off, from the same config.json read (HostSettings.CurrentAgentMessaging); false keeps them on.
    public bool RestrictionsOff { get; init; }

    public bool RemoteEnabled => Remote == OwnAccount;

    // Whom agents may message (the beta scope): the same signed-in person's agents on any of their machines, or nobody.
    public string Scope => RemoteEnabled ? SamePerson : Off;

    // The section as config.json's top-level object holds it, off when another name there reads as it misspelt.
    // messageDelivery (MessageDeliverySettings, #5865) and relayMessages (#5671) are sections of their own, exactly as spelt.
    public static (AgentMessagingSettings Settings, IReadOnlyList<string> Problems) ReadRoot(JsonElement root)
    {
        var (settings, problems) = Read(root.TryGetProperty(Section, out var section) ? section : null);
        var misspelt = root.EnumerateObject().Where(p => p.Name is not (Section or "messageDelivery" or "relayMessages") && ReadsAsSection(p.Name))
            .Select(p => $"{Limits.KeepStart(p.Name, 40)} is not a section; if {Section} was meant, spell it so; remote agent messaging is off").ToList();
        return misspelt.Count == 0 ? (settings, problems) : (Closed, [.. problems, .. misspelt]);
    }

    // Letters and digits only, any case: it holds "messag", or is at most two single-character edits from "agentmessaging".
    static bool ReadsAsSection(string name)
    {
        var plain = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        var wanted = Section.ToLowerInvariant();
        if (plain.Contains("messag", StringComparison.Ordinal)) { return true; }
        if (Math.Abs(plain.Length - wanted.Length) > 2) { return false; }
        var row = Enumerable.Range(0, wanted.Length + 1).ToArray();
        for (var i = 1; i <= plain.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= wanted.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (plain[i - 1] == wanted[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[wanted.Length] <= 2;
    }

    public static (AgentMessagingSettings Settings, IReadOnlyList<string> Problems) Read(JsonElement? section)
    {
        var problems = new List<string>();
        if (section is not { } s || s.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (s.ValueKind != JsonValueKind.Object)
        {
            problems.Add("agentMessaging is not an object, so remote agent messaging is off");
            return (Closed, problems);
        }
        var settings = Default;
        if (s.TryGetProperty("remote", out var remote) && remote.ValueKind != JsonValueKind.Null)
        {
            var value = remote.ValueKind == JsonValueKind.String ? remote.GetString() : null;
            settings = settings with { Remote = value == OwnAccount ? OwnAccount : Off, RemoteSet = true, RemoteKeyOn = value == OwnAccount };
            if (value is not (OwnAccount or Off)) { problems.Add($"agentMessaging.remote is not \"{Off}\" or \"{OwnAccount}\", so remote agent messaging is off"); }
        }
        // scope (docs/design/beta-messaging.md section 3): "same-person" is an explicit on, "off" is off, and anything else is off and
        // reported, so a value this build does not know never widens whom agents may message. Off from either key wins.
        if (s.TryGetProperty("scope", out var scope) && scope.ValueKind != JsonValueKind.Null)
        {
            var value = scope.ValueKind == JsonValueKind.String ? scope.GetString() : null;
            if (value == SamePerson) { settings = settings with { Remote = settings.RemoteSet ? settings.Remote : OwnAccount, RemoteSet = true }; }
            else
            {
                settings = settings with { Remote = Off, RemoteSet = true, RemoteKeyOn = false };
                if (value != Off) { problems.Add($"agentMessaging.scope is not \"{Off}\" or \"{SamePerson}\", so remote agent messaging is off"); }
            }
        }
        if (s.TryGetProperty("allowAllTargets", out var all) && all.ValueKind != JsonValueKind.Null)
        {
            if (all.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings = settings with { AllowAllTargets = all.ValueKind == JsonValueKind.True }; }
            else { problems.Add("agentMessaging.allowAllTargets is not true or false, so own agents may not type into allow-all sessions"); }
        }
        if (s.TryGetProperty("allowAllLaunchedTargets", out var launched))
        {
            if (launched.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings = settings with { AllowAllLaunchedTargets = launched.ValueKind == JsonValueKind.True }; }
            else { problems.Add("agentMessaging.allowAllLaunchedTargets is not true or false, so the all-launched grant is off"); }
        }
        // #5884: absent means on, so a fresh install's launched sessions receive with no hand-set grant; the explicit-on check below still applies.
        else { settings = settings with { AllowAllLaunchedTargets = true }; }
        if (s.TryGetProperty("laneDelivery", out var lane))
        {
            if (lane.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings = settings with { LaneDelivery = lane.ValueKind == JsonValueKind.True }; }
            else { settings = settings with { LaneDelivery = false }; problems.Add("agentMessaging.laneDelivery is not true or false, so lane delivery is off"); }
        }
        if (s.TryGetProperty("claudeBusyQueue", out var busyQueue))
        {
            if (busyQueue.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings = settings with { ClaudeBusyQueue = busyQueue.ValueKind == JsonValueKind.True }; }
            else { problems.Add("agentMessaging.claudeBusyQueue is not true or false, so busy sends to Claude stay refused"); }
        }
        if (s.TryGetProperty("copilotBusyQueue", out var copilotQueue))
        {
            if (copilotQueue.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings = settings with { CopilotBusyQueue = copilotQueue.ValueKind == JsonValueKind.True }; }
            else { problems.Add("agentMessaging.copilotBusyQueue is not true or false, so busy Copilot sends wait until idle"); }
        }
        if (s.TryGetProperty("allowAllTargetSessions", out var targets) && targets.ValueKind != JsonValueKind.Null)
        {
            if (targets.ValueKind != JsonValueKind.Array) { problems.Add("agentMessaging.allowAllTargetSessions is not a list, so no session is admitted by the list (allowAllLaunchedTargets is separate)"); }
            else
            {
                var sessions = new List<string>();
                foreach (var entry in targets.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.GetString()))
                    {
                        problems.Add("agentMessaging.allowAllTargetSessions contains an empty or non-string entry; it is ignored");
                        continue;
                    }
                    var id = entry.GetString()!;
                    if (!sessions.Contains(id, StringComparer.Ordinal)) { sessions.Add(id); }
                }
                settings = settings with { AllowAllTargetSessions = sessions };
            }
        }
        var unknown = s.EnumerateObject().Where(p => !Keys.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{Section}.{Limits.KeepStart(p.Name, 40)} is not a setting, so remote agent messaging is off").ToList();
        if (unknown.Count > 0) { return (Closed, [.. problems, .. unknown]); }
        // A section with a problem may have been meant as off, so the default does not turn it on; an
        // explicit own-account keeps its list problems as before. allow-all counts only with remote set to own-account.
        if (!settings.RemoteSet && problems.Count > 0) { settings = settings with { Remote = Off }; }
        if (!settings.RemoteEnabled || !settings.RemoteSet) { settings = settings with { AllowAllTargets = false }; }
        if (!settings.RemoteEnabled || !settings.RemoteSet) { settings = settings with { AllowAllLaunchedTargets = false, ClaudeBusyQueue = false, CopilotBusyQueue = false }; }
        // #6160: lane delivery changes how a message is delivered, not whom agents may message, so it needs messaging on but not an
        // explicit on: an upgraded host whose file never named it reads on, as a fresh install does.
        if (!settings.RemoteEnabled) { settings = settings with { LaneDelivery = false }; }
        return (settings, problems);
    }
}

