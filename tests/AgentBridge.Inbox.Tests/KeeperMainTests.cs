using System.Diagnostics;
using AgentBridge.Inbox.Keeper;
using Xunit;

// L1a-2 (inbox-contract §6, §7.6): the keeper command's run. It enters its own job, registers, and only on the host's ack starts its Copilot
// runtime once, with the launch's permissions; a refusal starts nothing. The launch comes from the command line the host wrote.
public sealed class KeeperMainTests
{
    static readonly Guid Request = Guid.Parse("6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"), Nonce = Guid.Parse("0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90");
    static readonly string Cwd = Path.GetTempPath();
    readonly List<string> steps = [];
    ProcessStartInfo? started;

    Task<int> Run(string permissions, string? refused)
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, permissions, "claude-opus-5.5");
        return KeeperMain.RunAsync(launch, "4242:638000000000000000",
            enterJob: () => steps.Add("job"),
            // Preset as a person's environment could carry it, so Ask must take it out.
            runtime: a => new ProcessStartInfo("copilot") { WorkingDirectory = a.WorkingDirectory, ArgumentList = { "--acp" },
                Environment = { [AcpPermissions.AllowAllVariable] = "true" } },
            register: (r, n, identity, _) =>
            {
                steps.Add($"register {r} {n} {identity}");
                return Task.FromResult(refused);
            },
            run: (info, _) =>
            {
                steps.Add("start");
                started = info;
                return Task.FromResult(7);
            });
    }

    [Fact]
    public async Task On_the_ack_it_starts_the_runtime_once_with_the_launch_permissions_after_entering_its_job()
    {
        Assert.Equal(7, await Run(AcpPermissions.AllowAll, refused: null));

        Assert.Equal(["job", $"register {Request} {Nonce} 4242:638000000000000000", "start"], steps);
        Assert.Equal(["--acp", "--allow-all"], started!.ArgumentList);
        Assert.Equal(Cwd, started.WorkingDirectory);
    }

    [Fact]
    public async Task Ask_starts_with_no_grant_and_without_the_allow_all_variable()
    {
        await Run(AcpPermissions.Ask, refused: null);

        Assert.Equal(["--acp"], started!.ArgumentList);
        Assert.False(started.Environment.ContainsKey(AcpPermissions.AllowAllVariable));
    }

    [Fact]
    public async Task A_refused_registration_starts_nothing()
    {
        Assert.Equal(KeeperMain.Refused, await Run(AcpPermissions.AllowAll, refused: "stale-nonce"));

        Assert.Equal(["job", $"register {Request} {Nonce} 4242:638000000000000000"], steps);
        Assert.Null(started);
    }

    [Fact]
    public void The_arguments_the_host_writes_read_back_exactly()
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, "gpt-6.1-sol");
        Assert.Equal(launch, KeeperArguments.Parse(launch.ToArguments()));
        var noModel = launch with { Model = null };
        Assert.Equal(noModel, KeeperArguments.Parse(noModel.ToArguments()));
        var resume = launch with { Resume = Guid.NewGuid().ToString("D") };
        Assert.Equal(resume, KeeperArguments.Parse(resume.ToArguments()));
        var options = launch with { Effort = "high", Mode = "plan", Context = "long_context" };
        Assert.Equal(options, KeeperArguments.Parse(options.ToArguments()));
        // On a Copilot keeper --mode is its ACP mode, never Codex's Plan.
        Assert.False(options.Plan);
        Assert.Equal(options, KeeperArguments.Parse([.. options.ToArguments(), "--agent", "copilot"]));
    }

    // Each row leads with its own short name: xunit cuts an array after 5 items, and rows sharing a display name can't be retried (#9820).
    public static TheoryData<string, string[]> NotALaunch => new()
    {
        { "no-request", new[] { "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask" } },
        { "no-permissions", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd } },
        { "request-not-a-guid", new[] { "--request", "not-a-guid", "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask" } },
        { "relative-cwd", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", "relative", "--permissions", "ask" } },
        { "unknown-permissions", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "yolo" } },
        { "permissions-twice", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--permissions", "allowAll" } },
        { "allow-all-flag", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--allow-all" } },
        { "model-without-value", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--model" } },
        { "blank-effort", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--effort", " " } },
        { "empty-mode", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--mode", "" } },
        { "context-twice", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--context", "default", "--context", "default" } },
        { "resume-not-a-guid", new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--resume", "sess_1" } },
    };

    [Theory, MemberData(nameof(NotALaunch))]
    public void Anything_else_on_the_command_line_is_refused(string why, string[] args)
    {
        _ = why;
        Assert.Equal("keeper:bad-arguments", Assert.Throws<ArgumentException>(() => KeeperArguments.Parse(args)).Message.Split(' ')[0]);
    }

    // X4: a keeper for Codex. A Copilot keeper's command line is exactly what it was before there was a choice.
    [Fact]
    public void A_Codex_keepers_arguments_read_back_exactly_and_a_Copilot_keepers_are_unchanged()
    {
        var copilot = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, "gpt-6.1-sol");
        Assert.Equal(["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "ask", "--model", "gpt-6.1-sol"], copilot.ToArguments());
        Assert.Equal((KeeperArguments.Copilot, false), (KeeperArguments.Parse(copilot.ToArguments()).Agent, KeeperArguments.Parse(copilot.ToArguments()).Plan));

        var codex = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.AllowAll, null, Agent: KeeperArguments.Codex);
        Assert.Equal(["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "allowAll", "--agent", "codex"], codex.ToArguments());
        Assert.Equal(codex, KeeperArguments.Parse(codex.ToArguments()));
        var planning = codex with { Model = "gpt-6.1-sol", Plan = true };
        Assert.Equal(planning, KeeperArguments.Parse(planning.ToArguments()));
        Assert.Equal(["--mode", "plan"], planning.ToArguments().TakeLast(2));
        var effort = planning with { Effort = "xhigh" };
        Assert.Equal(["--effort", "xhigh", "--agent", "codex", "--mode", "plan"], effort.ToArguments().TakeLast(6));
        Assert.Equal(effort, KeeperArguments.Parse(effort.ToArguments()));
        // Named, it is still Copilot: the host may write it either way.
        Assert.Equal(copilot, KeeperArguments.Parse([.. copilot.ToArguments(), "--agent", "copilot"]));
    }

    [Fact] // #8308 review: Effort, Mode and Context come after Agent and Plan, so a positional caller still picks the same agent
    public void A_positional_agent_and_plan_keep_their_meaning()
    {
        var codex = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.AllowAll, null, null, KeeperArguments.Codex);
        Assert.Equal((KeeperArguments.Codex, (string?)null), (codex.Agent, codex.Effort));
    }

    static string[] Codex(string permissions, params string[] more) =>
        ["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", permissions, "--agent", "codex", .. more];

    public static TheoryData<string, string, string[]> NotACodexLaunch => new()
    {
        // Nothing answers Codex's approval requests yet, so a Codex keeper that would ask is refused by name, not left to hang.
        { "ask", KeeperArguments.CodexNeedsAllowAll, Codex("ask") },
        { "ask-in-plan-mode", KeeperArguments.CodexNeedsAllowAll, Codex("ask", "--mode", "plan") },
        { "resume", KeeperArguments.CodexResumeUnsupported, Codex("allowAll", "--resume", "6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e12") },
        { "default-mode", "keeper:bad-arguments", Codex("allowAll", "--mode", "default") },
        { "mode-twice", "keeper:bad-arguments", Codex("allowAll", "--mode", "plan", "--mode", "plan") },
        { "agent-twice", "keeper:bad-arguments", Codex("allowAll", "--agent", "codex") },
        { "unknown-agent", "keeper:bad-arguments", ["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "allowAll", "--agent", "gemini"] },
        { "claude-mode", "keeper:bad-arguments", ["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "ask", "--agent", "claude", "--mode", "plan"] },
        // #8457: a Codex effort is only a name the launch tuning offers (LaunchProtocol.IsEffort), so nothing else ever reaches Codex.
        { "effort-empty", "keeper:bad-arguments", Codex("allowAll", "--effort", "") },
        { "effort-upper", "keeper:bad-arguments", Codex("allowAll", "--effort", "HIGH") },
        { "effort-newline", "keeper:bad-arguments", Codex("allowAll", "--effort", "high\nmodel=x") },
        { "effort-trailing-newline", "keeper:bad-arguments", Codex("allowAll", "--effort", "high\n") },
        { "effort-json", "keeper:bad-arguments", Codex("allowAll", "--effort", "high\",\"model\":\"x") },
        { "effort-space", "keeper:bad-arguments", Codex("allowAll", "--effort", "high model_reasoning_summary=none") },
        { "effort-assign", "keeper:bad-arguments", Codex("allowAll", "--effort", "x=y") },
        { "effort-flag", "keeper:bad-arguments", Codex("allowAll", "--effort", "-c") },
        { "effort-bool", "keeper:bad-arguments", Codex("allowAll", "--effort", "true") },
        { "effort-long", "keeper:bad-arguments", Codex("allowAll", "--effort", new string('h', 33)) },
        { "effort-twice", "keeper:bad-arguments", Codex("allowAll", "--effort", "high", "--effort", "high") },
    };

    [Theory, MemberData(nameof(NotACodexLaunch))]
    public void A_Codex_launch_that_cannot_be_served_is_refused_by_name(string why, string refusal, string[] args)
    {
        _ = why;
        Assert.Equal(refusal, Assert.Throws<ArgumentException>(() => KeeperArguments.Parse(args)).Message.Split(' ')[0]);
    }

    [Fact]
    public async Task A_Codex_keeper_starts_codex_app_server_with_nothing_of_Copilots_on_it()
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.AllowAll, "gpt-6.1-sol", Agent: KeeperArguments.Codex, Plan: true);
        ProcessStartInfo? info = null;

        var code = await KeeperMain.RunAsync(launch, "4242:638000000000000000", () => { }, a => AcpRuntime.Codex("codex", a.WorkingDirectory),
            (_, _, _, _) => Task.FromResult<string?>(null), (given, _) => { info = given; return Task.FromResult(7); });

        Assert.Equal(7, code);
        // The model, the mode and the permissions are the thread's (the adapter's), not the command line's.
        Assert.Equal(["app-server"], info!.ArgumentList);
        Assert.Equal(("codex", Cwd, true), (info.FileName, info.WorkingDirectory, info.CreateNoWindow));
        Assert.Equal("never", CodexPermissions.Policy(AcpPermissions.AllowAll));
    }

    [Fact]
    public async Task A_Codex_command_line_that_carries_anything_of_its_own_is_never_started()
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.AllowAll, null, Agent: KeeperArguments.Codex);
        foreach (var preset in new[] { new[] { "app-server", "-c", "approval_policy=\"never\"" }, ["app-server", "--sandbox", "danger-full-access"], ["--profile", "x", "app-server"], [] })
        {
            var started = false;
            var info = new ProcessStartInfo("codex") { WorkingDirectory = Cwd };
            foreach (var a in preset) { info.ArgumentList.Add(a); }
            await Assert.ThrowsAsync<ArgumentException>(() => KeeperMain.RunAsync(launch, "4242:1", () => { }, _ => info,
                (_, _, _, _) => Task.FromResult<string?>(null), (_, _) => { started = true; return Task.FromResult(0); }));
            Assert.False(started);
        }
        Assert.Equal("codex:raw-arguments", Assert.Throws<ArgumentException>(() => CodexPermissions.Apply(new ProcessStartInfo("codex", "app-server"), AcpPermissions.AllowAll)).Message.Split(' ')[0]);
        // Asked directly, the policy for "ask" is the same refusal, and an unknown word is never a permission.
        Assert.Equal(KeeperArguments.CodexNeedsAllowAll, Assert.Throws<ArgumentException>(() => CodexPermissions.Policy(AcpPermissions.Ask)).Message.Split(' ')[0]);
        Assert.Equal("codex:unknown-permissions", Assert.Throws<ArgumentException>(() => CodexPermissions.Policy("yolo")).Message.Split(' ')[0]);
    }
}
