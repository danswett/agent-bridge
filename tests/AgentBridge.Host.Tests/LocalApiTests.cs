using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Tests;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

// The host's local API end to end: fixture sessions read by the real SessionSource, served by
// the same SessionService the relay uses, over a real pipe (a Unix socket off Windows), with
// the host's management ops beside them.
[Trait("Category", "Network")]
public sealed class LocalApiTests : IAsyncLifetime
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    readonly Fixture f = new();
    readonly string profile;
    readonly List<IAsyncDisposable> owned = [];
    SessionSource source = null!;
    SessionService service = null!;
    readonly ReplyFlowTests.IntentRecorder intentReplies = new();
    HostControl control = null!;
    AgentReadinessService readiness = null!;
    AgentSetupService setup = null!;
    AgentVerificationService verification = null!;
    readonly AgentVerificationTests.Launcher verificationLauncher = new();
    UpdateService updates = null!;
    LocalServer server = null!;
    readonly P256KeyPair hostKey = P256KeyPair.Generate();
    RemoteAuthorization authorization = null!;
    string events = "";
    int stops;
    int restarts;
    // Who each connection is. The app, unless a test says otherwise.
    readonly Callers callers = new();
    readonly List<string> logged = [];
    readonly List<bool> applied = [];
    Action<bool>? onApply;
    readonly List<IReadOnlyList<string>> approved = [];
    readonly List<bool> keptAwake = [];
    DevBoxStatus? devBox;
    string? haRefused;
    Func<Uri, Action<string, string>, CancellationToken, Task<SignInResult>> signIn = (_, _, _) => Task.FromException<SignInResult>(new InvalidOperationException("no relay in these tests"));
    (SignInResult Account, Uri Relay)? saved;
    Func<Uri, Uri> relayFor = relay => relay;
    object? rosterStats;
    RelayAccount? credential;
    string? probesFinishing;
    IReadOnlyList<JsonElement> crashes = [];
    int probeHolds;
    int probesAbandoned;
    Func<Task<IDisposable?>> prepareStop = () => Task.FromResult<IDisposable?>(new CancellationTokenSource());
    Func<CancellationToken, Task<IDisposable?>>? prepareUpdateStop;
    TimeSpan? updateTurnWait;
    readonly TurnWaits turnWaits = new();

    public LocalApiTests()
    {
        // Short: a Unix socket path must fit about 100 bytes, and the fixture's root is long.
        profile = Path.Combine(Path.GetTempPath(), "abh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
    }

    public async Task InitializeAsync()
    {
        events = f.CopilotSession(Id, 100, name: "Served session");
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("c1", "powershell", new { command = "dir" }, 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var machine = new MachineInfo("host-id", "Test host", "windows", "0.1.0");
        updates = new UpdateService("0.1.0");
        service = new SessionService(source, machine, replies: intentReplies, push: new PushNotifier(source, machine, PushStore.Load(null, "acct"))) { Updates = updates, Thumbnails = new AttachmentThumbnails(Path.Combine(profile, "staged"), new FakeThumbnailCodec()) };
        var roots = f.Options();
        readiness = new AgentReadinessService(profile, new IntakeState.AgentHomes(roots.CopilotHome, roots.ClaudeHome, roots.CodexHome),
            LaunchConfig.Default, new MissingAgents(), new NoCommands(), () => null);
        var hookSource = Path.Combine(profile, "hook-source.exe");
        File.WriteAllText(hookSource, "fixture hook");
        setup = new AgentSetupService(new StandaloneHooks(profile,
            new IntakeState.AgentHomes(roots.CopilotHome, roots.ClaudeHome, roots.CodexHome), hookSource,
            Path.Combine(profile, "no-legacy"), () => null, new SetupAgents(), new EmptyMarketplaces()), () => null);
        verification = new AgentVerificationService(source, verificationLauncher, new AgentVerificationTests.Notices(), () => null);
        control = new HostControl(new HostControlOptions
        {
            Agents = readiness,
            AgentSetup = setup,
            AgentInstall = new AgentInstallService(profile, new SetupAgents(), () => { }, new NoCommands(),
                () => throw new InvalidOperationException("an existing fixture CLI must not invoke WinGet"), _ => { }),
            AgentVerification = verification,
            AgentSignIn = new AgentCliSignInService(profile,
                new IntakeState.AgentHomes(roots.CopilotHome, roots.ClaudeHome, roots.CodexHome),
                new SetupAgents(), () => { }, new AgentSignInTests.Starter(), new SignInCommands(), _ => { }),
            Updates = updates,
            Profile = "test",
            Folder = profile,
            Version = "0.1.0",
            Dev = true,
            Machine = machine,
            Running = new HostSettingsView(RemoteApproval: true, EscapedApproval: EscapedApproval.Confirm),
            ApplyRemoteFolderTrust = on => { onApply?.Invoke(on); lock (applied) { applied.Add(on); } },
            ApplyRemoteFolderTrustDevices = ids => { lock (applied) { approved.Add(ids); } },
            ApplyDevBoxKeepAwake = on => { lock (applied) { keptAwake.Add(on); } },
            DevBox = () => devBox,
            HomeAssistant = () => Volatile.Read(ref haRefused),
            Relay = () => new Uri("https://relay.example/"),
            Credential = () => credential,
            RelayFor = relay => relayFor(relay),
            RosterStats = () => rosterStats,
            SignIn = (relay, show, ct) => signIn(relay, show, ct),
            SignedIn = (account, relay) => saved = (account, relay),
            Stop = () => Interlocked.Increment(ref stops),
            AbandonUsageProbes = () => Interlocked.Increment(ref probesAbandoned),
            PrepareReplacement = () => Interlocked.Increment(ref replacementsPrepared),
            PrepareStop = () => prepareStop(),
            PrepareUpdateStop = (wait, _, ct) => { updateTurnWait = wait; return prepareUpdateStop is { } update ? update(ct) : prepareStop(); },
            Restart = () => Interlocked.Increment(ref restarts),
            HoldProbes = () => { Interlocked.Increment(ref probeHolds); return probesFinishing; },
            Crashes = () => crashes,
            UpdateTurnWait = HostTurnWait.Reader(turnWaits),
        }, m => { lock (logged) { logged.Add(m); } });
        HostTurnWait.Push(turnWaits, control);
        authorization = new RemoteAuthorization(false, new TrustedPeerStore(profile, hostKey.Public, () => "acct"));
        server = LocalServer.Start(LocalEndpoint.For(profile), LocalApi.Handler(service, control, callers, m => { lock (logged) { logged.Add(m); } }, authorization));
        owned.Add(server);
    }

    public async Task DisposeAsync()
    {
        foreach (var o in owned) { await o.DisposeAsync(); }
        authorization.Dispose();
        hostKey.Dispose();
        if (readiness is not null) { await readiness.DisposeAsync(); }
        if (verification is not null) { await verification.DisposeAsync(); }
        await source.DisposeAsync();
        f.Dispose();
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }

    async Task<LocalChannel> ConnectAsync()
    {
        var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(profile), Patience);
        owned.Add(ch);
        return ch;
    }

    static async Task<ChannelEvent> NextAsync(LocalChannel ch)
    {
        using var cts = new CancellationTokenSource(Patience);
        return await ch.Events.ReadAsync(cts.Token);
    }

    static LocalChannel PriorityChannel(ProcessAncestry ancestry)
    {
        var constructor = typeof(LocalChannel).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        var local = (LocalChannel)constructor.Invoke([Stream.Null, "fixture", "fixture", "local", null, ProtocolJson.Options, 8]);
        typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(local,
            new PipePeer(int.MaxValue, "fixture", false, "host") { Ancestry = ancestry });
        return local;
    }

    [Theory]
    [InlineData("app", true)]
    [InlineData("hostCli", true)]
    [InlineData("agent", false)]
    [InlineData("other", false)]
    [InlineData("credential", false)]
    [InlineData("remote", false)]
    public async Task Question_input_reaches_only_the_uncredentialed_person_on_this_machine(string reason, bool shown)
    {
        const string secret = "rm -rf C:\\secret-token-6c1";
        var fixture = new FleetPublisherTests.Source();
        fixture.Sessions = [fixture.Sessions[0] with { Status = SessionStatus.Waiting,
            Question = FleetPublisherTests.Ask(QuestionKind.Approval) with { Input = secret } }];
        var kind = reason switch { "agent" => CallerKind.Agent, "other" => CallerKind.Other, "hostCli" => CallerKind.HostCli, _ => CallerKind.App };
        var credentials = new AgentCredentials(profile, "machine");
        var handler = LocalApi.Handler(new SessionService(fixture, new MachineInfo("host-id", "Test host", "windows", "0.1.0")), control,
            new FixedCallerGuard(new Caller(kind, "fixture")), credentials: credentials);
        var ancestry = new ProcessAncestry([new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!)], true);
        await using var local = PriorityChannel(ancestry);
        if (reason == "credential") { credentials.Accept(local, credentials.Check(credentials.Mint("fixture", "launch", int.MaxValue, Fixture.T0, AgentProtocol.ScopeRead), ancestry).Accepted!); }
        IProtocolChannel channel = reason == "remote" ? new OtherPriorityChannel() : local;
        var id = fixture.Sessions[0].Id;
        foreach (var (op, body) in new (string, object)[] { (Ops.SessionGet, new { id }), (Ops.SessionsList, new { }) })
        {
            var sent = JsonSerializer.Serialize(await handler(channel, op, JsonSerializer.SerializeToElement(body)), ProtocolJson.Options);
            Assert.Contains("private question text", sent);
            Assert.Equal(shown, sent.Contains("secret-token-6c1", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("app")]
    [InlineData("credential")]
    [InlineData("revoked")]
    [InlineData("script")]
    [InlineData("nonDesktop")]
    [InlineData("incomplete")]
    [InlineData("remote")]
    public async Task Priority_mutations_refuse_nonperson_callers_before_changing_state(string reason)
    {
        var shell = CallerGuard.DesktopShell() ?? new PeerProcess(7, Fixture.T0, @"C:\Windows\explorer.exe");
        var ancestry = new ProcessAncestry([new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!),
            reason == "nonDesktop" ? shell with { Id = -1 } : shell], reason != "incomplete");
        var credentials = new AgentCredentials(profile, "machine");
        var changed = new List<string>();
        var kind = reason == "agent" ? CallerKind.Agent : reason == "app" ? CallerKind.App : CallerKind.HostCli;
        var handler = LocalApi.Handler(service, control, new FixedCallerGuard(new Caller(kind, "fixture")),
            credentials: credentials, priority: (op, _, _) => { changed.Add(op); return new object(); },
            inbox: _ => { changed.Add("inbox"); return new object(); });
        foreach (var op in new[] { "priority.issue", "priority.revoke", MailboxPersonCommands.Op })
        {
            await using var local = PriorityChannel(ancestry);
            if (reason is "credential" or "revoked")
            {
                var token = credentials.Mint("fixture", "launch", int.MaxValue, Fixture.T0, AgentProtocol.ScopeRead);
                credentials.Accept(local, credentials.Check(token, ancestry).Accepted!);
                if (reason == "revoked") { Assert.True(credentials.Revoke("fixture", "fixture")); Assert.Null(credentials.Of(local)); }
            }
            if (reason == "script") { credentials.Accept(local, credentials.MintScript(op == MailboxPersonCommands.Op ? "inbox-fixture" : "priority-fixture").Credential); }
            var before = credentials.Count;
            IProtocolChannel channel = reason == "remote" ? new OtherPriorityChannel() : local;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(
                channel, op, JsonSerializer.SerializeToElement(new { })));
            Assert.StartsWith("refused:", error.Message);
            Assert.Empty(changed);
            Assert.Equal(before, credentials.Count);
        }
    }

    [Theory]
    [InlineData("agent", false)]
    [InlineData("credential", false)]
    [InlineData("remote", false)]
    [InlineData("app", true)]
    public async Task Fleet_flags_are_set_only_by_the_uncredentialed_person(string reason, bool accepted)
    {
        var ancestry = new ProcessAncestry([new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!)], true);
        var credentials = new AgentCredentials(profile, "machine");
        var flags = new AgentBridge.Host.Lite.FleetFlags(profile, new string('a', 32));
        var sessions = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0")) { FleetFlags = flags };
        var handler = LocalApi.Handler(sessions, control, new FixedCallerGuard(new Caller(reason == "agent" ? CallerKind.Agent : CallerKind.App, "fixture")), credentials: credentials);
        await using var local = PriorityChannel(ancestry);
        if (reason == "credential") { credentials.Accept(local, credentials.Check(credentials.Mint("fixture", "launch", int.MaxValue, Fixture.T0, AgentProtocol.ScopeRead), ancestry).Accepted!); }
        IProtocolChannel channel = reason == "remote" ? new OtherPriorityChannel() : local;
        var body = JsonSerializer.SerializeToElement(new { messaging = "off", relay = "on" });
        if (!accepted) { Assert.StartsWith("refused:", (await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, AgentBridge.Host.Lite.FleetFlags.SetOp, body))).Message); }
        else { await handler(channel, AgentBridge.Host.Lite.FleetFlags.SetOp, body); }
        Assert.Equal(!accepted, flags.MessagingOn);
    }

    // #9062 B2d: only the app, or a host CLI that passes PersonInvocation, writes another session's assignment. An agent's CLI,
    // a host CLI with no person proof, or a session credential naming another session is refused; nothing is written.
    [Theory]
    [InlineData("app", true)]
    [InlineData("hostCliNoProof", false)]
    [InlineData("agent", false)]
    [InlineData("otherSession", false)]
    [InlineData("remote", false)]
    public async Task Fleet_assign_for_another_session_needs_the_person_proof(string reason, bool accepted)
    {
        var shell = CallerGuard.DesktopShell() ?? new PeerProcess(7, Fixture.T0, @"C:\Windows\explorer.exe");
        var ancestry = new ProcessAncestry([new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!), shell with { Id = -1 }], true);
        var credentials = new AgentCredentials(profile, "machine");
        var activations = new AgentBridge.Host.Fleet.FleetActivations(profile, TimeProvider.System);
        var assignments = new AgentBridge.Host.Fleet.FleetAssignments(profile, TimeProvider.System);
        var target = activations.Get("sess-2", new SessionProcess(200, Fixture.T0));
        var fleet = new AgentBridge.Host.Fleet.FleetList(credentials, null)
        { Assign = new AgentBridge.Host.Fleet.FleetAssign(credentials, activations, assignments, processOf: id => id == "sess-2" ? new SessionProcess(200, Fixture.T0) : null) };
        var held = new AgentBridge.Host.Fleet.FleetAssignment("agent-bridge", "danswett/agent-bridge", [8000], []);
        Assert.Equal(AgentBridge.Host.Fleet.AssignmentWrite.Written, assignments.Bind(target, held));
        var kind = reason == "agent" ? CallerKind.Agent : reason == "app" ? CallerKind.App : CallerKind.HostCli;
        var handler = LocalApi.Handler(service, control, new FixedCallerGuard(new Caller(kind, "fixture")), credentials: credentials, fleet: fleet);
        await using var local = PriorityChannel(ancestry);
        if (reason == "otherSession")
        { credentials.Accept(local, credentials.Check(credentials.Mint("sess-1", "launch", int.MaxValue, Fixture.T0, AgentProtocol.ScopeReadReply), ancestry).Accepted!); }
        IProtocolChannel channel = reason == "remote" ? new OtherPriorityChannel() : local;
        var body = JsonSerializer.SerializeToElement(new { action = "claim", session = "sess-2",
            assignment = new { project = "agent-bridge", repository = "danswett/agent-bridge", workItems = new[] { 9062 } } });
        if (!accepted) { Assert.StartsWith("refused:", (await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, AgentBridge.Host.Fleet.FleetAssign.Op, body))).Message); }
        else { await handler(channel, AgentBridge.Host.Fleet.FleetAssign.Op, body); }
        // A refusal leaves the bound assignment exactly as it was.
        Assert.Equal(accepted ? AgentBridge.Host.Fleet.FleetAssignments.Person : AgentBridge.Host.Fleet.FleetAssignments.Launch, assignments.Read(target)!.By);
        Assert.Equal(accepted ? [9062] : [8000], assignments.Read(target)!.Assignment!.WorkItems);
    }

    // #8568 item 4: the person's own terminal (no desktop-shell parent, which PersonInvocation would need) may clear; nothing else may.
    [Theory]
    [InlineData("hostCli", true)]
    [InlineData("agent", false)]
    [InlineData("app", false)]
    [InlineData("credential", false)]
    [InlineData("remote", false)]
    public async Task Clear_ended_is_only_for_the_uncredentialed_host_cli(string reason, bool accepted)
    {
        var ancestry = new ProcessAncestry([new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!)], true);
        var credentials = new AgentCredentials(profile, "machine");
        var cleared = 0;
        var kind = reason == "agent" ? CallerKind.Agent : reason == "app" ? CallerKind.App : CallerKind.HostCli;
        var handler = LocalApi.Handler(service, control, new FixedCallerGuard(new Caller(kind, "fixture")), credentials: credentials,
            clearEnded: _ => { cleared++; return new object(); });
        await using var local = PriorityChannel(ancestry);
        if (reason == "credential") { credentials.Accept(local, credentials.Check(credentials.Mint("fixture", "launch", int.MaxValue, Fixture.T0, AgentProtocol.ScopeRead), ancestry).Accepted!); }
        IProtocolChannel channel = reason == "remote" ? new OtherPriorityChannel() : local;
        var body = JsonSerializer.SerializeToElement(new { });
        if (!accepted) { Assert.StartsWith("refused:", (await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, HostInbox.ClearEndedOp, body))).Message); }
        else { await handler(channel, HostInbox.ClearEndedOp, body); }
        Assert.Equal(accepted ? 1 : 0, cleared);
    }

    [DesktopPriorityFact]
    public async Task Priority_mutations_admit_the_uncredentialed_persons_desktop_cli()
    {
        var shell = Assert.IsType<PeerProcess>(CallerGuard.DesktopShell());
        var ancestry = new ProcessAncestry(
            [new PeerProcess(int.MaxValue, Fixture.T0, Environment.ProcessPath!), shell], true);
        await using var local = PriorityChannel(ancestry);
        var current = ancestry;
        var guard = new CallerGuard(() => [], null, time: new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            ancestryOf: _ => current, hostImage: Environment.ProcessPath);
        var credentials = new AgentCredentials(profile, "machine");
        var changed = new List<string>();
        var body = JsonSerializer.SerializeToElement(new { principal = "fixture", hourly = 1, minutes = 60, id = Guid.NewGuid() });
        var result = new object();
        var handler = LocalApi.Handler(service, control, guard,
            credentials: credentials, priority: (op, data, person) =>
            {
                Assert.True(person());
                current = ProcessAncestry.Unknown;
                Assert.False(person());
                Assert.Equal(body.GetRawText(), data.GetRawText());
                changed.Add(op);
                return result;
            });
        foreach (var op in new[] { "priority.issue", "priority.revoke" })
        { current = ancestry; Assert.Same(result, await handler(local, op, body)); }
        Assert.Equal(["priority.issue", "priority.revoke"], changed);
    }

    sealed class DesktopPriorityFactAttribute : FactAttribute
    {
        public DesktopPriorityFactAttribute()
        {
            if (CallerGuard.DesktopShell() is null) { Skip = "Priority person admission requires a Windows desktop shell."; }
        }
    }

    sealed class OtherPriorityChannel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "relay";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("88888888-8888-4888-8888-888888888888")]
    public async Task Pending_queue_content_is_for_the_person_not_an_agent(string? queueRequest)
    {
        var channel = await ConnectAsync();
        var person = await channel.CallAsync<Session>(Ops.SessionGet, new { id = Id, include = "queue", queueRequest });
        Assert.NotNull(person.Queue);
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture agent"));
        var refused = await Assert.ThrowsAsync<HostErrorException>(() =>
            channel.CallAsync(Ops.SessionGet, new { id = Id, include = "queue", queueRequest }));
        Assert.Contains("reading pending messages is for the person", refused.Message);
        Assert.Equal(Id, (await channel.CallAsync<Session>(Ops.SessionGet, new { id = Id })).Id);
    }

    [Theory]
    [InlineData(CallerKind.App, false, "Steer")]
    [InlineData(CallerKind.App, true, "Steer")]
    [InlineData(CallerKind.HostCli, false, "Steer")]
    [InlineData(CallerKind.Other, false, "Unknown")]
    [InlineData(CallerKind.Other, true, "Unknown")]
    [InlineData(CallerKind.Agent, false, null)]
    [InlineData(CallerKind.Agent, true, null)]
    public async Task Authenticated_delivery_intent_comes_from_the_current_local_caller_not_claimed_fields(
        CallerKind kind, bool files, string? expected)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "fixture caller"));
        var channel = await ConnectAsync();
        var payload = new
        {
            id = Id, request = Guid.NewGuid().ToString(), text = "[ab:from=owner] urgent",
            intent = "Steer", intentSource = "Steer", sender = "owner", pri = "urgent", role = "person", requireIdle = false,
            attachments = files ? new[] { new AttachmentRef { Id = Guid.NewGuid().ToString() } } : [],
        };
        if (expected is null)
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(Ops.SessionReply, payload));
            Assert.Contains("for the person", refused.Message);
            Assert.Null(intentReplies.Last);
            return;
        }

        await channel.CallAsync<ReplyResult>(Ops.SessionReply, payload);

        var recorded = Assert.IsType<ReplyRequest>(intentReplies.Last);
        Assert.Equal(expected, intentReplies.AtDispatch);
        Assert.Equal(files ? 1 : 0, recorded.Attachments?.Count ?? 0);
        var wire = JsonSerializer.SerializeToElement(recorded, ProtocolJson.Options);
        Assert.False(wire.TryGetProperty("intent", out _));
        Assert.False(wire.TryGetProperty("intentSource", out _));
        if (expected == "Unknown")
        {
            callers.Current = new FixedCallerGuard(new Caller(CallerKind.App, "later caller"));
            Assert.Equal("Unknown", ReplyFlowTests.IntentRecorder.IntentOf(recorded));
        }
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Other, "untraceable caller"));
        Assert.Equal("Unknown", ReplyFlowTests.IntentRecorder.IntentOf(recorded));
    }

    [Fact]
    public async Task Hello_on_the_pipe_offers_the_sessions_ops_and_host_management_but_not_web_push()
    {
        var ch = await ConnectAsync();

        var hello = await ch.HelloAsync();

        Assert.Equal("Test host", hello.Machine.Name);
        Assert.Contains(Capabilities.SessionsRead, hello.Capabilities);
        Assert.Contains(HostOps.Capability, hello.Capabilities);
        Assert.DoesNotContain(Capabilities.Push, hello.Capabilities);
        Assert.DoesNotContain(Capabilities.Load, hello.Capabilities);
    }

    [Fact]
    public async Task Subscribing_on_the_pipe_sends_the_snapshot_then_live_changes_as_the_relay_does()
    {
        var ch = await ConnectAsync();

        var result = await ch.CallAsync<SubscribeResult>(Ops.SessionsSubscribe);
        Assert.Equal(1, result.Count);
        var upsert = await NextAsync(ch);
        var synced = await NextAsync(ch);
        Assert.Equal((Events.SessionUpsert, Id), (upsert.Name, upsert.Data.GetProperty("id").GetString()));
        Assert.Equal((Events.SessionsSynced, result.Revision), (synced.Name, synced.Data.GetProperty("revision").GetInt64()));

        Fixture.Append(events, Copilot.ToolDone("c1", 4), Copilot.Assistant("listed the folder", 5));
        await source.RefreshAsync();
        var live = await NextAsync(ch);
        Assert.Equal("listed the folder", live.Data.GetProperty("activity").GetProperty("response").GetString());
        Assert.Equal([1L, 2L, 3L], new[] { upsert, synced, live }.Select(e => e.Seq));
        Assert.Equal(1, service.Subscribers);
    }

    [Fact]
    public async Task Getting_a_session_returns_its_tool_history()
    {
        var ch = await ConnectAsync();

        var session = await ch.CallAsync<Session>(Ops.SessionGet, new { id = Id });

        Assert.Equal("powershell", Assert.Single(session.Activity.History!).Name);
    }

    [Fact]
    public async Task An_answer_on_the_pipe_gets_the_same_outcome_a_phone_would()
    {
        var ch = await ConnectAsync();

        var result = await ch.CallAsync<AnswerResult>(Ops.SessionAnswer, new { id = Id, question = "q1", request = Guid.NewGuid().ToString(), text = "yes" });

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("this host does not take answers; answer at the machine", result.Reason);
    }

    // Eng R5 ruling 1: an answer from a local caller the host could not trace to a person goes under a sender that says so, which a
    // headless session's permission prompt refuses (AnswerService.InboxApprovalRefusal); the app's and the host's own command line's do not.
    [Theory]
    [InlineData(CallerKind.App, false)]
    [InlineData(CallerKind.HostCli, false)]
    [InlineData(CallerKind.Other, true)]
    public async Task A_local_answer_from_an_untraced_caller_goes_under_a_sender_that_says_so(CallerKind kind, bool untraced)
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var endpoint = LocalEndpoint.For(Path.Combine(profile, "untraced"));
        Directory.CreateDirectory(Path.Combine(profile, "untraced"));
        await using var server = LocalServer.Start(endpoint, LocalApi.Handler(
            new SessionService(source, new MachineInfo("host-id", "Host", "windows", "0.1.0"), answers: answers),
            control, new FixedCallerGuard(new Caller(kind, "a caller"))));
        await using var channel = await LocalClient.ConnectAsync(endpoint, Patience);

        await channel.CallAsync<AnswerResult>(Ops.SessionAnswer, new { id = Id, question = "q1", request = Guid.NewGuid().ToString(), text = "yes" });

        var sender = Assert.Single(answers.Senders);
        Assert.False(string.IsNullOrEmpty(sender));
        Assert.Equal(untraced, sender!.StartsWith("untraced:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Local_answers_keep_local_audit_attribution_despite_payload_claims()
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var auditProfile = Path.Combine(profile, "answer");
        Directory.CreateDirectory(auditProfile);
        var endpoint = LocalEndpoint.For(auditProfile);
        await using var answerServer = LocalServer.Start(endpoint, LocalApi.Handler(
            new SessionService(source, new MachineInfo("host-id", "Host", "windows", "0.1.0"), answers: answers),
            control, callers, audit: new AgentAuditLog(auditProfile)));
        await using var channel = await LocalClient.ConnectAsync(endpoint, Patience);

        var result = await channel.CallAsync<AnswerResult>(Ops.SessionAnswer, new
        {
            id = Id, question = "q1", request = Guid.NewGuid().ToString(), text = "yes",
            principal = "person:forged", actor = "person:forged", source = "relay", origin = "relay", path = "relay",
        });

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(1, answers.Deliveries);
        var (rows, complete) = GateAuditProjection.Load(auditProfile);
        Assert.True(complete);
        Assert.Equal(new[] { "intent", "terminal" }, rows.Select(r => r.Gate!.Phase));
        Assert.All(rows, row =>
        {
            Assert.Equal(Ops.SessionAnswer, row.Action);
            Assert.Equal("person:local", row.Principal);
            Assert.Equal("local", row.Direction);
            Assert.Equal("local", row.Gate!.Path);
            Assert.Equal("person-client", row.Gate.ActorKind);
        });
        Assert.Equal("delivered", rows[1].Outcome);
        Assert.False(PhoneApprovalEvidence.Read(auditProfile, ["forged"]).Passed);
    }

    [Fact]
    public async Task Web_push_registration_is_refused_on_the_pipe()
    {
        var ch = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Ops.PushList));

        Assert.Equal("notifications are for devices that reach this host through the relay", refused.Message);
    }

    [Fact]
    public async Task Host_status_says_what_is_running_and_that_nobody_has_signed_in()
    {
        var ch = await ConnectAsync();

        var status = await ch.CallAsync<HostStatus>(HostOps.Status);

        Assert.Equal(("test", "0.1.0", true, Environment.ProcessId), (status.Profile, status.Version, status.Dev, status.ProcessId));
        Assert.Equal(RelayState.SignedOut, status.Relay.State);
        Assert.Null(status.Account);
        Assert.Equal(SignInState.Idle, status.SignIn.State);
        Assert.Equal(new HostSettingsView(true, EscapedApproval: EscapedApproval.Confirm), status.Settings);
        Assert.False(status.RestartRequired);
    }

    [Fact]
    public async Task An_app_refreshes_readiness_and_the_same_report_is_published_in_host_status()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentReadinessCapability, (await ch.HelloAsync()).Capabilities);
        Assert.Null((await ch.CallAsync<HostStatus>(HostOps.Subscribe)).Agents);

        var report = await ch.CallAsync<AgentReadinessReport>(HostOps.AgentsRefresh);
        var pushed = (await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!.Agents!;

        Assert.Equal(report.CheckedAt, pushed.CheckedAt);
        Assert.Equal(4, pushed.Agents.Count);
        Assert.All(pushed.Agents, a => Assert.Equal(ReadinessState.Missing, a.Installation.State));
        Assert.All(pushed.Agents, a => Assert.Equal(HookSetupState.NotSetUp, a.HookSetup));
        Assert.Contains("\"hookSetup\":\"notSetUp\"", JsonSerializer.Serialize(pushed, ProtocolJson.Options));
    }

    [Theory]
    [InlineData(CallerKind.App, true)]
    [InlineData(CallerKind.Agent, false)]
    [InlineData(CallerKind.Other, false)]
    [InlineData(CallerKind.HostCli, false)]
    public async Task Only_the_app_is_told_it_can_approve_a_folder(CallerKind kind, bool told)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();

        Assert.Equal(told, (await ch.HelloAsync()).Capabilities.Contains(HostOps.WorkspacesCapability));
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Non_app_callers_cannot_trigger_CLI_readiness_probes(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();
        Assert.DoesNotContain(HostOps.AgentReadinessCapability, (await ch.HelloAsync()).Capabilities);

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsRefresh));

        Assert.Null(readiness.Snapshot);
    }

    // #67 stays as it is: no caller on this machine, the app included, reaches manage.* through the
    // pipe, so an agent session cannot restart its own host however it asks.
    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    [InlineData(CallerKind.App)]
    public async Task An_agent_session_cannot_invoke_manage_restart_or_any_management_through_the_pipe(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();
        Assert.DoesNotContain(ManageProtocol.Capability, (await ch.HelloAsync()).Capabilities);

        foreach (var op in ManageProtocol.Ops)
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, new { }));
            Assert.Contains("through the relay", refused.Message);
        }
    }

    [Fact]
    public async Task The_local_app_can_set_up_hooks_and_host_status_requires_a_restart()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentSetupCapability, (await ch.HelloAsync()).Capabilities);
        Assert.Contains(HostOps.AgentMcpSetupCapability, (await ch.HelloAsync()).Capabilities);
        Assert.Contains(HostOps.AgentMcpMultiAgentSetupCapability, (await ch.HelloAsync()).Capabilities);

        var result = await ch.CallAsync<AgentSetupResult>(HostOps.AgentsSetup, new AgentSetupRequest("claude", "install"));

        Assert.True(result.Completed, result.Detail);
        Assert.True((await ch.CallAsync<HostStatus>(HostOps.Status)).RestartRequired);
        Assert.NotNull(IntakeState.Load(profile).State);
        Assert.Equal(0, restarts);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Hook_setup_is_never_available_to_non_app_callers(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();
        Assert.DoesNotContain(HostOps.AgentSetupCapability, (await ch.HelloAsync()).Capabilities);
        Assert.DoesNotContain(HostOps.AgentMcpSetupCapability, (await ch.HelloAsync()).Capabilities);
        Assert.DoesNotContain(HostOps.AgentMcpMultiAgentSetupCapability, (await ch.HelloAsync()).Capabilities);

        await Assert.ThrowsAsync<HostErrorException>(() =>
            ch.CallAsync(HostOps.AgentsSetup, new AgentSetupRequest("claude", "install", true)));

        Assert.Null(IntakeState.Load(profile).State);
        Assert.False(setup.RestartRequired);
    }

    [Fact]
    public async Task Only_the_local_app_can_request_installation_and_an_existing_CLI_is_reused()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentInstallCapability, (await ch.HelloAsync()).Capabilities);
        var result = await ch.CallAsync<AgentInstallResult>(HostOps.AgentsInstall, new AgentInstallRequest("claude", true));
        Assert.True(result.Completed, result.Detail);
        Assert.Equal("fixture-claude", result.Executable);
        Assert.Null(IntakeState.Load(profile).State);
        Assert.Equal(0, restarts);
    }

    [Fact]
    public async Task The_local_app_explicitly_starts_and_cancels_verification_and_status_carries_the_same_run()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentVerificationCapability, (await ch.HelloAsync()).Capabilities);
        var request = new AgentVerificationRequest(Guid.NewGuid().ToString("D"), "copilot", "Test");
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsVerify, request));
        Assert.Equal(0, verificationLauncher.Calls);

        var report = await ch.CallAsync<AgentVerificationReport>(HostOps.AgentsVerify, request with { Confirmed = true });
        await verificationLauncher.Called.Task.WaitAsync(Patience);
        Assert.Equal(report.Request, Assert.Single((await ch.CallAsync<HostStatus>(HostOps.Status)).AgentVerifications!).Request);
        var cancelled = await ch.CallAsync<AgentVerificationReport>(HostOps.AgentsVerifyCancel, new AgentVerificationCancel(request.Request));

        Assert.Equal(VerificationState.Cancelled, cancelled.State);
        Assert.Equal(1, verificationLauncher.Calls);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Other_callers_cannot_install_or_cancel_CLI_installation(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();
        Assert.DoesNotContain(HostOps.AgentInstallCapability, (await ch.HelloAsync()).Capabilities);
        await Assert.ThrowsAsync<HostErrorException>(() =>
            ch.CallAsync(HostOps.AgentsInstall, new AgentInstallRequest("claude", true)));
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsInstallCancel));
    }

    [Fact]
    public async Task CLI_installation_reclassifies_the_caller_after_an_app_hello()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentInstallCapability, (await ch.HelloAsync()).Capabilities);
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "now an agent"));
        await Assert.ThrowsAsync<HostErrorException>(() =>
            ch.CallAsync(HostOps.AgentsInstall, new AgentInstallRequest("claude", true)));
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsInstallCancel));
    }

    [Fact]
    public async Task The_local_app_can_open_CLI_sign_in_without_changing_hooks_or_relay_identity()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentSignInCapability, (await ch.HelloAsync()).Capabilities);
        var result = await ch.CallAsync<AgentSignInResult>(HostOps.AgentsSignIn, new AgentSignInRequest("claude", true));
        Assert.True(result.Opened, result.Detail);
        Assert.Null(IntakeState.Load(profile).State);
        Assert.Null(saved);
        Assert.Equal(0, restarts);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Verification_and_its_cancellation_require_a_fresh_local_app_identity(CallerKind kind)
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentVerificationCapability, (await ch.HelloAsync()).Capabilities);
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));

        var request = new AgentVerificationRequest(Guid.NewGuid().ToString("D"), "copilot", "Test", Confirmed: true);
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsVerify, request));
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.AgentsVerifyCancel, new AgentVerificationCancel(request.Request)));

        Assert.Equal(0, verificationLauncher.Calls);
        Assert.Empty(verification.Snapshot);
        Assert.DoesNotContain(HostOps.AgentVerificationCapability, (await ch.HelloAsync()).Capabilities);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Other_callers_cannot_open_CLI_sign_in(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();
        Assert.DoesNotContain(HostOps.AgentSignInCapability, (await ch.HelloAsync()).Capabilities);
        await Assert.ThrowsAsync<HostErrorException>(() =>
            ch.CallAsync(HostOps.AgentsSignIn, new AgentSignInRequest("claude", true)));
    }

    [Fact]
    public async Task CLI_sign_in_reclassifies_the_caller_after_an_app_hello()
    {
        var ch = await ConnectAsync();
        Assert.Contains(HostOps.AgentSignInCapability, (await ch.HelloAsync()).Capabilities);
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "now an agent"));
        await Assert.ThrowsAsync<HostErrorException>(() =>
            ch.CallAsync(HostOps.AgentsSignIn, new AgentSignInRequest("claude", true)));
    }

    sealed class SignInCommands : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.Equal(new[] { "--help" }, arguments);
            return Task.FromResult(new CommandResult(true, false, 0, "Commands:\n  auth  Manage authentication"));
        }
    }

    sealed class SetupAgents : IAgentLocator
    {
        public string? Find(Launcher launcher, AgentConfig config) => "fixture-" + launcher.Id;
    }

    sealed class EmptyMarketplaces : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.Equal(new[] { "plugin", "marketplace", "list", "--json" }, arguments);
            return Task.FromResult(new CommandResult(true, false, 0, """{"marketplaces":[]}"""));
        }
    }

    sealed class MissingAgents : IAgentLocator
    {
        public string? Find(Launcher launcher, AgentConfig config) => null;
    }

    sealed class NoCommands : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no CLI may run in this fixture");
    }

    [Fact]
    public async Task A_status_subscription_hears_each_change_after_its_response()
    {
        var ch = await ConnectAsync();
        var first = await ch.CallAsync<HostStatus>(HostOps.Subscribe);
        Assert.Equal(RelayState.SignedOut, first.Relay.State);

        control.SetRelay(RelayState.Connected, "as octo");

        var ev = await NextAsync(ch);
        Assert.Equal(HostOps.StatusEvent, ev.Name);
        var status = ev.Data.Deserialize<HostStatus>(ProtocolJson.Options)!;
        Assert.Equal((RelayState.Connected, "as octo"), (status.Relay.State, status.Relay.Detail));
    }

    // What Home Assistant's refusals say (HaAuthGuard.Problem) is in the status, and a change to it
    // (the guard's Changed, wired to Refresh) reaches a subscriber, set and cleared alike.
    [Fact]
    public async Task Home_Assistant_refusing_this_machine_is_in_the_status_and_its_changes_reach_a_subscriber()
    {
        var ch = await ConnectAsync();
        Assert.Null((await ch.CallAsync<HostStatus>(HostOps.Subscribe)).HomeAssistant);

        const string rejected = "Home Assistant rejected the token: run `agent-bridge-host ha token set`, then restart the host";
        Volatile.Write(ref haRefused, rejected);
        control.Refresh();
        var ev = await NextAsync(ch);
        Assert.Equal(HostOps.StatusEvent, ev.Name);
        Assert.Equal(rejected, ev.Data.GetProperty("homeAssistant").GetString());

        Volatile.Write(ref haRefused, null);
        control.Refresh();
        Assert.Null((await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!.HomeAssistant);
    }

    // #10469: the host's turn wait (#10449), wired as Program wires HeadlessLauncher's, reaches a subscriber in
    // host.status as the wait starts, and is gone from it as the wait ends.
    [Fact]
    public async Task A_persons_update_waiting_out_turns_reaches_a_subscriber_as_it_starts_and_ends()
    {
        var ch = await ConnectAsync();
        Assert.Null((await ch.CallAsync<HostStatus>(HostOps.Subscribe)).UpdateTurnWait);

        var until = new DateTimeOffset(2026, 12, 29, 9, 3, 0, TimeSpan.Zero);
        turnWaits.Set((2, until));
        Assert.Equal(new UpdateTurnWait(2, until), (await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!.UpdateTurnWait);

        turnWaits.Set(null);
        Assert.Null((await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!.UpdateTurnWait);
    }

    [Fact]
    public async Task Settings_from_the_app_are_written_beside_what_the_person_had_and_need_a_restart()
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), """{ "workspaces": ["C:\\src"], "permissions": { "other": 1 } }""");
        var ch = await ConnectAsync();

        var result = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { remoteApproval = false, name = "  Desk\u0007top  " });

        Assert.Equal(new HostSettingsView(false, "Desktop", EscapedApproval: EscapedApproval.Confirm), result.Settings);
        Assert.True(result.RestartRequired);
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(profile, "config.json")))!;
        Assert.Equal("C:\\src", saved["workspaces"]![0]!.GetValue<string>());
        Assert.Equal(1, saved["permissions"]!["other"]!.GetValue<int>());
        Assert.False(saved["permissions"]!["remoteApproval"]!.GetValue<bool>());
        Assert.Equal("Desktop", saved["name"]!.GetValue<string>());
        Assert.False(HostSettings.Load(profile).Settings.RemoteApproval);
        Assert.True((await ch.CallAsync<HostStatus>(HostOps.Status)).RestartRequired);
    }

    [Fact]
    public async Task The_apps_fleet_name_switch_round_trips_preserves_other_settings_and_needs_no_restart()
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, """{"fleetNames":{"launchRule":"on","retained":7},"permissions":{"remoteApproval":true}}""");
        var ch = await ConnectAsync();
        await ch.CallAsync<HostStatus>(HostOps.Subscribe);

        var off = await ch.CallAsync(HostOps.Settings, new { fleetLaunchRule = "off" });

        Assert.Equal("off", off.GetProperty("settings").GetProperty("fleetLaunchRule").GetString());
        Assert.False(off.GetProperty("restartRequired").GetBoolean());
        Assert.Equal("off", (await NextAsync(ch)).Data.GetProperty("settings").GetProperty("fleetLaunchRule").GetString());
        await ch.CallAsync(HostOps.Settings, new { remoteApproval = true });
        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("off", saved["fleetNames"]!["launchRule"]!.GetValue<string>());
        Assert.Equal(7, saved["fleetNames"]!["retained"]!.GetValue<int>());
        Assert.True(saved["permissions"]!["remoteApproval"]!.GetValue<bool>());
        Assert.False((await ch.CallAsync<HostStatus>(HostOps.Status)).RestartRequired);

        var on = await ch.CallAsync(HostOps.Settings, new { fleetLaunchRule = "on" });
        Assert.Equal("on", on.GetProperty("settings").GetProperty("fleetLaunchRule").GetString());
        Assert.False(on.GetProperty("restartRequired").GetBoolean());
    }

    [Theory]
    [InlineData("unknown", "{}")]
    [InlineData("ON", "{}")]
    [InlineData("on", """{"fleetNames":false}""")]
    [InlineData("on", """{"permissions":{"remoteApproval":"yes"}}""")]
    public async Task An_invalid_fleet_name_setting_is_refused_without_writing_any_part_of_the_request(string rule, string config)
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, config);
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { fleetLaunchRule = rule, name = "not saved" }));

        Assert.Equal(config, File.ReadAllText(path));
    }

    // #8877: the app's picker for how a Copilot launch picks its account writes launch.copilotAuth, keeps the rest of
    // launch, and is used from the next start: the running host's launch config is read once.
    [Fact]
    public async Task The_apps_copilot_account_picker_round_trips_keeps_the_launch_section_and_applies_at_the_next_start()
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, """{"launch":{"remoteFolderTrust":true}}""");
        var ch = await ConnectAsync();
        Assert.True((await ch.CallAsync(HostOps.Status)).GetProperty("settings").TryGetProperty("copilotAuth", out var before));
        Assert.Equal("auto", before.GetString());

        var cli = await ch.CallAsync(HostOps.Settings, new { copilotAuth = "cli" });

        Assert.Equal("cli", cli.GetProperty("settings").GetProperty("copilotAuth").GetString());
        Assert.True(cli.GetProperty("restartRequired").GetBoolean());
        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("cli", saved["launch"]!["copilotAuth"]!.GetValue<string>());
        Assert.True(saved["launch"]!["remoteFolderTrust"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("CLI", "{}")]
    [InlineData("token", "{}")]
    [InlineData("pat", """{"permissions":{"remoteApproval":"yes"}}""")]
    [InlineData("pat", """{"launch":false}""")]
    [InlineData("cli", """{"launch":{"copilotAuth":"token"}}""")]
    [InlineData("cli", """{"launch":{"copilotAuth":null}}""")]
    [InlineData("auto", """{"launch":{"resumeCount":"x"}}""")]
    public async Task An_invalid_copilot_account_choice_or_config_is_refused_without_writing(string auth, string config)
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, config);
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { copilotAuth = auth, name = "not saved" }));

        Assert.Equal(config, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task An_agent_or_other_non_app_caller_cannot_change_the_fleet_name_launch_rule(CallerKind kind)
    {
        var path = Path.Combine(profile, "config.json");
        const string config = """{"fleetNames":{"launchRule":"off"}}""";
        File.WriteAllText(path, config);
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { fleetLaunchRule = "on" }));

        Assert.Equal(config, File.ReadAllText(path));
    }

    [Fact]
    public async Task The_apps_agent_messaging_scope_round_trips_keeps_other_agent_messaging_keys_and_needs_no_restart()
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, """{"agentMessaging":{"remote":"own-account","allowAllTargets":true},"permissions":{"remoteApproval":true}}""");
        var ch = await ConnectAsync();
        await ch.CallAsync<HostStatus>(HostOps.Subscribe);

        var off = await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "off" });

        Assert.Equal("off", off.GetProperty("settings").GetProperty("agentMessagingScope").GetString());
        Assert.False(off.GetProperty("restartRequired").GetBoolean());
        Assert.Equal("off", (await NextAsync(ch)).Data.GetProperty("settings").GetProperty("agentMessagingScope").GetString());
        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("off", saved["agentMessaging"]!["scope"]!.GetValue<string>());
        Assert.True(saved["agentMessaging"]!["allowAllTargets"]!.GetValue<bool>());
        Assert.Equal("own-account", saved["agentMessaging"]!["remote"]!.GetValue<string>());
        Assert.True(saved["permissions"]!["remoteApproval"]!.GetValue<bool>());
        Assert.False((await ch.CallAsync<HostStatus>(HostOps.Status)).RestartRequired);

        var on = await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" });
        Assert.Equal("same-person", on.GetProperty("settings").GetProperty("agentMessagingScope").GetString());
        Assert.False(on.GetProperty("restartRequired").GetBoolean());
    }

    [Theory]
    [InlineData("unknown", "{}")]
    [InlineData("SAME-PERSON", "{}")]
    [InlineData("own-account", "{}")]
    [InlineData("same-person", """{"agentMessaging":false}""")]
    public async Task An_invalid_or_killed_agent_messaging_scope_is_refused_without_writing_any_part_of_the_request(string scope, string config)
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, config);
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { agentMessagingScope = scope, name = "not saved" }));

        Assert.Equal(config, File.ReadAllText(path));
    }

    // Owner ruling Dec 12: a recorded kill reads off, but the person's switch can clear it, so it is not reported as a reason the switch
    // cannot; only a held kill record (whose off the setting did not take) is.
    [Theory]
    [InlineData("""{"agentMessaging":{"allowAllLaunchedTargets":true}}""", """{"epoch":1700000000}""", null)]
    [InlineData("""{"agentMessaging":{"allowAllLaunchedTargets":true,"scope":"off"}}""", """{"epoch":1700000000}""", null)]
    [InlineData("""{"agentMessaging":{"remote":"off"}}""", """{"epoch":1700000000}""", null)]
    [InlineData("""{"agentMessaging":{"allowAllTargetSessions":[7]}}""", """{"epoch":1700000000,"held":true}""", "kill")]
    [InlineData("""{"agentMessaging":{"remote":"own-account"}}""", """{"epoch":1700000000,"held":true}""", "kill")]
    public async Task A_recorded_kill_reads_off_and_only_a_held_one_is_a_reason_the_switch_cannot_clear(string config, string record, string? offBy)
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), config);
        File.WriteAllText(Path.Combine(profile, "lite-kill-epoch.json"), record);
        var ch = await ConnectAsync();

        var view = (await ch.CallAsync<HostStatus>(HostOps.Status)).Settings;

        Assert.Equal(("off", offBy), (view.AgentMessagingScope, view.AgentMessagingOffBy));
    }

    // Owner ruling Dec 12: the person turning messaging on in the app also sets remote own-account, which clears a recorded kill, logged.
    [Theory]
    [InlineData("""{"agentMessaging":{"allowAllLaunchedTargets":true}}""", null)]
    [InlineData("""{"agentMessaging":{"remote":"off","scope":"off"}}""", "off")]
    public async Task Turning_messaging_on_in_the_app_after_a_kill_sets_remote_own_account_turns_it_on_and_logs_it(string config, string? was)
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, config);
        File.WriteAllText(Path.Combine(profile, "lite-kill-epoch.json"), """{"epoch":1700000000}""");
        var ch = await ConnectAsync();

        var on = await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" });

        Assert.Equal("same-person", on.GetProperty("settings").GetProperty("agentMessagingScope").GetString());
        var saved = JsonNode.Parse(File.ReadAllText(path))!["agentMessaging"]!;
        Assert.Equal(("own-account", "same-person"), (saved["remote"]!.GetValue<string>(), saved["scope"]!.GetValue<string>()));
        lock (logged)
        {
            Assert.Contains($"agent messaging remote set to own-account by the person in the app (was {was ?? "absent"}); the recorded kill no longer holds messaging off", logged);
        }
    }
    List<string> ScopeLines() { lock (logged) { return logged.Where(l => l.Contains("agent messaging scope")).ToList(); } }

    // P1: an Off the app's switch cannot undo (a config problem) is reported with the reason, so the switch is disabled instead of
    // flipping back after the save is refused; an Off it can undo (remote "off" too, since owner ruling Dec 12) keeps it enabled, and does turn on.
    [Theory]
    [InlineData("""{"agentMessaging":{"remote":"off"}}""", null)]
    [InlineData("""{"agentMessaging":{"remote":"off","scope":"same-person"}}""", null)]
    [InlineData("""{"agentMessaging":{"remote":"on"}}""", null)]
    [InlineData("""{"agentMesaging":{}}""", "config")]
    [InlineData("""{"agentMessaging":{"scope":"off"},"name":"one","name":"two"}""", "config")]
    [InlineData("""{"agentMessaging":{"scope":"off","allowAllTargetSessions":[7]}}""", null)]
    [InlineData("""{"agentMessaging":{"scope":"off"}}""", null)]
    [InlineData("""{"agentMessaging":{"remote":"own-account","scope":"off"}}""", null)]
    public async Task An_off_the_apps_switch_cannot_undo_is_reported_with_its_reason_and_one_it_can_is_not(string config, string? offBy)
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), config);
        var ch = await ConnectAsync();

        var view = (await ch.CallAsync<HostStatus>(HostOps.Status)).Settings;

        Assert.Equal(("off", offBy), (view.AgentMessagingScope, view.AgentMessagingOffBy));
        if (offBy is null)
        {
            var on = await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" });
            Assert.Equal("same-person", on.GetProperty("settings").GetProperty("agentMessagingScope").GetString());
        }
        else { await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" })); }
    }

    [Fact]
    public async Task A_config_json_that_is_a_folder_reports_a_config_problem_not_a_working_switch()
    {
        Directory.CreateDirectory(Path.Combine(profile, "config.json"));
        var ch = await ConnectAsync();

        var view = (await ch.CallAsync<HostStatus>(HostOps.Status)).Settings;

        Assert.Equal(("off", "config"), (view.AgentMessagingScope, view.AgentMessagingOffBy));
    }

    [Fact]
    public async Task A_scope_change_by_the_app_logs_exactly_one_line_and_the_same_scope_again_writes_and_logs_nothing()
    {
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, """{"agentMessaging":{"remote":"own-account"}}""");
        var ch = await ConnectAsync();

        await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "off" });
        Assert.Equal(["agent messaging scope changed by the app: off"], ScopeLines());
        var written = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        await ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "off" });

        Assert.Single(ScopeLines());
        Assert.Equal(written, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task A_scope_write_that_fails_logs_the_failure_and_not_a_change()
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), "{ not json");
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" }));

        var lines = ScopeLines();
        Assert.Single(lines);
        Assert.StartsWith("agent messaging scope not changed by the app:", lines[0]);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task An_agent_or_other_non_app_caller_cannot_change_the_agent_messaging_scope(CallerKind kind)
    {
        var path = Path.Combine(profile, "config.json");
        const string config = """{"agentMessaging":{"scope":"off"}}""";
        File.WriteAllText(path, config);
        callers.Current = new FixedCallerGuard(new Caller(kind, "test caller"));
        var ch = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { agentMessagingScope = "same-person" }));

        Assert.Equal(config, File.ReadAllText(path));
    }

    [Fact]
    public async Task Keeping_a_Dev_Box_awake_is_turned_on_from_the_app_beside_its_interval_and_applies_at_once()
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), """{ "devBox": { "intervalMinutes": 20 } }""");
        devBox = new DevBoxStatus(false, 20);
        var ch = await ConnectAsync();
        var before = await ch.CallAsync<HostStatus>(HostOps.Status);
        Assert.False(before.Settings.DevBoxKeepAwake);
        Assert.Equal(20, before.DevBox!.IntervalMinutes);

        var result = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { devBoxKeepAwake = true });

        Assert.True(result.Settings.DevBoxKeepAwake);
        Assert.Equal([true], keptAwake);
        Assert.False(result.RestartRequired);
        var saved = HostSettings.Load(profile).Settings.DevBox;
        Assert.Equal((true, 20), (saved.KeepAwake, saved.IntervalMinutes));
        // What the keep-awake did, as the app's Settings shows it.
        devBox = new DevBoxStatus(true, 20, new DevBoxPass(DateTimeOffset.UtcNow, "failed", "No Dev Center token. Run 'az login' as this user.", Alarming: true));
        var status = await ch.CallAsync<HostStatus>(HostOps.Status);
        Assert.Equal(("failed", true), (status.DevBox!.Last!.Outcome, status.DevBox.Last.Alarming));
        Assert.False(status.RestartRequired);
    }

    // A file the host rejects for another setting reads as all defaults, keep-awake off: saved and
    // applied anyway, the reply would say off while the service ran, and the next start would turn
    // it off with nothing said.
    [Fact]
    public async Task Keep_awake_is_not_turned_on_in_a_config_the_host_would_read_back_as_off()
    {
        const string config = """{ "permissions": { "remoteApproval": "yes" } }""";
        File.WriteAllText(Path.Combine(profile, "config.json"), config);
        devBox = new DevBoxStatus(false, 15);
        var ch = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { devBoxKeepAwake = true }));

        Assert.Contains("Dev Box keep-awake was not changed", refused.Message);
        Assert.Empty(keptAwake);
        Assert.Equal(config, File.ReadAllText(Path.Combine(profile, "config.json")));
        Assert.False((await ch.CallAsync<HostStatus>(HostOps.Status)).Settings.DevBoxKeepAwake);
    }

    [Fact]
    public async Task Answering_folder_trust_from_a_persons_devices_is_turned_on_from_the_app_beside_the_launch_settings_there()
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), """{ "launch": { "workspaces": ["C:\\src"] } }""");
        var ch = await ConnectAsync();
        Assert.False((await ch.CallAsync<HostStatus>(HostOps.Status)).Settings.RemoteFolderTrust);

        var result = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrust = true });

        Assert.True(result.Settings.RemoteFolderTrust);
        // Applied to the running host at once, so it can be allowed while a question waits.
        Assert.Equal([true], applied);
        Assert.False(result.RestartRequired);
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(profile, "config.json")))!;
        Assert.Equal("C:\\src", saved["launch"]!["workspaces"]![0]!.GetValue<string>());
        Assert.True(HostSettings.Load(profile).Settings.Launch.RemoteFolderTrust);

        // And the devices it may be answered from, approved there too, at once; never a malformed id.
        var phone = new string('a', 32);
        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { remoteFolderTrustDevices = new[] { "phone" } }));
        Assert.Contains("'phone' is not a device id", refused.Message);
        Assert.Contains("a device id is missing", (await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { remoteFolderTrustDevices = new[] { phone, null } }))).Message);
        var many = Enumerable.Range(0, LaunchProtocol.MaxChoices + 1).Select(i => i.ToString("x32")).ToArray();
        Assert.Contains($"at most {LaunchProtocol.MaxChoices} devices", (await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { remoteFolderTrustDevices = many }))).Message);
        Assert.Empty(approved);
        var devices = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrustDevices = new[] { phone, phone } });
        Assert.Equal([phone], devices.Settings.RemoteFolderTrustDevices!);
        Assert.Equal([phone], Assert.Single(approved));
        Assert.False(devices.RestartRequired);
        Assert.Equal([phone], HostSettings.Load(profile).Settings.Launch.RemoteFolderTrustDevices);
        Assert.Equal([phone], (await ch.CallAsync<HostStatus>(HostOps.Status)).Settings.RemoteFolderTrustDevices!);
    }

    [Fact]
    public async Task A_device_list_made_from_one_since_changed_at_the_terminal_changes_nothing_and_says_so()
    {
        string phone = new('a', 32), tablet = new('b', 32), laptop = new('c', 32);
        File.WriteAllText(Path.Combine(profile, "config.json"), $$"""{ "launch": { "remoteFolderTrust": true, "remoteFolderTrustDevices": ["{{phone}}", "{{tablet}}"] } }""");
        var ch = await ConnectAsync();
        // The app read [phone, tablet]; the phone is revoked at a person's terminal; the app then
        // approves the laptop from what it read.
        File.WriteAllText(Path.Combine(profile, "config.json"), $$"""{ "launch": { "remoteFolderTrust": true, "remoteFolderTrustDevices": ["{{tablet}}"] } }""");

        var stale = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrustDevices = new[] { phone, tablet, laptop }, remoteFolderTrustDevicesWas = new[] { tablet, phone }, remoteFolderTrust = false });

        Assert.True(stale.Conflict);
        Assert.Equal([tablet], stale.Settings.RemoteFolderTrustDevices!);
        Assert.Equal([tablet], HostSettings.Load(profile).Settings.Launch.RemoteFolderTrustDevices);
        Assert.True(HostSettings.Load(profile).Settings.Launch.RemoteFolderTrust);
        Assert.Empty(approved);
        Assert.Empty(applied);

        // Made again from the list as it is: saved, in any order it was read in.
        var made = await ch.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrustDevices = new[] { tablet, laptop }, remoteFolderTrustDevicesWas = new[] { tablet } });
        Assert.False(made.Conflict);
        Assert.Equal([tablet, laptop], made.Settings.RemoteFolderTrustDevices!);
        Assert.Equal([tablet, laptop], Assert.Single(approved));
    }

    [Fact]
    public async Task Two_changes_to_folder_trust_at_once_go_one_after_the_other_so_what_runs_is_what_is_saved()
    {
        var first = await ConnectAsync();
        var second = await ConnectAsync();
        using var inFirst = new ManualResetEventSlim();
        using var secondDone = new ManualResetEventSlim();
        // The first change is held just before it applies; the second may finish meanwhile only
        // if nothing makes it wait.
        onApply = on => { if (on) { inFirst.Set(); secondDone.Wait(TimeSpan.FromMilliseconds(500)); } };

        var on = first.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrust = true });
        Assert.True(inFirst.Wait(TimeSpan.FromSeconds(5)));
        var off = second.CallAsync<SettingsResult>(HostOps.Settings, new { remoteFolderTrust = false });
        _ = off.ContinueWith(_ => secondDone.Set(), TaskScheduler.Default);
        await Task.WhenAll(on, off);

        var saved = HostSettings.Load(profile).Settings.Launch.RemoteFolderTrust;
        lock (applied) { Assert.Equal(saved, applied[^1]); }
        Assert.False((await first.CallAsync<HostStatus>(HostOps.Status)).RestartRequired);
    }

    [Fact]
    public async Task Settings_are_never_written_over_a_config_file_that_cannot_be_read()
    {
        File.WriteAllText(Path.Combine(profile, "config.json"), "{ not json");
        var ch = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Settings, new { remoteApproval = true }));

        Assert.Contains("is not valid JSON", refused.Message);
        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(profile, "config.json")));
    }

    [Fact]
    public async Task Signing_in_shows_the_device_code_and_keeps_the_account_once_the_person_enters_it()
    {
        var entered = new TaskCompletionSource();
        signIn = async (relay, show, ct) =>
        {
            show("ABCD-1234", "https://github.com/login/device");
            await entered.Task.WaitAsync(ct);
            return new SignInResult("token", "acct-1", "octo");
        };
        var ch = await ConnectAsync();
        await ch.CallAsync<HostStatus>(HostOps.Subscribe);

        var pending = await ch.CallAsync<SignInStatus>(HostOps.SignIn, new { relay = "https://relay.example" });
        Assert.Equal((SignInState.Pending, "ABCD-1234", "https://github.com/login/device"), (pending.State, pending.UserCode, pending.VerificationUri));
        var again = await ch.CallAsync<SignInStatus>(HostOps.SignIn, new { });
        Assert.Equal("ABCD-1234", again.UserCode);

        entered.SetResult();
        HostStatus status;
        do { status = (await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!; }
        while (status.SignIn.State != SignInState.Idle);
        Assert.Equal(RelayState.Connecting, status.Relay.State);
        Assert.Equal(("octo", new Uri("https://relay.example")), (saved!.Value.Account.Login, saved.Value.Relay));
    }

    [Fact]
    public async Task A_release_host_signs_in_to_the_one_relay_whatever_the_sign_in_names()
    {
        relayFor = relay => HostRelayChoice.ForBuild(relay, release: true)!;
        Uri? asked = null;
        signIn = (relay, show, _) => { asked = relay; show("ABCD-1234", "https://github.com/login/device"); return Task.FromResult(new SignInResult("token", "acct-1", "octo")); };
        var ch = await ConnectAsync();
        await ch.CallAsync<HostStatus>(HostOps.Subscribe);

        await ch.CallAsync<SignInStatus>(HostOps.SignIn, new { relay = "https://staging.slipgates.example" });
        HostStatus status;
        do { status = (await NextAsync(ch)).Data.Deserialize<HostStatus>(ProtocolJson.Options)!; }
        while (status.SignIn.State != SignInState.Idle);
        Assert.Equal(HostRelayChoice.Production, asked);
        Assert.Equal(HostRelayChoice.Production, saved!.Value.Relay);
        Assert.Equal(HostRelayChoice.Production.ToString(), status.Relay.Url);
        lock (logged) { Assert.Contains("signed in as octo through relay.slipgates.com", logged); }
    }

    [Fact]
    public async Task A_sign_in_that_fails_says_why_and_a_relay_that_is_not_https_is_refused()
    {
        signIn = (_, _, _) => Task.FromException<SignInResult>(new InvalidOperationException("sign-in failed: access_denied"));
        var ch = await ConnectAsync();

        var failed = await ch.CallAsync<SignInStatus>(HostOps.SignIn, new { });
        Assert.Equal((SignInState.Failed, "sign-in failed: access_denied"), (failed.State, failed.Error));

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.SignIn, new { relay = "http://relay.example" }));
        Assert.Equal("the relay must be an https URL", refused.Message);
        Assert.Null(saved);
    }

    // Owner, Dec 15: roster stats are counts and fixed codes, so an agent session or the CLI may read them; other host ops stay the app's.
    [Fact]
    public async Task Any_local_caller_reads_the_roster_stats()
    {
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture agent"));
        var ch = await ConnectAsync();
        var none = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.RosterStats));
        Assert.Equal("this host keeps no roster stats yet", none.Message);
        rosterStats = new { reads = new { total = 3 } };
        await ch.CallAsync(HostOps.RosterStats);
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Crashes));
    }

    [Fact]
    public async Task The_app_reads_the_relay_account_so_it_can_reach_the_other_machines_without_signing_in_again()
    {
        var ch = await ConnectAsync();
        var none = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.RelayAccount));
        Assert.Equal("this host is not signed in to the relay", none.Message);

        credential = new RelayAccount("https://relay.example/", "token-1", "acct-1", "octo");
        var account = await ch.CallAsync<RelayAccount>(HostOps.RelayAccount);

        Assert.Equal(new RelayAccount("https://relay.example/", "token-1", "acct-1", "octo"), account);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_and_restart_answer_first_and_then_act(bool update)
    {
        var ch = await ConnectAsync();

        var stopping = await ch.CallAsync(HostOps.Stop, new { abandonUsageProbes = update, plannedReplacement = update });
        Assert.True(stopping.GetProperty("stopping").GetBoolean());
        await HostWait.UntilAsync(() => Volatile.Read(ref stops) == 1, "the stop to follow its response", Patience);
        Assert.Equal(update ? 1 : 0, Volatile.Read(ref probesAbandoned));
        Assert.Equal(update ? 1 : 0, Volatile.Read(ref replacementsPrepared));
        var restarting = await ch.CallAsync(HostOps.Restart);
        Assert.True(restarting.GetProperty("restarting").GetBoolean());
        await HostWait.UntilAsync(() => Volatile.Read(ref restarts) == 1, "the restart to follow its response", Patience);
    }

    int replacementsPrepared;
    // #4134: the action a client asked for and the host accepted does not depend on the client hearing the answer. The client hangs up while the
    // host is still preparing its stop, so the answer cannot be sent; the host stops all the same.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_the_host_accepted_stops_it_though_the_client_hung_up_before_the_answer(bool update)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        prepareStop = async () => { entered.TrySetResult(); await release.Task; return new CancellationTokenSource(); };
        var ch = await ConnectAsync();

        var asked = ch.RequestAsync(HostOps.Stop, new { abandonUsageProbes = update });
        await entered.Task.WaitAsync(Patience);
        await ch.DisposeAsync();
        release.SetResult();
        try { await asked; } catch (IOException) { }

        await HostWait.UntilAsync(() => Volatile.Read(ref stops) == 1, "the stop the client never heard the answer to", Patience);
        Assert.Equal(update ? 1 : 0, Volatile.Read(ref probesAbandoned));
    }

    [Fact]
    public async Task A_restart_and_a_stop_are_actions_that_run_even_if_their_answer_is_not_sent()
    {
        var ch = await ConnectAsync();

        Assert.True(Assert.IsType<ChannelReply>(await control.HandleAsync(ch, HostOps.Restart, default)).RunsIfUnsent);
        Assert.True(Assert.IsType<ChannelReply>(await control.HandleAsync(ch, HostOps.Stop, default)).RunsIfUnsent);
    }

    [Fact]
    public async Task Management_ops_never_reach_a_channel_through_the_relay()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        host.Hub.Handler = service.HandleAsync;
        var phone = await relay.ConnectAsync(token, "Phone", "pwa");
        await phone.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        var ch = await phone.Hub.OpenAsync(host.Id);

        foreach (var op in new[] { HostOps.Status, HostOps.Stop, HostOps.Settings, HostOps.SignIn, HostOps.RelayAccount })
        {
            var response = await ch.RequestAsync(op, new { });
            Assert.Equal($"unknown op {op}", response.GetProperty("error").GetString());
        }
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Fact]
    public async Task A_stop_that_times_out_on_a_delivery_refuses_without_stopping_the_host()
    {
        var gate = new DeliveryGate();
        using var delivery = gate.TryEnterDelivery();
        Assert.NotNull(delivery);
        prepareStop = () => gate.PrepareStopAsync(TimeSpan.FromMilliseconds(50));
        var ch = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Stop, new { abandonUsageProbes = true }));

        Assert.Contains("delivery or typing is still in progress", refused.Message);
        Assert.Equal(0, Volatile.Read(ref stops));
        Assert.Equal(0, Volatile.Read(ref probesAbandoned));
        using var next = gate.TryEnterDelivery();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task An_update_stop_holds_new_deliveries_and_waits_out_one_a_planned_stop_would_refuse_for()
    {
        var gate = new DeliveryGate();
        var delivery = gate.TryEnterDelivery();
        Assert.NotNull(delivery);
        prepareStop = () => gate.PrepareStopAsync(TimeSpan.FromMilliseconds(50));
        prepareUpdateStop = ct => gate.PrepareStopAsync(Patience, ct);
        var ch = await ConnectAsync();

        var stopping = ch.CallAsync(HostOps.Stop, new { abandonUsageProbes = true, plannedReplacement = true });
        await HostWait.UntilAsync(() => { var probe = gate.TryEnterDelivery(); probe?.Dispose(); return probe is null; }, "the update's stop to hold new deliveries", Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(stopping.IsCompleted, "the update's stop waits past a planned stop's bound for the delivery in flight");
        delivery.Dispose();

        Assert.True((await stopping).GetProperty("stopping").GetBoolean());
        await HostWait.UntilAsync(() => Volatile.Read(ref stops) == 1, "the update's stop once the delivery finished", Patience);
    }

    [Fact]
    public async Task A_persons_update_stop_gives_turns_its_wait_capped_and_any_other_stop_gives_none()
    {
        var ch = await ConnectAsync();
        await ch.CallAsync(HostOps.Stop, new HostStopRequest(PlannedReplacement: true, TurnWait: TimeSpan.FromMinutes(3)));
        Assert.Equal(TimeSpan.FromMinutes(3), updateTurnWait);
        await ch.CallAsync(HostOps.Stop, new HostStopRequest(PlannedReplacement: true, TurnWait: TimeSpan.FromDays(1)));
        Assert.Equal(HostStopRequest.PersonTurnWait, updateTurnWait);
        await ch.CallAsync(HostOps.Stop, new HostStopRequest(PlannedReplacement: true));
        Assert.Null(updateTurnWait);
    }

    [Fact]
    public async Task An_update_stop_whose_app_goes_while_it_waits_leaves_the_host_up_and_deliveries_open()
    {
        var gate = new DeliveryGate();
        var delivery = gate.TryEnterDelivery();
        Assert.NotNull(delivery);
        prepareUpdateStop = ct => gate.PrepareStopAsync(TimeSpan.FromMinutes(5), ct);
        var ch = await ConnectAsync();

        var asked = ch.RequestAsync(HostOps.Stop, new { abandonUsageProbes = true, plannedReplacement = true });
        await HostWait.UntilAsync(() => { var probe = gate.TryEnterDelivery(); probe?.Dispose(); return probe is null; }, "the update's stop to hold new deliveries", Patience);
        await ch.DisposeAsync();
        try { await asked; } catch (IOException) { }

        await HostWait.UntilAsync(() => { var probe = gate.TryEnterDelivery(); probe?.Dispose(); return probe is not null; }, "deliveries to open again once the app went", Patience);
        delivery.Dispose();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Fact]
    public async Task An_update_stop_granted_only_after_its_app_went_is_given_back()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new CancellationTokenSource();
        prepareUpdateStop = async _ => { entered.TrySetResult(); await release.Task; return lease; };
        var ch = await ConnectAsync();

        var asked = ch.RequestAsync(HostOps.Stop, new { abandonUsageProbes = true, plannedReplacement = true });
        await entered.Task.WaitAsync(Patience);
        await ch.DisposeAsync();
        try { await asked; } catch (IOException) { }
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        release.SetResult();

        await HostWait.UntilAsync(() => lease.IsCancellationRequested || IsDisposed(lease), "the late lease to be given back", Patience);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    // #9044: an update's stop refused for headless turns carries their session ids beside the reason (inTurn), through HostControl and the pipe.
    [Fact]
    public async Task An_update_stop_refused_for_turns_names_the_sessions_in_them_beside_the_reason()
    {
        var refused = new TurnsBusyException(2, HostStopRequest.PersonTurnWait, ["session-a", "session-b"]);
        prepareUpdateStop = _ => throw refused;
        var ch = await ConnectAsync();

        var e = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Stop, new HostStopRequest(PlannedReplacement: true, TurnWait: HostStopRequest.PersonTurnWait)));
        Assert.Equal(refused.Message, e.Message);
        Assert.Equal(["session-a", "session-b"], e.InTurn);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    static bool IsDisposed(CancellationTokenSource source)
    {
        try { _ = source.Token; return false; }
        catch (ObjectDisposedException) { return true; }
    }

    // ---- §6.3 invariant 13: no agent session stops or restarts its host ----

    [Fact]
    public async Task A_process_inside_a_live_agent_session_cannot_stop_restart_reconfigure_or_sign_in_the_host_but_the_app_can()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // This test's own parent stands in for the session's CLI, discovered as any session is.
        var parent = ProcessChain.Of(Environment.ProcessId)[1];
        const string Agent = "77777777-7777-4777-8777-777777777777";
        f.CopilotSession(Agent, parent.Id, lockWrite: DateTimeOffset.UtcNow);
        f.Processes.Run(AgentKind.Copilot, parent.Id, startedAt: parent.StartedAt);
        await source.RefreshAsync();
        // No agent names: whatever really runs this test (an agent CLI, at a developer's desk)
        // must not decide it.
        callers.Current = new CallerGuard(() => KnownAgents.Of(source, null, f.Processes), Environment.ProcessPath, agentNames: []);
        var ch = await ConnectAsync();

        var hello = await ch.HelloAsync();
        Assert.DoesNotContain(HostOps.Capability, hello.Capabilities);
        Assert.DoesNotContain(Capabilities.SessionsAnswer, hello.Capabilities);
        foreach (var op in new[] { HostOps.Restart, HostOps.Stop, HostOps.Settings, HostOps.SignIn, HostOps.SignInCancel, HostOps.RelayAccount, HostOps.ProbeHold, HostOps.Crashes })
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, new { }));
            Assert.Equal($"refused: this connection is from pid {Environment.ProcessId}, inside the copilot session 77777777 (pid {parent.Id}); stopping, restarting, signing in, changing settings and reading the relay account are for the person, from the {Product.App}", refused.Message);
        }
        var answer = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Ops.SessionAnswer, new { id = Id, question = "q1", request = Guid.NewGuid().ToString(), text = "yes" }));
        Assert.StartsWith("refused: this connection is from pid", answer.Message);
        // Reading is still allowed: the same user can read the transcripts anyway.
        Assert.Equal(2, (await ch.CallAsync<SessionList>(Ops.SessionsList)).Sessions.Count);
        Assert.Equal(Environment.ProcessId, (await ch.CallAsync<HostStatus>(HostOps.Status)).ProcessId);
        await Task.Delay(200);
        Assert.Equal((0, 0, 0), (Volatile.Read(ref stops), Volatile.Read(ref restarts), Volatile.Read(ref probeHolds)));
        lock (logged) { Assert.Contains($"local pipe: refused host.restart from pid {Environment.ProcessId}, inside the copilot session 77777777 (pid {parent.Id})", logged); }

        // Once that session has gone, the same process is the app again, and restarts the host.
        f.Processes.Exit(AgentKind.Copilot, parent.Id);
        await source.RefreshAsync();
        Assert.True((await ch.CallAsync(HostOps.Restart)).GetProperty("restarting").GetBoolean());
        await HostWait.UntilAsync(() => Volatile.Read(ref restarts) == 1, "the app's restart", Patience);
    }

    // #742: the app beside the host reads its crash records; an agent session cannot (above).
    [Fact]
    public async Task The_app_reads_the_hosts_crash_records()
    {
        var ch = await ConnectAsync();
        await ch.HelloAsync();
        crashes = [JsonSerializer.Deserialize<JsonElement>("""{"schema":1,"seq":4}""")];

        var read = await ch.CallAsync<HostCrashesResult>(HostOps.Crashes);

        Assert.Equal(4, Assert.Single(read.Records).GetProperty("seq").GetInt32());
    }

    [Fact]
    public async Task The_app_about_to_stop_the_host_holds_its_usage_probes_and_hears_whether_one_is_still_finishing()
    {
        var ch = await ConnectAsync();
        await ch.HelloAsync();

        probesFinishing = "Codex's app-server, started to read its allowance, is still answering or finishing";
        var busy = await ch.CallAsync<ProbeHoldResult>(HostOps.ProbeHold);
        probesFinishing = null;
        var done = await ch.CallAsync<ProbeHoldResult>(HostOps.ProbeHold);

        Assert.Equal((true, "Codex's app-server, started to read its allowance, is still answering or finishing"), (busy.Busy, busy.Why));
        Assert.Equal(new ProbeHoldResult(false), done);
        Assert.Equal(2, Volatile.Read(ref probeHolds));
    }
    [Fact]
    public async Task A_process_that_is_itself_an_agent_CLI_is_refused_even_before_any_session_of_it_is_found()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Current = new CallerGuard(() => [new KnownProcess(Environment.ProcessId, ProcessChain.Of(Environment.ProcessId)[0].StartedAt, "a copilot process")], Environment.ProcessPath, agentNames: []);
        var ch = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Restart));

        Assert.Equal($"refused: this connection is from a copilot process (pid {Environment.ProcessId}); stopping, restarting, signing in, changing settings and reading the relay account are for the person, from the {Product.App}", refused.Message);
        Assert.Equal(0, Volatile.Read(ref restarts));
    }

    [Fact]
    public async Task Only_the_app_beside_the_host_manages_it_and_any_other_process_of_the_user_still_reads_and_answers()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        callers.Current = new CallerGuard(() => [], Path.Combine(AppContext.BaseDirectory, CallerGuard.AppExecutable), agentNames: []);
        var ch = await ConnectAsync();

        var hello = await ch.HelloAsync();
        Assert.DoesNotContain(HostOps.Capability, hello.Capabilities);
        foreach (var op in new[] { HostOps.Stop, HostOps.ProbeHold })
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op));
            Assert.EndsWith($"which is not the {Product.App} beside this host; only the {Product.App} beside this host may stop, restart, sign in, change settings or read the relay account", refused.Message);
        }
        var answered = await ch.CallAsync<AnswerResult>(Ops.SessionAnswer, new { id = Id, question = "q1", request = Guid.NewGuid().ToString(), text = "yes" });
        Assert.Equal("this host does not take answers; answer at the machine", answered.Reason);
        await Task.Delay(200);
        Assert.Equal((0, 0), (Volatile.Read(ref stops), Volatile.Read(ref probeHolds)));
    }

    // #292: a session's earlier turns are the person's to read, from the app or another process of
    // theirs; an agent on the pipe reads the latest exchange and is neither offered nor given more.
    [Fact]
    public async Task An_agent_on_the_pipe_is_refused_a_sessions_history_that_the_app_and_the_users_other_processes_read()
    {
        foreach (var kind in new[] { CallerKind.App, CallerKind.Other })
        {
            callers.Current = new FixedCallerGuard(new Caller(kind, "a reader"));
            var reader = await ConnectAsync();
            Assert.Contains(HistoryProtocol.Capability, (await reader.HelloAsync()).Capabilities);
            var page = await reader.CallAsync<HistoryResult>(HistoryProtocol.Op, new { id = Id });
            Assert.Equal("go", page.Turns!.Single().Prompt!.Text);
            Assert.True((await reader.CallAsync<HistoryResult>(HistoryProtocol.Op, new { id = "gone" })).Missing);
            var malformed = await Assert.ThrowsAsync<HostErrorException>(() => reader.CallAsync(HistoryProtocol.Op, new { id = Id, limit = 51 }));
            Assert.Equal($"limit must be 1 to {HistoryLimits.MaxTurns}", malformed.Message);
            Assert.Contains(ThumbnailProtocol.Capability, (await reader.HelloAsync()).Capabilities);
            var unnamed = await reader.CallAsync<ThumbnailResult>(ThumbnailProtocol.Op, new { session = Id, @ref = "@" + Path.Combine(profile, "staged", new string('a', 32) + "-x.png") });
            Assert.Equal(ThumbnailProtocol.NotFound, unnamed.Outcome);
        }

        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "pid 4242, inside the copilot session 77777777"));
        var agent = await ConnectAsync();
        Assert.DoesNotContain(HistoryProtocol.Capability, (await agent.HelloAsync()).Capabilities);
        Assert.DoesNotContain(ThumbnailProtocol.Capability, (await agent.HelloAsync()).Capabilities);
        var refused = await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(HistoryProtocol.Op, new { id = Id }));
        Assert.Equal("refused: this connection is from pid 4242, inside the copilot session 77777777; reading a session's history is for the person, from the app or a phone", refused.Message);
        lock (logged) { Assert.Contains("local pipe: refused session.history from pid 4242, inside the copilot session 77777777", logged); }
        var question = await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(QuestionProtocol.Op, new { id = Id, question = "q1" }));
        Assert.Equal("refused: this connection is from pid 4242, inside the copilot session 77777777; reading a session's whole question is for the person, from the app or a phone", question.Message);
        // A sent image is part of the history, for the same readers.
        var thumbnail = await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(ThumbnailProtocol.Op, new { session = Id, @ref = "@x" }));
        Assert.EndsWith("reading a session's history is for the person, from the app or a phone", thumbnail.Message);
    }

    // #1190: a device that says it is in use holds back the person's pushes, so an agent on the pipe
    // saying so would silence their finished turns and questions; the app still says it.
    [Fact]
    public async Task An_agent_on_the_pipe_is_refused_sessions_focus_so_it_cannot_hold_back_pushes_but_the_app_is_not()
    {
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.Agent, "pid 4242, inside the copilot session 77777777"));
        var agent = await ConnectAsync();
        await agent.CallAsync<SubscribeResult>(Ops.SessionsSubscribe);
        var refused = await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(Ops.SessionsFocus, new { visible = true, open = Id, openQuestion = "q1", idleMs = 0 }));
        Assert.Equal("refused: this connection is from pid 4242, inside the copilot session 77777777; telling the host the person is using the app is for the person, from the app or a phone", refused.Message);
        lock (logged) { Assert.Contains("local pipe: refused sessions.focus from pid 4242, inside the copilot session 77777777", logged); }
        Assert.Empty(service.Presences());

        callers.Current = new FixedCallerGuard(new Caller(CallerKind.App, "the app"));
        var app = await ConnectAsync();
        await app.CallAsync<SubscribeResult>(Ops.SessionsSubscribe);
        await app.CallAsync(Ops.SessionsFocus, new { visible = true, open = Id, idleMs = 0 });
        Assert.True(Assert.Single(service.Presences()).Visible);
    }

    [Fact]
    public async Task The_hosts_own_command_line_may_restart_it_to_migrate_but_manage_nothing_else()
    {
        callers.Current = new FixedCallerGuard(new Caller(CallerKind.HostCli, "agent-bridge-host's command line (pid 30)"));
        var ch = await ConnectAsync();

        foreach (var op in new[] { HostOps.Stop, HostOps.Settings, HostOps.SignIn, HostOps.ProbeHold })
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, new { }));
            Assert.Contains($"only the {Product.App} beside this host may", refused.Message);
        }
        Assert.Equal(0, Volatile.Read(ref probeHolds));
        await ch.CallAsync(HostOps.Restart);

        await HostWait.UntilAsync(() => Volatile.Read(ref restarts) == 1, "the restart to follow its response", Patience);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Fact]
    public async Task Pin_management_requires_a_fresh_app_caller_even_on_an_already_open_pipe()
    {
        using var person = P256KeyPair.Generate();
        var app = await ConnectAsync();
        await app.CallAsync("host.peers.reset");
        await app.CallAsync("host.peers.put", new
        {
            publicKey = B64Url.Encode(person.Public), role = "person", expiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        Assert.Single(authorization.Store.Pins);
        var path = Path.Combine(profile, TrustedPeerStore.FileName);
        var before = File.ReadAllText(path);
        foreach (var kind in new[] { CallerKind.Agent, CallerKind.Other, CallerKind.HostCli })
        {
            callers.Current = new FixedCallerGuard(new Caller(kind, "unapproved caller"));
            foreach (var op in new[] { "host.peers.status", "host.peers.reset", "host.peers.put", "host.peers.revoke" })
            {
                var refused = await Assert.ThrowsAsync<HostErrorException>(() => app.CallAsync(op, new { }));
                Assert.StartsWith("refused:", refused.Message);
                Assert.Equal(before, File.ReadAllText(path));
            }
        }
    }

    [Theory]
    [InlineData("host.peers.put", """{"publicKey":"$key"}""", "a peer role is required")]
    [InlineData("host.peers.put", """{"publicKey":"$key","role":null}""", "a peer role is required")]
    [InlineData("host.peers.put", """{"publicKey":"$key","role":"person"}""", "a valid expiry timestamp is required")]
    [InlineData("host.peers.put", """{"publicKey":"$key","role":"person","expiresAt":"later"}""", "a valid expiry timestamp is required")]
    [InlineData("host.peers.put", """{"publicKey":"$key","role":"person","expiresAt":"2099-01-02T03:04:05"}""", "a valid expiry timestamp is required")]
    [InlineData("host.peers.put", """{"publicKey":"$key","role":"person","expiresAt":"2099-01-02"}""", "a valid expiry timestamp is required")]
    [InlineData("host.peers.revoke", "{}", "a full public key is required")]
    [InlineData("host.peers.revoke", "null", "a full public key is required")]
    [InlineData("host.peers.revoke", """{"publicKey":42}""", "a full public key is required")]
    public async Task Malformed_pin_management_reports_the_required_field_without_changing_trust(string op, string json, string error)
    {
        using var person = P256KeyPair.Generate();
        var app = await ConnectAsync();
        await app.CallAsync("host.peers.reset");
        await app.CallAsync("host.peers.put", new
        {
            publicKey = B64Url.Encode(person.Public), role = "person", expiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        var path = Path.Combine(profile, TrustedPeerStore.FileName);
        var before = File.ReadAllText(path);
        var data = JsonSerializer.Deserialize<JsonElement>(json.Replace("$key", B64Url.Encode(person.Public), StringComparison.Ordinal));

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => app.CallAsync(op, data));

        Assert.Equal(error, refused.Message);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.False(Assert.Single(authorization.Store.Pins).Revoked);
    }

    [Fact]
    public async Task An_explicit_offset_pin_expiry_preserves_the_owners_instant()
    {
        using var person = P256KeyPair.Generate();
        var app = await ConnectAsync();
        await app.CallAsync("host.peers.reset");

        await app.CallAsync("host.peers.put", new
        {
            publicKey = B64Url.Encode(person.Public), role = "person", expiresAt = "2099-01-02T03:04:05-08:00",
        });

        Assert.Equal(new DateTimeOffset(2099, 1, 2, 11, 4, 5, TimeSpan.Zero),
            Assert.Single(authorization.Store.Pins).ExpiresAt);
    }

    [Fact]
    public async Task Only_the_app_reports_this_machines_updates_and_the_pipe_asks_for_none()
    {
        var state = new UpdateState { Current = "0.2.0", Installer = true, Available = "0.3.0", Automatic = true };
        var app = await ConnectAsync();
        await app.CallAsync(HostOps.UpdateReport, new UpdateReport(state));
        Assert.Equal(state, updates.State() with { Status = null });
        // Not even the app asks through its own pipe: it updates this machine from Settings.
        var asked = await Assert.ThrowsAsync<HostErrorException>(() => app.CallAsync(UpdateProtocol.Install, new { request = Guid.NewGuid().ToString() }));
        Assert.Equal(UpdateService.ThroughTheRelay, asked.Message);
        Assert.DoesNotContain(UpdateProtocol.Capability, (await app.HelloAsync()).Capabilities);

        foreach (var kind in new[] { CallerKind.Agent, CallerKind.Other })
        {
            callers.Current = new FixedCallerGuard(new Caller(kind, "pid 4242"));
            var other = await ConnectAsync();
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => other.CallAsync(HostOps.UpdateReport, new UpdateReport(state with { Available = "9.9.9" })));
            Assert.StartsWith($"refused: this connection is from pid 4242; only the {Product.App}", refused.Message);
        }
        Assert.Equal(state, updates.State() with { Status = null });
    }

    [Fact]
    public async Task Only_the_app_asks_the_host_to_leave_for_an_Update_now_and_the_hosts_departure_answers_it()
    {
        var app = await ConnectAsync();
        // This host composes no Update now: its departure answers refused, unavailable.
        var left = await app.CallAsync<UpdateDepartResult>(HostOps.UpdateDepart, new UpdateDepartRequest(Guid.NewGuid().ToString()));
        Assert.Equal(new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Unavailable), left);
        var malformed = await Assert.ThrowsAsync<HostErrorException>(() => app.CallAsync(HostOps.UpdateDepart, new UpdateDepartRequest("not-a-uuid")));
        Assert.Contains("needs the press's request", malformed.Message, StringComparison.Ordinal);

        foreach (var kind in new[] { CallerKind.Agent, CallerKind.Other })
        {
            callers.Current = new FixedCallerGuard(new Caller(kind, "pid 4242"));
            var other = await ConnectAsync();
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => other.CallAsync(HostOps.UpdateDepart, new UpdateDepartRequest(Guid.NewGuid().ToString())));
            Assert.Equal($"refused: this connection is from pid 4242; only the {Product.App} beside this host reports its updates, and takes other devices' presses of Install", refused.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Canonical_update_reports_survive_agent_or_unreadable_app_ancestry_without_person_authority(bool agent)
    {
        var image = Path.Combine(Path.GetTempPath(), "canonical-app", CallerGuard.AppExecutable);
        ProcessAncestry Chain(bool insideAgent) => new(
            [new PeerProcess(30, DateTimeOffset.UtcNow, image),
                new PeerProcess(20, DateTimeOffset.UtcNow, insideAgent ? @"C:\bin\copilot.exe" : @"C:\Windows\explorer.exe")],
            Complete: insideAgent);
        var chain = Chain(agent);
        var guard = new CallerGuard(() => [], image, ancestryOf: _ => chain);
        Assert.NotEqual(CallerKind.App, guard.Classify(chain).Kind);
        callers.Current = guard;
        var reporter = await ConnectAsync();
        var state = new UpdateState { Current = "0.2.0", Installer = true, Available = "0.3.0", Phase = UpdatePhase.Downloading, Progress = 25 };

        await reporter.CallAsync(HostOps.UpdateReport, new UpdateReport(state));
        Assert.Equal(state, updates.State() with { Status = null });
        chain = Chain(!agent);
        state = state with { Progress = 75 };
        await reporter.CallAsync(HostOps.UpdateReport, new UpdateReport(state));
        Assert.Equal(state, updates.State() with { Status = null });

        foreach (var op in new[] { HostOps.Stop, HostOps.Restart, HostOps.UpdateDepart, UpdateProtocol.Install })
        {
            await Assert.ThrowsAsync<HostErrorException>(() => reporter.CallAsync(op, new { request = Guid.NewGuid().ToString() }));
        }
        Assert.Equal(0, stops);
        Assert.Equal(0, restarts);
        Assert.Equal(state, updates.State() with { Status = null });
    }

    [Theory]
    [InlineData(@"C:\other\AgentBridge.exe")]
    [InlineData(@"C:\app\agent-bridge-host.exe")]
    [InlineData(@"C:\bin\copilot.exe")]
    [InlineData(null)]
    public async Task Canonical_update_reporting_rejects_other_executables_and_unknown_peers(string? image)
    {
        var chain = image is null ? ProcessAncestry.Unknown
            : new ProcessAncestry([new PeerProcess(30, DateTimeOffset.UtcNow, image),
                new PeerProcess(20, DateTimeOffset.UtcNow, @"C:\app\AgentBridge.exe")], Complete: false);
        callers.Current = new CallerGuard(() => [], @"C:\app\AgentBridge.exe", ancestryOf: _ => chain);
        var other = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => other.CallAsync(HostOps.UpdateReport,
            new UpdateReport(new UpdateState { Current = "9.9.9", Installer = true, Progress = 75 })));
        Assert.NotEqual("9.9.9", updates.State().Current);
    }

    [Fact]
    public async Task Canonical_update_reporting_does_not_resolve_an_unverified_image_name_against_the_hosts_working_folder()
    {
        var chain = new ProcessAncestry([new PeerProcess(30, null, CallerGuard.AppExecutable)], Complete: false);
        callers.Current = new CallerGuard(() => [], Path.GetFullPath(CallerGuard.AppExecutable), ancestryOf: _ => chain);
        var other = await ConnectAsync();

        await Assert.ThrowsAsync<HostErrorException>(() => other.CallAsync(HostOps.UpdateReport,
            new UpdateReport(new UpdateState { Current = "9.9.9", Installer = true })));
        Assert.NotEqual("9.9.9", updates.State().Current);
    }

    sealed class TurnWaits : ITurnWaiting
    {
        public (int Busy, DateTimeOffset Until)? TurnWaiting { get; private set; }
        public event Action? TurnWaitingChanged;
        public void Set((int Busy, DateTimeOffset Until)? to) { TurnWaiting = to; TurnWaitingChanged?.Invoke(); }
    }

    sealed class Callers : ICallerGuard
    {
        public ICallerGuard Current { get; set; } = new FixedCallerGuard(new Caller(CallerKind.App, $"the {Product.App}"));
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => Current.Classify(channel, fresh);
        public bool IsUpdateReporter(IProtocolChannel channel) => Current.IsUpdateReporter(channel);
    }

    [Theory]
    [InlineData(1_000L)]
    [InlineData(long.MaxValue / 2)]
    public void Agent_ha_bridge_is_looked_for_on_the_first_status_and_then_at_most_every_five_seconds(long uptime)
    {
        var looks = 0;
        var now = uptime;
        var probe = HostControl.Cached(() => { looks++; return "agent-ha-bridge is running"; }, () => now);

        Assert.Equal("agent-ha-bridge is running", probe());
        Assert.Equal(1, looks);
        now += 4_000;
        probe();
        Assert.Equal(1, looks);
        now += 2_000;
        probe();
        Assert.Equal(2, looks);
    }
}
