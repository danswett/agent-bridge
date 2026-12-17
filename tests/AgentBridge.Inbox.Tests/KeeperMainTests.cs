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
    }

    public static TheoryData<string[]> NotALaunch => new()
    {
        new[] { "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask" },                                       // no request
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd },                               // no permissions
        new[] { "--request", "not-a-guid", "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", "relative", "--permissions", "ask" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "yolo" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--permissions", "allowAll" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--allow-all" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--model" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--effort", " " },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--mode", "" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--context", "default", "--context", "default" },
        new[] { "--request", Request.ToString(), "--nonce", Nonce.ToString(), "--cwd", Cwd, "--permissions", "ask", "--resume", "sess_1" },
    };

    [Theory, MemberData(nameof(NotALaunch))]
    public void Anything_else_on_the_command_line_is_refused(string[] args) =>
        Assert.Equal("keeper:bad-arguments", Assert.Throws<ArgumentException>(() => KeeperArguments.Parse(args)).Message.Split(' ')[0]);
}
