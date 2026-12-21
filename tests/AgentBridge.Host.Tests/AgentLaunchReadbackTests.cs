using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

[Trait("Category", "Network")]
public sealed class AgentLaunchReadbackTests : LaunchFlowFixture
{
    const string Principal = "agent:machine/parent";

    (Func<IProtocolChannel, string, JsonElement, Task<object?>> Handle, AgentCredentials Credentials, Chan Channel) Pipe(LaunchService launcher)
    {
        var credentials = new AgentCredentials(f.Root, "machine");
        var channel = new Chan();
        // One start time for the credential and the caller's process: Check refuses them more than 1 s apart, and two reads can straddle a stall (#2558).
        var started = DateTimeOffset.UtcNow;
        var token = credentials.Mint("parent", "launch", 100, started, AgentProtocol.ScopeRead);
        credentials.Accept(channel, credentials.Check(token,
            new AgentBridge.Local.ProcessAncestry([new AgentBridge.Local.PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        var service = new SessionService(source, new MachineInfo("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        return (LocalApi.Handler(service, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")),
            credentials: credentials, audit: new AgentAuditLog(f.Root)), credentials, channel);
    }

    static JsonElement Body(LaunchRequest request) => JsonSerializer.SerializeToElement(request, ProtocolJson.Options);

    static async Task<LaunchResult> Replay(Func<IProtocolChannel, string, JsonElement, Task<object?>> handle,
        IProtocolChannel channel, LaunchRequest request)
    {
        object? result = null;
        var error = await Record.ExceptionAsync(async () => { result = await handle(channel, LaunchProtocol.Launch, Body(request)); });
        Assert.Null(error);
        return Assert.IsType<LaunchResult>(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_reads_only_its_own_result_by_repeating_the_same_request(bool started)
    {
        var launcher = Launcher(Config());
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "claude",
            Workspace = "App", Permissions = LaunchProtocol.Ask, Prompt = "private prompt" };
        // A missing launcher produces a real remembered refusal without starting a process.
        if (started)
        {
            locator.Installed["claude"] = @"C:\fake\claude.exe";
            Git(f.Root, "init", "-q", "-b", "main", app);
            File.WriteAllText(Path.Combine(app, "README.md"), "fixture");
            Git(app, "add", "README.md");
            Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "fixture");
            launcher = Launcher(Config(c => c with { Workspaces = [new("App", app, true)] }),
                agentWorktreeCheck: AgentLaunchWorktreeCheck.Check);
        }
        var first = await launcher.LaunchAsync(request, Principal);
        Assert.Equal(started ? LaunchOutcome.Started : LaunchOutcome.Refused, first.Outcome);
        var (handle, credentials, channel) = Pipe(launcher);

        var repeat = await Replay(handle, channel, request);

        Assert.Equal(first.Outcome, repeat.Outcome);
        Assert.Equal(first.Session, repeat.Session);
        Assert.Equal(started ? first.Reason : "the launch could not be completed; check details at the machine", repeat.Reason);
        Assert.Null(repeat.Launched?.Cwd);
        Assert.Null(repeat.Trust);
        Assert.Equal(started ? 1 : 0, starter.Specs.Count);
        Assert.Equal(LaunchOutcome.Refused, (await launcher.LaunchAsync(request, "agent:machine/other")).Outcome);
        Assert.Equal(LaunchOutcome.Refused, (await launcher.LaunchAsync(request, "person-device")).Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle(channel, LaunchProtocol.Launch,
            Body(request with { Prompt = "changed" })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle(channel, LaunchProtocol.Launch,
            Body(request with { Request = Guid.NewGuid().ToString("D") })));
        credentials.RevokeSession("parent", "fixture");
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle(channel, LaunchProtocol.Launch, Body(request)));
        Assert.Equal(started ? 1 : 0, starter.Specs.Count);
    }

    [Theory]
    [InlineData(@"The worktree root cannot be created: C:\private\worktrees is denied")]
    [InlineData("The worktree root cannot be created: /private/worktrees is denied")]
    public async Task A_replayed_refusal_does_not_disclose_a_host_path(string reason)
    {
        var launcher = Launcher(Config());
        launcher.NamedLaunch = (_, _, _) => Task.FromResult(new LaunchResult(LaunchOutcome.Refused, reason));
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "fixture" };
        Assert.Equal(reason, (await launcher.LaunchAsync(request, Principal)).Reason);
        var (handle, _, channel) = Pipe(launcher);

        var repeat = await Replay(handle, channel, request);

        Assert.Equal(LaunchOutcome.Refused, repeat.Outcome);
        Assert.Equal("the launch could not be completed; check details at the machine", repeat.Reason);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("copilot")]
    public async Task The_options_readback_lists_only_offered_agents_models_and_workspace_labels_without_paths(string agentId)
    {
        File.WriteAllText(Path.Combine(f.Root, HostSettings.FileName), """
            {"agents":{"enabled":true,"restrictions":"on","inbound":{"local":{"launch":{
              "workspaces":["App"],"permissions":"ask","agents":["AGENT"]}}}}}
            """.Replace("AGENT", agentId));
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var launcher = Launcher(Config(c => c with { Workspaces = [new("App", app, true), new("API", api, true)] }));
        var (handle, _, channel) = Pipe(launcher);

        var options = JsonSerializer.SerializeToElement(await handle(channel, LaunchProtocol.Options, Body(new LaunchRequest { Request = "unused" })), ProtocolJson.Options);

        var agent = Assert.Single(options.GetProperty("agents").EnumerateArray());
        Assert.Equal(agentId, agent.GetProperty("id").GetString());
        Assert.False(agent.TryGetProperty("oneShot", out _));
        Assert.NotEmpty(agent.GetProperty("models").EnumerateArray());
        Assert.Equal("App", Assert.Single(options.GetProperty("workspaces").EnumerateArray()).GetProperty("label").GetString());
        Assert.DoesNotContain("path", options.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Root, options.GetRawText());
        Assert.False(options.TryGetProperty("resumable", out _));
        Assert.False(options.TryGetProperty("trust", out _));
        Assert.DoesNotContain("allowAll", options.GetRawText());
    }

    // #6382: with agents.restrictions off (the default) and no inbound allow-list, an ungranted launch may name any offered agent and
    // any approved workspace the person has not excluded, plain ones too since the owner's Dec 13 16:24 ruling, so the options offer
    // exactly those, still as labels without paths.
    [Fact]
    public async Task With_restrictions_off_and_no_allow_list_the_options_offer_what_an_ungranted_launch_may_name()
    {
        File.WriteAllText(Path.Combine(f.Root, HostSettings.FileName), """{"agents":{"enabled":true,"inbound":{"exclude":{"workspaces":["API"]}}}}""");
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var launcher = Launcher(Config(c => c with { Workspaces = [new("App", app, true), new("API", api, true), new("Open", f.Root, false)] }));
        var (handle, _, channel) = Pipe(launcher);

        var options = JsonSerializer.SerializeToElement(await handle(channel, LaunchProtocol.Options, Body(new LaunchRequest { Request = "unused" })), ProtocolJson.Options);

        Assert.Equal((await launcher.OptionsAsync()).Agents.Select(a => a.Id), options.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Contains("claude", options.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Equal(["App", "Open"], options.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("label").GetString()));
        Assert.DoesNotContain(f.Root, options.GetRawText());
    }

    [Fact]
    public async Task A_replayed_launch_that_waited_behind_a_startup_question_hides_it_and_never_answers_it()
    {
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?",
            "\u276f 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var launcher = Launcher(Config(c => c with { QueueWait = TimeSpan.FromSeconds(1) }));
        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App" }, "person-device");
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App" };
        // #5551: an agent's launch waits behind the question rather than being told busy, and at its deadline fails queue-timeout.
        var waiting = launcher.LaunchAsync(request, Principal);
        await WaitForLogAsync($"launch {request.Request![..8]}: waiting to start");
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(LaunchOutcome.Failed, (await waiting.WaitAsync(Patience)).Outcome);
        var (handle, _, channel) = Pipe(launcher);

        var repeat = await Replay(handle, channel, request);

        Assert.Equal(LaunchOutcome.Failed, repeat.Outcome);
        Assert.Null(repeat.Trust);
        Assert.DoesNotContain(app, repeat.Reason);
        Assert.DoesNotContain("Copilot", repeat.Reason);
        Assert.Empty(screens.Typed);
        Assert.Single(starter.Specs);
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "untrusted-wire-id";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
