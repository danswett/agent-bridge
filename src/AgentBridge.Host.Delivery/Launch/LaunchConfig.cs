using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// The launch section of the host's config.json (docs/host-config.md): which folders a session
// may be launched in, and the machine's defaults. Nothing here is approved until a person at
// the machine adds it: with no workspaces, nothing new can be launched, and only sessions
// whose folders are approved can be resumed.
public sealed record LaunchConfig
{
    public static readonly LaunchConfig Default = new();

    // false turns launching off on this machine: hello leaves sessions.launch out.
    public bool Enabled { get; init; } = true;
    // The section was refused (SectionOff), so whatever it chose, an agent's account among it, is unknown: resuming refuses too.
    public bool Unread { get; init; }
    public bool HiddenConsole { get; init; } = true;
    public IReadOnlyList<WorkspaceConfig> Workspaces { get; init; } = [];
    public string? DefaultWorkspace { get; init; }
    // "auto" (the first installed, in Launchers.All's order) or a launcher id.
    public string DefaultAgent { get; init; } = "auto";
    // What a launch that does not say gets: "allowAll" (no permission prompts; Phase 1, ui.md 6.15 rule 4, #7711) or "ask".
    public string Permissions { get; init; } = LaunchProtocol.AllowAll;
    public string WorktreeRoot { get; init; } = "~/repos/wt";
    // Managed worktrees per repository; 0 is no cap.
    public int WorktreeLimit { get; init; } = 10;
    // How long since this host made a worktree before the reclaimer may remove it once it is
    // finished (clean, detached, nothing ahead of its base, no live session in it).
    public double WorktreeIdleHours { get; init; } = 12;
    // Agency profiles to offer; empty offers every profile Agency lists.
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public string? DefaultProfile { get; init; }
    public int ResumeCount { get; init; } = 12;
    // launch.resumableKeep and resumableMinAgeDays (#6230, ResumableRetention): the newest Copilot sessions kept resumable,
    // and how long one past them must be quiet before it is archived. 0 is off. Until launch.resumableArchive, a pass only counts.
    public int ResumableKeep { get; init; }
    public double ResumableMinAgeDays { get; init; } = 14;
    public bool ResumableArchive { get; init; }
    // A retention value that was wrong, and so left as it was. Said (logged and shown), never one of Read's Problems: those
    // stop launching and resuming, and retention is not worth that.
    public IReadOnlyList<string> RetentionWarnings { get; init; } = [];
    public IReadOnlyDictionary<string, AgentConfig> Agents { get; init; } = new Dictionary<string, AgentConfig>();
    // launch.tokens (docs/design/agent-accounts.md): the machine's named tokens, names only.
    public IReadOnlyList<AgentToken> Tokens { get; init; } = [];
    // Moving ended sessions between this account's machines (docs/host-transfer.md).
    public TransferConfig Transfer { get; init; } = TransferConfig.Default;
    // Whether a person may answer a launched agent's folder-trust question from one of their
    // devices (launch.trust). Off unless a person at the machine turns it on: trusting a folder
    // lets the agent run what is in it.
    public bool RemoteFolderTrust { get; init; }
    // The devices, by id, a person approved at the machine to answer from: none until they do.
    public IReadOnlyList<string> RemoteFolderTrustDevices { get; init; } = [];
    // The GitHub login a Copilot or Agency launch must be made as (launch.copilotAccount). Unset asks only
    // that the credential spent be valid (#1518); quota never refuses (owner, Dec 13).
    public string? CopilotAccount { get; init; }
    // launch.copilotAuth (#6893): auto (default), pat or cli.
    public CopilotAuth CopilotAuth { get; init; } = CopilotAuth.Auto;
    public SessionJobCaps SessionCaps { get; init; } = new();
    // launch.workerMcp: for each role a coordinator may launch a worker as, the MCP servers (by
    // name, as in the person's own mcp-config.json) that worker keeps (#1525). A role not here
    // keeps none but the slipgates messaging server (WorkerMcp). Matched exactly, never by pattern.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> WorkerMcp { get; init; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    // launch.queue (Q5, #5551): agent launches kept waiting for their start turn, and how long one waits before it fails
    // queue-timeout; within LaunchStartQueue's caps of 32 and 10 minutes.
    public int QueueMax { get; init; } = LaunchStartQueue.MaximumQueued;
    public TimeSpan QueueWait { get; init; } = LaunchStartQueue.MaximumWait;

    public AgentConfig Agent(string id) => Agents.TryGetValue(id, out var a) ? a : AgentConfig.Default;

    // Reads the "launch" object. Problems are said, never thrown: an entry that is wrong is
    // left out, and a section that cannot be read turns launching off rather than guessing.
    // Such a section's problem, and only it, ends in SectionOff (SectionUnread).
    public const string SectionOff = "; launching is off";
    public static bool SectionUnread(IReadOnlyList<string> problems) => problems.Any(p => p.EndsWith(SectionOff, StringComparison.Ordinal));

    public static (LaunchConfig Config, IReadOnlyList<string> Problems) Read(JsonElement? launch)
    {
        var problems = new List<string>();
        var retention = new List<string>();
        if (launch is not { } l || l.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (l.ValueKind != JsonValueKind.Object) { return (Default with { Enabled = false, Unread = true }, ["launch is not an object" + SectionOff]); }
        try
        {
            var config = Default;
            if (Get(l, "enabled") is { } enabled) { config = config with { Enabled = Bool(enabled, "launch.enabled") }; }
            if (Get(l, "hiddenConsole") is { } hidden) { config = config with { HiddenConsole = Bool(hidden, "launch.hiddenConsole") }; }
            if (Get(l, "workspaces") is { } workspaces) { config = config with { Workspaces = ReadWorkspaces(workspaces, problems) }; }
            if (Get(l, "defaultWorkspace") is { } dw) { config = config with { DefaultWorkspace = Text(dw, "launch.defaultWorkspace") }; }
            if (Get(l, "defaultAgent") is { } da)
            {
                var agent = Text(da, "launch.defaultAgent") ?? "auto";
                if (agent != "auto" && !LaunchProtocol.Agents.Contains(agent)) { throw new FormatException($"launch.defaultAgent '{agent}' is not auto or one of {string.Join(", ", LaunchProtocol.Agents)}"); }
                config = config with { DefaultAgent = agent };
            }
            if (Get(l, "permissions") is { } p)
            {
                var permissions = Text(p, "launch.permissions") ?? LaunchProtocol.AllowAll;
                if (permissions is not (LaunchProtocol.Ask or LaunchProtocol.AllowAll)) { throw new FormatException($"launch.permissions is not '{LaunchProtocol.Ask}' or '{LaunchProtocol.AllowAll}'"); }
                config = config with { Permissions = permissions };
            }
            if (Get(l, "worktrees") is { } w)
            {
                if (w.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.worktrees is not an object"); }
                if (Get(w, "root") is { } root) { config = config with { WorktreeRoot = Text(root, "launch.worktrees.root") ?? config.WorktreeRoot }; }
                if (Get(w, "limit") is { } limit) { config = config with { WorktreeLimit = (int)Number(limit, "launch.worktrees.limit", 0, 1000, whole: true) }; }
                if (Get(w, "idleHours") is { } idle) { config = config with { WorktreeIdleHours = Number(idle, "launch.worktrees.idleHours", 0, 24 * 365) }; }
            }
            if (Get(l, "profiles") is { } profiles) { config = config with { Profiles = Strings(profiles, "launch.profiles") }; }
            if (Get(l, "defaultProfile") is { } dp) { config = config with { DefaultProfile = Text(dp, "launch.defaultProfile") }; }
            if (Get(l, "resumeCount") is { } rc) { config = config with { ResumeCount = (int)Number(rc, "launch.resumeCount", 0, LaunchProtocol.MaxResumable, whole: true) }; }
            // Retention is not worth turning launching off for: a bad value leaves it as it was.
            if (Get(l, "resumableKeep") is { } rk)
            {
                try
                {
                    var keep = (int)Number(rk, "launch.resumableKeep", 0, 1_000_000, whole: true);
                    if (keep is > 0 and < 50) { throw new FormatException("launch.resumableKeep is not 0 (off) or at least 50"); }
                    config = config with { ResumableKeep = keep };
                }
                catch (FormatException e) { retention.Add(e.Message + "; ignored"); }
            }
            if (Get(l, "resumableMinAgeDays") is { } ra)
            {
                try { config = config with { ResumableMinAgeDays = Number(ra, "launch.resumableMinAgeDays", 1, 36_500) }; }
                catch (FormatException e) { retention.Add(e.Message + "; ignored"); }
            }
            if (Get(l, "resumableArchive") is { } rar)
            {
                try { config = config with { ResumableArchive = Bool(rar, "launch.resumableArchive") }; }
                catch (FormatException e) { retention.Add(e.Message + "; ignored"); }
            }
            if (Get(l, "transfer") is { } tr) { config = config with { Transfer = ReadTransfer(tr) }; }
            if (Get(l, "copilotAccount") is { } ca) { config = config with { CopilotAccount = Text(ca, "launch.copilotAccount") }; }
            if (Once(l, "tokens", "launch") is { } tokens) { config = config with { Tokens = ReadTokens(tokens) }; }
            if (Get(l, "copilotAuth") is { } cau)
            {
                config = config with { CopilotAuth = Text(cau, "launch.copilotAuth") switch
                {
                    "auto" or null => CopilotAuth.Auto, "pat" => CopilotAuth.Pat, "cli" => CopilotAuth.Cli,
                    var other => throw new FormatException($"launch.copilotAuth '{other}' is not auto, pat or cli"),
                } };
            }
            if (Get(l, "sessionCaps") is { } caps)
            {
                if (caps.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.sessionCaps is not an object"); }
                config = config with { SessionCaps = new(
                    Get(caps, "cpuPercent") is { } cpu ? (int)Number(cpu, "launch.sessionCaps.cpuPercent", 0, 100, whole: true) : 0,
                    Get(caps, "memoryMiB") is { } memory ? (int)Number(memory, "launch.sessionCaps.memoryMiB", 0, int.MaxValue, whole: true) : 0) };
            }
            if (Get(l, "workerMcp") is { } wm)
            {
                if (wm.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.workerMcp is not an object"); }
                var roles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (var entry in wm.EnumerateObject())
                {
                    // A role that cannot be named on a launch could never match, so it is left out.
                    if (!LaunchProtocol.IsRole(entry.Name)) { problems.Add($"launch.workerMcp.{entry.Name} is not a role name (letters, digits, hyphens); ignored"); continue; }
                    roles[entry.Name] = Strings(entry.Value, $"launch.workerMcp.{entry.Name}");
                }
                config = config with { WorkerMcp = roles };
            }
            if (Get(l, "remoteFolderTrust") is { } rft) { config = config with { RemoteFolderTrust = Bool(rft, "launch.remoteFolderTrust") }; }
            if (Get(l, "queue") is { } q)
            {
                if (q.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.queue is not an object"); }
                if (Get(q, "maxQueued") is { } mq) { config = config with { QueueMax = (int)Number(mq, "launch.queue.maxQueued", 1, LaunchStartQueue.MaximumQueued, whole: true) }; }
                if (Get(q, "waitSeconds") is { } ws) { config = config with { QueueWait = TimeSpan.FromSeconds(Number(ws, "launch.queue.waitSeconds", 1, LaunchStartQueue.MaximumWait.TotalSeconds, whole: true)) }; }
            }
            if (Get(l, "remoteFolderTrustDevices") is { } rfd)
            {
                var ids = Strings(rfd, "launch.remoteFolderTrustDevices");
                foreach (var bad in ids.Where(i => !TransferProtocol.IsDeviceId(i))) { problems.Add($"launch.remoteFolderTrustDevices: '{bad}' is not a device id; ignored"); }
                config = config with { RemoteFolderTrustDevices = [.. ids.Where(TransferProtocol.IsDeviceId)] };
            }
            if (Once(l, "agents", "launch") is { } agents)
            {
                if (agents.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.agents is not an object"); }
                var map = new Dictionary<string, AgentConfig>(StringComparer.Ordinal);
                foreach (var entry in agents.EnumerateObject())
                {
                    if (!LaunchProtocol.Agents.Contains(entry.Name)) { problems.Add($"launch.agents.{entry.Name} is not an agent this host launches; ignored"); continue; }
                    if (map.ContainsKey(entry.Name)) { throw new FormatException($"launch.agents names {entry.Name} twice"); }
                    map[entry.Name] = ReadAgent(entry.Value, $"launch.agents.{entry.Name}");
                }
                config = config with { Agents = map };
            }
            return (retention.Count == 0 ? config : config with { RetentionWarnings = retention }, problems);
        }
        catch (FormatException e)
        {
            problems.Add(e.Message + SectionOff);
            return (Default with { Enabled = false, Unread = true }, problems);
        }
    }

    static List<WorkspaceConfig> ReadWorkspaces(JsonElement workspaces, List<string> problems)
    {
        if (workspaces.ValueKind != JsonValueKind.Array) { throw new FormatException("launch.workspaces is not an array"); }
        var list = new List<WorkspaceConfig>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        foreach (var w in workspaces.EnumerateArray())
        {
            var at = $"launch.workspaces[{i++}]";
            if (list.Count >= LaunchProtocol.MaxWorkspaces) { problems.Add($"{at} and after: at most {LaunchProtocol.MaxWorkspaces} workspaces; ignored"); break; }
            string? path = null, label = null;
            var isolate = false;
            if (w.ValueKind == JsonValueKind.String) { path = w.GetString(); }
            else if (w.ValueKind == JsonValueKind.Object)
            {
                path = Get(w, "path") is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;
                label = Get(w, "label") is { ValueKind: JsonValueKind.String } lb ? lb.GetString() : null;
                if (Get(w, "isolate") is { } iso)
                {
                    // A setting the person may have meant as on is never read as off: an entry
                    // whose isolate is not a boolean is not a place to launch at all.
                    if (iso.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { problems.Add($"{at}.isolate is not true or false; the workspace is left out"); continue; }
                    isolate = iso.ValueKind == JsonValueKind.True;
                }
            }
            if (string.IsNullOrWhiteSpace(path)) { problems.Add($"{at} has no path; left out"); continue; }
            var full = Folders.Expand(path);
            if (full is null) { problems.Add($"{at}.path is not an absolute path; left out"); continue; }
            label = string.IsNullOrWhiteSpace(label) ? Folders.DefaultLabel(full) : label.Trim();
            label = Limits.KeepStart(label, LaunchProtocol.MaxLabel)!;
            // Two entries under one label could not be told apart by a client: the first keeps
            // it, as agent-ha-bridge's Get-BridgeWorkspaceChoices does.
            if (!labels.Add(label)) { label = Limits.KeepStart($"{label} ({full})", LaunchProtocol.MaxLabel)!; labels.Add(label); }
            list.Add(new WorkspaceConfig(label, full, isolate));
        }
        return list;
    }

    static TransferConfig ReadTransfer(JsonElement t)
    {
        if (t.ValueKind != JsonValueKind.Object) { throw new FormatException("launch.transfer is not an object"); }
        var config = TransferConfig.Default;
        if (Get(t, "serve") is { } serve) { config = config with { Serve = Bool(serve, "launch.transfer.serve") }; }
        if (Get(t, "receive") is { } receive) { config = config with { Receive = Bool(receive, "launch.transfer.receive") }; }
        if (Get(t, "maxBytes") is { } max)
        {
            config = config with { MaxBytes = (long)Number(max, "launch.transfer.maxBytes", 1024 * 1024, TransferProtocol.MostBytes, whole: true) };
        }
        config = config with { MaxSourceBytes = config.MaxBytes * 10 };
        if (Get(t, "maxSourceBytes") is { } source)
        {
            config = config with { MaxSourceBytes = (long)Number(source, "launch.transfer.maxSourceBytes", config.MaxBytes, 20L * 1024 * 1024 * 1024, whole: true) };
        }
        return config;
    }

    static AgentConfig ReadAgent(JsonElement a, string at)
    {
        if (a.ValueKind != JsonValueKind.Object) { throw new FormatException($"{at} is not an object"); }
        var config = AgentConfig.Default;
        if (Get(a, "path") is { } path) { config = config with { Path = Text(path, $"{at}.path") }; }
        if (Get(a, "model") is { } model) { config = config with { Model = Text(model, $"{at}.model") }; }
        if (Get(a, "effort") is { } effort) { config = config with { Effort = Text(effort, $"{at}.effort") }; }
        if (Get(a, "context") is { } context) { config = config with { Context = Text(context, $"{at}.context") }; }
        if (Get(a, "models") is { } models) { config = config with { Models = Strings(models, $"{at}.models") }; }
        if (Get(a, "efforts") is { } efforts) { config = config with { Efforts = Strings(efforts, $"{at}.efforts") }; }
        if (Get(a, "contexts") is { } contexts) { config = config with { Contexts = Strings(contexts, $"{at}.contexts") }; }
        if (Get(a, "extraArgs") is { } extra) { config = config with { ExtraArgs = Strings(extra, $"{at}.extraArgs", unique: false) }; }
        if (Once(a, "account", at) is { } account) { config = config with { Account = ReadAccount(account, $"{at}.account") }; }
        return config;
    }

    // `{ "source": "login" }` or `{ "source": "token", "name": "<name>" }`, exactly those members.
    static AgentAccount ReadAccount(JsonElement a, string at)
    {
        if (a.ValueKind != JsonValueKind.Object) { throw new FormatException($"{at} is not an object"); }
        var members = a.EnumerateObject().Select(p => p.Name).ToList();
        // A member written twice is refused, never settled by whichever one the parser keeps (Copilot review, #7183).
        if (members.Count != members.Distinct(StringComparer.Ordinal).Count()) { throw new FormatException($"{at} names a member twice"); }
        var source = Get(a, "source") is { } s ? Text(s, $"{at}.source") : null;
        if (source == "login" && members.All(m => m == "source")) { return AgentAccount.StoredLogin; }
        if (source == "token" && members.All(m => m is "source" or "name") && Get(a, "name") is { } n && Name(n, $"{at}.name") is { } name)
        {
            return AgentToken.IsName(name) ? new(false, name) : throw new FormatException($"{at}.name is not a token name (1-64 of A-Za-z0-9 . _ -, never a token value)");
        }
        throw new FormatException($"{at} is not {{\"source\":\"login\"}} or {{\"source\":\"token\",\"name\":\"<name>\"}}");
    }

    // launch.tokens: names, agents and expected logins only; a value never appears here.
    static IReadOnlyList<AgentToken> ReadTokens(JsonElement t)
    {
        if (t.ValueKind != JsonValueKind.Array) { throw new FormatException("launch.tokens is not a list"); }
        var tokens = new List<AgentToken>();
        foreach (var e in t.EnumerateArray())
        {
            var at = $"launch.tokens[{tokens.Count}]";
            if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Any(p => p.Name is not ("name" or "agent" or "expectedLogin" or "note"))
                || e.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
            { throw new FormatException($"{at} is not an object of name, agent, expectedLogin and note, each at most once"); }
            var name = Get(e, "name") is { } n ? Name(n, $"{at}.name") : null;
            if (!AgentToken.IsName(name)) { throw new FormatException($"{at}.name is not a token name (1-64 of A-Za-z0-9 . _ -, never a token value)"); }
            // Windows credential targets ignore case, so `work` and `Work` would be one secret.
            if (tokens.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) { throw new FormatException($"launch.tokens names '{name}' twice"); }
            var agent = Get(e, "agent") is { } g ? Text(g, $"{at}.agent") : null;
            if (agent is null || !LaunchProtocol.Agents.Contains(agent)) { throw new FormatException($"{at}.agent is not one of {string.Join(", ", LaunchProtocol.Agents)}"); }
            var expected = Get(e, "expectedLogin") is { } login ? Text(login, $"{at}.expectedLogin") : null;
            if (expected is not null && !AgentToken.IsLogin(expected)) { throw new FormatException($"{at}.expectedLogin is not a GitHub login (1-39 of A-Za-z0-9 -, never a token value)"); }
            tokens.Add(new(name!, agent, expected)
            { Note = Get(e, "note") is { } note ? Text(note, $"{at}.note") : null });
        }
        return tokens;
    }

    // Absent and null are the same thing, as on the wire.
    static JsonElement? Get(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    // A member that chooses an account is read only when written once: a later null must not hide the first (Q16 on #10114).
    static JsonElement? Once(JsonElement o, string name, string at) =>
        o.EnumerateObject().Count(p => p.NameEquals(name)) > 1 ? throw new FormatException($"{at} names {name} twice") : Get(o, name);

    static bool Bool(JsonElement v, string at) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new FormatException($"{at} is not true or false"),
    };

    static string? Text(JsonElement v, string at)
    {
        if (v.ValueKind != JsonValueKind.String) { throw new FormatException($"{at} is not a string"); }
        var s = v.GetString()!.Trim();
        return s.Length == 0 ? null : s;
    }

    // Names are read as written: a padded name is refused, not trimmed into another secret's name.
    static string Name(JsonElement v, string at) =>
        v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException($"{at} is not a string");

    static double Number(JsonElement v, string at, double min, double max, bool whole = false)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || double.IsNaN(d) || d < min || d > max || (whole && d != Math.Floor(d)))
        {
            throw new FormatException($"{at} is not a {(whole ? "whole number" : "number")} from {min} to {max}");
        }
        return d;
    }

    static IReadOnlyList<string> Strings(JsonElement v, string at, bool unique = true)
    {
        if (v.ValueKind != JsonValueKind.Array) { throw new FormatException($"{at} is not an array of strings"); }
        var list = new List<string>();
        foreach (var s in v.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.String) { throw new FormatException($"{at} is not an array of strings"); }
            var text = unique ? s.GetString()!.Trim() : s.GetString()!;
            if (text.Length == 0 || (unique && list.Contains(text, StringComparer.Ordinal))) { continue; }
            list.Add(text);
            if (list.Count > LaunchProtocol.MaxChoices) { throw new FormatException($"{at} has more than {LaunchProtocol.MaxChoices} entries"); }
        }
        return list;
    }
}

// launch.transfer: whether this machine hands its ended sessions to the account's other
// machines (serve) and brings theirs in (receive), and how large a bundle may be: MaxBytes on
// the wire, compressed (agent-ha-bridge's newSession.transferMaxBytes, 25 MB, at most 200 MB),
// and MaxSourceBytes read from disk to make one (newSession.transferMaxSourceBytes, ten times
// that), which also bounds what a bundle may unpack to here.
public sealed record TransferConfig
{
    public static readonly TransferConfig Default = new();

    public bool Serve { get; init; } = true;
    public bool Receive { get; init; } = true;
    public long MaxBytes { get; init; } = TransferProtocol.DefaultMaxBytes;
    public long MaxSourceBytes { get; init; } = TransferProtocol.DefaultMaxBytes * 10;
}

// One approved folder. Path is absolute, as written (with ~ expanded); Isolate starts each new
// session in a git worktree of its own.
public sealed record WorkspaceConfig(string Label, string Path, bool Isolate);

// One launcher's settings. Model, effort and context are its defaults; the lists replace the
// built-in ones (Launchers). Agency reads Copilot's tuning, since that is the command line it
// passes on. ExtraArgs go on every launch's command line, as written: the person's own.
public sealed record AgentConfig
{
    public static readonly AgentConfig Default = new();

    public string? Path { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? Context { get; init; }
    public IReadOnlyList<string> Models { get; init; } = [];
    public IReadOnlyList<string> Efforts { get; init; } = [];
    public IReadOnlyList<string> Contexts { get; init; } = [];
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];
    // launch.agents.<id>.account (docs/design/agent-accounts.md): null keeps today's behaviour (Copilot: the user-level
    // COPILOT_GITHUB_TOKEN, offered for migration; others: their own sign-in).
    public AgentAccount? Account { get; init; }
}

// Where an agent's account comes from: its own stored login, or one named token from launch.tokens. Names only: a token's
// value lives in the OS credential store and never in settings.
public sealed record AgentAccount(bool Login, string? Token)
{
    public static readonly AgentAccount StoredLogin = new(true, null);
}

// One named token (launch.tokens): which agent it is for and, optionally, the login it must belong to. No value.
public sealed record AgentToken(string Name, string Agent, string? ExpectedLogin)
{
    // A person's own label for it; never a value.
    public string? Note { get; init; }

    // The credential-store target for a name, as an opaque key (Eng ruling Q1): built only from a validated name, never parsed.
    public string Target => "AgentBridge/agent-token/" + Name;

    // A name is never token-shaped (Q35 P1): a pasted value is refused here, so it is never stored, repeated or logged as a name.
    public static bool IsName(string? name) => name is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && !LooksLikeSecret(name);

    // The one way to log a name: a name as written, anything else withheld and never echoed.
    public static string LogName(string? name) => name is null ? "(no name)" : IsName(name) ? name : "(withheld: not a token name)";

    // A GitHub login (1-39 of A-Za-z0-9 and -) that is not token-shaped, so a pasted token is never kept or repeated as one (Q35 P1).
    public static bool IsLogin(string? login) => login is { Length: <= 39 } && IsName(login) && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    // The one way to show a configured login: as written when it is one, otherwise withheld.
    public static string LogLogin(string? login) => IsLogin(login) ? login! : "(withheld: not a login)";

    static readonly string[] SecretPrefixes = ["ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_", "sk-"];

    // A known token prefix, or a run of 32+ letters and digits mixing both (a key, hash or token body anywhere in it).
    static bool LooksLikeSecret(string name)
    {
        if (SecretPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) { return true; }
        int run = 0; bool letter = false, digit = false;
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c)) { run = 0; letter = digit = false; continue; }
            run++; letter |= char.IsAsciiLetter(c); digit |= char.IsAsciiDigit(c);
            if (run >= 32 && letter && digit) { return true; }
        }
        return false;
    }
}
