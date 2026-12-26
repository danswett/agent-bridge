using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

[Trait("Category", "Network")]
public sealed class AgentAdoptionPipeTests : IAsyncLifetime
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abap3-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider clock = new();
    readonly List<string> logs = [];
    readonly Fixture fixture = new();
    readonly Callers callers = new();
    readonly Launcher launcher = new();
    AgentCredentials store = null!;
    SessionSource source = null!;
    SessionService sessions = null!;
    LocalServer server = null!;
    string events = "";
    const string Session = "88888888-8888-4888-8888-888888888888";
    static DateTimeOffset Started { get { using var p = Process.GetCurrentProcess(); return p.StartTime.ToUniversalTime(); } }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        events = fixture.CopilotSession(Session, Environment.ProcessId);
        fixture.Processes.Run(AgentKind.Copilot, Environment.ProcessId);
        source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        sessions = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"), launcher: launcher);
        store = new AgentCredentials(root, "machine1", clock, logs.Add, (_, _) => true);
        server = LocalServer.Start(LocalEndpoint.For(root), LocalApi.Handler(sessions, null!, callers, logs.Add, credentials: store, audit: new AgentAuditLog(root, clock, logs.Add)));
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        await source.DisposeAsync();
        fixture.Dispose();
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task The_pipe_issues_once_inside_the_window_and_never_logs_the_token()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        store.Adopt(Session, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var claim = await ch.CallAsync<AgentCredentialResult>(AgentProtocol.Credential);
        Assert.Equal("agent:machine1/" + Session, claim.Principal);
        Assert.DoesNotContain(logs, l => l.Contains(claim.Token));
        var twice = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Credential));
        Assert.Equal("refused: no adopted session covers this caller", twice.Message);
        await ch.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = claim.Token });
        var credentialed = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Credential));
        Assert.Equal("refused: this connection already has an agent credential", credentialed.Message);
    }

    [Fact]
    public async Task The_pipe_renews_only_on_a_connection_that_said_hello()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var token = store.Mint(Session, "launch-1", Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var early = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Renew));
        Assert.Equal("refused: this connection has no agent credential", early.Message);
        var hello = await ch.CallAsync<AgentHelloResult>(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        clock.Advance(TimeSpan.FromDays(6));
        var renewed = await ch.CallAsync<AgentRenewResult>(AgentProtocol.Renew);
        Assert.True(renewed.Renewed);
        Assert.Equal((hello.Principal, hello.Scope, clock.GetUtcNow().AddDays(7)), (renewed.Principal, renewed.Scope, renewed.ExpiresAt));
        Assert.DoesNotContain(logs, l => l.Contains(token));
        store.RevokeSession(Session, "stopped");
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Renew));
        var rows = Directory.EnumerateFiles(Path.Combine(root, "audit"), "agents-*.jsonl").SelectMany(File.ReadLines).Where(l => l.Contains(AgentProtocol.Renew));
        Assert.Equal(["attempted", "accepted", "refused"], rows.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("outcome").GetString()));
    }

    [Fact]
    public async Task The_pipe_refuses_a_lapsed_window_without_issuing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        store.Adopt(Session, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        clock.Advance(TimeSpan.FromMinutes(AgentProtocol.AdoptionMinutes));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var error = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Credential));
        Assert.Equal("refused: no adopted session covers this caller", error.Message);
        Assert.Equal(0, store.Count);
    }

    [Theory]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    public async Task A_person_can_adopt_a_discovered_session_and_revoke_the_pending_window(CallerKind kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = kind;
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var adopted = await ch.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, new AgentAdoptRequest { Session = Session });
        Assert.Equal(AgentProtocol.ScopeRead, adopted.Scope);
        Assert.True(callers.Fresh);
        Assert.True((await ch.CallAsync<AgentRevokeResult>(AgentProtocol.Revoke, new AgentRevokeRequest { Session = Session })).Revoked);
        Assert.Null(store.Claim(new ProcessAncestry([new PeerProcess(Environment.ProcessId, Started, "fixture")], true)).Token);
    }

    [Fact]
    public async Task Repeating_the_app_opt_in_preserves_the_original_pending_window()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await MatchDiscoveredProcessToPipe();
        callers.Kind = CallerKind.App;
        await using var app = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var request = new AgentAdoptRequest { Session = Session };
        var first = await app.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(first, await app.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request));
        Assert.Equal(0, store.Count);
        clock.Advance(TimeSpan.FromMinutes(AgentProtocol.AdoptionMinutes - 1));
        Assert.Null(store.Claim(Ancestry()).Token);
    }

    [Theory]
    [InlineData(CallerKind.App, false)]
    [InlineData(CallerKind.HostCli, false)]
    [InlineData(CallerKind.App, true)]
    public async Task An_expired_opt_in_can_be_opened_again_by_a_person(CallerKind kind, bool claimed)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await MatchDiscoveredProcessToPipe();
        callers.Kind = kind;
        await using var person = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var request = new AgentAdoptRequest { Session = Session };
        var first = await person.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request);
        if (claimed) { Assert.NotNull(store.Claim(Ancestry()).Token); }
        clock.Advance(claimed ? TimeSpan.FromDays(AgentCredentials.DefaultDays) : TimeSpan.FromMinutes(AgentProtocol.AdoptionMinutes));

        var next = await person.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request);

        Assert.True(next.ExpiresAt > first.ExpiresAt);
        Assert.Equal(clock.GetUtcNow().AddMinutes(AgentProtocol.AdoptionMinutes), next.ExpiresAt);
        Assert.NotNull(store.Claim(Ancestry()).Token);
    }

    [Fact]
    public async Task Explicit_person_CLI_readoption_still_replaces_a_claimed_credential()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await MatchDiscoveredProcessToPipe();
        callers.Kind = CallerKind.HostCli;
        await using var person = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var request = new AgentAdoptRequest { Session = Session };
        await person.CallAsync(AgentProtocol.Adopt, request);
        var old = store.Claim(Ancestry()).Token!;

        await person.CallAsync(AgentProtocol.Adopt, request);

        Assert.Null(store.Check(old, Ancestry()).Accepted);
        Assert.NotNull(store.Claim(Ancestry()).Token);
    }

    [Fact]
    public async Task Repeating_the_app_opt_in_keeps_the_claimed_credential_and_connection()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await MatchDiscoveredProcessToPipe();
        callers.Kind = CallerKind.App;
        await using var app = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var request = new AgentAdoptRequest { Session = Session };
        await app.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request);
        var claim = store.Claim(Ancestry());
        await using var agent = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        await agent.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = claim.Token! });
        clock.Advance(TimeSpan.FromMinutes(1));

        var repeated = await app.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, request);

        Assert.Equal(claim.Credential!.ExpiresAt, repeated.ExpiresAt);
        Assert.NotNull(store.Check(claim.Token, Ancestry()).Accepted);
        Assert.Null(store.Claim(Ancestry()).Token);
        Assert.Equal(1, store.Count);
        Assert.NotNull(await agent.CallAsync<AgentRenewResult>(AgentProtocol.Renew));
    }

    [Theory]
    [InlineData(CallerKind.App, AgentProtocol.Adopt, false)]
    [InlineData(CallerKind.HostCli, AgentProtocol.Adopt, true)]
    [InlineData(CallerKind.App, AgentProtocol.Revoke, true)]
    [InlineData(CallerKind.HostCli, AgentProtocol.Revoke, false)]
    public async Task A_credentialed_connection_never_becomes_a_person_even_after_revocation(CallerKind kind, string op, bool revoked)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = kind;
        var token = store.Mint("source-session", "launch1", Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        store.Adopt(Session, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        await using var agent = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        await agent.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        if (revoked) { store.Revoke("source-session", "fixture"); }

        var error = await Assert.ThrowsAsync<HostErrorException>(() =>
            agent.CallAsync(op, new AgentAdoptRequest { Session = Session }));

        Assert.Contains("for the person at this machine", error.Message);
        Assert.True(callers.Fresh);
        Assert.NotNull(store.Claim(Ancestry()).Token);
    }

    // #8477 review: an answer from a pipe that said hello with a credential goes under the untraced sender even after the credential
    // was revoked and the caller classifies as the app or the host's command line, so a headless approval refuses it.
    [Theory]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    public async Task A_formerly_credentialed_connection_answers_as_untraced_not_as_the_person(CallerKind kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = kind;
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var at = Path.Combine(root, "answer");
        Directory.CreateDirectory(at);
        await using var answering = LocalServer.Start(LocalEndpoint.For(at), LocalApi.Handler(
            new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"), answers: answers), null!, callers, logs.Add, credentials: store));
        var token = store.Mint("source-session", "launch1", Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        await using var agent = await LocalClient.ConnectAsync(LocalEndpoint.For(at));
        await agent.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        store.Revoke("source-session", "fixture");

        await agent.CallAsync<AnswerResult>(Ops.SessionAnswer, new { id = Session, question = "q1", request = Guid.NewGuid().ToString(), text = "yes" });

        var sender = Assert.Single(answers.Senders);
        Assert.StartsWith("untraced:", sender);
    }

    // Copilot review on #10090: a pipe whose credential was revoked is never the person's, so it is neither offered nor allowed a discard.
    [Fact]
    public async Task A_formerly_credentialed_app_pipe_is_neither_offered_nor_allowed_a_queue_discard()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = CallerKind.App;
        var at = Path.Combine(root, "queue");
        Directory.CreateDirectory(at);
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { QueueAction = (_, _, _) => new QueueActionResult(QueueActionOutcome.Done) };
        await using var server = LocalServer.Start(LocalEndpoint.For(at), LocalApi.Handler(service, new HostControl(new HostControlOptions { Profile = "test", Folder = at, Version = "0.1.0",
            Machine = new("machine1", "Fixture", "windows", "0.1.0"), Running = new(RemoteApproval: false), SignIn = (_, _, _) => throw new InvalidOperationException(),
            SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { } }), callers, logs.Add, credentials: store));
        var token = store.Mint("source-session", "launch1", Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        await using var pipe = await LocalClient.ConnectAsync(LocalEndpoint.For(at));
        await pipe.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        store.Revoke("source-session", "fixture");

        Assert.DoesNotContain(SessionQueueActions.DiscardCapability, (await pipe.CallAsync<HelloResult>(Ops.Hello, new { })).Capabilities);
        var error = await Assert.ThrowsAsync<HostErrorException>(() => pipe.CallAsync(SessionQueueActions.Op, new { id = Session, request = Guid.NewGuid().ToString(), action = "discard", reason = "stale" }));
        Assert.Contains("acting on a queued message is for the person in the app", error.Message);
    }

    [Fact]
    public async Task An_app_opt_in_reports_the_named_store_failure_instead_of_success()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = CallerKind.App;
        store.Mint(Session, AgentCredentials.AdoptedLaunch, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        store.Revoke(Session, "fixture");
        Assert.NotNull(store.Problem);
        await using var app = await LocalClient.ConnectAsync(LocalEndpoint.For(root));

        var error = await Assert.ThrowsAsync<HostErrorException>(() =>
            app.CallAsync(AgentProtocol.Adopt, new AgentAdoptRequest { Session = Session }));

        Assert.Equal("refused: the credential store is unavailable", error.Message);
        Assert.Null(store.Claim(Ancestry()).Token);
    }

    static ProcessAncestry Ancestry() => new([new PeerProcess(Environment.ProcessId, Started, "fixture")], true);

    async Task MatchDiscoveredProcessToPipe()
    {
        fixture.CopilotSession(Session, Environment.ProcessId, lockWrite: Started);
        fixture.Processes.Run(AgentKind.Copilot, Environment.ProcessId, startedAt: Started);
        await source.RefreshAsync();
    }

    [Theory]
    [InlineData(CallerKind.Agent, AgentProtocol.Adopt)]
    [InlineData(CallerKind.Other, AgentProtocol.Adopt)]
    [InlineData(CallerKind.Agent, AgentProtocol.Revoke)]
    [InlineData(CallerKind.Other, AgentProtocol.Revoke)]
    public async Task Adoption_mutations_refuse_agents_and_unattributed_callers(CallerKind kind, string op)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = kind;
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var error = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, new { session = Session }));
        Assert.Contains("for the person at this machine", error.Message);
        Assert.True(callers.Fresh);
    }

    [Theory]
    [InlineData(AgentProtocol.Adopt)]
    [InlineData(AgentProtocol.Revoke)]
    [InlineData(AgentProtocol.Credential)]
    public async Task The_relay_session_handler_never_serves_adoption(string op)
    {
        Assert.Null(await sessions.HandleAsync(null!, op, JsonSerializer.SerializeToElement(new { session = Session })));
        Assert.Equal(0, store.Count);
    }

    [Theory]
    [InlineData("adopt")]
    [InlineData("revoke")]
    public async Task The_cli_refuses_person_commands_before_connecting_inside_an_agent(string verb)
    {
        var error = new StringWriter();
        Assert.Equal(4, await AgentCommands.RunAsync(["agents", verb, Session], root, () => true, TextWriter.Null, error));
        Assert.False(File.Exists(Path.Combine(root, AgentCredentials.FileName)));
    }

    [Theory]
    [InlineData("adopt")]
    [InlineData("revoke")]
    public async Task A_trailing_profile_is_rejected_before_the_person_guard_or_connection(string verb)
    {
        var guarded = false;
        var error = new StringWriter();
        var result = await AgentCommands.RunWithProfileAsync(["agents", verb, Session, "--profile"], root,
            () => { guarded = true; return true; }, TextWriter.Null, error);
        Assert.Equal(2, result);
        Assert.False(guarded);
        Assert.Contains("--profile requires one valid profile name", error.ToString());
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task An_invalid_profile_is_rejected_before_the_person_guard_or_connection()
    {
        var error = new StringWriter();
        Assert.Equal(2, await AgentCommands.RunWithProfileAsync(["agents", "adopt", Session, "--profile", "..\\outside"], root,
            () => throw new InvalidOperationException("must not check"), TextWriter.Null, error));
        Assert.Contains("--profile requires one valid profile name", error.ToString());
    }

    [Fact]
    public void Adoption_never_returns_a_new_process_that_appeared_after_the_guard_ran()
    {
        var original = source.ProcessOf(Session)!;
        launcher.Checking = () =>
        {
            fixture.Processes.Run(AgentKind.Copilot, original.Id, startedAt: original.StartedAt!.Value.AddHours(1));
            Task.Run(() => source.RefreshAsync()).GetAwaiter().GetResult();
        };
        var checkedProcess = sessions.ProcessForAdoption(Session);
        Assert.NotEqual(original, source.ProcessOf(Session));
        Assert.Equal(original, checkedProcess);
    }

    [Fact]
    public async Task The_cli_prints_only_the_claimed_token_and_exits_nonzero_on_refusal()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        store.Adopt(Session, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await AgentCommands.RunAsync(["agents", "credential"], root, () => throw new InvalidOperationException(), output, error));
        var token = output.ToString().Trim();
        Assert.Equal(AgentProtocol.TokenLength, token.Length);
        Assert.DoesNotContain(token, error.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(1, await AgentCommands.RunAsync(["agents", "credential"], root, () => false, output, error));
        Assert.Equal("", output.ToString());
        Assert.Contains("no adopted session", error.ToString());
    }

    [Fact]
    public async Task The_cli_routes_a_persons_adopt_and_revoke_with_the_selected_scope()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = CallerKind.HostCli;
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await AgentCommands.RunWithProfileAsync(["agents", "adopt", Session, "--scope", "read+reply", "--profile", Path.GetFileName(root)], Path.GetDirectoryName(root)!, () => false, output, error));
        Assert.Contains("as read+reply", output.ToString());
        Assert.Contains("--profile " + Path.GetFileName(root), output.ToString());
        Assert.Equal(0, await AgentCommands.RunWithProfileAsync(["agents", "revoke", Session, "--profile", Path.GetFileName(root)], Path.GetDirectoryName(root)!, () => false, output, error));
        Assert.Contains("no longer acts", output.ToString());
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task A_persons_cli_revoke_removes_launch_scope_and_refuses_the_sessions_next_launch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var token = store.Mint(Session, "launch1", Environment.ProcessId, Started, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        await using var agent = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        await agent.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        var ancestry = new ProcessAncestry([new PeerProcess(Environment.ProcessId, Started, "fixture")], true);
        Assert.NotNull(store.Check(token, ancestry).Accepted);
        Assert.Equal(4, await AgentCommands.RunAsync(["agents", "revoke", Session], root, () => true, TextWriter.Null, TextWriter.Null));
        Assert.NotNull(store.Check(token, ancestry).Accepted);

        callers.Kind = CallerKind.HostCli;
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await AgentCommands.RunAsync(["agents", "revoke", Session], root, () => false, output, error));
        Assert.Contains("no longer acts", output.ToString());
        Assert.Equal("", error.ToString());
        Assert.Null(store.Check(token, ancestry).Accepted);
        callers.Kind = CallerKind.Agent;
        var refusal = await Assert.ThrowsAsync<HostErrorException>(() =>
            agent.CallAsync(LaunchProtocol.Launch, new LaunchRequest { Request = Guid.NewGuid().ToString("D") }));
        Assert.Contains("for the person", refusal.Message);
    }

    [Fact]
    public async Task The_cli_treats_an_absent_revocation_as_a_successful_no_op()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = CallerKind.HostCli;
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await AgentCommands.RunAsync(["agents", "revoke", Session], root, () => false, output, error));
        Assert.Contains("had no adoption or credential", output.ToString());
        Assert.Equal("", error.ToString());
        Assert.True(callers.Fresh);
    }

    [Theory]
    [InlineData("""{"session":"missing"}""")]
    [InlineData("""{"session":null}""")]
    [InlineData("""{"session":123}""")]
    [InlineData("""{"session":"88888888-8888-4888-8888-888888888888","scope":"read+reply+launch"}""")]
    public async Task Invalid_adoption_requests_fail_without_issuing(string body)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Kind = CallerKind.App;
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Adopt, JsonSerializer.Deserialize<JsonElement>(body)));
        Assert.Equal(0, store.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_host_launched_process_is_not_adoptable_even_without_a_current_credential(bool revoked, bool child)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var process = source.ProcessOf(Session)!;
        launcher.Processes = [new Started(child ? process.Id + 1 : process.Id, process.StartedAt!.Value)];
        if (revoked) { store.Mint(Session, "launch1", process.Id, process.StartedAt.Value, AgentProtocol.ScopeRead); store.Revoke(Session, "fixture"); }
        callers.Kind = CallerKind.HostCli;
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var error = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(AgentProtocol.Adopt, new AgentAdoptRequest { Session = Session }));
        Assert.Contains("host launched", error.Message);
        Assert.Equal(0, store.Count);
    }

    sealed class Launcher : ISessionLauncher
    {
        public IReadOnlyList<Started> Processes { get; set; } = [];
        public Action? Checking { get; set; }
        public bool Available => false;
        public IReadOnlyList<Started> LaunchedProcesses() => Processes;
        public bool LaunchedSession(string session, SessionProcess? process)
        {
            Checking?.Invoke();
            return session == Session && Processes.Count > 0;
        }
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    sealed class Callers : ICallerGuard
    {
        public CallerKind Kind { get; set; } = CallerKind.Other;
        public bool Fresh { get; private set; }
        public Caller Classify(AgentBridge.Transport.IProtocolChannel channel, bool fresh = false) { Fresh = fresh; return new(Kind, "fixture"); }
    }
}
