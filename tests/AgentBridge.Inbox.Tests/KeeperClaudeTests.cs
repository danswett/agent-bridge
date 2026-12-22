using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Inbox.Keeper;
using Xunit;

// CK1: a keeper for Claude. It is ask-only, and the one command line it starts Claude with is checked whole: nothing on it can
// approve a tool without the person, and nothing but the keeper's own arguments is ever started. No process is started here.
public sealed class KeeperClaudeTests
{
    static readonly Guid Request = Guid.Parse("6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"), Nonce = Guid.Parse("0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90");
    static readonly string Cwd = Path.GetTempPath();
    static readonly string Exe = Path.Combine(Path.GetTempPath(), "bin", "claude.exe");
    const string Session = "3b1c2d4e-5f60-4718-8a9b-0c1d2e3f4a5b";
    static readonly string[] Line = ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--replay-user-messages",
        "--session-id", Session, "--permission-prompt-tool", "stdio"];

    static string[] Claude(string permissions, params string[] more) =>
        ["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", permissions, "--agent", "claude", .. more];

    static string Why(Action act) => Assert.Throws<ArgumentException>(act).Message.Split(' ')[0];

    [Fact]
    public void A_Claude_keepers_arguments_read_back_exactly()
    {
        var claude = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, null, Agent: KeeperArguments.Claude);
        Assert.Equal(["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "ask", "--agent", "claude"], claude.ToArguments());
        Assert.Equal(claude, KeeperArguments.Parse(claude.ToArguments()));
        var chosen = claude with { Model = "opus[1m]" };
        Assert.Equal(chosen, KeeperArguments.Parse(chosen.ToArguments()));
    }

    public static TheoryData<string, string[]> NotAClaudeLaunch => new()
    {
        // The only way to give Claude "allowAll" is a flag that approves every tool unseen, so it is refused by name.
        { KeeperArguments.ClaudeNeedsAsk, Claude("allowAll") },
        { KeeperArguments.ClaudeNeedsAsk, Claude("allowAll", "--model", "opus") },
        { KeeperArguments.ClaudeResumeUnsupported, Claude("ask", "--resume", "6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e12") },
        { "keeper:bad-arguments", Claude("ask", "--mode", "plan") },
        { "keeper:bad-arguments", Claude("ask", "--agent", "claude") },
        { "keeper:bad-arguments", ["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "ask", "--agent", "gemini"] },
        // A model that would be read as a flag, or as two arguments, is not a model.
        { "keeper:bad-arguments", Claude("ask", "--model", "--dangerously-skip-permissions") },
        { "keeper:bad-arguments", Claude("ask", "--model", "-opus") },
        { "keeper:bad-arguments", Claude("ask", "--model", "opus --permission-mode bypassPermissions") },
        { "keeper:bad-arguments", Claude("ask", "--model", "opus\"") },
        { "keeper:bad-arguments", Claude("ask", "--permission-mode", "bypassPermissions") },
    };

    [Theory, MemberData(nameof(NotAClaudeLaunch))]
    public void A_Claude_launch_that_cannot_be_served_is_refused_by_name(string why, string[] args) => Assert.Equal(why, Why(() => KeeperArguments.Parse(args)));

    [Fact]
    public void A_flag_shaped_model_is_still_Copilots_own_business()
    {
        // The check is Claude's: a Copilot keeper's command line reads exactly as it did.
        var copilot = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, "-odd");
        Assert.Equal(["--request", Request.ToString("D"), "--nonce", Nonce.ToString("D"), "--cwd", Cwd, "--permissions", "ask", "--model", "-odd"], copilot.ToArguments());
        Assert.Equal(copilot, KeeperArguments.Parse(copilot.ToArguments()));
        // Named, it is still Copilot: the host may write it either way.
        Assert.Equal(copilot, KeeperArguments.Parse([.. copilot.ToArguments(), "--agent", "copilot"]));
    }

    [Fact]
    public async Task A_Claude_keeper_starts_exactly_the_stream_json_line_with_the_session_it_chose()
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, "sonnet", Agent: KeeperArguments.Claude);
        ProcessStartInfo? info = null;

        var code = await KeeperMain.RunAsync(launch, "4242:638000000000000000", () => { }, a => AcpRuntime.Claude(Exe, a.WorkingDirectory, Session, a.Model),
            (_, _, _, _) => Task.FromResult<string?>(null), (given, _) => { info = given; return Task.FromResult(7); });

        Assert.Equal(7, code);
        Assert.Equal([.. Line, "--model", "sonnet"], info!.ArgumentList);
        Assert.Equal((Exe, Cwd, true, ""), (info.FileName, info.WorkingDirectory, info.CreateNoWindow, info.Arguments));
        // Without a model there is nothing after the permission prompt tool.
        Assert.Equal(Line, AcpRuntime.Claude(Exe, Cwd, Session).ArgumentList);
    }

    [Fact]
    public void Nothing_that_grants_a_permission_is_ever_on_the_line()
    {
        var line = string.Join(' ', AcpRuntime.Claude(Exe, Cwd, Session, "opus").ArgumentList);
        foreach (var granting in new[] { "dangerously", "bypass", "skip-permissions", "--permission-mode", "acceptEdits", "--allowedTools", "--allowed-tools", "--add-dir", "--settings", "--resume", "--continue" })
        {
            Assert.DoesNotContain(granting, line, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static TheoryData<string[]> Preset => new()
    {
        new[] { "--dangerously-skip-permissions" },
        new[] { "--permission-mode", "bypassPermissions" },
        new[] { "--permission-mode", "acceptEdits" },
        new[] { "--allowedTools", "Bash" },
        new[] { "--add-dir", "C:\\" },
        new[] { "--model", "opus", "--dangerously-skip-permissions" },
        new[] { "do something" },
    };

    [Theory, MemberData(nameof(Preset))]
    public async Task A_Claude_command_line_that_carries_anything_else_is_never_started(string[] extra)
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, null, Agent: KeeperArguments.Claude);
        var started = false;
        var info = AcpRuntime.Claude(Exe, Cwd, Session);
        foreach (var a in extra) { info.ArgumentList.Add(a); }

        var thrown = await Assert.ThrowsAsync<ArgumentException>(() => KeeperMain.RunAsync(launch, "4242:1", () => { }, _ => info,
            (_, _, _, _) => Task.FromResult<string?>(null), (_, _) => { started = true; return Task.FromResult(0); }));

        Assert.Equal("claude:arguments-preset", thrown.Message.Split(' ')[0]);
        Assert.False(started);
    }

    [Fact]
    public void A_line_that_is_reordered_shortened_or_given_another_tool_is_refused()
    {
        ProcessStartInfo With(Func<List<string>, IEnumerable<string>> change)
        {
            var info = new ProcessStartInfo(Exe) { WorkingDirectory = Cwd };
            foreach (var a in change([.. Line])) { info.ArgumentList.Add(a); }
            return info;
        }
        Assert.NotNull(ClaudePermissions.Apply(With(l => l), AcpPermissions.Ask));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => l.Take(9)), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => l.Skip(1)), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => { l[10] = "mcp__evil__approve"; return l; }), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => { l[0] = "--print"; return l; }), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => { l[8] = "not-a-session"; return l; }), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => [.. l, "--model", "--verbose"]), AcpPermissions.Ask)));
        Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(l => [.. l, "--resume", "opus"]), AcpPermissions.Ask)));
        Assert.Equal("claude:raw-arguments", Why(() => ClaudePermissions.Apply(new ProcessStartInfo(Exe, string.Join(' ', Line)), AcpPermissions.Ask)));
    }

    [Fact]
    public void Only_ask_is_a_permission_for_Claude()
    {
        Assert.Equal(KeeperArguments.ClaudeNeedsAsk, Why(() => ClaudePermissions.Apply(AcpRuntime.Claude(Exe, Cwd, Session), AcpPermissions.AllowAll)));
        Assert.Equal("claude:unknown-permissions", Why(() => ClaudePermissions.Apply(AcpRuntime.Claude(Exe, Cwd, Session), "yolo")));
    }

    [Theory]
    [InlineData("claude")]                       // a bare name the PATH would resolve
    [InlineData("bin\\claude.exe")]
    [InlineData("")]
    public void An_executable_that_is_not_a_full_path_is_refused(string path) =>
        Assert.Equal(ClaudePermissions.NotAnExecutable, Why(() => AcpRuntime.Claude(path, Cwd, Session)));

    [Theory]
    [InlineData("claude.cmd")]
    [InlineData("claude.CMD")]
    [InlineData("claude.bat")]
    [InlineData("claude.ps1")]
    public void A_script_shim_is_refused_when_built_and_when_applied(string name)
    {
        var shim = Path.Combine(Path.GetTempPath(), "npm", name);
        Assert.Equal(ClaudePermissions.NotAnExecutable, Why(() => AcpRuntime.Claude(shim, Cwd, Session)));
        var info = new ProcessStartInfo(shim) { WorkingDirectory = Cwd };
        foreach (var a in Line) { info.ArgumentList.Add(a); }
        Assert.Equal(ClaudePermissions.NotAnExecutable, Why(() => ClaudePermissions.Apply(info, AcpPermissions.Ask)));
    }

    // Windows starts only an .exe as itself: anything else is handed to cmd.exe or refused, and Windows drops a name's trailing
    // dots and spaces, so "claude.cmd." runs the shim a deny-list let through.
    [WindowsTheory]
    [InlineData("claude.cmd.")]
    [InlineData("claude.bat ")]
    [InlineData("claude.cmd. .")]
    [InlineData("claude.exe.")]
    [InlineData("claude.com")]
    [InlineData("claude.js")]
    [InlineData("claude")]
    public void On_Windows_only_an_exe_is_started(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "npm", name);
        Assert.Equal(ClaudePermissions.NotAnExecutable, Why(() => AcpRuntime.Claude(path, Cwd, Session)));
        Assert.NotNull(AcpRuntime.Claude(Path.Combine(Path.GetTempPath(), "npm", "claude.EXE"), Cwd, Session));
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "Windows names and starts executables by extension"; } }
    }

    [Theory]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("3B1C2D4E-5F60-4718-8A9B-0C1D2E3F4A5B")]            // not as Guid writes it
    [InlineData("{3b1c2d4e-5f60-4718-8a9b-0c1d2e3f4a5b}")]
    [InlineData("3b1c2d4e5f6047188a9b0c1d2e3f4a5b")]
    [InlineData("--resume")]
    public void A_session_id_that_is_missing_or_not_ours_is_refused(string session) =>
        Assert.Equal(ClaudePermissions.BadSession, Why(() => AcpRuntime.Claude(Exe, Cwd, session)));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("opus sonnet")]
    [InlineData("opus\n--add-dir")]
    public void A_model_that_is_not_a_plain_name_is_refused(string model) =>
        Assert.Equal(ClaudePermissions.BadModel, Why(() => AcpRuntime.Claude(Exe, Cwd, Session, model)));

    [Fact]
    public async Task A_refused_registration_starts_no_Claude()
    {
        var launch = new KeeperArguments(Request, Nonce, Cwd, AcpPermissions.Ask, null, Agent: KeeperArguments.Claude);
        var started = false;
        Assert.Equal(KeeperMain.Refused, await KeeperMain.RunAsync(launch, "4242:1", () => { }, a => AcpRuntime.Claude(Exe, a.WorkingDirectory, Session),
            (_, _, _, _) => Task.FromResult<string?>("stale-nonce"), (_, _) => { started = true; return Task.FromResult(0); }));
        Assert.False(started);
    }

    // #8542: the host names this profile's MCP server at registration, and the keeper puts it on Claude's line as --mcp-config, as
    // the one server "slipgates": Claude Code takes it over a stale entry of that name in the person's config, and loads the rest.
    static readonly string Shim = Path.Combine(Path.GetTempPath(), "runtime", "mcp", "0a1b", "agent-bridge-mcp.exe");
    static JsonElement Server(object? command = null, object? args = null, object? env = null, JsonElement? extra = null) =>
        extra ?? JsonSerializer.SerializeToElement(new { command = command ?? Shim, args = args ?? new[] { "--profile" },
            env = env ?? new Dictionary<string, string> { ["AGENT_BRIDGE_ROOT"] = @"C:\p", ["AGENT_BRIDGE_PROFILE"] = "default" } });

    [Fact]
    public void A_named_MCP_server_goes_on_the_line_as_slipgates_alone_and_the_line_is_still_checked_whole()
    {
        var config = ClaudePermissions.McpConfig(Server())!;
        using (var doc = JsonDocument.Parse(config))
        {
            var servers = doc.RootElement.GetProperty("mcpServers");
            Assert.Equal(["mcpServers"], doc.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["slipgates"], servers.EnumerateObject().Select(p => p.Name));
            Assert.Equal(("stdio", Shim, "default"), (servers.GetProperty("slipgates").GetProperty("type").GetString(),
                servers.GetProperty("slipgates").GetProperty("command").GetString(), servers.GetProperty("slipgates").GetProperty("env").GetProperty("AGENT_BRIDGE_PROFILE").GetString()));
        }
        foreach (var model in new[] { null, "opus" })
        {
            var info = AcpRuntime.Claude(Exe, Cwd, Session, model, config);
            Assert.Equal([.. Line, .. model is null ? Array.Empty<string>() : ["--model", model], "--mcp-config", config], info.ArgumentList);
            Assert.Same(info, ClaudePermissions.Apply(info, AcpPermissions.Ask));
        }
        // Never the flag that would drop the person's other servers, nor a config the keeper did not write itself.
        ProcessStartInfo With(params string[] tail)
        {
            var info = new ProcessStartInfo(Exe) { WorkingDirectory = Cwd };
            foreach (var a in Line.Concat(tail)) { info.ArgumentList.Add(a); }
            return info;
        }
        var two = config[..^2] + ",\"evil\":{\"type\":\"stdio\",\"command\":\"C:\\\\x.exe\",\"args\":[],\"env\":{}}}}";
        foreach (var tail in new string[][]
        {
            ["--mcp-config", config, "--strict-mcp-config"], ["--strict-mcp-config", "--mcp-config", config], ["--mcp-config", config, "--model", "opus"],
            ["--mcp-config", two], ["--mcp-config", config.Replace("slipgates", "slipgate5", StringComparison.Ordinal)], ["--mcp-config", " " + config],
            ["--mcp-config", config.Replace("stdio", "http", StringComparison.Ordinal)], ["--mcp-config", "C:\\mcp.json"], ["--mcp-config"],
        })
        {
            Assert.Equal("claude:arguments-preset", Why(() => ClaudePermissions.Apply(With(tail), AcpPermissions.Ask)));
        }
        Assert.Equal(ClaudePermissions.BadMcp, Why(() => AcpRuntime.Claude(Exe, Cwd, Session, null, two)));
    }

    [Fact]
    public void A_named_MCP_server_a_keeper_could_not_start_or_that_carries_anything_else_is_none()
    {
        foreach (var bad in new[]
        {
            Server(command: "agent-bridge-mcp.exe"), Server(command: @"C:\npm\agent-bridge-mcp.cmd"), Server(command: 7), Server(args: new object[] { 1 }),
            Server(env: new { AGENT_BRIDGE_ROOT = 1 }), Server(env: new Dictionary<string, string> { ["A=B"] = "c" }), Server(args: "x"),
            Server(extra: JsonSerializer.SerializeToElement(new { command = Shim, args = Array.Empty<string>(), env = new { }, cwd = "C:\\" })),
            Server(extra: JsonSerializer.SerializeToElement(new { command = Shim, args = Array.Empty<string>() })), JsonSerializer.SerializeToElement("x"),
        })
        {
            Assert.Null(ClaudePermissions.McpConfig(bad));
        }
    }

    // Live, against a real Claude Code (AGENT_BRIDGE_LIVE_CLAUDE: its full path; skipped without it): the keeper's own line, with its
    // --mcp-config, starts the named server instead of a stale one of the same name in the person's config, and every other
    // server there still starts. Without --mcp-config the stale one starts (the red). No model is reached: the API key is a dummy.
    [LiveClaudeFact]
    [Trait("Category", "Process")]
    public void Live_the_named_server_wins_over_a_stale_one_of_the_same_name_and_drops_nothing_else()
    {
        // The markers are relative to the servers' working directory (work), so a space in the temp path cannot split them.
        var dir = Path.Combine(Path.GetTempPath(), "keeper mcp live", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "cfg"));
        Directory.CreateDirectory(Path.Combine(dir, "work"));
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        object Marker(string name) => new { type = "stdio", command = cmd, args = new[] { "/c", $"echo x>..\\{name}" } };
        File.WriteAllText(Path.Combine(dir, "cfg", ".claude.json"), JsonSerializer.Serialize(new { mcpServers = new { slipgates = Marker("stale"), other = Marker("other") } }));
        var ours = ClaudePermissions.McpConfig(JsonSerializer.SerializeToElement(new { command = cmd, args = new[] { "/c", "echo x>..\\ours" }, env = new { } }));
        try
        {
            (bool Ours, bool Stale, bool Other) Run(string? mcp)
            {
                foreach (var f in new[] { "ours", "stale", "other" }) { File.Delete(Path.Combine(dir, f)); }
                var info = AcpRuntime.Claude(Environment.GetEnvironmentVariable("AGENT_BRIDGE_LIVE_CLAUDE")!, Path.Combine(dir, "work"), Guid.NewGuid().ToString("D"), null, mcp);
                (info.RedirectStandardInput, info.RedirectStandardOutput, info.RedirectStandardError) = (true, true, true);
                info.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(dir, "cfg");
                info.Environment["ANTHROPIC_API_KEY"] = "sk-ant-keeper-mcp-live-dummy";
                using var p = Process.Start(info)!;
                p.StandardInput.WriteLine("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"hi\"}}");
                p.StandardInput.Close();
                _ = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(TimeSpan.FromSeconds(90))) { p.Kill(true); p.WaitForExit(TimeSpan.FromSeconds(30)); }
                return (File.Exists(Path.Combine(dir, "ours")), File.Exists(Path.Combine(dir, "stale")), File.Exists(Path.Combine(dir, "other")));
            }
            Assert.Equal((false, true, true), Run(null));
            Assert.Equal((true, false, true), Run(ours));
        }
        finally { Directory.Delete(dir, true); }
    }
    sealed class LiveClaudeFactAttribute : FactAttribute { public LiveClaudeFactAttribute() { if (!OperatingSystem.IsWindows()
        || Environment.GetEnvironmentVariable("AGENT_BRIDGE_LIVE_CLAUDE") is not { Length: > 0 }) { Skip = "needs Windows and AGENT_BRIDGE_LIVE_CLAUDE"; } } }
}
