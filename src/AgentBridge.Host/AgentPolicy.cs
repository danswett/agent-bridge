using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// config.json's agents section (docs/host-config.md; design/agent-principals.md 5.1): what this
// machine lets agents do, in both directions. It is changed at the machine, or by a person's signed manage.agents.set press while
// restrictions are off (ManageAgents); nothing here is ever read from a wire request. Not every key is read yet: docs/host-config.md says which.
//
// Phase 1 (owner, Dec 13): with agents.restrictions off, agents.enabled and agents.launch.enabled are on unless the person
// states them false, and an absent section is Default (both on, every grant off, the design's default limits). Fail closed:
// a section, or a nested object, that is not what it should be is Off, and said.
// A single bad key falls back to that key's own default; docs/host-config.md says which cases are
// not reported and which do not narrow. Limits can only be lowered: the design's number is
// both the default and the ceiling. Invalid launch limits refuse launch rather than silently
// using defaults; all four are required when launch is enabled. Unknown keys are said and ignored.
public sealed record AgentPolicy
{
    public const int DefaultCredentialDays = 7;
    public const string ScopeNone = "none", ScopeRead = "read", ScopeReadReply = "read+reply", ScopeReadReplyLaunch = "read+reply+launch";

    public static readonly AgentPolicy Off = new();
    public static readonly AgentPolicy Default = new() { Enabled = true, LaunchEnabled = true, HeadlessCopilot = true };

    public bool Enabled { get; init; }
    public bool LaunchEnabled { get; init; }
    // The fleet launch route (launch:fleet script credentials). Off until the owner sets agents.fleetLaunch.enabled in config.json; never read from a wire request (#2770).
    public bool FleetLaunchEnabled { get; init; }
    // agents.endWhenIdle.enabled (#5650): the host ends a session launched with --end-when-idle once it is idle (EndWhenIdleService).
    public bool EndWhenIdleEnabled { get; init; }
    // Whether the person stated it: launched reviewers are ended when idle unless it is stated false (Chief S53 ruling, Dec 13).
    public bool EndWhenIdleSet { get; init; }
    // The host's idle end, for --end-when-idle and reviewer sessions alike: on unless the person states agents.endWhenIdle.enabled false
    // (Chief S54, Dec 16: an opt-in left off on a target host silently kept every --end-when-idle headless session alive).
    public bool IdleEndOn => !EndWhenIdleSet || EndWhenIdleEnabled;
    // agents.headless.copilot (docs/design/session-adoption.md section 4): the person's switch that admits new headless
    // Copilot launches and adoptions on this host. On unless stated false (owner, Dec 15: headless is the default); turning it
    // off never strands an inbox-owned or adopting session.
    public bool HeadlessCopilot { get; init; }
    // agents.headless.claude (CK2): the same switch for headless Claude launches (a keeper running `claude -p`). OFF unless
    // stated true, whatever agents.enabled says: a headless Claude session has not been run end to end on a real machine,
    // and nothing routes its permission questions to a person yet. Nothing reads it yet either: no launch is admitted by it.
    public bool HeadlessClaude { get; init; }
    // agents.headless.forms (L1, Eng R5 Dec 18): the person's switch for the forms a headless session's agent may open. On unless
    // stated false; set at the machine only (config set), never by manage.agents.set; read at each keeper registration.
    public bool HeadlessForms { get; init; } = true;
    // agents.roster.shareMetadata (#4972 R4a-0; docs/protocol/fleet-registry-extension.md, consent): the person's consent to publish
    // session metadata groups. Off unless stated true, whatever agents.restrictions says; read fresh for each publish.
    public bool RosterShareMetadata { get; init; }
    // agents.headless.cancelStuckTurns (FABLE-TURNS-REVIEW step 9; owner decision 3, Dec 16: on by default): the host cancels a headless
    // turn left open with mail held behind it and nothing running (StuckTurnCancelService). Unstated is on; stated false or null is off.
    public bool? CancelStuckTurns { get; init; }
    public bool StuckTurnCancelOn => CancelStuckTurns != false;
    // agents.reviewClaims (#6894): how old a dead reader's review claim is before it is released (ReviewClaimSweeper), and the
    // verdict folder it reads, never writes, to prove no verdict was posted; unset, nothing is released.
    public int ReviewClaimMinutes { get; init; } = ReviewClaimSweeper.DefaultMinutes;
    public string? ReviewVerdictFolder { get; init; }
    // agents.reviewClaims.relaunchWorkspace (#6894 P2b): the workspace a released claim's reader is relaunched in; unset, none is.
    public string? ReviewRelaunchWorkspace { get; init; }
    // agents.reviewClaims.escalateRole (#6894 P2c): the catalog role whose seat holder is told of a claim that died twice; unset, none is.
    public string? ReviewEscalateRole { get; init; }
    public FleetRoleLaunchPolicy FleetRoleLaunch { get; init; } = FleetRoleLaunchPolicy.Off;
    public IReadOnlyList<string> FleetWorkspaces { get; init; } = [];
    public int CredentialDays { get; init; } = DefaultCredentialDays;
    public string IssueLaunched { get; init; } = ScopeNone;
    public string IssueAdopted { get; init; } = ScopeNone;
    public bool OutboundRemote { get; init; }
    public bool OutboundAllowAgentLaunchedToLaunch { get; init; }
    public AgentInboundPolicy InboundLocal { get; init; } = AgentInboundPolicy.Off;
    public AgentInboundPolicy InboundRemote { get; init; } = AgentInboundPolicy.Off;
    public IReadOnlyList<string> ExcludedSessions { get; init; } = [];
    public IReadOnlyList<string> ExcludedWorkspaces { get; init; } = [];
    // A session is excluded by its id and nothing else: never by a title or a fleet name.
    public bool Excludes(string session) => ExcludedSessions.Contains(session, StringComparer.OrdinalIgnoreCase);
    // The role names that count as coordinators for resume (#4318), set only by the person; empty means resume is off.
    public IReadOnlyList<string> ResumeRoles { get; init; } = [];
    // agents.chiefRole (#6860): the coordinator role, set only by the person, whose sessions are the Chief; null means nobody is.
    // It moves to FleetRoleAccountPolicy.ChiefRole when the account store ships.
    public string? ChiefRole { get; init; }
    // agents.chiefWake (S59, owner Jan 1, 2027): minutes between the host's wakes of the seated Chief (ChiefWake); 0 is off.
    public int ChiefWake { get; init; }
    public string? ChiefWakeProblem { get; init; }
    // agents.compactionCapAlert (#10391): the roles whose sessions on this host are alerted when a session reaches the compaction cap; empty: none.
    public IReadOnlyList<string> CompactionCapAlert { get; init; } = [];
    public AgentPolicyLimits Limits { get; init; } = AgentPolicyLimits.Default;
    // agents.restrictions (#6382): Phase 1 defaults the policy gates (grants, allow-lists, pins, caller checks) off; "on" restores them.
    // The own-account boundary and the kill switches never depend on it. A bad value is the Phase-1 default "off", and is said (#6840).
    public bool Restrictions { get; init; }

    // "prefix" or "none"; the design forces the prefix for cross-account, so prefix is the default.
    public string Label { get; init; } = "prefix";

    public static (AgentPolicy Policy, IReadOnlyList<string> Problems) Read(JsonElement? section)
    {
        var problems = new List<string>();
        if (section is not { } s) { return (Default, problems); }
        // A stated null is not an absent section: it reads as off, as it always has.
        if (s.ValueKind == JsonValueKind.Null) { return (Off, problems); }
        if (s.ValueKind != JsonValueKind.Object) { return Denied(problems, "agents is not an object"); }
        var policy = Off;
        JsonElement? launchLimits = null;
        var inboundLocal = AgentInboundPolicy.Off;
        var inboundRemote = AgentInboundPolicy.Off;
        var headlessStated = false;
        foreach (var p in s.EnumerateObject())
        {
            switch (p.Name)
            {
                case "enabled": policy = policy with { Enabled = Switch(p.Value, "agents.enabled", problems) }; break;
                case "restrictions": policy = policy with { Restrictions = Choice(p.Value, "agents.restrictions", ["off", "on"], "off", problems) == "on" }; break;
                case "fleetRoleLaunch":
                    policy = policy with { FleetRoleLaunch = FleetRoleLaunchPolicy.Read(p.Value, problems) };
                    break;
                case "fleet":
                    if (!Object(p.Value, "agents.fleet", problems, out var fleet)) { return Denied(problems); }
                    foreach (var f in fleet.EnumerateObject())
                    {
                        if (f.Name == "workspaces") { policy = policy with { FleetWorkspaces = Strings(f.Value, "agents.fleet.workspaces", problems) ?? [] }; }
                        else { Unknown($"agents.fleet.{f.Name}", problems); }
                    }
                    break;
                case "fleetLaunch":
                    if (!Object(p.Value, "agents.fleetLaunch", problems, out var fleetLaunch)) { return Denied(problems); }
                    foreach (var f in fleetLaunch.EnumerateObject())
                    {
                        if (f.Name == "enabled") { policy = policy with { FleetLaunchEnabled = Bool(f.Value, "agents.fleetLaunch.enabled", problems) }; }
                        else { Unknown($"agents.fleetLaunch.{f.Name}", problems); }
                    }
                    break;
                case "headless":
                    if (!Object(p.Value, "agents.headless", problems, out var headless)) { return Denied(problems); }
                    foreach (var h in headless.EnumerateObject())
                    {
                        if (h.Name == "copilot") { policy = policy with { HeadlessCopilot = Bool(h.Value, "agents.headless.copilot", problems) }; headlessStated = true; }
                        // Its own value and nothing of Copilot's: stating claude leaves copilot unstated, still following agents.enabled.
                        else if (h.Name == "claude") { policy = policy with { HeadlessClaude = Bool(h.Value, "agents.headless.claude", problems) }; }
                        else if (h.Name == "forms") { policy = policy with { HeadlessForms = Bool(h.Value, "agents.headless.forms", problems) }; }
                        else if (h.Name == "cancelStuckTurns") { policy = policy with { CancelStuckTurns = Bool(h.Value, "agents.headless.cancelStuckTurns", problems) }; }
                        else { Unknown($"agents.headless.{h.Name}", problems); }
                    }
                    break;
                case "roster":
                    if (!Object(p.Value, "agents.roster", problems, out var roster)) { return Denied(problems); }
                    // Consent holds only when the whole section is well formed: any problem in it shares nothing.
                    var rosterProblems = problems.Count;
                    var shareMetadata = false;
                    foreach (var r in roster.EnumerateObject())
                    {
                        if (r.Name == "shareMetadata") { shareMetadata = Bool(r.Value, "agents.roster.shareMetadata", problems); }
                        else { Unknown($"agents.roster.{r.Name}", problems); }
                    }
                    policy = policy with { RosterShareMetadata = shareMetadata && problems.Count == rosterProblems };
                    break;
                case "endWhenIdle":
                    if (!Object(p.Value, "agents.endWhenIdle", problems, out var endWhenIdle)) { return Denied(problems); }
                    foreach (var e in endWhenIdle.EnumerateObject())
                    {
                        if (e.Name == "enabled") { policy = policy with { EndWhenIdleEnabled = Bool(e.Value, "agents.endWhenIdle.enabled", problems), EndWhenIdleSet = true }; }
                        else { Unknown($"agents.endWhenIdle.{e.Name}", problems); }
                    }
                    break;
                case "launch":
                    if (!Object(p.Value, "agents.launch", problems, out var launch)) { return Denied(problems); }
                    foreach (var l in launch.EnumerateObject())
                    {
                        if (l.Name == "enabled") { policy = policy with { LaunchEnabled = Switch(l.Value, "agents.launch.enabled", problems) }; }
                        else { Unknown($"agents.launch.{l.Name}", problems); }
                    }
                    break;
                case "credentialDays": policy = policy with { CredentialDays = Int(p.Value, "agents.credentialDays", 1, DefaultCredentialDays, DefaultCredentialDays, problems) }; break;
                case "label":
                    policy = policy with { Label = Choice(p.Value, "agents.label", ["prefix", "none"], "prefix", problems) };
                    break;
                case "links":
                    if (p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() != 0) { problems.Add("agents.links must be an empty list in this version; ignored"); }
                    break;
                case "issue":
                    if (!Object(p.Value, "agents.issue", problems, out var issue)) { return Denied(problems); }
                    var scopes = new[] { ScopeNone, ScopeRead, ScopeReadReply, ScopeReadReplyLaunch };
                    foreach (var i in issue.EnumerateObject())
                    {
                        if (i.Name == "launched") { policy = policy with { IssueLaunched = Choice(i.Value, "agents.issue.launched", scopes, ScopeNone, problems) }; }
                        else if (i.Name == "adopted") { policy = policy with { IssueAdopted = Choice(i.Value, "agents.issue.adopted", scopes, ScopeNone, problems) }; }
                        else { Unknown($"agents.issue.{i.Name}", problems); }
                    }
                    break;
                case "outbound":
                    if (!Object(p.Value, "agents.outbound", problems, out var outbound)) { return Denied(problems); }
                    foreach (var o in outbound.EnumerateObject())
                    {
                        if (o.Name == "remote") { policy = policy with { OutboundRemote = Bool(o.Value, "agents.outbound.remote", problems) }; }
                        else if (o.Name == "allowAgentLaunchedToLaunch") { policy = policy with { OutboundAllowAgentLaunchedToLaunch = Bool(o.Value, "agents.outbound.allowAgentLaunchedToLaunch", problems) }; }
                        else { Unknown($"agents.outbound.{o.Name}", problems); }
                    }
                    break;
                case "inbound":
                    if (!Object(p.Value, "agents.inbound", problems, out var inbound)) { return Denied(problems); }
                    foreach (var i in inbound.EnumerateObject())
                    {
                        if (i.Name is "local" or "remote")
                        {
                            if (!Object(i.Value, $"agents.inbound.{i.Name}", problems, out var side)) { return Denied(problems); }
                            var parsed = ReadInbound(side, $"agents.inbound.{i.Name}", i.Name == "remote", problems);
                            if (i.Name == "local") { inboundLocal = parsed; } else { inboundRemote = parsed; }
                        }
                        else if (i.Name == "exclude")
                        {
                            if (!Object(i.Value, "agents.inbound.exclude", problems, out var exclude)) { return Denied(problems); }
                            foreach (var e in exclude.EnumerateObject())
                            {
                                if (e.Name == "sessions")
                                {
                                    // Anything but a session id may have been meant to keep a session out of reach and would match
                                    // none, so the policy is off. The entry itself is not repeated into the log.
                                    var ids = Strings(e.Value, "agents.inbound.exclude.sessions", problems, keep: int.MaxValue);
                                    if (ids is null || !ids.All(FleetSessionId.IsCanonical)) { return Denied(problems, "agents.inbound.exclude.sessions holds session ids only (lowercase UUIDs, 8-4-4-4-12)"); }
                                    policy = policy with { ExcludedSessions = ids };
                                }
                                else if (e.Name == "workspaces")
                                {
                                    // An exclusion that cannot be read fails closed, like sessions: an empty list would admit what it meant to keep out.
                                    var names = Strings(e.Value, "agents.inbound.exclude.workspaces", problems, keep: int.MaxValue);
                                    if (names is null) { return Denied(problems); }
                                    policy = policy with { ExcludedWorkspaces = names };
                                }
                                else { Unknown($"agents.inbound.exclude.{e.Name}", problems); }
                            }
                        }
                        else { Unknown($"agents.inbound.{i.Name}", problems); }
                    }
                    break;
                case "resume":
                    if (!Object(p.Value, "agents.resume", problems, out var resume)) { return Denied(problems); }
                    foreach (var r in resume.EnumerateObject())
                    {
                        if (r.Name != "roles") { Unknown($"agents.resume.{r.Name}", problems); continue; }
                        var roles = Strings(r.Value, "agents.resume.roles", problems);
                        if (roles is not null && roles.All(role => System.Text.RegularExpressions.Regex.IsMatch(role, "^[A-Za-z0-9-]{1,64}$"))) { policy = policy with { ResumeRoles = roles }; }
                        else if (roles is not null) { problems.Add("agents.resume.roles: a role is letters, digits and hyphens, up to 64"); }
                    }
                    break;
                case "reviewClaims":
                    if (!Object(p.Value, "agents.reviewClaims", problems, out var reviewClaims)) { return Denied(problems); }
                    foreach (var r in reviewClaims.EnumerateObject())
                    {
                        if (r.Name == "timeoutMinutes") { policy = policy with { ReviewClaimMinutes = Int(r.Value, "agents.reviewClaims.timeoutMinutes", 5, 1440, ReviewClaimSweeper.DefaultMinutes, problems) }; }
                        else if (r.Name == "verdictFolder" && r.Value.ValueKind == JsonValueKind.String && Path.IsPathFullyQualified(r.Value.GetString()!))
                        { policy = policy with { ReviewVerdictFolder = r.Value.GetString() }; }
                        else if (r.Name == "verdictFolder") { problems.Add("agents.reviewClaims.verdictFolder is not a full folder path; no review claim is released"); }
                        else if (r.Name == "relaunchWorkspace" && r.Value.ValueKind == JsonValueKind.String && r.Value.GetString() is { Length: > 0 } relaunchIn)
                        { policy = policy with { ReviewRelaunchWorkspace = relaunchIn }; }
                        else if (r.Name == "relaunchWorkspace") { problems.Add("agents.reviewClaims.relaunchWorkspace is not a workspace name; no reader is relaunched"); }
                        else if (r.Name == "escalateRole" && r.Value.ValueKind == JsonValueKind.String && r.Value.GetString() is { } escalateTo && !string.IsNullOrWhiteSpace(escalateTo))
                        { policy = policy with { ReviewEscalateRole = escalateTo }; }
                        else if (r.Name == "escalateRole") { problems.Add("agents.reviewClaims.escalateRole is not a role name; no review claim is escalated"); }
                        else { Unknown($"agents.reviewClaims.{r.Name}", problems); }
                    }
                    break;
                case "chiefRole":
                    if (p.Value.ValueKind == JsonValueKind.String && LaunchProtocol.IsRole(p.Value.GetString())) { policy = policy with { ChiefRole = p.Value.GetString() }; }
                    else { problems.Add("agents.chiefRole is one coordinator role name (letters, digits and hyphens, up to 64); nobody is the Chief"); }
                    break;
                case "chiefWake":
                    // Its own problem, never a section problem: a bad value turns only the wake off, not agents.* (PR #10771 review).
                    if (p.Value.ValueKind == JsonValueKind.Null) { break; }
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var wake)
                        && (wake == 0 || wake is >= AgentBridge.Host.ChiefWake.MinMinutes and <= AgentBridge.Host.ChiefWake.MaxMinutes)) { policy = policy with { ChiefWake = wake }; }
                    else { policy = policy with { ChiefWakeProblem = $"agents.chiefWake is not 0 or a whole number from {AgentBridge.Host.ChiefWake.MinMinutes} to {AgentBridge.Host.ChiefWake.MaxMinutes}; the Chief wake is off" }; }
                    break;
                case "compactionCapAlert":
                    var alerted = Strings(p.Value, "agents.compactionCapAlert", problems);
                    if (alerted is not null && alerted.All(LaunchProtocol.IsRole)) { policy = policy with { CompactionCapAlert = alerted }; }
                    else if (alerted is not null) { problems.Add("agents.compactionCapAlert: a role is letters, digits and hyphens, up to 64; nobody is alerted"); }
                    break;
                case "limits":
                    if (!Object(p.Value, "agents.limits", problems, out var limits)) { return Denied(problems); }
                    launchLimits = limits;
                    policy = policy with { Limits = AgentPolicyLimits.Read(limits, problems) };
                    break;
                default: Unknown($"agents.{p.Name}", problems); break;
            }
        }
        // Phase 1: unstated switches are on while restrictions are off, and off when they are on; a stated value always stands.
        var stated = s.TryGetProperty("launch", out var launchSection) && launchSection.ValueKind == JsonValueKind.Object && launchSection.TryGetProperty("enabled", out _);
        if (!policy.Restrictions)
        {
            if (!s.TryGetProperty("enabled", out _)) { policy = policy with { Enabled = true }; }
            if (!stated) { policy = policy with { LaunchEnabled = true }; }
        }
        // Headless is the default (owner, Dec 15): unstated, it follows agents.enabled, so a host with agents off
        // never admits a headless session it did not state; a stated value always stands.
        if (!headlessStated) { policy = policy with { HeadlessCopilot = policy.Enabled }; }
        // Phase 1 (#6382): with restrictions off a missing limit is its built-in default; a stated bad value is still a problem.
        var parsedLimits = AgentLaunchLimits.Read(launchLimits, policy.LaunchEnabled && policy.Restrictions, problems);
        return (policy with { InboundLocal = inboundLocal, InboundRemote = inboundRemote, Limits = policy.Limits with { Launch = parsedLimits } }, problems);
    }

    static AgentInboundPolicy ReadInbound(JsonElement side, string path, bool remote, List<string> problems)
    {
        var result = AgentInboundPolicy.Off;
        foreach (var p in side.EnumerateObject())
        {
            var key = $"{path}.{p.Name}";
            switch (p.Name)
            {
                case "fromMachines" when remote:
                    // "any" is a wide grant, so it is only accepted spelled out; the narrowest reading is none.
                    result = result with { FromMachines = p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "any" ? ["any"] : Strings(p.Value, key, problems) ?? [] };
                    break;
                case "read": result = result with { Read = Choice(p.Value, key, ["any", "agent-launched", "none"], "none", problems) }; break;
                case "reply": result = result with { Reply = Choice(p.Value, key, ["forced-ask", "agent-launched", "none"], "none", problems) }; break;
                case "gate": result = result with { Gate = Choice(p.Value, key, ["off", "quiet", "push"], "off", problems) }; break;
                case "allowAllTargets": result = result with { AllowAllTargets = AllowAll(p.Value, key, problems) }; break;
                case "coordinationGroups": result = result with { CoordinationGroups = Groups(p.Value, key, problems) }; break;
                case "launch": result = result with { Launch = Launch(p.Value, key, problems) }; break;
                default: Unknown(key, problems); break;
            }
        }
        return result;
    }

    // false (the default) or { "workspaces": "same" | "any" }.
    static string? AllowAll(JsonElement v, string key, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.False || v.ValueKind == JsonValueKind.Null) { return null; }
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("workspaces", out var w) && w.ValueKind == JsonValueKind.String && w.GetString() is "same" or "any") { return w.GetString(); }
        problems.Add($"{key} is not false or {{ \"workspaces\": \"same\" or \"any\" }}; it is false");
        return null;
    }

    // false (the default) or { maxHours 4..24, perMemberPerDay, perGroupPerMinute }; all three are required.
    static AgentCoordinationGroups? Groups(JsonElement v, string key, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.False || v.ValueKind == JsonValueKind.Null) { return null; }
        if (v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("maxHours", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var hours) && hours is >= 4 and <= 24
            && v.TryGetProperty("perMemberPerDay", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var perDay) && perDay >= 1
            && v.TryGetProperty("perGroupPerMinute", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var perMinute) && perMinute >= 1
            && v.EnumerateObject().Count() == 3)
        {
            return new AgentCoordinationGroups(hours, perDay, perMinute);
        }
        problems.Add($"{key} is not false or {{ maxHours 4 to 24, perMemberPerDay, perGroupPerMinute }} with whole numbers from 1; it is false");
        return null;
    }

    // false (the default) or { workspaces: "approved" | [labels], permissions: "ask", agents: [ids], profiles: [names] }.
    static AgentLaunchGrant? Launch(JsonElement v, string key, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.False || v.ValueKind == JsonValueKind.Null) { return null; }
        if (v.ValueKind != JsonValueKind.Object) { problems.Add($"{key} is not false or an object; it is false"); return null; }
        IReadOnlyList<string> workspaces = [];
        IReadOnlyList<string> agents = [];
        IReadOnlyList<string> profiles = [];
        var allowAllLaunch = false;
        var ok = true;
        foreach (var p in v.EnumerateObject())
        {
            var k = $"{key}.{p.Name}";
            switch (p.Name)
            {
                case "workspaces":
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "approved") { workspaces = ["approved"]; }
                    else if (Strings(p.Value, k, problems) is { } labels) { workspaces = labels; }
                    else { ok = false; }
                    break;
                // An unattended launch is ask only; allowAll is a gated launch, never a standing grant.
                case "permissions":
                    if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != "ask") { problems.Add($"{k} is not \"ask\"; the launch grant is off"); ok = false; }
                    break;
                case "agents": if (Strings(p.Value, k, problems) is { } a) { agents = a; } else { ok = false; } break;
                case "profiles": if (Strings(p.Value, k, problems) is { } pr) { profiles = pr; } else { ok = false; } break;
                case "allowAllLaunch":
                    allowAllLaunch = Bool(p.Value, k, problems);
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { ok = false; }
                    break;
                default: Unknown(k, problems); break;
            }
        }
        if (!v.TryGetProperty("permissions", out _)) { problems.Add($"{key}.permissions must be stated as \"ask\"; the launch grant is off"); ok = false; }
        return ok && workspaces.Count > 0 ? new AgentLaunchGrant(workspaces, agents, profiles, allowAllLaunch) : null;
    }

    static (AgentPolicy, IReadOnlyList<string>) Denied(List<string> problems, string? why = null)
    {
        if (why is not null) { problems.Add(why); }
        problems.Add(DeniedProblem);
        return (Off, problems);
    }

    const string DeniedProblem = "agents: the agents policy is off until this is fixed; agent.send and non-fleet Home Assistant launches carry on; HA fleet launches require readable policy";
    const string LaunchRefused = "; agent launch is refused";

    // #9067: a problem that turns the agents policy off or refuses agent launch, so it still refuses with restrictions off. The rest
    // (an unknown key, a value read the narrower way) is said in config show but no longer refuses a launch while restrictions are off.
    public static bool Fatal(string problem) => problem == DeniedProblem || problem.EndsWith(LaunchRefused, StringComparison.Ordinal);

    static bool Object(JsonElement v, string path, List<string> problems, out JsonElement obj)
    {
        obj = v;
        if (v.ValueKind == JsonValueKind.Object) { return true; }
        problems.Add($"{path} is not an object");
        return false;
    }

    static void Unknown(string path, List<string> problems) => problems.Add($"{path} is not a setting; ignored");

    static bool Bool(JsonElement v, string path, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.True) { return true; }
        if (v.ValueKind != JsonValueKind.False && v.ValueKind != JsonValueKind.Null) { problems.Add($"{path} is not true or false, so it is false"); }
        return false;
    }

    // #9075: a malformed agents.enabled or agents.launch.enabled is a settings problem that refuses launch, not a silent kill switch;
    // an explicit false stays the kill switch.
    static bool Switch(JsonElement v, string path, List<string> problems)
    {
        var before = problems.Count;
        var on = Bool(v, path, problems);
        if (problems.Count > before) { problems[^1] += LaunchRefused; }
        return on;
    }

    static string Choice(JsonElement v, string path, string[] allowed, string fallback, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.String && v.GetString() is { } s && allowed.Contains(s)) { return s; }
        if (v.ValueKind != JsonValueKind.Null) { problems.Add($"{path} is not one of {string.Join(", ", allowed)}, so it is {fallback}"); }
        return fallback;
    }

    internal static int Int(JsonElement v, string path, int min, int max, int fallback, List<string> problems)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= min && n <= max) { return n; }
        if (v.ValueKind != JsonValueKind.Null) { problems.Add($"{path} is not a whole number from {min} to {max}, so it is {fallback}"); }
        return fallback;
    }

    // keep bounds a list that grants: a name past it grants nothing. An exclude list denies, so it is never cut:
    // a dropped name there would be reachable, with nothing said.
    static List<string>? Strings(JsonElement v, string path, List<string> problems, int keep = 64)
    {
        if (v.ValueKind == JsonValueKind.Array && v.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())))
        {
            return v.EnumerateArray().Select(e => e.GetString()!).Distinct().Take(keep).ToList();
        }
        problems.Add($"{path} is not a list of names, so it is empty");
        return null;
    }
}

public sealed record AgentInboundPolicy
{
    public static readonly AgentInboundPolicy Off = new();

    // Only inbound.remote has it: "any" or the machines named; empty reaches none.
    public IReadOnlyList<string> FromMachines { get; init; } = [];
    public string Read { get; init; } = "none";
    public string Reply { get; init; } = "none";
    public string Gate { get; init; } = "off";
    // null is off; otherwise "same" or "any".
    public string? AllowAllTargets { get; init; }
    public AgentCoordinationGroups? CoordinationGroups { get; init; }
    public AgentLaunchGrant? Launch { get; init; }
}

public sealed record AgentCoordinationGroups(int MaxHours, int PerMemberPerDay, int PerGroupPerMinute);

public sealed record AgentLaunchGrant(IReadOnlyList<string> Workspaces, IReadOnlyList<string> Agents, IReadOnlyList<string> Profiles,
    bool AllowAllLaunch = false);

public sealed record AgentPolicyLimits
{
    public static readonly AgentPolicyLimits Default = new();

    public int MaxDepth { get; init; } = 3;
    public int ConversationMessages { get; init; } = 20;
    public int ConversationMinutes { get; init; } = 60;
    public int PerPairPerMinute { get; init; } = 6;
    public int PerTargetPerMinute { get; init; } = 12;
    public AgentLaunchLimits Launch { get; init; } = AgentLaunchLimits.Default;
    public int LaunchesPerOriginPerHour => Launch.LaunchesPerOriginPerHour;
    public int LaunchesPerMachinePerHour => Launch.LaunchesPerMachinePerHour;

    internal static AgentPolicyLimits Read(JsonElement limits, List<string> problems)
    {
        var d = Default;
        var result = d;
        foreach (var p in limits.EnumerateObject())
        {
            var path = $"agents.limits.{p.Name}";
            switch (p.Name)
            {
                case "maxDepth": result = result with { MaxDepth = AgentPolicy.Int(p.Value, path, 1, d.MaxDepth, d.MaxDepth, problems) }; break;
                case "conversationMessages": result = result with { ConversationMessages = AgentPolicy.Int(p.Value, path, 1, d.ConversationMessages, d.ConversationMessages, problems) }; break;
                case "conversationMinutes": result = result with { ConversationMinutes = AgentPolicy.Int(p.Value, path, 1, d.ConversationMinutes, d.ConversationMinutes, problems) }; break;
                case "perPairPerMinute": result = result with { PerPairPerMinute = AgentPolicy.Int(p.Value, path, 1, d.PerPairPerMinute, d.PerPairPerMinute, problems) }; break;
                case "perTargetPerMinute": result = result with { PerTargetPerMinute = AgentPolicy.Int(p.Value, path, 1, d.PerTargetPerMinute, d.PerTargetPerMinute, problems) }; break;
                case "launchesPerOriginPerHour" or "launchesPerMachinePerHour" or "launchAttemptsPerOriginPerHour"
                    or "liveAgentLaunched" or "agentLaunchedIdleHours" or "fleetPerHour" or "liveFleetWorkers" or "raise": break;
                default: problems.Add($"{path} is not a setting; ignored"); break;
            }
        }
        return result;
    }
}
