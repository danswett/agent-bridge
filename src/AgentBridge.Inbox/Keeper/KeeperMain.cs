using System.Diagnostics;

namespace AgentBridge.Inbox.Keeper;

// The launch a keeper runs, as the host that spawned it wrote it on the keeper's command line. It needs no other trust: only the process the
// host spawned for this request and nonce can register (KeeperRegistration), so a keeper started by anyone else never starts a runtime.
// Exactly these flags, each once; anything else is refused, never guessed. Resume: the session a keeper spawned again after an app update loads
// (ACP session/load) instead of starting a new one. Effort, mode and context: what the keeper applies after the session starts (ACP session/set_config_option).
public sealed record KeeperArguments(Guid RequestId, Guid Nonce, string WorkingDirectory, string Permissions, string? Model, string? Resume = null,
    string? Effort = null, string? Mode = null, string? Context = null)
{
    const string Bad = "keeper:bad-arguments";

    public IReadOnlyList<string> ToArguments()
    {
        List<string> args = ["--request", RequestId.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", WorkingDirectory, "--permissions", Permissions];
        if (Model is not null) { args.AddRange(["--model", Model]); }
        if (Resume is not null) { args.AddRange(["--resume", Resume]); }
        if (Effort is not null) { args.AddRange(["--effort", Effort]); }
        if (Mode is not null) { args.AddRange(["--mode", Mode]); }
        if (Context is not null) { args.AddRange(["--context", Context]); }
        return args;
    }

    public static KeeperArguments Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--request" or "--nonce" or "--cwd" or "--permissions" or "--model" or "--resume" or "--effort" or "--mode" or "--context") || i + 1 >= args.Count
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
            || values.TryGetValue("--mode", out var mode) && string.IsNullOrWhiteSpace(mode)
            || values.TryGetValue("--context", out var context) && string.IsNullOrWhiteSpace(context)
            || values.TryGetValue("--resume", out var resume) && (!Guid.TryParseExact(resume, "D", out var session) || session.ToString("D") != resume))
        {
            throw new ArgumentException(Bad, nameof(args));
        }
        return new(requestId, nonceId, cwd, permissions, model, resume, effort, mode, context);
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
            running = run(AcpPermissions.Apply(runtime(launch), launch.Permissions), ct);
            return Task.CompletedTask;
        });
        if (await keeper.RegisterAsync(ct) is not null || running is null) { return Refused; }
        return await running;
    }
}
