using System.Diagnostics;

namespace AgentBridge.Inbox.Keeper;

// The launch a keeper runs, as the host that spawned it wrote it on the keeper's command line. It needs no other trust: only the process the
// host spawned for this request and nonce can register (KeeperRegistration), so a keeper started by anyone else never starts a runtime.
// Exactly these flags, each once; anything else is refused, never guessed. Resume: the session a keeper spawned again after an app update loads
// (ACP session/load) instead of starting a new one. Effort, mode and context: what the keeper applies after the session starts (ACP session/set_config_option).
// Agent (X4): which runtime the keeper runs. Absent on the command line it is Copilot, so a Copilot keeper's command line is exactly
// what it was. Codex runs `codex app-server`; Plan (`--mode plan`, Codex only) starts its turns in Plan mode, an explicit launch
// choice (owner-approved Dec 16) because Codex asks its blocking questions only there and works differently in it. On a Copilot
// keeper `--mode` is Mode, the ACP mode it sets like effort and context; on a Codex keeper it is Plan, and only `plan` is taken.
// Effort on a Codex keeper (#8457): only a name the launch tuning offers, sent as every turn's effort, never on Codex's command line.
public sealed record KeeperArguments(Guid RequestId, Guid Nonce, string WorkingDirectory, string Permissions, string? Model, string? Resume = null,
    string Agent = KeeperArguments.Copilot, bool Plan = false, string? Effort = null, string? Mode = null, string? Context = null)
{
    public const string Copilot = "copilot", Codex = "codex";
    const string Bad = "keeper:bad-arguments";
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
            || values.TryGetValue("--agent", out var agent) && agent is not (Copilot or Codex)
            // Plan is the only mode there is to ask a Codex keeper for; a Copilot keeper's mode is any it names (its ACP mode).
            || values.TryGetValue("--mode", out var mode) && (agent == Codex ? mode != "plan" : string.IsNullOrWhiteSpace(mode))
            // An effort (#8457) reaches Codex only as a name the host's launch tuning offers.
            || agent == Codex && effort is not null && !AgentBridge.Protocol.LaunchProtocol.IsEffort(effort))
        {
            throw new ArgumentException(Bad, nameof(args));
        }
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
            // environment; Codex's go to its thread (CodexPermissions.Policy), and its command line must carry nothing of its own.
            running = run(launch.Agent == KeeperArguments.Codex ? CodexPermissions.Apply(runtime(launch), launch.Permissions) : AcpPermissions.Apply(runtime(launch), launch.Permissions), ct);
            return Task.CompletedTask;
        });
        if (await keeper.RegisterAsync(ct) is not null || running is null) { return Refused; }
        return await running;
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
