// Bridge Protocol v1, launching: launch.options and session.launch. The contract is
// docs/protocol/v1-launch.md; these records mirror it and serialize to exactly that JSON with
// ProtocolJson.Options.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.Protocol;

public static partial class LaunchProtocol
{
    public const string Capability = "sessions.launch";
    public const string Options = "launch.options";
    // B2/B3 (#7697, #7698): a host that says this announces each change to what launch.options answers, as OptionsChanged, on the
    // channel that serves it and only to one whose hello asked for changes (as hello.changed). A client then asks again only when a
    // notice's version differs from the answer it holds; without it, it asks when the Launch page opens, as before. Never polled.
    public const string Notice = "launch.options.notice";
    public const string OptionsChanged = "launch.options.changed";
    public const string Launch = "session.launch";

    // The opening prompt. One request carries it whole, so it is bounded well inside a
    // message; a longer handover goes as an attachment (Copilot), as at the machine.
    public const int MaxPrompt = 16 * 1024;
    public const int MaxRequest = 20 * 1024;

    // Names a client sends back: an agent id, a workspace label, a session to resume, a
    // profile, and model, effort and context values. Each is matched against what
    // launch.options offered, so these bound only what a host has to read.
    public const int MaxName = 256;

    // What launch.options lists, and how long each entry may be.
    public const int MaxWorkspaces = 64;
    public const int MaxResumable = 50;
    public const int MaxChoices = 64;
    public const int MaxLabel = 120;
    public const int MaxOptionsBytes = 40 * 1024;

    public const string Ask = "ask";
    public const string AllowAll = "allowAll";

    // The launchers a host can start. Agency starts Copilot sessions, with an Agency profile.
    public static readonly IReadOnlyList<string> Agents = ["agency", "copilot", "claude", "codex"];

    // #8288 row 11: the kinds whose headless keeper sends a launch's attachments with its first prompt (staged into its inbox append). Any
    // other kind's headless launch with attachments is refused by name (NoHeadlessAttachments), never has them dropped.
    public static readonly IReadOnlyList<string> HeadlessAttachments = ["copilot"];
    public static string NoHeadlessAttachments(string kind) => $"headless {Cut(kind)} can't take attachments yet";

    // Null when the request can be acted on; otherwise why not, for a refused outcome. Whether
    // the values name something this machine offers is the host's (launch.options).
    public static string? Check(LaunchRequest launch, bool requireClaimDisplayRole = true)
    {
        if (CheckMcpProfiles(launch.McpProfiles) is { } profiles) { return profiles; }
        if (launch.FleetName is not null && (launch.Resume is not null || launch.Transfer is not null)) { return "fleetName is only for a new session"; }
        if (launch.Agent is { } agent && !Agents.Contains(agent, StringComparer.Ordinal)) { return $"unknown agent '{Cut(agent)}'; this protocol launches {string.Join(", ", Agents)}"; }
        if (launch.Headless == true && launch.Attachments is { Count: > 0 } && launch.Agent is { } kind && !HeadlessAttachments.Contains(kind, StringComparer.Ordinal))
        { return NoHeadlessAttachments(kind); }
        // A headless resume (ruling A) reopens an ended headless session; the host checks that it is one.
        if (launch.Headless == true && (launch.Agent != "copilot" || launch.Transfer is not null || launch.OneShot == true))
        { return "headless is only for a copilot session, new or resumed, without transfer or oneShot"; }
        foreach (var (name, value) in new[] { ("workspace", launch.Workspace), ("resume", launch.Resume), ("profile", launch.Profile), ("model", launch.Model), ("effort", launch.Effort), ("context", launch.Context) })
        {
            if (value is null) { continue; }
            if (Encoding.UTF8.GetByteCount(value) > MaxName) { return $"the {name} is longer than {MaxName} bytes"; }
            if (value.Any(char.IsControl)) { return $"the {name} holds control characters"; }
        }

        // Model, effort and context reach a command line, so they are refused outright unless
        // they look like what an agent names its own: never a space, a quote or a leading dash.
        foreach (var (name, value) in new[] { ("model", launch.Model), ("effort", launch.Effort), ("context", launch.Context) })
        {
            if (value is { Length: > 0 } && !IsTuning(value)) { return $"'{Cut(value)}' is not a {name} any agent offers"; }
        }
        // A role is matched exactly against launch.workerMcp and names MCP servers to start, so
        // only a plain name is taken.
        if (launch.Role is not null && !RoleName().IsMatch(launch.Role)) { return $"'{Cut(launch.Role)}' is not a role name; use letters, digits and hyphens, at most {MaxRole}"; }
        if (launch.CoordinatorRole is not null && !RoleName().IsMatch(launch.CoordinatorRole)) { return $"'{Cut(launch.CoordinatorRole)}' is not a coordinator role name; use letters, digits and hyphens, at most {MaxRole}"; }
        if (launch.CoordinatorRole is not null && (launch.Resume is not null || launch.Transfer is not null)) { return "a coordinator role is for a new session"; }
        if (launch.AgentScope is not null && launch.AgentScope != AgentProtocol.ScopeReadReplyLaunch)
        { return $"'{Cut(launch.AgentScope)}' is not an agent scope a launch can ask for; the only one is \"{AgentProtocol.ScopeReadReplyLaunch}\""; }
        if (launch.AgentScope is not null && (launch.Resume is not null || launch.Transfer is not null)) { return "an agent scope is for a new session"; }
        if (launch.SessionRole is not null)
        {
            if (launch.SessionRole != SessionRoles.OneShot) { return "unknown sessionRole; a launch may say only one-shot (a coordinator is given coordinatorRole)"; }
            if (launch.Resume is not null || launch.Transfer is not null) { return "sessionRole is only for a new session"; }
        }
        if (launch.DisplayRole is not null)
        {
            if (DisplayRoles.Known(launch.DisplayRole) is null) { return "unknown displayRole"; }
            if (launch.Resume is not null || launch.Transfer is not null) { return "displayRole is only for a new session"; }
        }
        if (launch.Claim is { } claim && (claim.Length is 0 or > 200 || claim.Any(char.IsControl)))
        { return "claim must be 1 to 200 characters without control characters"; }
        if (requireClaimDisplayRole && launch.Claim is not null && launch.DisplayRole is null) { return "claim requires displayRole"; }
        if (launch.Assignment is { } assignment)
        {
            if (launch.Claim is null) { return "assignment requires claim"; }
            if (!IsAssignment(assignment.Project, assignment.Repository, assignment.WorkItems, assignment.Prs))
            { return $"assignment holds ids only: a project, an owner/name repository and at most {MaxAssignmentReferences} distinct positive work item and PR numbers"; }
        }
        if (launch.Resume is not null && launch.Workspace is not null)
        {
            return "a resumed session reopens in its own folder; name a workspace or a session to resume, not both";
        }
        if (launch.Resume is { Length: 0 }) { return "the session to resume is empty"; }
        if (launch.Transfer is { } transfer)
        {
            if (launch.Resume is not null) { return "a transferred session is brought from another machine; name a session to resume or one to transfer, not both"; }
            // No silent fallback to the default workspace: the session's own folder is on the
            // other machine, and where it opens here is the person's choice.
            if (launch.Workspace is null) { return "a session from another machine has no folder here; name the workspace it opens in"; }
            if (TransferProtocol.Check(transfer) is { } bad) { return bad; }
        }
        if (launch.Workspace is { Length: 0 }) { return "the workspace is empty"; }
        if (launch.Permissions is { } p && p is not (Ask or AllowAll)) { return $"unknown permissions '{Cut(p)}'; use '{Ask}' or '{AllowAll}'"; }

        var attachments = launch.Attachments ?? [];
        if (attachments.Count > AttachmentLimits.PerReply) { return $"a launch carries at most {AttachmentLimits.PerReply} attachments"; }
        if (attachments.Any(a => a is null || !Attachments.IsId(a.Id))) { return "each attachment must be the UUID of one sent with attachment.start"; }
        if (attachments.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != attachments.Count) { return "the same attachment is in the launch twice"; }

        var prompt = launch.Prompt ?? "";
        if (Encoding.UTF8.GetByteCount(prompt) > MaxPrompt) { return $"the prompt is longer than {MaxPrompt / 1024} KiB; send the rest as an attachment or a reply once it has started"; }

        if (launch.OneShot == true && launch.FleetName is not null) { return "oneShot does not support fleetName"; }
        if (launch.OneShot == true && (launch.Agent != "copilot" || launch.Resume is not null || launch.Transfer is not null || Flatten(prompt).Length == 0))
        { return "oneShot requires an explicit new copilot session with a prompt"; }
        // The agent takes the prompt as its first input, so the rules for a reply hold: one
        // beginning with / or ! would run as a command on the machine, however many invisible
        // characters come first (Invisible).
        return Invisible.First(prompt) switch
        {
            '/' => "a prompt cannot start with /, which the agent would run as a command; type commands at the machine",
            '!' => "a prompt cannot start with !, which the agent would run as a shell command; type commands at the machine",
            _ => null,
        };
    }

    // endWhenIdle: the host's EndWhenIdleService acts on it unless agents.endWhenIdle.enabled is stated false (#5650 parity slice; the full policy is S13,
    // docs/design/native-launcher.md 4.6). It never ends a lead or a resumed session. Kept out of Check so request records stored before this rule still load.
    public static string? CheckEndWhenIdle(LaunchRequest launch)
    {
        if (launch.EndWhenIdle != true) { return null; }
        if (launch.Resume is not null || launch.Transfer is not null) { return "endWhenIdle is only for a new session"; }
        return launch.CoordinatorRole is not null || launch.DisplayRole == "lead" ? "endWhenIdle is refused for a lead" : null;
    }

    public static string? CheckMcpProfiles(IReadOnlyList<string>? profiles)
    {
        if (profiles is null) { return null; }
        if (profiles.Count > MaxChoices) { return $"mcpProfiles carries at most {MaxChoices} task profiles"; }
        if (profiles.Any(p => p is null || Encoding.UTF8.GetByteCount(p) > MaxName || p == "fleet-base" || !FleetProfileName().IsMatch(p)))
        { return "mcpProfiles must contain fleet task-profile names, not fleet-base"; }
        return profiles.Distinct(StringComparer.Ordinal).Count() == profiles.Count ? null : "mcpProfiles contains duplicate task profiles";
    }

    [GeneratedRegex(@"\Afleet-[a-z][a-z0-9-]*\z")]
    private static partial Regex FleetProfileName();

    // The prompt as it reaches the agent: every control character, line breaks included, and
    // the Unicode line and paragraph separators become spaces, and the ends are trimmed. A
    // command line holds one line, and an Enter inside it would submit part of the prompt.
    public static string Flatten(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt)) { return ""; }
        var b = new StringBuilder(prompt.Length);
        foreach (var c in prompt) { b.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c); }
        return b.ToString().Trim();
    }

    static string Cut(string value) => Limits.KeepStart(value, 64)!;

    public static bool IsTuning(string? value) => value is not null && !value.Any(char.IsControl) && Tuning().IsMatch(value);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:\[\]-]{0,127}$")]
    private static partial Regex Tuning();

    public const int MaxRole = 64;

    // roster-anchor.md: at most four assignment references a session.
    public const int MaxAssignmentReferences = 4;

    // One rule for every assignment a host takes: plain ids, never titles, branches or other text.
    public static bool IsAssignment(string? project, string? repository, IReadOnlyList<int>? workItems, IReadOnlyList<int>? prs) =>
        IsAssignmentName(project) && repository?.Split('/') is [var owner, var name] && IsAssignmentName(owner) && IsAssignmentName(name)
        && (workItems?.Count ?? 0) + (prs?.Count ?? 0) <= MaxAssignmentReferences && PositiveDistinct(workItems) && PositiveDistinct(prs);

    static bool IsAssignmentName(string? s) => s is { Length: > 0 and <= 100 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    static bool PositiveDistinct(IReadOnlyList<int>? n) => n is null || n.All(i => i > 0) && n.Distinct().Count() == n.Count;

    public static bool IsRole(string? value) => value is not null && RoleName().IsMatch(value);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,63}$")]
    private static partial Regex RoleName();
}

// session.launch. Request is the client's UUID for this press, with session.answer's
// semantics. Absent (or null) settings take the machine's defaults; an empty model, effort or
// context asks for the agent's own default, over the machine's.
public sealed record LaunchRequest
{
    public required string Request { get; init; }
    public bool? OneShot { get; init; }
    public string? Agent { get; init; }
    public string? Workspace { get; init; }
    public string? Resume { get; init; }
    public string? FleetName { get; init; }
    public string? Profile { get; init; }
    [Strict(Strictness.Security)]
    public IReadOnlyList<string>? McpProfiles { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Context { get; init; }
    public string? Permissions { get; init; }
    // The job a coordinator starts this worker for (letters, digits and hyphens). Only a launch
    // with a role has its MCP servers narrowed, to those launch.workerMcp lists for that role
    // (none when it lists none, except the slipgates messaging server, always kept); a launch without one is a person's and keeps their own.
    public string? Role { get; init; }
    // The role a PERSON gives a coordinator session they launch (the app's Role box; leads, Quality, SRE, the Chief). Not the worker role above:
    // it narrows no MCP servers. The host records it in the launch record, and only a person's launch can (an agent's or a script's is refused);
    // a later fleet.resume judges the caller by it (docs/design/agent-resume.md).
    public string? CoordinatorRole { get; init; }
    // The app's "May start agents" tick (#2777), a PERSON's launch only: the launched session gets the agent launch scope, read+reply+launch (the
    // only value), instead of read. The host refuses it unless its agent launch switch is on, and refuses an agent's or a script's launch carrying it.
    public string? AgentScope { get; init; }
    // What a new session is for, for the fleet roster (SessionRoles). Separate from Role: it narrows nothing and grants nothing.
    public string? SessionRole { get; init; }
    public string? DisplayRole { get; init; }
    public string? Prompt { get; init; }
    public IReadOnlyList<AttachmentRef>? Attachments { get; init; }
    // With sessions.transfer: a session from another machine, resumed here as one of its own
    // (docs/protocol/v1-transfer.md). Not with resume; needs workspace.
    public LaunchTransfer? Transfer { get; init; }
    public string? Claim { get; init; }
    // #9062: the committed work claim's ids (roster-contract.md `assignment`), typed so no host parses the opaque claim.
    // Only with a claim; the host records it with the launch for its assignment store. Grants and routes nothing.
    public LaunchAssignment? Assignment { get; init; }
    public bool? EndWhenIdle { get; init; }
    // Headless (inbox-contract §6, docs/design/session-adoption.md section 4): the session runs under a keeper over ACP, its input inbox-owned
    // from the start and its first prompt sent through the inbox, never typed. Only an explicit new Copilot session; the host admits it only
    // while its person-set agents.headless.copilot is on.
    public bool? Headless { get; init; }
    // #1008: with Allow all on Claude, the person's yes to its Bypass Permissions warning, signed by their device (TrustProtocol.Bypass).
    // Only through the relay, from a device launch.remoteFolderTrustDevices lists: a bad one is refused there, and on any other path it confirms nothing.
    [Strict(Strictness.Security)]
    public SignedCommand? Bypass { get; init; }
    // Set by the host only, once Bypass checks out: the device that gave it. In process only, so no client can claim it.
    [JsonIgnore]
    public string? BypassBy { get; init; }
    [JsonConverter(typeof(LaunchDeadlineConverter))]
    public DateTimeOffset? QueueDeadline { get; init; }
    [JsonConverter(typeof(LaunchDeadlineConverter))]
    public DateTimeOffset? FollowingDeadline { get; init; }
    // The catalog role whose seat this launch opens once its session registers (a fleet launch's seatRole), and its catalog kind.
    // In process only: never read from or written to any wire, so no client can name a seat through session.launch.
    [JsonIgnore]
    public string? SeatRole { get; init; }
    [JsonIgnore]
    public string? SeatClass { get; init; }
    // The exact full session id a fleet launch replaces (roster replaces); in process only, like SeatRole.
    [JsonIgnore]
    public string? Replaces { get; init; }
}

// session.launch's assignment (#9062): ids only, checked by LaunchProtocol.Check.
public sealed record LaunchAssignment
{
    public string? Project { get; init; }
    public string? Repository { get; init; }
    public IReadOnlyList<int>? WorkItems { get; init; }
    public IReadOnlyList<int>? Prs { get; init; }

    // By value: a stored assignment read back is the same assignment.
    public bool Equals(LaunchAssignment? other) => other is not null && Project == other.Project && Repository == other.Repository
        && (WorkItems ?? []).SequenceEqual(other.WorkItems ?? []) && (Prs ?? []).SequenceEqual(other.Prs ?? []);

    public override int GetHashCode() => HashCode.Combine(Project, Repository);
}

// Session: the session's id, once known (always with started). Launched: what it was started
// with, after the machine's defaults filled what the request left out.
public sealed record LaunchResult(LaunchOutcome Outcome, string? Reason = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    public string? Session { get; init; }
    public LaunchedWith? Launched { get; init; }
    // With unconfirmed or busy because a launched agent is asking whether to trust its folder:
    // that question (launch.trust).
    public TrustQuestion? Trust { get; init; }
}

// An outcome a client does not know reads as Unconfirmed: something may have started.
[UnknownAs(Unconfirmed)]
public enum LaunchOutcome { Started, Unconfirmed, Busy, Refused, Failed }

public sealed record LaunchedWith
{
    public required string Agent { get; init; }
    public bool? OneShot { get; init; }
    public string? Workspace { get; init; }
    public string? Resume { get; init; }
    public string? Cwd { get; init; }
    public bool? Worktree { get; init; }
    public string? Profile { get; init; }
    [Strict(Strictness.Security)]
    public IReadOnlyList<string>? McpProfiles { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Context { get; init; }
    [Strict(Strictness.Security)]
    public required string Permissions { get; init; }
    // For a transferred session: where it came from. Resume is its new id here.
    public LaunchedTransfer? Transfer { get; init; }
}

public sealed record LaunchedTransfer
{
    [Strict(Strictness.Identity)]
    public required string From { get; init; }
    public required string Session { get; init; }
    public required long Bytes { get; init; }
}

// launch.options' result: what session.launch can name on this machine now.
public sealed record LaunchOptions
{
    public IReadOnlyList<LaunchAgent> Agents { get; init; } = [];
    public IReadOnlyList<LaunchWorkspace> Workspaces { get; init; } = [];
    public IReadOnlyList<ResumableSession> Resumable { get; init; } = [];
    public required LaunchDefaults Defaults { get; init; }
    // Set when a launch now would be busy, saying why.
    public string? Busy { get; init; }
    // Set while the host's list of resumable sessions is still being read for the first time:
    // the other choices are complete, and a client lists again for the sessions.
    public bool? ResumablePending { get; init; }
    // Folder-trust questions launched agents are waiting on (launch.trust). Absent when none.
    public IReadOnlyList<TrustQuestion>? Trust { get; init; }
    // Set only when resumable sessions were left out of this answer (#1292), so a client can tell a
    // partial list from a full one. A count and a reason, never a title, folder or path.
    public ResumableIncomplete? ResumableIncomplete { get; init; }
    // Set when the host's agent launch switch is on (agents.enabled and agents.launch.enabled): a client may then offer the "May start agents" tick.
    public bool? AgentLaunch { get; init; }
    // Set when the host admits a headless Copilot launch now (its headless path is composed and agents.headless.copilot is on): a client may
    // then offer the Headless tick (headless on the launch).
    public bool? Headless { get; init; }
    // L1b: false beside an offered Headless tick while the person-set agents.headless.forms is off (an agent's forms are then cancelled);
    // absent otherwise, which a client reads as on.
    public bool? HeadlessForms { get; init; }
    // #8558: with Headless, the permissions a headless launch needs ("allowAll": a headless session cannot answer permission prompts). A
    // client offers the Headless tick only while these are picked.
    public string? HeadlessPermissions { get; init; }
    // #1008: true only for a caller whose yes to Claude's Bypass Permissions warning the host would take now (bypass on session.launch):
    // through the relay, from a person's device approved at the machine, with launch.remoteFolderTrust on. A client offers the warning only
    // then; a bypass from any other caller refuses the whole launch. Absent otherwise.
    public bool? Bypass { get; init; }
    // B3 (#7698): increases with each change within one host run (a restart may start it again, so any other value is a change).
    public int? Version { get; init; }
    // #9752: whether a launch may name a fleet name on this machine now (fleetNames.launchRule, read fresh; false when unreadable). Absent from
    // older hosts, which means on.
    public bool? FleetNames { get; init; }
}

// #7697 H2: launch.options' result when asked with ifVersion and what the host would answer now is exactly what it answered with
// that version in this run. The asker keeps the answer it holds.
public sealed record LaunchOptionsUnchanged
{
    public bool Unchanged => true;
    public required int Version { get; init; }
}

// launch.options.changed: what launch.options answers changed; Version is the answer's version now.
public sealed record LaunchOptionsChanged
{
    public required int Version { get; init; }
}

// Resumable sessions the host did not check in time. Reason is "deadline", the only value v1
// sends; a client treats any value the same. Omitted is at least 1: a record saying 0 or fewer
// is unreadable (absent, inside launch.options), as a count of nothing left out is no omission.
[JsonConverter(typeof(ResumableIncompleteConverter))]
public sealed record ResumableIncomplete
{
    public ResumableIncomplete(int omitted, string reason)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(omitted, 1);
        Omitted = omitted;
        Reason = reason ?? throw new ArgumentNullException(nameof(reason));
    }

    public int Omitted { get; }
    public string Reason { get; }
}

sealed class ResumableIncompleteConverter : JsonConverter<ResumableIncomplete>
{
    public override ResumableIncomplete Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var o = doc.RootElement;
        if (o.ValueKind != JsonValueKind.Object
            || !o.TryGetProperty("omitted", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var omitted) || omitted < 1
            || !o.TryGetProperty("reason", out var r) || r.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("not a resumableIncomplete");
        }
        return new ResumableIncomplete(omitted, r.GetString()!);
    }

    public override void Write(Utf8JsonWriter writer, ResumableIncomplete value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("omitted", value.Omitted);
        writer.WriteString("reason", value.Reason);
        writer.WriteEndObject();
    }
}

// One launcher. Models, efforts and contexts are the values it takes; none of them is the
// agent's own default, which a client offers as well and sends as "".
public sealed record LaunchAgent
{
    public bool? OneShot { get; init; }
    [Strict(Strictness.Identity)]
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required AgentKind Kind { get; init; }
    public IReadOnlyList<string> Models { get; init; } = [];
    public IReadOnlyList<string> Efforts { get; init; } = [];
    public IReadOnlyList<string> Contexts { get; init; } = [];
    public IReadOnlyList<string>? Profiles { get; init; }
    public LaunchTuning? Defaults { get; init; }
    // It takes attachments with the opening prompt (with sessions.attach).
    public bool? Attachments { get; init; }
    // It starts its session only on a first message, so a launch must carry a prompt.
    public bool? NeedsPrompt { get; init; }
}

public sealed record LaunchTuning
{
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Context { get; init; }
    public string? Profile { get; init; }
}

public sealed record LaunchWorkspace
{
    // What session.launch names it by.
    [Strict(Strictness.Identity)]
    public required string Label { get; init; }
    public required string Path { get; init; }
    // A new session here starts in a git worktree of its own.
    public bool? Isolate { get; init; }
}

public sealed record ResumableSession
{
    [Strict(Strictness.Identity)]
    public required string Id { get; init; }
    public required AgentKind Agent { get; init; }
    // The launcher that resumes it.
    [Strict(Strictness.Identity)]
    public required string Launcher { get; init; }
    public required string Title { get; init; }
    public string? Cwd { get; init; }
    public string? Workspace { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record LaunchDefaults
{
    public string? Agent { get; init; }
    public string? Workspace { get; init; }
    // What a launch runs with unless the person picks otherwise: never guessed.
    [Strict(Strictness.Security)]
    public required string Permissions { get; init; }
}

// `sessionRole` (#4745) in the fleet roster, never said by the session itself: `one-shot` is the launcher's word about a new
// session; `lead` is read from the coordinator role only a person's launch records (coordinatorRole). Absent is unknown. It
// comes from same-user-writable host state, untrusted wherever it is read.
// A forgeable (same-user-writable) field can only BLOCK, never UNLOCK.
public static class SessionRoles
{
    public const string OneShot = "one-shot";
    public const string Lead = "lead";
    // In the relay's ready when its roster allow-list takes sessionRole; an older relay refuses a whole record that carries it.
    public const string RelayCapability = "rosterSessionRole";
    public static string? Known(string? role) => role is OneShot or Lead ? role : null;
}

// Display-only launcher claims; never coordinator identity, lifecycle eligibility or permission.
public static class DisplayRoles
{
    public const string RelayCapability = "rosterDisplayRole";
    public static string? Known(string? role) => role is "lead" or "builder" or "reviewer" or "helper" ? role : null;
}
