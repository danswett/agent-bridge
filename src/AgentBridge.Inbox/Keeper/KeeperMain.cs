using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Inbox.Keeper;

// The launch a keeper runs, as the host that spawned it wrote it on the keeper's command line. It needs no other trust: only the process the
// host spawned for this request and nonce can register (KeeperRegistration), so a keeper started by anyone else never starts a runtime.
// Exactly these flags, each once; anything else is refused, never guessed. Resume: the session a keeper spawned again after an app update loads
// (ACP session/load) instead of starting a new one. Effort, mode and context: what the keeper applies after the session starts (ACP session/set_config_option).
// Agent (CK1, X4): which runtime the keeper runs. Absent on the command line it is Copilot, so a Copilot keeper's command line is exactly
// what it was. Claude runs `claude -p` over stream-json (ClaudePermissions.Arguments). It is ask-only: nothing on its command line may
// approve a tool without the person, so "allowAll" is refused by name and never mapped to a bypass or skip-permissions flag; it takes no mode.
// Codex runs `codex app-server`; Plan (`--mode plan`, Codex only) starts its turns in Plan mode, an explicit launch
// choice (owner-approved Dec 16) because Codex asks its blocking questions only there and works differently in it. On a Copilot
// keeper `--mode` is Mode, the ACP mode it sets like effort and context; on a Codex keeper it is Plan, and only `plan` is taken.
public sealed record KeeperArguments(Guid RequestId, Guid Nonce, string WorkingDirectory, string Permissions, string? Model, string? Resume = null,
    string Agent = KeeperArguments.Copilot, bool Plan = false, string? Effort = null, string? Mode = null, string? Context = null)
{
    public const string Copilot = "copilot", Claude = "claude", Codex = "codex";
    const string Bad = "keeper:bad-arguments";
    // A Claude keeper asked for "allowAll": the only way to give it is a flag that approves every tool unseen, which a keeper
    // never passes. Its permission requests reach the adapter as questions for the person instead.
    public const string ClaudeNeedsAsk = "keeper:claude-needs-ask";
    // No --resume yet: the session id is one the keeper chooses for a new session.
    public const string ClaudeResumeUnsupported = "keeper:claude-resume-unsupported";
    // A Codex keeper asked to "ask": Codex would send approval requests (run this command, change this file) and nothing answers
    // them yet (approvals as questions is not built), so the turn would wait for ever. Refused by name until it is.
    public const string CodexNeedsAllowAll = "keeper:codex-needs-allow-all";
    // No thread/resume yet.
    public const string CodexResumeUnsupported = "keeper:codex-resume-unsupported";

    public IReadOnlyList<string> ToArguments()
    {
        List<string> args = ["--request", RequestId.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", WorkingDirectory, "--permissions", Permissions];
        if (Model is not null) { args.AddRange(["--model", Model]); }
        if (Resume is not null) { args.AddRange(["--resume", Resume]); }
        if (Effort is not null) { args.AddRange(["--effort", Effort]); }
        if (Agent != Copilot) { args.AddRange(["--agent", Agent]); }
        if (Plan) { args.AddRange(["--mode", "plan"]); }
        else if (Mode is not null) { args.AddRange(["--mode", Mode]); }
        if (Context is not null) { args.AddRange(["--context", Context]); }
        return args;
    }

    public static KeeperArguments Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--request" or "--nonce" or "--cwd" or "--permissions" or "--model" or "--resume" or "--effort" or "--mode" or "--context" or "--agent") || i + 1 >= args.Count
                || !values.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException(Bad, nameof(args));
            }
        }
        if (!values.TryGetValue("--request", out var request) || !Guid.TryParseExact(request, "D", out var requestId)
            || !values.TryGetValue("--nonce", out var nonce) || !Guid.TryParseExact(nonce, "D", out var nonceId)
            || !values.TryGetValue("--cwd", out var cwd) || !Path.IsPathFullyQualified(cwd)
            || !values.TryGetValue("--permissions", out var permissions) || permissions is not (AcpPermissions.Ask or AcpPermissions.AllowAll)
            || values.TryGetValue("--model", out var model) && string.IsNullOrWhiteSpace(model)
            || values.TryGetValue("--effort", out var effort) && string.IsNullOrWhiteSpace(effort)
            || values.TryGetValue("--context", out var context) && string.IsNullOrWhiteSpace(context)
            || values.TryGetValue("--resume", out var resume) && (!Guid.TryParseExact(resume, "D", out var session) || session.ToString("D") != resume)
            || values.TryGetValue("--agent", out var agent) && agent is not (Copilot or Claude or Codex)
            // Claude's model goes on its command line, where a value shaped like a flag would be read as one.
            || agent == Claude && model is not null && !ClaudePermissions.Model(model)
            // Plan is the only mode there is to ask a Codex keeper for; a Claude keeper takes none; a Copilot keeper's mode is any it names (its ACP mode).
            || values.TryGetValue("--mode", out var mode) && (agent == Codex ? mode != "plan" : agent == Claude || string.IsNullOrWhiteSpace(mode)))
        {
            throw new ArgumentException(Bad, nameof(args));
        }
        if (agent == Claude && permissions != AcpPermissions.Ask) { throw new ArgumentException(ClaudeNeedsAsk, nameof(args)); }
        if (agent == Claude && resume is not null) { throw new ArgumentException(ClaudeResumeUnsupported, nameof(args)); }
        if (agent == Codex && permissions != AcpPermissions.AllowAll) { throw new ArgumentException(CodexNeedsAllowAll, nameof(args)); }
        if (agent == Codex && resume is not null) { throw new ArgumentException(CodexResumeUnsupported, nameof(args)); }
        return new(requestId, nonceId, cwd, permissions, model, resume, agent ?? Copilot, agent == Codex && mode is not null, effort, agent == Codex ? null : mode, context);
    }
}

// L1a-2 of headless launch (inbox-contract §6 and §7.6, r-t): the keeper command's run. The keeper enters its own kill-on-close job first
// (KeeperRuntimeJob.EnterSelf), so its runtime is born in it and never outlives it. It registers with the host, and only on the ack starts its
// Copilot ACP runtime, once (KeeperLaunch), with the launch's permissions made explicit (AcpPermissions). A refusal starts nothing and the
// keeper exits; the §7.6 sweep replaces it. Its exit code is the runtime's. INERT until r-t: the `keeper` verb composes it there, with the pipe
// registration, the real job and AcpRuntime, and the adapter that serves the runtime.
public static class KeeperMain
{
    // The keeper's exit code when the host refused its registration.
    public const int Refused = 3;

    // identity: this keeper's pid and start time, as KeeperProcess.Identity writes it.
    // runtime: the runtime's start info for this launch (AcpRuntime.Copilot); the permissions are applied here, never by the caller.
    // run: starts the runtime, serves it, and completes with its exit code.
    public static async Task<int> RunAsync(KeeperArguments launch, string identity, Action enterJob,
        Func<KeeperArguments, ProcessStartInfo> runtime,
        Func<Guid, Guid, string, CancellationToken, Task<string?>> register,
        Func<ProcessStartInfo, CancellationToken, Task<int>> run, CancellationToken ct = default)
    {
        enterJob();
        Task<int>? running = null;
        var keeper = new KeeperLaunch(launch.RequestId, launch.Nonce, identity, register, _ =>
        {
            // The permissions are applied here, never by the caller, each agent's own way: Copilot's on its command line and
            // environment; Claude's command line must be exactly the one line a keeper writes (ClaudePermissions.Apply), which grants nothing;
            // Codex's go to its thread (CodexPermissions.Policy), and its command line must carry nothing of its own.
            var info = runtime(launch);
            running = run(launch.Agent == KeeperArguments.Claude ? ClaudePermissions.Apply(info, launch.Permissions)
                : launch.Agent == KeeperArguments.Codex ? CodexPermissions.Apply(info, launch.Permissions)
                : AcpPermissions.Apply(info, launch.Permissions), ct);
            return Task.CompletedTask;
        });
        if (await keeper.RegisterAsync(ct) is not null || running is null) { return Refused; }
        return await running;
    }
}

// CK1: the launch's Permissions choice for a Claude keeper, and the one command line a keeper starts Claude with. Claude asks the
// keeper for each tool permission over its own stdio (--permission-prompt-tool stdio), which the adapter opens as a question for
// the person, so "ask" is the only choice there is: "allowAll" is refused (KeeperArguments.ClaudeNeedsAsk) and no bypass,
// skip-permissions, accept-edits, permission-mode, allowed-tools or added-directory flag is ever written. The line is checked
// whole, not searched for bad flags: anything but exactly these arguments, in this order, is never started, so a flag nobody
// has thought of grants nothing either. The prompt is never on it (it goes over stdin as a `user` line), nor any credential.
// Not covered here: what the person's own Claude settings already allow (permissions in settings.json, a default mode set
// there) and what the child inherits in its environment; whether those apply under -p is for the live qualification to say.
public static class ClaudePermissions
{
    public const string NotAnExecutable = "claude:not-an-executable", BadSession = "claude:bad-session-id", BadModel = "claude:bad-model",
        BadMcp = "claude:bad-mcp-config";
    // The one MCP server a keeper names on Claude's line: this profile's, under the name the host registers it as.
    public const string McpServer = "slipgates";

    // The whole command line after the executable. sessionId is ours (a new session's id, lowercase D form); the model is the
    // launch's, when it chose one; mcpConfig is McpConfig's text for the server the host named at registration, when it named one.
    public static IReadOnlyList<string> Arguments(string sessionId, string? model = null, string? mcpConfig = null)
    {
        if (!Session(sessionId)) { throw new ArgumentException(BadSession, nameof(sessionId)); }
        if (model is not null && !Model(model)) { throw new ArgumentException(BadModel, nameof(model)); }
        if (mcpConfig is not null && McpLine(mcpConfig) != mcpConfig) { throw new ArgumentException(BadMcp, nameof(mcpConfig)); }
        List<string> args = ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--replay-user-messages",
            "--session-id", sessionId, "--permission-prompt-tool", "stdio"];
        if (model is not null) { args.AddRange(["--model", model]); }
        if (mcpConfig is not null) { args.AddRange(["--mcp-config", mcpConfig]); }
        return args;
    }

    // #8542: an update moves the MCP shim's folder, and a registration left naming the old one starts no Slipgates server, so the
    // session reads no mail. A keeper names the server the host runs now, as --mcp-config: Claude Code takes it over an entry of the
    // same name in the person's own config, and still loads every other server there (no --strict-mcp-config; Claude Code 2.1.334).
    // The text for the server {command, args, env} the host's ack named, written one way only; null when it is anything else, or a
    // command a keeper could not start (Executable).
    public static string? McpConfig(JsonElement server) => McpConfig(server, typed: false);

    // typed: the server as McpConfig wrote it, with its "type" (stdio); otherwise as the ack names it, without.
    static string? McpConfig(JsonElement server, bool typed)
    {
        if (server.ValueKind != JsonValueKind.Object || server.EnumerateObject().Count() != (typed ? 4 : 3)
            || typed && !(server.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "stdio")
            || !server.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String || !Executable(command.GetString())
            || !server.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array || args.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String)
            || !server.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object
            || env.EnumerateObject().Any(e => e.Name.Length == 0 || e.Name.Contains('=') || e.Value.ValueKind != JsonValueKind.String))
        { return null; }
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteStartObject("mcpServers");
            w.WriteStartObject(McpServer);
            w.WriteString("type", "stdio");
            w.WriteString("command", command.GetString());
            w.WriteStartArray("args");
            foreach (var a in args.EnumerateArray()) { w.WriteStringValue(a.GetString()); }
            w.WriteEndArray();
            w.WriteStartObject("env");
            foreach (var e in env.EnumerateObject().OrderBy(e => e.Name, StringComparer.Ordinal)) { w.WriteString(e.Name, e.Value.GetString()); }
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // An --mcp-config value read back: McpConfig's text for its one server, so only text McpConfig wrote equals it; null otherwise.
    static string? McpLine(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } root && root.EnumerateObject().Count() == 1
                && root.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object && servers.EnumerateObject().Count() == 1
                && servers.TryGetProperty(McpServer, out var server) ? McpConfig(server, typed: true) : null;
        }
        catch (JsonException) { return null; }
    }

    // A session id is exactly a GUID as Guid writes it ("D", lowercase): never empty, never anything a shell or the CLI could read otherwise.
    public static bool Session(string? sessionId) => Guid.TryParseExact(sessionId, "D", out var id) && id != Guid.Empty && id.ToString("D") == sessionId;

    // A model name is a plain word: letters, digits, '.', '-', '_', ':' and '[' ']' (as in "opus[1m]"), starting with a letter or
    // digit, so it can never be read as a flag or split into two arguments.
    public static bool Model(string? model) => model is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(model[0])
        && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']');

    // Something a keeper can start as a process and own the stdio of: a full path that is not a script shim. On Windows that is an
    // .exe and nothing else (a .cmd or .bat goes through cmd.exe, which reparses the arguments, and Windows drops trailing dots and
    // spaces, so "claude.cmd." is the shim). Elsewhere a script starts by its #! with the arguments as given, as npm's claude does.
    public static bool Executable(string? path) => path is { Length: > 0 } && Path.IsPathFullyQualified(path)
        && Path.GetExtension(path) is var e && !(e.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || e.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || e.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        && (!OperatingSystem.IsWindows() || e.Equals(".exe", StringComparison.OrdinalIgnoreCase));

    public static ProcessStartInfo Apply(ProcessStartInfo info, string permissions)
    {
        if (permissions == AcpPermissions.AllowAll) { throw new ArgumentException(KeeperArguments.ClaudeNeedsAsk, nameof(permissions)); }
        if (permissions != AcpPermissions.Ask) { throw new ArgumentException("claude:unknown-permissions", nameof(permissions)); }
        if (!string.IsNullOrEmpty(info.Arguments)) { throw new ArgumentException("claude:raw-arguments", nameof(info)); }
        if (!Executable(info.FileName)) { throw new ArgumentException(NotAnExecutable, nameof(info)); }
        var a = info.ArgumentList;
        // Exactly what Arguments writes for the session (and model, and MCP server) the line itself names; anything else was preset by
        // something else.
        var model = a.Count > 12 && a[11] == "--model" ? a[12] : null;
        var at = model is null ? 11 : 13;
        var mcp = a.Count == at + 2 && a[at] == "--mcp-config" ? a[at + 1] : null;
        var expected = a.Count >= 11 && a.Count == at + (mcp is null ? 0 : 2) && Session(a[8]) && (model is null || Model(model))
            && (mcp is null || McpLine(mcp) == mcp) ? Arguments(a[8], model, mcp) : null;
        if (expected is null || !a.SequenceEqual(expected, StringComparer.Ordinal)) { throw new ArgumentException("claude:arguments-preset", nameof(info)); }
        return info;
    }
}

// X4: the launch's Permissions choice for a Codex keeper. Codex takes it per thread, not on the command line: "allowAll" is
// approvalPolicy "never" on thread/start, exactly what a console launch's `--ask-for-approval never` says (Launchers); the sandbox
// is left as the person's own Codex configuration has it, as there. "ask" is refused until approvals are questions (see
// KeeperArguments.CodexNeedsAllowAll). The child's command line must be `app-server` and nothing else: a `-c` override, a profile
// or a sandbox flag preset there would decide without the launch.
public static class CodexPermissions
{
    public static ProcessStartInfo Apply(ProcessStartInfo info, string permissions)
    {
        _ = Policy(permissions);
        if (!string.IsNullOrEmpty(info.Arguments)) { throw new ArgumentException("codex:raw-arguments", nameof(info)); }
        if (info.ArgumentList is not ["app-server"]) { throw new ArgumentException("codex:arguments-preset", nameof(info)); }
        return info;
    }

    // What thread/start is given for approvalPolicy.
    public static string Policy(string permissions) => permissions switch
    {
        AcpPermissions.AllowAll => "never",
        AcpPermissions.Ask => throw new ArgumentException(KeeperArguments.CodexNeedsAllowAll, nameof(permissions)),
        _ => throw new ArgumentException("codex:unknown-permissions", nameof(permissions)),
    };
}
