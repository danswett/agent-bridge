using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #3237 S3: session.launch from a person-started read+reply+launch agent over the pipe, by request id.
public sealed class AgentPipeLaunchTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-pipe-launch-").FullName;
    readonly FakeLauncher launcher = new();
    readonly string request = Guid.NewGuid().ToString("D");
    Func<int, GrantProcessObservation>? inspect;
    string? account = "123";

    public AgentPipeLaunchTests() => File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """
        {"agents":{"enabled":true,"launch":{"enabled":true},
          "limits":{"launchesPerOriginPerHour":3,"launchesPerMachinePerHour":10,"liveAgentLaunched":6,"agentLaunchedIdleHours":2},
          "inbound":{"local":{"launch":{"workspaces":["App"],"permissions":"ask","agents":["claude"]}}}},
         "launch":{"workspaces":[{"label":"App","path":"
        """.TrimEnd() + folder.Replace("\\", "\\\\") + "\",\"isolate\":true}]}}");

    public void Dispose() => Directory.Delete(folder, true);

    LaunchConfig Running(params string[] extraArgs) => LaunchConfig.Default with { Workspaces = [new("App", folder, true)],
        Agents = new Dictionary<string, AgentConfig> { ["claude"] = AgentConfig.Default with { ExtraArgs = extraArgs } } };

    sealed record Pipe(Func<IProtocolChannel, string, JsonElement, Task<object?>> Handle, Chan Channel, AgentCredentials Credentials,
        AgentPipeLaunch Launch);

    Pipe Open(string session = "parent", string scope = AgentProtocol.ScopeReadReplyLaunch, int depth = 0,
        string launch = "person-launch", AgentCredentials? credentials = null, (LaunchRequestStore?, string?)? store = null,
        P256KeyPair? grantKey = null, bool legacy = false, bool grantOnly = false, ISessionSource? source = null, TimeProvider? auditTime = null,
        FleetRemoteLaunchSender? remoteLaunch = null, Func<string?>? currentAccount = null, CallerKind caller = CallerKind.Agent,
        AgentBridge.Host.Fleet.IRoleSeatClient? seats = null)
    {
        credentials ??= new AgentCredentials(folder, "machine");
        if (source is not null) { launcher.ProcessOf = source.ProcessOf; }
        launcher.FleetConfig ??= Running();
        var channel = new Chan();
        // One start time for the credential and the caller's process: Check refuses them more than 1 s apart, and two reads can straddle a stall (#2558).
        var started = DateTimeOffset.UtcNow;
        var token = credentials.Mint(session, launch, 100, started, scope, depth, depth > 0 ? ["ancestor"] : null);
        credentials.Accept(channel, credentials.Check(token,
            new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        var (requests, problem) = store ?? LaunchRequestStore.Open(folder, TimeProvider.System);
        var audit = new AgentAuditLog(folder) { DeviceKey = grantKey };
        var service = new SessionService(source ?? new FleetPublisherTests.Source(), new MachineInfo("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        var agentLaunch = new AgentPipeLaunch(folder, credentials, service, audit, requests, problem, time: auditTime, fleetGrants: grantKey is null ? null
            : new FleetGrantLaunch(folder, grantKey, currentAccount ?? (() => account), new('a', 32), credentials, launcher, inspect: inspect)
            { Log = line => { lock (grantLog) { grantLog.Add(line); } }, Seats = seats });
        return new(LocalApi.Handler(service, null!, new FixedCallerGuard(new Caller(caller, "fixture")),
            credentials: credentials, audit: audit, auditTime: auditTime, agentLaunch: legacy || grantOnly ? null : agentLaunch,
            grantLaunch: grantOnly ? agentLaunch : null, remoteLaunch: remoteLaunch), channel, credentials, agentLaunch);
    }

    JsonElement Body(string? id = null, string prompt = "hello", string workspace = "App", string? permissions = LaunchProtocol.Ask) =>
        JsonSerializer.SerializeToElement(new LaunchRequest { Request = id ?? request, Agent = "claude", Workspace = workspace,
            Permissions = permissions, Prompt = prompt }, ProtocolJson.Options);

    static async Task<LaunchResult> Launch(Pipe pipe, JsonElement body) =>
        Assert.IsType<LaunchResult>(await pipe.Handle(pipe.Channel, LaunchProtocol.Launch, body));

    static async Task<string> Refusal(Pipe pipe, string op, JsonElement body) =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() => pipe.Handle(pipe.Channel, op, body))).Message;

    readonly List<string> grantLog = [];
    string[] AuditRows() => Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl")
        .SelectMany(File.ReadAllLines).Where(l => l.Contains("\"refused\"")).ToArray();

    // #6894 P2b: the host's review-sweeper caller launches through every check of an agent launch, as its own principal. It exists only in
    // this process and is never saved, so a copy of it (all a pipe or relay caller could present) is not live and launches nothing.
    [Fact]
    public async Task The_host_review_sweeper_launches_as_its_own_principal_and_a_copy_of_it_is_refused()
    {
        var pipe = Open();
        var host = pipe.Credentials.HostCaller(ReviewClaimHostActions.Principal);
        Assert.Same(host, pipe.Credentials.HostCaller(ReviewClaimHostActions.Principal));
        Assert.Equal("agent:machine/review-sweeper", pipe.Credentials.PrincipalOf(host));
        Assert.True(pipe.Credentials.IsLive(host));
        Assert.DoesNotContain("review-sweeper", File.ReadAllText(Path.Combine(folder, AgentCredentials.FileName)));

        Assert.Equal(LaunchOutcome.Started, (await pipe.Launch.LaunchAsync(host, Body())).Outcome);
        Assert.Equal(1, launcher.Launches);

        var copy = host with { };
        Assert.False(pipe.Credentials.IsLive(copy));
        var refused = await pipe.Launch.LaunchAsync(copy, Body(Guid.NewGuid().ToString("D")));
        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Contains("no longer live", refused.Reason);
        Assert.Equal(1, launcher.Launches);
    }

    // #10434: each host caller is its own principal. One cached credential for every name made the second caller the review-sweeper.
    [Fact]
    public async Task Each_host_caller_name_is_its_own_live_principal_and_only_the_sweeper_may_launch()
    {
        var pipe = Open();
        var sweeper = pipe.Credentials.HostCaller(ReviewClaimHostActions.Principal);
        var cap = pipe.Credentials.HostCaller("host:compaction-cap", AgentProtocol.ScopeReadReply);
        Assert.Same(cap, pipe.Credentials.HostCaller("host:compaction-cap", AgentProtocol.ScopeReadReply));
        Assert.Equal("agent:machine/host:compaction-cap", pipe.Credentials.PrincipalOf(cap));
        Assert.Equal("agent:machine/review-sweeper", pipe.Credentials.PrincipalOf(sweeper));
        Assert.True(pipe.Credentials.IsLive(cap));
        Assert.True(pipe.Credentials.IsLive(sweeper));
        Assert.False(pipe.Credentials.IsLive(cap with { }));

        Assert.Contains("needs read+reply+launch scope", (await Assert.ThrowsAsync<InvalidOperationException>(() => pipe.Launch.LaunchAsync(cap, Body()))).Message);
        Assert.Equal(0, launcher.Launches);
    }

    // #5650: the host's idle end finds the launch's provenance from the stored record id alone, as the launcher derived it.
    [Fact]
    public void A_stored_pipe_record_id_maps_to_the_launcher_id_and_no_other_record_does()
    {
        var request = Guid.NewGuid().ToString("D");
        Assert.Equal(AgentPipeLaunch.LaunchId("agent:host/session", request), AgentPipeLaunch.LaunchIdOfRecord(AgentPipeLaunch.Key("agent:host/session", request)));
        Assert.Null(AgentPipeLaunch.LaunchIdOfRecord(request));
    }

    [Fact]
    public async Task A_non_grant_launch_without_a_production_pipe_keeps_the_legacy_person_only_refusal()
    {
        var pipe = Open(legacy: true);
        Assert.Contains("for the person", await Refusal(pipe, LaunchProtocol.Launch, Body()));
        Assert.Equal(0, launcher.Launches);
        Assert.NotEmpty(AuditRows());
    }

    [Theory]
    [InlineData(AgentProtocol.ScopeRead, 0, "person-launch", "read+reply+launch")]
    [InlineData(AgentProtocol.ScopeReadReply, 0, "person-launch", "read+reply+launch")]
    [InlineData(AgentProtocol.ScopeReadReplyLaunch, 1, "person-launch", "agent-started")]
    public async Task A_caller_without_scope_or_at_depth_is_refused_audited_and_launches_nothing(string scope, int depth, string launch, string reason)
    {
        var pipe = Open(scope: scope, depth: depth, launch: launch);

        Assert.Contains(reason, await Refusal(pipe, LaunchProtocol.Launch, Body()));
        Assert.Equal(0, launcher.Launches);
        Assert.Contains(AuditRows(), r => r.Contains(request) && r.Contains("agent:machine/parent"));
    }

    public static TheoryData<string, string> BadRequests => new()
    {
        { """{"request":"REQ","agent":"claude","workspace":"Private","permissions":"ask"}""", "approved workspace" },
        { """{"request":"REQ","agent":"claude","workspace":"App","permissions":"allow-all"}""", "ask" },
        { """{"request":"REQ","agent":"claude","workspace":"App","permissions":"ask","resume":"s"}""", "resume" },
        { """{"agent":"claude","workspace":"App","permissions":"ask"}""", "request id" },
        { """{"request":"not-a-uuid","agent":"claude","workspace":"App","permissions":"ask"}""", "request id" },
        { """{"request":"REQ","agent":"codex","workspace":"App","permissions":"ask"}""", "agents.inbound.local.launch.agents" },
    };

    [Theory]
    [MemberData(nameof(BadRequests))]
    public async Task A_request_with_bad_fields_or_no_request_id_is_refused_and_audited(string json, string reason)
    {
        var pipe = Open();

        Assert.Contains(reason, await Refusal(pipe, LaunchProtocol.Launch, JsonDocument.Parse(json.Replace("REQ", request)).RootElement));
        Assert.Equal(0, launcher.Launches);
        Assert.NotEmpty(AuditRows());
    }

    [Fact]
    public async Task Extra_arguments_in_the_running_launch_settings_refuse_although_config_json_has_none()
    {
        launcher.FleetConfig = Running("--allow-all-tools");
        var pipe = Open();

        var refused = await Launch(pipe, Body());

        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Contains("extraArgs", refused.Reason);
        Assert.Equal(0, launcher.Launches);
        Assert.Contains(AuditRows(), r => r.Contains("extraArgs"));
        Assert.Equal(LaunchOutcome.Refused, (await Launch(pipe, Body())).Outcome);
    }

    [Fact]
    public async Task A_damaged_request_record_refuses_every_launch()
    {
        File.WriteAllText(Path.Combine(folder, LaunchRequestStore.FileName), "{ damaged");
        var pipe = Open(store: LaunchRequestStore.Open(folder, TimeProvider.System));

        Assert.Contains("can't be used", await Refusal(pipe, LaunchProtocol.Launch, Body()));
        Assert.Equal(0, launcher.Launches);
        Assert.Equal("{ damaged", File.ReadAllText(Path.Combine(folder, LaunchRequestStore.FileName)));
    }

    [Fact]
    public async Task Another_principal_cannot_read_or_take_over_a_request_id()
    {
        var credentials = new AgentCredentials(folder, "machine");
        var store = LaunchRequestStore.Open(folder, TimeProvider.System);
        await Launch(Open(credentials: credentials, store: store), Body());
        var other = Open("other", credentials: credentials, store: store);

        Assert.Contains("no launch request", await Refusal(other, AgentPipeLaunch.StatusOp, StatusBody()));
        Assert.Equal(1, launcher.Launches);
    }

    JsonElement StatusBody(string? id = null) => JsonSerializer.SerializeToElement(new { request = id ?? request });

    static async Task<AgentLaunchStatus> Status(Pipe pipe, JsonElement body) =>
        Assert.IsType<AgentLaunchStatus>(await pipe.Handle(pipe.Channel, AgentPipeLaunch.StatusOp, body));

    [Fact]
    public async Task A_watch_waits_forty_seconds_for_the_terminal_record_without_polling()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = LaunchRequestStore.Open(folder, clock);
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var pipe = Open(store: store, auditTime: clock);
        await Launch(pipe, Body());
        var watch = pipe.Handle(pipe.Channel, "launch.watch", JsonSerializer.SerializeToElement(
            new { request, deadline = clock.GetUtcNow().AddMinutes(1) }));
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.False(watch.IsCompleted);
        launcher.RegisterPending!();
        var terminal = Assert.IsType<AgentLaunchStatus>(await watch.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("launched", terminal.State);
        Assert.Equal(launcher.RegisteredSession, terminal.Session);
    }

    [Fact]
    public async Task A_watch_deadline_returns_pending_and_another_principals_watch_is_refused()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = LaunchRequestStore.Open(folder, clock);
        launcher.LateRegistration = true;
        var pipe = Open(store: store, auditTime: clock);
        await Launch(pipe, Body());
        var body = JsonSerializer.SerializeToElement(new { request, deadline = clock.GetUtcNow().AddSeconds(40) });
        var other = Open("other", credentials: pipe.Credentials, store: store);
        Assert.Contains("no launch request", await Refusal(other, "launch.watch", body));
        var watch = pipe.Handle(pipe.Channel, "launch.watch", body);
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal("launching", Assert.IsType<AgentLaunchStatus>(await watch.WaitAsync(TimeSpan.FromSeconds(5))).State);
        var unknown = JsonNode.Parse(body.GetRawText())!.AsObject();
        unknown["surprise"] = true;
        await Assert.ThrowsAsync<ArgumentException>(() => pipe.Handle(pipe.Channel, "launch.watch",
            JsonSerializer.SerializeToElement(unknown)));
    }

    [Fact]
    public async Task New_launch_metadata_is_stored_without_changing_the_launch_and_unknown_fields_refuse()
    {
        var pipe = Open();
        var body = JsonNode.Parse(Body().GetRawText())!.AsObject();
        body["claim"] = "agent-bridge#2743|builder";
        body["endWhenIdle"] = true;
        body["displayRole"] = "builder";
        body["queueDeadline"] = DateTimeOffset.UtcNow.AddMinutes(10);
        body["followingDeadline"] = DateTimeOffset.UtcNow.AddMinutes(30);
        Assert.Equal(LaunchOutcome.Started, (await Launch(pipe, JsonSerializer.SerializeToElement(body))).Outcome);
        var reopened = LaunchRequestStore.Open(folder, TimeProvider.System).Store!;
        var saved = JsonSerializer.SerializeToElement(Assert.Single(reopened.All()), ProtocolJson.Options);
        var accepted = JsonSerializer.SerializeToElement(body.Deserialize<LaunchRequest>(ProtocolJson.Options), ProtocolJson.Options);
        foreach (var field in new[] { "claim", "endWhenIdle", "displayRole", "queueDeadline", "followingDeadline" })
        { Assert.Equal(accepted.GetProperty(field).GetRawText(), saved.GetProperty(field).GetRawText()); }
        Assert.DoesNotContain("hello", File.ReadAllText(Path.Combine(folder, LaunchRequestStore.FileName)));
        body["claim"] = "different";
        Assert.Contains("requestReused", await Refusal(pipe, LaunchProtocol.Launch, JsonSerializer.SerializeToElement(body)));
        body["surprise"] = true;
        Assert.Contains("unsupported", await Refusal(pipe, LaunchProtocol.Launch, JsonSerializer.SerializeToElement(body)));
        Assert.Equal(1, launcher.Launches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, true, true)]
    public async Task Production_grant_watches_recheck_liveness_and_cancel_when_the_channel_closes(bool close, bool ungranted, bool changeAccount = false)
    {
        using var signingKey = P256KeyPair.Generate();
        var pipe = Open(grantOnly: true, grantKey: signingKey);
        var caller = pipe.Credentials.Of(pipe.Channel)!;
        var key = AgentPipeLaunch.Key(pipe.Credentials.PrincipalOf(caller), request);
        var launched = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        pipe.Launch.Requests!.Enqueue(key, ungranted ? FleetGrantLaunch.Bind(launched) : "fixture");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(1);
        var body = ungranted ? JsonSerializer.SerializeToElement(launched with { WatchUntil = deadline },
            ProtocolJson.Options) : JsonSerializer.SerializeToElement(new { request, deadline });
        var watch = pipe.Handle(pipe.Channel, ungranted ? FleetLaunchCommands.WatchOp : LaunchWatch.Op, body);
        Assert.False(watch.IsCompleted);
        if (close)
        {
            pipe.Channel.Gone.SetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            if (changeAccount) { account = "456"; } else { pipe.Credentials.Revoke("parent", "test"); }
            pipe.Launch.Requests.Refuse(key, "fixture");
            if (ungranted) { Assert.Equal("policy", Assert.IsType<FleetLaunchReceipt>(await watch.WaitAsync(TimeSpan.FromSeconds(5))).Reason); }
            else { Assert.Contains("no longer live", (await Assert.ThrowsAsync<InvalidOperationException>(() => watch.WaitAsync(TimeSpan.FromSeconds(5)))).Message); }
        }
    }

    [Fact]
    public async Task Native_grant_metadata_survives_translation_and_its_terminal_record_is_watchable()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, grantOnly: true);
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with
        { Claim = "agent-bridge#2743|builder", DisplayRole = "builder", EndWhenIdle = true, QueueDeadline = DateTimeOffset.UtcNow.AddMinutes(10) };
        await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        var record = Assert.Single(pipe.Launch.Requests!.All());
        Assert.Equal(input.Claim, record.Claim);
        Assert.True(record.EndWhenIdle);
        Assert.NotNull(record.QueueDeadline);
        pipe.Launch.Requests.Fail(record.Id, "fixture");
        var terminal = Assert.IsType<AgentLaunchStatus>(await pipe.Handle(pipe.Channel, "launch.watch",
            JsonSerializer.SerializeToElement(new { request, deadline = DateTimeOffset.UtcNow.AddMinutes(1) })));
        Assert.Equal("failed", terminal.State);
    }

    // #9062 B2d: a fleet launch's assignment (ids only, with its claim) is recorded with the launch, granted or not, for B2c to bind.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fleet_launch_records_its_assignment_with_the_launch(bool granted)
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, grantOnly: true);
        var assignment = new LaunchAssignment { Project = "agent-bridge", Repository = "danswett/agent-bridge", WorkItems = [9062], Prs = [9672] };
        var input = (granted ? GrantBody(grant) : Ungranted()).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with
        { Claim = "agent-bridge#9062|builder", DisplayRole = "builder", Assignment = assignment };
        await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.Equal(assignment, Assert.Single(pipe.Launch.Requests!.All()).Assignment);
    }

    [Theory]
    [InlineData(null, "danswett/agent-bridge", false, "assignment")]
    [InlineData("agent-bridge#9062", "not a repo", false, "assignment")]
    [InlineData("agent-bridge#9062", "danswett/agent-bridge", true, "resume")]
    [InlineData("agent-bridge#9062", "danswett/agent-bridge", false, null)]
    public void A_fleet_launch_takes_an_assignment_only_with_a_claim_and_ids_only(string? claim, string repository, bool resume, string? field)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "next", resume ? "" : "App", "claude", Permissions: "ask", Claim: claim,
            DisplayRole: "builder", Resume: resume ? "0b1c2d3e" : null,
            Assignment: new LaunchAssignment { Project = "agent-bridge", Repository = repository, WorkItems = [9062] });
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        if (field is null) { Assert.Equal(repository, FleetGrantLaunch.Parse(json).Assignment?.Repository); }
        else { Assert.Equal(field, Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(json)).Field); }
        Assert.False(JsonSerializer.SerializeToElement(input with { Assignment = null }, ProtocolJson.Options).TryGetProperty("assignment", out _));
    }

    // The seat role is never in the launch request's JSON: a fleet launch restores it from its parsed input, so it reaches the launcher.
    [Fact]
    public async Task A_seat_role_reaches_the_launcher_through_the_fleet_pipe_and_never_through_the_wire_request()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, grantOnly: true);
        LaunchRequest? seen = null;
        launcher.BeforeTerminal = (r, _, _) => seen = r;
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { DisplayRole = "builder", SeatRole = "lane-native" };
        await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.Equal(("lane-native", "builder"), (seen?.SeatRole, seen?.SeatClass));
        Assert.False(JsonSerializer.SerializeToElement(seen, ProtocolJson.Options).TryGetProperty("seatRole", out _));
        Assert.Null(JsonSerializer.Deserialize<LaunchRequest>("{\"request\":\"" + request + "\",\"seatRole\":\"x\"}", ProtocolJson.Options)!.SeatRole);
    }

    sealed class Seats(AgentBridge.Host.Fleet.SeatHolder? holder) : AgentBridge.Host.Fleet.IRoleSeatClient
    {
        public int Reads;
        public Task<AgentBridge.Host.Fleet.SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AgentBridge.Host.Fleet.SeatHolder> ReadAsync(string roleName, CancellationToken ct = default)
        { Reads++; return holder is null ? throw new IOException("relay gone") : Task.FromResult(holder); }
        public Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AgentBridge.Host.Fleet.SeatList> ReadAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    // Owner S54: a seat launch with no replaces of its own replaces the seat's verified holder, read before the new session claims the
    // seat; an explicit replaces wins, and no verified holder, an unreadable seat or the launcher itself records nothing.
    const string Holder = "0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0";
    const string Explicit = "1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0";
    [Theory]
    [InlineData("verified", null, "parent", Holder)]
    [InlineData("verified", Explicit, "parent", Explicit)]
    [InlineData("none", null, "parent", null)]
    [InlineData("pending", null, "parent", null)]
    [InlineData("error", null, "parent", null)]
    [InlineData("short", null, "parent", null)]
    [InlineData("unreadable", null, "parent", null)]
    [InlineData("verified", null, Holder, null)]
    [InlineData("unseated", null, "parent", null)]
    public async Task A_seat_launch_records_the_seats_verified_holder_as_replaced(string seat, string? replaces, string launcherSession, string? expected)
    {
        using var key = P256KeyPair.Generate();
        var seats = new Seats(seat switch
        {
            "none" => new(null, "r", null, 1),
            "pending" => new(null, "r", Holder, 0),
            "error" => new("unavailable", "r", Holder, 1),
            "short" => new(null, "r", Holder[..8] + Holder[9..13] + Holder[14..18], 1),
            "unreadable" => null,
            _ => new(null, "r", Holder, 3),
        });
        var pipe = Open(session: launcherSession, grantKey: key, grantOnly: true, seats: seats);
        LaunchRequest? seen = null;
        launcher.BeforeTerminal = (r, _, _) => seen = r;
        var input = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with
        { DisplayRole = "builder", SeatRole = seat == "unseated" ? null : "lane-native", Replaces = replaces };
        await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.NotNull(seen);
        Assert.Equal(expected, seen.Replaces);
        Assert.Equal(seat == "unseated" || replaces is not null ? 0 : 1, seats.Reads);
    }

    // #10503 S2 (owner ruling A): a Chief holding the seat (as a person seated it) and the body of its fleet launch into role.
    (Pipe Pipe, string Holder, string Next, JsonElement Body) SeatedChiefLaunching(string role = "chief")
    {
        var config = Path.Combine(folder, HostSettings.FileName);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!;
        root["agents"]!["chiefRole"] = "chief";
        File.WriteAllText(config, root.ToJsonString());
        var key = P256KeyPair.Generate();
        var (pipe, _, _) = Granted(key, grantOnly: true);
        var holder = pipe.Credentials.Of(pipe.Channel)!.Session;
        Assert.True(ChiefSeat.Write(folder, new(1, "chief", holder, DateTimeOffset.UtcNow, "person", 100, DateTimeOffset.UtcNow)));
        var next = launcher.RegisteredSession = Guid.NewGuid().ToString();
        pipe.Launch.SeatProcess = s => s == next ? new(200, SuccessorStarted) : null;
        var input = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { DisplayRole = "lead", SeatRole = role };
        return (pipe, holder, next, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
    }
    static readonly DateTimeOffset SuccessorStarted = new(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
    List<string> HandoffRows() => [.. Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines)
        .Where(l => l.Contains("fleet.chief.handoff"))];

    // Transfer only: the seat moves at bind to the successor's launch-recorded incarnation, only if the launcher is still the Chief then,
    // and is audited; nobody else's launch moves it.
    [Theory]
    [InlineData(true, true, "chief", true)]
    [InlineData(false, false, "chief", false)]   // a non-Chief launching into the Chief role grants nothing
    [InlineData(true, true, "builder", false)]   // the Chief launching another role keeps its seat
    [InlineData(true, false, "chief", false)]    // revoked before the successor bound
    public async Task The_chief_hands_its_seat_to_the_chief_it_launches_and_no_one_else_moves_it(bool chiefAtLaunch, bool chiefAtBind, string role, bool moves)
    {
        var (pipe, holder, next, body) = SeatedChiefLaunching(role);
        var asked = 0;
        pipe.Launch.IsChief = c => c.Session == holder && (++asked == 1 ? chiefAtLaunch : chiefAtBind);

        Assert.True((await GrantedLaunch(pipe, body)).Registered);

        var seat = ChiefSeat.Read(folder).Seat!;
        Assert.Equal(moves ? (next, $"handoff:{holder}", 200, SuccessorStarted) : (holder, "person", 100, seat.Started), (seat.Session, seat.From, seat.Pid, seat.Started));
        if (moves) { Assert.Contains(HandoffRows(), l => l.Contains(next) && l.Contains("\"done\"")); } else { Assert.DoesNotContain(HandoffRows(), l => l.Contains("\"done\"")); }
    }

    // Q37 (r5081523497's root): the handoff seats only a successor that could then hold the seat, through the host's own SeatableProcess:
    // a one-shot successor is refused and the holder kept, so the Chief is never evicted for a seat nobody holds.
    [Theory]
    [InlineData(SessionRoles.OneShot, false)]
    [InlineData(null, true)]
    public async Task A_one_shot_successor_is_not_handed_the_seat_and_the_holder_keeps_it(string? sessionRole, bool moves)
    {
        var (pipe, holder, next, body) = SeatedChiefLaunching();
        pipe.Launch.IsChief = c => c.Session == holder;
        var source = new FleetPublisherTests.Source { Binding = s => s == next ? new(200, SuccessorStarted) : null };
        launcher.RecordedSessionRole = (_, _) => sessionRole;
        pipe.Launch.SeatProcess = new SessionService(source, new("machine", "Test", "windows", "0.1.0"), launcher: launcher).SeatableProcess;

        Assert.True((await GrantedLaunch(pipe, body)).Registered);

        Assert.Equal(moves ? next : holder, ChiefSeat.Read(folder).Seat!.Session);
    }

    // Q37 M4: the handoff's audit row is written before the seat moves, and a handoff whose row cannot be written does not move it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_handoff_is_audited_before_the_seat_moves_or_it_does_not_move(bool auditable)
    {
        var (pipe, holder, next, body) = SeatedChiefLaunching();
        var asked = 0;
        (bool Attempted, string Seated)? atCheck = null;
        pipe.Launch.IsChief = c =>
        {
            if (++asked == 2) { atCheck = (HandoffRows().Any(l => l.Contains("\"attempted\"")), ChiefSeat.Read(folder).Seat!.Session); }
            return c.Session == holder;
        };
        BlockedAuditFile? blocked = null;
        if (!auditable)
        {
            var seatProcess = pipe.Launch.SeatProcess!;
            pipe.Launch.SeatProcess = s =>
            {
                Assert.True(new AgentAuditLog(folder).Append(new("local", Guid.NewGuid().ToString(), "fixture", [], "fixture", "x", "ok")));
                blocked ??= new BlockedAuditFile(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "agents-*.jsonl").Single());
                return seatProcess(s);
            };
        }

        try { Assert.True((await GrantedLaunch(pipe, body)).Registered); }
        finally { blocked?.Dispose(); }

        Assert.Equal(auditable ? next : holder, ChiefSeat.Read(folder).Seat!.Session);
        if (auditable) { Assert.Equal((true, holder), atCheck); } else { Assert.Null(atCheck); }
    }

    // Q37 M8: agents.chiefRole changed between the Chief's launch and its successor's registration hands nothing over.
    [Theory]
    [InlineData("other")]
    [InlineData(null)]
    public async Task A_chief_role_changed_before_the_successor_binds_hands_nothing_over(string? role)
    {
        var (pipe, holder, _, body) = SeatedChiefLaunching();
        pipe.Launch.IsChief = c => c.Session == holder;
        launcher.BeforePrepare = () =>
        {
            var config = Path.Combine(folder, HostSettings.FileName);
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!;
            root["agents"]!["chiefRole"] = role;
            File.WriteAllText(config, root.ToJsonString());
        };

        Assert.True((await GrantedLaunch(pipe, body)).Registered);

        Assert.Equal((holder, "person"), (ChiefSeat.Read(folder).Seat!.Session, ChiefSeat.Read(folder).Seat!.From));
        Assert.DoesNotContain(HandoffRows(), l => l.Contains("\"done\""));
    }

    // A successor this host holds no launch-recorded process for is given no seat: the seat binds an incarnation, never a bare session id.
    [Fact]
    public async Task A_successor_with_no_recorded_process_is_not_handed_the_seat()
    {
        var (pipe, holder, _, body) = SeatedChiefLaunching();
        pipe.Launch.IsChief = c => c.Session == holder;
        pipe.Launch.SeatProcess = _ => null;

        Assert.True((await GrantedLaunch(pipe, body)).Registered);

        Assert.Equal((holder, "person"), (ChiefSeat.Read(folder).Seat!.Session, ChiefSeat.Read(folder).Seat!.From));
        Assert.Contains(HandoffRows(), l => l.Contains("\"refused\""));
    }

    // r5080630882: a start the launcher answers with no registration told first is the audit's replay of an earlier one (perhaps long
    // ended), not a successor binding now, so it hands nothing over.
    [Fact]
    public async Task A_replayed_start_hands_the_seat_to_no_one()
    {
        var (pipe, holder, next, body) = SeatedChiefLaunching();
        pipe.Launch.IsChief = c => c.Session == holder;
        launcher.Answer = new(LaunchOutcome.Started) { Session = next };

        await GrantedLaunch(pipe, body);

        Assert.Equal((holder, "person"), (ChiefSeat.Read(folder).Seat!.Session, ChiefSeat.Read(folder).Seat!.From));
        Assert.Empty(HandoffRows());
    }

    // r5080630915: the handoff's last Chief check and its seat write are one step: a person's clear arriving between them waits, and wins.
    [Fact]
    public async Task A_person_clearing_the_seat_during_the_handoff_check_waits_and_wins()
    {
        var (pipe, holder, _, body) = SeatedChiefLaunching();
        var asked = 0;
        Task<bool>? clear = null;
        var clearedDuringCheck = false;
        pipe.Launch.IsChief = c =>
        {
            if (++asked == 2)
            {
                clear = Task.Run(() => ChiefSeat.Clear(folder));
                clearedDuringCheck = clear.Wait(TimeSpan.FromMilliseconds(300));
            }
            return c.Session == holder;
        };

        Assert.True((await GrantedLaunch(pipe, body)).Registered);
        Assert.True(await clear!);

        Assert.False(clearedDuringCheck);
        Assert.Equal((null, true), ChiefSeat.Read(folder));
    }

    [Fact]
    public async Task An_ungranted_headless_copilot_launch_reaches_the_launcher_as_headless()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        LaunchRequest? seen = null;
        launcher.BeforeTerminal = (r, _, _) => seen = r;
        var input = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Agent = "copilot", Headless = true };
        await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.Equal(1, launcher.Launches);
        Assert.True(seen?.Headless);
    }

    [Fact]
    public async Task Launch_status_reads_a_started_launch_and_keeps_it_for_the_retention_window()
    {
        var pipe = Open();
        var started = await Launch(pipe, Body());

        var status = await Status(pipe, StatusBody(request.ToUpperInvariant()));

        Assert.Equal(request, status.Request);
        Assert.Equal("launched", status.State);
        Assert.Equal(started.Session, status.Session);
        Assert.Equal(status.ChangedAt + LaunchRequestStore.Retention, status.KeptUntil);
    }

    [Fact]
    public async Task Launch_status_names_an_expired_outcome_only_to_its_own_caller()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = LaunchRequestStore.Open(folder, clock);
        var pipe = Open(store: store, auditTime: clock);
        await Launch(pipe, Body());
        Assert.Equal("launched", (await Status(pipe, StatusBody())).State);
        clock.Advance(LaunchRequestStore.Retention);

        Assert.Contains("requestUsed", await Refusal(pipe, AgentPipeLaunch.StatusOp, StatusBody()));
        var other = Open("other", credentials: pipe.Credentials, store: store);
        Assert.Contains("no launch request", await Refusal(other, AgentPipeLaunch.StatusOp, StatusBody()));
    }

    [Fact]
    public async Task Launch_status_reads_a_pending_launch_then_its_late_start_or_failure()
    {
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var pipe = Open();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(pipe, Body())).Outcome);

        var pending = await Status(pipe, StatusBody());
        Assert.Equal("launching", pending.State);
        Assert.Null(pending.Session);
        Assert.Null(pending.KeptUntil);

        launcher.RegisterPending!();
        var started = await Status(pipe, StatusBody());
        Assert.Equal("launched", started.State);
        Assert.Equal(launcher.RegisteredSession, started.Session);

        var failedRequest = Guid.NewGuid().ToString("D");
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(pipe, Body(failedRequest))).Outcome);
        pipe.Launch.Failed(AgentPipeLaunch.LaunchId(pipe.Credentials.PrincipalOf(pipe.Credentials.Of(pipe.Channel)!), failedRequest));
        var failed = await Status(pipe, StatusBody(failedRequest));
        Assert.Equal("failed", failed.State);
        Assert.Equal("failed", failed.Code);
        Assert.NotNull(failed.KeptUntil);
    }

    // #5551: a launch that never reached its start turn keeps its queue code on the record, and holds no slot.
    [Theory]
    [InlineData(LaunchOutcome.Failed, "queue-timeout", "failed")]
    [InlineData(LaunchOutcome.Refused, "queue-full", "refused")]
    [InlineData(LaunchOutcome.Refused, "credential", "refused")]
    [InlineData(LaunchOutcome.Refused, "workspace", "refused")]
    public async Task A_launch_that_never_reached_its_turn_is_recorded_with_its_queue_code(LaunchOutcome outcome, string code, string state)
    {
        launcher.Answer = new(outcome, code) { Code = code };
        var pipe = Open();
        Assert.Equal(outcome, (await Launch(pipe, Body())).Outcome);
        var status = await Status(pipe, StatusBody());
        Assert.Equal((state, code), (status.State, status.Code));
        AssertNoLiveSlot(pipe);
        // Replayed from the record, the same terminal outcome: never unconfirmed, which would say something may have started.
        launcher.Answer = null;
        var again = await Launch(pipe, Body());
        Assert.Equal((outcome, code, code), (again.Outcome, again.Code, again.Reason));
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task An_unconfirmed_launch_no_longer_followed_finishes_its_record_and_releases_its_slot()
    {
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var pipe = Open();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(pipe, Body())).Outcome);

        launcher.StopFollowingPending!();

        var status = await Status(pipe, StatusBody());
        Assert.Equal(("failed", "unconfirmed"), (status.State, status.Code));
        Assert.NotNull(status.KeptUntil);
        AssertNoLiveSlot(pipe);
        launcher.RegisterPending!();
        launcher.StopFollowingPending!();
        Assert.Equal(status, await Status(pipe, StatusBody()));
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(pipe, Body())).Outcome);
        Assert.Equal(1, launcher.Launches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_removed_before_or_after_registration_never_leaves_a_live_slot(bool before)
    {
        var source = new LifecycleSource();
        launcher.RegisteredSession = source.Session.Id;
        launcher.LateRegistration = true;
        var pipe = Open(source: source);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(pipe, Body())).Outcome);

        if (before) { source.Remove(); }
        launcher.RegisterPending!();
        if (!before) { source.Remove(); }

        Assert.Equal("launched", (await Status(pipe, StatusBody())).State);
        AssertNoLiveSlot(pipe);
    }

    [Fact]
    public async Task A_registered_live_session_keeps_its_slot_when_following_ends()
    {
        var source = new LifecycleSource();
        launcher.RegisteredSession = source.Session.Id;
        launcher.LateRegistration = true;
        var pipe = Open(source: source);
        await Launch(pipe, Body());
        launcher.RegisterPending!();

        launcher.StopFollowingPending!();

        Assert.Equal("launched", (await Status(pipe, StatusBody())).State);
        Assert.True(pipe.Credentials.LaunchGate.SessionEnded(source.Session.Id));
        AssertNoLiveSlot(pipe);
    }

    [Fact]
    public async Task An_observed_but_unready_session_finishes_unconfirmed_without_freeing_its_live_slot()
    {
        var source = new LifecycleSource();
        launcher.RegisteredSession = source.Session.Id;
        launcher.ObservedSession = source.Session.Id;
        launcher.LateRegistration = true;
        var pipe = Open(source: source);
        await Launch(pipe, Body());

        launcher.StopFollowingPending!();

        Assert.True(pipe.Credentials.LaunchGate.ObserveSession(source.Session.Id, null, false));
        var status = await Status(pipe, StatusBody());
        Assert.Equal(("failed", "unconfirmed"), (status.State, status.Code));
        source.Remove();
        AssertNoLiveSlot(pipe);
    }

    [Fact]
    public async Task Absent_discovery_under_a_hold_does_not_release_a_registered_sessions_slot()
    {
        var source = new LifecycleSource();
        launcher.RegisteredSession = source.Session.Id;
        launcher.LateRegistration = true;
        var pipe = Open(source: source);
        await Launch(pipe, Body());
        source.Remove();
        source.Held = new("unavailable", [source.Session.Agent]);

        launcher.RegisterPending!();

        Assert.True(pipe.Credentials.LaunchGate.SessionEnded(source.Session.Id));
        AssertNoLiveSlot(pipe);
    }

    [Fact]
    public async Task Ending_following_preserves_the_uncertain_grants_durable_charge()
    {
        using var key = P256KeyPair.Generate();
        launcher.LateRegistration = true;
        var (pipe, grant, store) = Granted(key);
        var body = GrantBody(grant);
        var input = body.Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        Assert.Equal(LaunchOutcome.Unconfirmed, (await GrantedLaunch(pipe, body)).Result.Outcome);

        launcher.StopFollowingPending!();

        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        var kept = new GrantCounters(store).Lookup(grant.Id, input.Request, grant.Subjects[0], binding);
        Assert.Equal(GrantLaunchOutcome.Unconfirmed, kept.Reservation!.Outcome);
        Assert.Equal(1, kept.Usage!.Live);
        Assert.Equal("unconfirmed", (await Status(pipe, StatusBody())).Code);
        AssertNoLiveSlot(pipe);
    }

    static void AssertNoLiveSlot(Pipe pipe)
    {
        var gate = pipe.Credentials.LaunchGate;
        // Fill every slot: even one leaked reservation makes the final admission fail.
        for (var i = 0; i < 6; i++)
        { Assert.True(gate.CheckLaunch($"probe-{i}", "probe", $"binding-{i}").Allowed); }
        for (var i = 0; i < 6; i++) { Assert.True(gate.LaunchFinished($"probe-{i}", "probe")); }
    }

    sealed class LifecycleSource : ISessionSource
    {
        readonly FleetPublisherTests.Source inner = new();
        public Session Session { get; } = FleetPublisherTests.NewSession(17);
        public long Revision => inner.Revision;
        public DiscoveryHeld? Held { get; set; }
        public LifecycleSource() => inner.Sessions.Add(Session);
        public event EventHandler<SessionChange>? Changed;
        public void Remove()
        {
            inner.Sessions.Remove(Session);
            Changed?.Invoke(this, new(SessionChangeKind.Removed, Session.Id, null, 1));
        }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public SessionProcess? ProcessOf(string id) => inner.ProcessOf(id);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Launch_status_refuses_an_unknown_request_and_one_that_is_not_a_uuid()
    {
        var pipe = Open();

        Assert.Contains("no launch request", await Refusal(pipe, AgentPipeLaunch.StatusOp, StatusBody()));
        foreach (var bad in new[] { StatusBody("not-a-uuid"), JsonSerializer.SerializeToElement(new { }) })
        {
            Assert.Contains("request id", (await Assert.ThrowsAsync<ArgumentException>(() => pipe.Handle(pipe.Channel, AgentPipeLaunch.StatusOp, bad))).Message);
        }
        Assert.Contains("can't be used", await Refusal(Open(store: (null, "not open")), AgentPipeLaunch.StatusOp, StatusBody()));
    }

    [Theory]
    [InlineData(AgentProtocol.ScopeRead)]
    [InlineData(AgentProtocol.ScopeReadReply)]
    public async Task Launch_status_needs_read_reply_launch_scope(string scope)
    {
        Assert.Contains("read+reply+launch", await Refusal(Open(scope: scope), AgentPipeLaunch.StatusOp, StatusBody()));
    }

    [Fact]
    public async Task Launch_status_is_refused_once_the_credential_is_revoked()
    {
        var pipe = Open();
        await Launch(pipe, Body());
        pipe.Credentials.Revoke("parent", "test");

        Assert.Contains("credential is required", await Refusal(pipe, AgentPipeLaunch.StatusOp, StatusBody()));
    }

    [Fact]
    public async Task A_pipe_launch_still_queued_at_a_restart_is_unconfirmed_and_never_launched()
    {
        var credentials = new AgentCredentials(folder, "machine");
        var (store, _) = LaunchRequestStore.Open(folder, TimeProvider.System);
        var pipe = Open(credentials: credentials, store: (store, null));
        var key = AgentPipeLaunch.Key(credentials.PrincipalOf(credentials.Of(pipe.Channel)!), request);
        store!.Enqueue(key, LaunchService.RequestBinding(Body().Deserialize<LaunchRequest>(ProtocolJson.Options)!));
        store.Enqueue("hosted-request-0001", "{}");
        Assert.Equal("queued", (await Status(pipe, StatusBody())).State);

        var (restarted, _) = LaunchRequestStore.Open(folder, TimeProvider.System);
        AgentPipeLaunch.Restore(restarted);
        var after = Open(credentials: credentials, store: (restarted, null));

        var status = await Status(after, StatusBody());
        Assert.Equal("failed", status.State);
        Assert.Equal("unconfirmed", status.Code);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Launch(after, Body())).Outcome);
        Assert.Equal(0, launcher.Launches);
        Assert.Equal(LaunchRequestState.Queued, restarted!.Get("hosted-request-0001")!.State);
    }

    (Pipe Pipe, GrantDocument Grant, GrantStore Store) Granted(P256KeyPair key, GrantCaps? caps = null, bool grantOnly = false,
        bool allScope = false, bool allowAllLaunch = false, FleetPublisherTests.Source? source = null,
        (LaunchRequestStore?, string?)? launchStore = null)
    {
        var pipe = Open(session: Guid.NewGuid().ToString(), grantKey: key, grantOnly: grantOnly, source: source, store: launchStore);
        var caller = pipe.Credentials.Of(pipe.Channel)!;
        var now = DateTimeOffset.UtcNow;
        var scope = new GrantScope([new('a', 32)], ["App"], ["claude"], ["small"], ["default"], ["medium"], ["default"],
            allScope ? ["ask", "allowAll"] : ["ask"]);
        var store = new GrantStore(folder, key, new(folder), scope);
        var grant = new GrantDocument(1, Guid.NewGuid(), "123", new("123", new('a', 32), "AQ", now, new('a', 64)),
            new(new('a', 32), Path.GetFileName(folder)), [new("123", new('a', 32), caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc))],
            ["launch"], scope, caps ?? new(3, 3, 2), now, 1, now.AddHours(8), AllowAllLaunch: allowAllLaunch);
        Assert.True(store.Issue(grant).Usable);
        return (pipe, grant, store);
    }
    JsonElement GrantBody(GrantDocument grant, string workspace = "App", string prompt = "hello") =>
        JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), grant.Id, "SG Builder 266", workspace, "claude",
            Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: prompt), ProtocolJson.Options);
    static async Task<FleetLaunchReceipt> GrantedLaunch(Pipe pipe, JsonElement body) =>
        Assert.IsType<FleetLaunchReceipt>(await pipe.Handle(pipe.Channel, LaunchProtocol.Launch, body));

    // Phase 1 (#6382): with agents.restrictions off (the default) even an agent-started caller launches with no grant;
    // "on" (grant-missing, and the depth check returns) and the kill switch still refuse; allowAll needs no opt-in while off (#9067).
    [Theory]
    [InlineData("", "", "ask", 1, null)]
    [InlineData("\"agents\":{", "\"agents\":{\"restrictions\":\"on\",", "ask", 0, "grant-missing")]
    [InlineData("\"agents\":{", "\"agents\":{\"restrictions\":\"on\",", "ask", 1, "policy")]
    [InlineData("", "", "allowAll", 1, null)]
    [InlineData("\"launch\":{\"enabled\":true}", "\"launch\":{\"enabled\":false}", "ask", 1, "kill-switch")]
    public async Task A_launch_with_no_grant_follows_agents_restrictions(string from, string to, string permissions, int depth, string? reason)
    {
        var config = Path.Combine(folder, HostSettings.FileName);
        if (from.Length > 0) { File.WriteAllText(config, File.ReadAllText(config).Replace(from, to)); }
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: depth, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 6382", "App", "claude", Permissions: permissions), ProtocolJson.Options));
        Assert.Equal((reason is null, reason, Guid.Empty), (receipt.Registered, receipt.Reason, receipt.Grant));
        Assert.Equal(reason is null ? 1 : 0, launcher.Launches);
        Assert.Equal(reason is null ? 1 : 0, launcher.Workers);
    }

    // Owner, Dec 13 16:24 (Phase 1): an ungranted launch may use an approved plain workspace, as a person's launch does. One the running
    // launcher no longer has as approved is refused with the fixed code "workspace", which the sender shows, never "policy".
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "workspace")]
    public async Task A_launch_with_no_grant_may_use_an_approved_plain_workspace(bool runningIsolated, string? reason)
    {
        var config = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"isolate\":true", "\"isolate\":false"));
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        launcher.FleetConfig = Running() with { Workspaces = [new("App", folder, runningIsolated)] };
        RegistrationEvidence(pipe, source);
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder plain", "App", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((reason is null, reason), (receipt.Registered, receipt.Reason));
        Assert.Equal(reason is null ? 1 : 0, launcher.Launches);
    }

    // Owner (Dec 15): an ungranted fleet launch reopens a stored session by its id: the launch is given the session, never a workspace or a
    // fleet name, and the launch service reopens it in its own folder (refusing it only while it is live).
    [Fact]
    public async Task A_launch_with_no_grant_resumes_a_stored_session_by_its_id()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        LaunchRequest? seen = null;
        var evidence = launcher.BeforeTerminal!;
        launcher.BeforeTerminal = (r, p, s) => { seen = r; evidence(r, p, s); };
        var resumed = Guid.NewGuid().ToString("D");
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "resume " + resumed, "", "claude", Permissions: "ask", Resume: resumed), ProtocolJson.Options));
        Assert.Equal((true, (string?)null, 1), (receipt.Registered, receipt.Reason, launcher.Launches));
        Assert.Equal((resumed, (string?)null, (string?)null), (seen!.Resume, seen.Workspace, seen.FleetName));
    }

    [Fact]
    public async Task A_resume_of_a_session_excluded_for_agents_is_refused_scope()
    {
        var resumed = Guid.NewGuid().ToString("D");
        var config = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"inbound\":{\"local\":", $"\"inbound\":{{\"exclude\":{{\"sessions\":[\"{resumed}\"]}},\"local\":"));
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "resume", "", "claude", Permissions: "ask", Resume: resumed), ProtocolJson.Options));
        Assert.Equal(("scope", 0), (receipt.Reason, launcher.Launches));
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("grant")]
    [InlineData("displayRole")]
    [InlineData("endWhenIdle")]
    [InlineData("id")]
    public void A_resume_is_a_stored_session_alone_with_no_grant_workspace_role_or_new_session_setting(string with)
    {
        var resumed = with == "id" ? "not a session id!" : Guid.NewGuid().ToString("D");
        var input = new FleetLaunchInput(1, Guid.NewGuid(), with == "grant" ? Guid.NewGuid() : Guid.Empty, "resume", with == "workspace" ? "App" : "",
            "claude", Permissions: "ask", DisplayRole: with == "displayRole" ? "reviewer" : null,
            EndWhenIdle: with == "endWhenIdle" ? true : null, Resume: resumed);
        Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(JsonSerializer.SerializeToElement(input, ProtocolJson.Options)));
    }

    // Ruling A: a resume may be headless; the host then checks that the session is an ended headless one (HeadlessLauncher).
    [Fact]
    public void A_headless_resume_is_taken()
    {
        var resumed = Guid.NewGuid().ToString("D");
        var parsed = FleetGrantLaunch.Parse(JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "resume", "", "copilot",
            Permissions: "ask", Headless: true, Resume: resumed), ProtocolJson.Options));
        Assert.Equal((true, resumed), (parsed.Headless, parsed.Resume));
    }

    // Phase 1 friction (Chief m111): with no grant, a workspace this machine has not approved is refused "workspace", the code the
    // sender shows, never the bare "policy"; a refusal that is still "policy" says its check in the host log.
    [Fact]
    public async Task A_launch_with_no_grant_naming_an_unapproved_workspace_is_refused_workspace_and_a_policy_refusal_is_logged()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        List<string> logged = [];
        pipe.Launch.Log = logged.Add;
        RegistrationEvidence(pipe, source);
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder unapproved", "repos", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((false, "workspace-unknown", 0), (receipt.Registered, receipt.Reason, launcher.Launches));
        Assert.Empty(logged);

        var broken = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source, store: (null, "fixture broken"));
        broken.Launch.Log = logged.Add;
        RegistrationEvidence(broken, source);
        var refused = await GrantedLaunch(broken, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty,
            "SG Builder broken", "App", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal("policy", refused.Reason);
        Assert.Contains(logged, l => l.Contains("refused policy") && l.Contains("fixture broken"));
    }

    // #9067 (owner u74 C1): with restrictions off workspace approval is not enforced: an existing folder by full path, outside every
    // listed workspace, launches; only a name that is neither listed nor an existing folder refuses, "workspace-unknown".
    [Fact]
    public async Task A_launch_with_no_grant_naming_an_existing_folder_by_full_path_launches_outside_the_list()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder by path", folder, "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((true, 1), (receipt.Registered, launcher.Launches));

        var missing = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(missing, source);
        var refused = await GrantedLaunch(missing, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty,
            "SG Builder missing", Path.Combine(folder, "missing"), "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((false, "workspace-unknown", 1), (refused.Registered, refused.Reason, launcher.Launches));
    }

    // #6392: restrictions off keeps the own-account fence: no signed-in account, or a switch between prepare and dispatch, refuses.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("123", "456")]
    public async Task A_launch_with_no_grant_needs_the_same_signed_in_account_at_prepare_and_dispatch(string? prepared, string? dispatched)
    {
        account = prepared;
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.BeforeDispatch = () => account = dispatched;
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 6392", "App", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((false, "account", 0), (receipt.Registered, receipt.Reason, launcher.Launches));
    }

    // #7524 (owner: a started launch always says started): with no grant, a session that started is reported started and registered
    // with its audit pending when its proof cannot be read afterward (no terminal row, or the audit damaged after the start). The host logs
    // the failed check; the session is neither ended nor launched again.
    [Theory]
    [InlineData("terminal")]
    [InlineData("incomplete")]
    public async Task A_launch_with_no_grant_that_started_says_started_when_its_proof_fails(string failed)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        if (failed == "terminal") { launcher.SkipTerminal = true; }
        else
        {
            launcher.AfterTerminal = (_, _, _) => File.AppendAllText(
                Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single(), "{ damaged\n");
        }
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((LaunchOutcome.Started, true, FleetGrantLaunch.AuditPending, "ask"),
            (receipt.Result.Outcome, receipt.Registered, receipt.Reason, receipt.Permissions));
        Assert.NotNull(receipt.Result.Session);
        Assert.Equal(1, launcher.Launches);
        Assert.Contains(grantLog, l => l.Contains($"check={failed}") && l.Contains("audit pending") && l.Contains(receipt.Result.Session!));
    }

    // #7524: a session that registers after the launch answered unconfirmed, and whose terminal audit row cannot then be written, still
    // settles its request as launched, so a repeat (or a wait) says started with its audit pending, not unconfirmed.
    [Fact]
    public async Task A_late_ungranted_start_whose_terminal_row_fails_says_started()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        launcher.TerminalFailure = () => new BlockedAuditFile(
            Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single());
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await GrantedLaunch(pipe, body)).Result.Outcome);
        launcher.RegisterPending!();
        var retry = await GrantedLaunch(pipe, body);
        Assert.Equal((LaunchOutcome.Started, launcher.RegisteredSession, true, FleetGrantLaunch.AuditPending),
            (retry.Result.Outcome, retry.Result.Session, retry.Registered, retry.Reason));
        Assert.Equal(1, launcher.Launches);
    }

    // #7524: a repeat that finds only the audit's intent row (its request record lost) is told the launcher's remembered start as started.
    [Fact]
    public async Task An_ungranted_repeat_replayed_from_the_audit_without_a_terminal_row_says_started()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var caller = Guid.NewGuid().ToString();
        var pipe = Open(session: caller, depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.SkipTerminal = true;
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        var first = await GrantedLaunch(pipe, body);
        launcher.Remembered = first.Result;
        var empty = Directory.CreateTempSubdirectory("ab-pipe-launch-store-").FullName;
        try
        {
            var again = Open(session: caller, depth: 1, grantKey: key, source: source, credentials: pipe.Credentials,
                store: LaunchRequestStore.Open(empty, TimeProvider.System));
            var replayed = await GrantedLaunch(again, body);
            Assert.Equal((LaunchOutcome.Started, first.Result.Session, true, FleetGrantLaunch.AuditPending),
                (replayed.Result.Outcome, replayed.Result.Session, replayed.Registered, replayed.Reason));
            Assert.Equal(1, launcher.Launches);
        }
        finally { Directory.Delete(empty, true); }
    }

    // #8257 review: a repeat after a restart that finds only the audit's intent row (its request record lost) is reconciled with the headless
    // launch its request already holds, not answered Unconfirmed: started, no second launch or intent, and the lost terminal row written.
    [Fact]
    public async Task A_repeat_replayed_from_the_audit_without_a_terminal_row_is_reconciled_with_its_headless_launch()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var caller = Guid.NewGuid().ToString();
        var pipe = Open(session: caller, depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.SkipTerminal = true;
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        var first = await GrantedLaunch(pipe, body);
        launcher.Reconciled = first.Result;
        var empty = Directory.CreateTempSubdirectory("ab-pipe-launch-store-").FullName;
        try
        {
            var again = Open(session: caller, depth: 1, grantKey: key, source: source, credentials: pipe.Credentials,
                store: LaunchRequestStore.Open(empty, TimeProvider.System));
            var replayed = await GrantedLaunch(again, body);
            Assert.Equal((LaunchOutcome.Started, first.Result.Session), (replayed.Result.Outcome, replayed.Result.Session));
            Assert.Equal(1, launcher.Launches);
            var (rows, _) = GateAuditProjection.Load(folder);
            Assert.Single(rows, row => row.Action == "session.launch" && row.Gate?.Phase == "intent");
            Assert.Equal(first.Result.Session, Assert.Single(rows, row => row.Action == "session.launch" && row.Gate?.Phase == "terminal").Target);
            Assert.True(launcher.ReconciledWorker);
        }
        finally { Directory.Delete(empty, true); }
    }

    // #10373 review: recovery after a restart (recoverOnly) only reads an audited start back, so a launch left with only its intent row is
    // never reconciled there: reconciling can spawn a suspended headless resume's keeper without the pipe's live checks. The same request
    // through the live path is reconciled.
    [Fact]
    public async Task Recovery_never_reconciles_a_launch_left_without_its_terminal_row()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var caller = Guid.NewGuid().ToString();
        var pipe = Open(session: caller, depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.SkipTerminal = true;
        LaunchRequest? audited = null;
        var evidence = launcher.BeforeTerminal!;
        launcher.BeforeTerminal = (launch, peer, session) => { audited = launch; evidence(launch, peer, session); };
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        var first = await GrantedLaunch(pipe, body);
        launcher.Reconciled = first.Result;
        var principal = pipe.Credentials.PrincipalOf(pipe.Credentials.Of(pipe.Channel)!);
        var launch = audited!;
        var service = new SessionService(source, new("machine", "Test", "windows", "0.1.0"), launcher: launcher);

        var recovered = await service.RecoverAgentLaunchAsync(launch, principal, new AgentAuditLog(folder) { DeviceKey = key }, GateLaunchAudit.Ungranted);
        Assert.NotEqual(LaunchOutcome.Started, recovered.Outcome);
        Assert.Null(launcher.ReconciledWorker);
        Assert.Equal(1, launcher.Launches);

        var live = await GateLaunchAudit.LaunchAsync(launcher, launch, principal, new AgentAuditLog(folder) { DeviceKey = key },
            new("local", "agent", principal, null, GateLaunchAudit.Ungranted));
        Assert.Equal(LaunchOutcome.Started, live.Outcome);
        Assert.True(launcher.ReconciledWorker);
    }

    // #8257 review: a remembered unstarted answer (Unconfirmed while the keeper loads) is read again from the launch row on a retry, and the
    // terminal row names the process only when this request's own record bound it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remembered_unconfirmed_headless_resume_is_reconciled_and_its_process_named_only_when_bound(bool bound)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var caller = Guid.NewGuid().ToString();
        var pipe = Open(session: caller, depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.SkipTerminal = true;
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        var first = await GrantedLaunch(pipe, body);
        launcher.Remembered = new(LaunchOutcome.Unconfirmed, "the keeper is still loading");
        launcher.Reconciled = first.Result;
        launcher.Bound = bound;
        var empty = Directory.CreateTempSubdirectory("ab-pipe-launch-store-").FullName;
        try
        {
            var again = Open(session: caller, depth: 1, grantKey: key, source: source, credentials: pipe.Credentials,
                store: LaunchRequestStore.Open(empty, TimeProvider.System));
            var replayed = await GrantedLaunch(again, body);
            Assert.Equal((LaunchOutcome.Started, first.Result.Session), (replayed.Result.Outcome, replayed.Result.Session));
            Assert.Equal(1, launcher.Launches);
            var (rows, _) = GateAuditProjection.Load(folder);
            var terminal = Assert.Single(rows, row => row.Action == "session.launch" && row.Gate?.Phase == "terminal");
            Assert.Equal(bound, terminal.Gate!.LaunchProcess is not null);
        }
        finally { Directory.Delete(empty, true); }
    }

    // #9431: a launch that started, whose record the host stopped before settling (failed "restarted" on reopen), is matched to its
    // audited start by a repeat after the restart and settled launched, not told unconfirmed. Without that audit it stays unknown.
    // Nothing is launched again either way. #9821: one whose record cannot be written then is still told the start it proved.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_repeat_after_a_restart_settles_a_restarted_record_only_from_its_audited_start(bool audited, bool unwritable)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var caller = Guid.NewGuid().ToString();
        var pipe = Open(session: caller, depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 9431", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await GrantedLaunch(pipe, body)).Result.Outcome);
        // The host stops after the session's terminal row is written but before its record says launched.
        var file = Path.Combine(folder, LaunchRequestStore.FileName);
        var launching = File.ReadAllBytes(file);
        launcher.RegisterPending!();
        File.WriteAllBytes(file, launching);
        if (!audited) { Directory.Delete(Path.Combine(folder, AgentAuditLog.FolderName), true); }
        var (restarted, _) = LaunchRequestStore.Open(folder, TimeProvider.System);
        var key9431 = Assert.Single(restarted!.All()).Id;
        Assert.Equal((LaunchRequestState.Failed, "restarted"), (restarted!.Get(key9431)!.State, restarted.Get(key9431)!.Code));
        var again = Open(session: caller, depth: 1, grantKey: key, source: source, credentials: pipe.Credentials, store: (restarted, null));
        // A directory at the record's path fails the store's replace on every OS (a read-only file does not on Linux).
        if (unwritable) { File.Delete(file); Directory.CreateDirectory(file); }
        FleetLaunchReceipt repeat;
        try { repeat = await GrantedLaunch(again, body); }
        finally { if (unwritable) { Directory.Delete(file); } }
        Assert.Equal(audited ? (LaunchOutcome.Started, launcher.RegisteredSession) : (LaunchOutcome.Unconfirmed, (string?)null),
            (repeat.Result.Outcome, repeat.Result.Session));
        Assert.Equal(audited && !unwritable ? (LaunchRequestState.Launched, launcher.RegisteredSession) : (LaunchRequestState.Failed, (string?)null),
            (restarted.Get(key9431)!.State, restarted.Get(key9431)!.Session));
        Assert.Equal(1, launcher.Launches);
    }

    // Owner (Dec 14, superseding #7524's refusal): an ungranted launch whose audit cannot be read or written is never refused for it. It starts
    // through the same audited launcher call and reports started with the audit-pending note.
    [Fact]
    public async Task A_launch_with_no_grant_and_an_unusable_audit_still_starts_with_the_audit_pending_note()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        Directory.CreateDirectory(Path.Combine(folder, AgentAuditLog.FolderName));
        File.WriteAllText(Path.Combine(folder, AgentAuditLog.FolderName, $"launches-{DateTime.UtcNow:yyyy-MM-dd}.jsonl"), "{ damaged");
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty,
            "SG Builder 7524", "App", "claude", Permissions: "ask"), ProtocolJson.Options));
        Assert.Equal((true, FleetGrantLaunch.AuditPending, LaunchOutcome.Started), (receipt.Registered, receipt.Reason, receipt.Result.Outcome));
        Assert.Equal(1, launcher.Launches);
    }

    // Phase 1 has no live quota, including while a worker's process is still live or cannot be observed.
    [Theory]
    [InlineData(GrantProcessStatus.Exited, false)]
    [InlineData(GrantProcessStatus.Live, true)]
    [InlineData(GrantProcessStatus.Live, false)]
    [InlineData(GrantProcessStatus.Unknown, false)]
    public async Task An_ungranted_worker_does_not_spend_a_live_slot_regardless_of_process_observation(GrantProcessStatus status, bool reused)
    {
        var config = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"liveAgentLaunched\":6", "\"liveAgentLaunched\":1"));
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        DateTimeOffset started = default;
        inspect = pid => new(status, status == GrantProcessStatus.Live ? new(pid, reused ? started.AddSeconds(-5) : started) : null);
        var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
        RegistrationEvidence(pipe, source);
        JsonElement Ungranted(Guid id) => JsonSerializer.SerializeToElement(new FleetLaunchInput(1, id, Guid.Empty,
            "SG Builder 6392", "App", "claude", Permissions: "ask"), ProtocolJson.Options);
        Assert.True((await GrantedLaunch(pipe, Ungranted(Guid.Parse(request)))).Registered);
        started = source.Binding(Assert.Single(launcher.Statuses, s => s.Request == request).Session!)!.StartedAt!.Value;
        var second = await GrantedLaunch(pipe, Ungranted(Guid.NewGuid()));
        Assert.Equal((true, 2), (second.Registered, launcher.Launches));
    }

    [Fact]
    public async Task Production_grant_only_wiring_keeps_ordinary_refusal_and_uses_the_existing_grant_pipe()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, grantOnly: true);
        Assert.Contains("for the person", await Refusal(pipe, LaunchProtocol.Launch, Body()));
        Assert.Equal(0, launcher.Launches);
        var result = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(1, launcher.Launches);
        Assert.False(result.Registered);
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Result.Outcome);
    }

    JsonElement Ungranted(string permissions = "ask") => JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request),
        Guid.Empty, "SG Builder 271", "App", "claude", Permissions: permissions, Prompt: "hello"), ProtocolJson.Options);

    [Theory]
    [InlineData(AgentProtocol.ScopeRead, false, "123", null)]
    [InlineData(AgentProtocol.ScopeReadReply, false, "123", null)]
    [InlineData(AgentProtocol.ScopeReadReplyLaunch, false, "123", null)]
    [InlineData(AgentProtocol.ScopeRead, true, "123", "kill-switch")]
    [InlineData(AgentProtocol.ScopeReadReply, true, "123", "kill-switch")]
    [InlineData(AgentProtocol.ScopeRead, false, null, "account")]
    [InlineData(AgentProtocol.ScopeReadReply, false, null, "account")]
    public async Task Mcp_launch_uses_the_grantless_native_path_and_keeps_the_callers_identity_and_kill_switch(
        string scope, bool disabled, string? signedInAccount, string? refusal)
    {
        account = signedInAccount;
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var parent = Guid.NewGuid().ToString("D");
        var pipe = Open(session: parent, scope: scope, depth: 1, grantKey: key, source: source, grantOnly: true);
        RegistrationEvidence(pipe, source);
        if (disabled)
        {
            var config = Path.Combine(folder, HostSettings.FileName);
            var settings = JsonNode.Parse(File.ReadAllText(config))!;
            settings["launch"]!["enabled"] = false;
            File.WriteAllText(config, settings.ToJsonString());
        }
        var calls = new List<(string Op, JsonElement Data)>();
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), (_, op, data) =>
        {
            if (op == Ops.Hello)
            {
                return Task.FromResult<object?>(new HelloResult(1, new("machine", "Test", "windows", "0.1.0"), ["sessions.read"]));
            }
            if (op == AgentProtocol.Hello)
            {
                return Task.FromResult<object?>(new { principal = pipe.Credentials.PrincipalOn(pipe.Channel),
                    scope = pipe.Credentials.Of(pipe.Channel)!.Scope });
            }
            if (op != "inbox.register") { calls.Add((op, data.Clone())); }
            return pipe.Handle(pipe.Channel, op, data);
        });
        await using var connection = await McpHost.OpenAsync(server.Endpoint, "fixture-credential");
        var call = new { jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "launch_agent_session", arguments = new { request, name = "MCP worker", agent = "claude",
                workspace = "App", permissions = "Ask permission", prompt = "hello" } } };
        var lines = new List<string>
        {
            """{"jsonrpc":"2.0","id":0,"method":"tools/list"}""",
            JsonSerializer.Serialize(call),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "read_launch_result", arguments = new { request } } }),
        };
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        using var output = new MemoryStream();
        await new McpServer(() => Task.FromResult<IMcpConnection?>(connection)).RunAsync(input, output);
        var replies = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToArray();
        var names = replies[0]["result"]!["tools"]!.AsArray().Select(tool => (string)tool!["name"]!).ToArray();
        Assert.Contains("launch_agent_session", names);
        Assert.Contains("read_launch_result", names);
        foreach (var name in new[] { "end_agent_session", "resume_agent_session", "wait_for_launch" })
        { Assert.Contains(name, names); }
        // Exposure only: the end policy for lower scopes is FleetStopTests.A_lower_scope_caller_cannot_end_another_session_by_record.
        var result = replies[1]["result"]!;
        Assert.Null(result["isError"]);
        var answer = result["structuredContent"]!;
        Assert.Equal(refusal is null ? "started" : "refused", (string?)answer["outcome"]);
        Assert.Equal(refusal, (string?)answer["reason"]);
        Assert.Equal(refusal is null, (bool?)answer["registered"]);
        Assert.True(JsonNode.DeepEquals(answer, replies[2]["result"]!["structuredContent"]));
        Assert.Equal(new[] { LaunchProtocol.Launch }, calls.Select(c => c.Op));
        var sent = calls[0];
        Assert.Equal(LaunchProtocol.Launch, sent.Op);
        Assert.Equal(Guid.Empty.ToString("D"), sent.Data.GetProperty("grant").GetString());
        Assert.Equal(refusal is null ? 1 : 0, launcher.Launches);
        Assert.DoesNotContain("home-assistant", launcher.Peers);
        if (refusal is null) { Assert.Equal($"agent:machine/{parent}", Assert.Single(launcher.Peers)); }
    }

    [Theory]
    [InlineData("\"launchesPerOriginPerHour\":3", "\"launchesPerOriginPerHour\":1")]
    [InlineData("\"launchesPerMachinePerHour\":10", "\"launchesPerMachinePerHour\":1")]
    [InlineData("\"liveAgentLaunched\":6", "\"liveAgentLaunched\":1")]
    [InlineData("\"workspaces\":[\"App\"]", "\"workspaces\":[\"other\"]")]
    public async Task Phase1_ungranted_launches_are_unmetered_but_request_ids_still_deduplicate(string from, string to)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace(from, to));
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        var first = Ungranted();
        var second = JsonSerializer.SerializeToElement(first.Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Request = Guid.NewGuid() }, ProtocolJson.Options);
        Assert.True((await GrantedLaunch(pipe, first)).Registered);
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        Assert.True((await GrantedLaunch(pipe, second)).Registered);
        Assert.True((await GrantedLaunch(pipe, first)).Registered);
        var changed = JsonSerializer.SerializeToElement(first.Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Prompt = "different" }, ProtocolJson.Options);
        Assert.Equal(LaunchOutcome.Refused, (await GrantedLaunch(pipe, changed)).Result.Outcome);
        Assert.Equal(2, launcher.Launches);
        Assert.False(pipe.Credentials.LaunchGate.SessionEnded(launcher.RegisteredSession));
    }

    [Theory]
    [InlineData("ask", false, true)]
    [InlineData("allowAll", false, true)]
    [InlineData("ask", true, true)]
    [InlineData("allowAll", true, true)]
    [InlineData("ask", false, false)]
    [InlineData("ask", true, false)]
    [InlineData("ask", false, true, false)]
    [InlineData("ask", true, true, false)]
    [InlineData("ask", false, true, true)]
    [InlineData("ask", true, true, true)]
    public async Task Phase1_fleet_callers_confirm_registration_with_their_own_principal_and_effective_permissions(string permissions, bool remote, bool late, bool? disableDuringWatch = null)
    {
        using var key = P256KeyPair.Generate();
        launcher.Ledger = new LaunchStatusLedger(null, _ => { });
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"permissions\":\"ask\"", "\"permissions\":\"ask\",\"allowAllLaunch\":true"));
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = late;
        var source = new FleetPublisherTests.Source();
        var sender = remote ? OpenSender(key, source: source) : ((FleetRemoteLaunchSender Sender, Link Link, Pipe Pipe, GrantDocument Grant, AgentCredential Caller)?)null;
        var pipe = Open(session: Guid.NewGuid().ToString(), grantKey: key, grantOnly: true,
            credentials: sender?.Pipe.Credentials, remoteLaunch: sender?.Sender, scope: AgentProtocol.ScopeReadReply, depth: 1, source: source);
        RegistrationEvidence(sender?.Pipe ?? pipe, source);
        var caller = pipe.Credentials.Of(pipe.Channel)!;
        Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Subject(pipe.Credentials, "123", new('a', 32), caller));
        var input = Ungranted(permissions).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Target = remote ? new('a', 32) : null };
        var result = await FleetLaunchCommandsTests.Run(["fleet", "launch", "--json", "-", "--wait"], async (op, data) =>
            {
                if (op is Ops.Hello or AgentProtocol.Hello) { return JsonSerializer.SerializeToElement(new { }); }
                void Disable() => File.WriteAllText(path, File.ReadAllText(path).Replace("\"launch\":{\"enabled\":true}", "\"launch\":{\"enabled\":false}"));
                if (op == FleetLaunchCommands.WatchOp && disableDuringWatch == false) { Disable(); }
                var response = pipe.Handle(pipe.Channel, op, JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                if (op is LaunchWatch.Op or FleetLaunchCommands.WatchOp)
                { Assert.False(response.IsCompleted); if (disableDuringWatch == true) { Disable(); } launcher.RegisterPending!(); }
                return JsonSerializer.SerializeToElement(await response, ProtocolJson.Options);
            }, input: JsonSerializer.Serialize(input, ProtocolJson.Options));
        string? Text(string name) => result.Json.GetProperty(name).GetString();
        Assert.Equal((0, "started", true, false, permissions, launcher.RegisteredSession, 1), (result.Exit, Text("outcome"), result.Json.GetProperty("registered").GetBoolean(),
            result.Json.GetProperty("uncertain").GetBoolean(), Text("permissions"), Text("sessionId"), launcher.Launches));
        Assert.Equal(remote ? AgentProtocol.Principal(sender!.Value.Link.Self, caller.Session) : pipe.Credentials.PrincipalOf(caller), Assert.Single(launcher.Peers));
        if (remote && disableDuringWatch is null)
        {
            var unknown = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input with
                { Request = Guid.NewGuid(), WatchUntil = DateTimeOffset.UtcNow }, ProtocolJson.Options));
            Assert.Equal((LaunchOutcome.Refused, "scope", 1), (unknown.Result.Outcome, unknown.Reason, launcher.Launches));
        }
    }

    // A grantless watch is bound to the launched payload: a changed one (allowAll launched, ask watched) is not that request.
    [Fact]
    public async Task Phase1_a_grantless_watch_confirms_only_the_payload_its_request_id_launched()
    {
        using var key = P256KeyPair.Generate();
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"permissions\":\"ask\"", "\"permissions\":\"ask\",\"allowAllLaunch\":true"));
        var source = new FleetPublisherTests.Source();
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        var launched = Ungranted("allowAll").Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        Assert.True((await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(launched, ProtocolJson.Options))).Registered);
        async Task<FleetLaunchReceipt> Watch(FleetLaunchInput input) => Assert.IsType<FleetLaunchReceipt>(await pipe.Handle(pipe.Channel,
            FleetLaunchCommands.WatchOp, JsonSerializer.SerializeToElement(input with { WatchUntil = DateTimeOffset.UtcNow.AddMinutes(1) }, ProtocolJson.Options)));
        var changed = await Watch(launched with { Permissions = "ask" });
        Assert.Equal((LaunchOutcome.Refused, "duplicate-id", false), (changed.Result.Outcome, changed.Reason, changed.Registered));
        var same = await Watch(launched);
        Assert.Equal((true, "allowAll", 1), (same.Registered, same.Permissions, launcher.Launches));
    }

    // The launch's own recorded refusal, seen by the CLI's grantless watch, is terminal (refused, exit 5), never pending.
    [Fact]
    public async Task Phase1_a_recorded_refusal_seen_by_a_grantless_watch_is_terminal_in_the_CLI()
    {
        using var key = P256KeyPair.Generate();
        launcher.Ledger = new LaunchStatusLedger(null, _ => { });
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var source = new FleetPublisherTests.Source();
        var pipe = Open(session: Guid.NewGuid().ToString(), grantKey: key, grantOnly: true, scope: AgentProtocol.ScopeReadReply, depth: 1, source: source);
        RegistrationEvidence(pipe, source);
        var id = AgentPipeLaunch.Key(pipe.Credentials.PrincipalOf(pipe.Credentials.Of(pipe.Channel)!), request);
        var result = await FleetLaunchCommandsTests.Run(["fleet", "launch", "--json", "-", "--wait"], async (op, data) =>
            {
                if (op is Ops.Hello or AgentProtocol.Hello) { return JsonSerializer.SerializeToElement(new { }); }
                if (op == FleetLaunchCommands.WatchOp)
                {
                    Assert.True(pipe.Launch.Requests!.Refuse(id, "refused"));
                    var path = Path.Combine(folder, HostSettings.FileName);
                    File.WriteAllText(path, File.ReadAllText(path).Replace("\"launch\":{\"enabled\":true}", "\"launch\":{\"enabled\":false}"));
                }
                return JsonSerializer.SerializeToElement(await pipe.Handle(pipe.Channel, op, JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options);
            }, input: Ungranted().GetRawText());
        Assert.Equal((5, "refused", false, "policy"), (result.Exit, result.Json.GetProperty("outcome").GetString(),
            result.Json.GetProperty("uncertain").GetBoolean(), result.Json.GetProperty("reason").GetString()));
    }

    // #7799: a watch says starting only while this host still follows the launch, so a caller follows that id instead of launching again;
    // a record nothing here is following stays unconfirmed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Phase1_a_watch_says_starting_only_while_this_host_still_follows_the_launch(bool following)
    {
        using var key = P256KeyPair.Generate();
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        launcher.LateRegistration = true;
        var source = new FleetPublisherTests.Source();
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        var launched = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        if (following) { Assert.Equal(LaunchOutcome.Unconfirmed, (await GrantedLaunch(pipe, Ungranted())).Result.Outcome); }
        else { pipe.Launch.Requests!.Enqueue(AgentPipeLaunch.Key(pipe.Credentials.PrincipalOf(pipe.Credentials.Of(pipe.Channel)!), request), FleetGrantLaunch.Bind(launched)); }
        var watched = Assert.IsType<FleetLaunchReceipt>(await pipe.Handle(pipe.Channel, FleetLaunchCommands.WatchOp,
            JsonSerializer.SerializeToElement(launched with { WatchUntil = DateTimeOffset.UtcNow }, ProtocolJson.Options)));
        Assert.Equal((LaunchOutcome.Unconfirmed, following ? "starting" : "unconfirmed", following ? 1 : 0),
            (watched.Result.Outcome, watched.Reason, launcher.Launches));
    }

    // #9067 (owner u74): with restrictions off the machine's Agency profile list is not enforced on an ungranted launch, at admission or dispatch.
    [Theory]
    [InlineData("other", false, true)]
    [InlineData("allowed", false, true)]
    [InlineData("allowed", true, true)]
    public async Task Phase1_ungranted_Agency_profiles_are_not_held_to_the_profile_list(string profile, bool atDispatch, bool allowed)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"agents\":[\"claude\"]", "\"agents\":[\"agency\"],\"profiles\":[\"allowed\"]"));
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        if (atDispatch) { launcher.BeforeDispatch = () => File.WriteAllText(path, File.ReadAllText(path).Replace("\"profiles\":[\"allowed\"]", "\"profiles\":[]")); }
        var input = Ungranted().Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Agent = "agency", LaunchProfile = profile };
        var receipt = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.Equal((allowed ? LaunchOutcome.Started : LaunchOutcome.Refused, allowed ? null : "scope", allowed ? 1 : 0), (receipt.Result.Outcome, receipt.Reason, launcher.Launches));
        if (allowed)
        {
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"profiles\":[\"allowed\"]", "\"profiles\":[]"));
            Assert.True((await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input with { WatchUntil = DateTimeOffset.UtcNow }, ProtocolJson.Options))).Registered);
        }
    }

    // Chief S52, Dec 12: a host had agents.enabled and agents.launch.enabled and nothing else, and every grantless fleet launch was refused "policy"
    // because the launch limits were missing. With restrictions off a missing limit is its default, and (#9067, owner u74) allowAll needs no opt-in.
    [Fact]
    public async Task Phase1_a_grantless_launch_needs_no_limits_or_inbound_block_or_allowAll_opt_in()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var path = Path.Combine(folder, HostSettings.FileName);
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text[..text.IndexOf("\"agents\"", StringComparison.Ordinal)]
            + "\"agents\":{\"enabled\":true,\"launch\":{\"enabled\":true},\"chiefRole\":\"chief\"},"
            + text[text.LastIndexOf("\"launch\":{\"workspaces\"", StringComparison.Ordinal)..]);
        var (loaded, unreadable) = HostSettings.Load(folder);
        Assert.Null(unreadable);
        Assert.Empty(loaded.SectionProblems);
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        var started = await GrantedLaunch(pipe, Ungranted());
        Assert.Equal((LaunchOutcome.Started, (string?)null, 1), (started.Result.Outcome, started.Reason, launcher.Launches));
        var allowAll = Ungranted("allowAll").Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Request = Guid.NewGuid() };
        var second = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(allowAll, ProtocolJson.Options));
        Assert.Equal((LaunchOutcome.Started, (string?)null, 2), (second.Result.Outcome, second.Reason, launcher.Launches));
    }

    // #9067: the kill switch still refuses an ungranted launch; turning the machine's allowAllLaunch off no longer does while restrictions are off.
    [Theory]
    [InlineData("kill-switch", false)]
    [InlineData("scope", false)]
    [InlineData("kill-switch", true)]
    [InlineData("scope", true)]
    public async Task Phase1_an_ungranted_launch_keeps_the_kill_switch_but_not_the_machines_allowAll_setting(string reason, bool atDispatch)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var pipe = Open(grantKey: key, grantOnly: true, source: source);
        RegistrationEvidence(pipe, source);
        var path = Path.Combine(folder, HostSettings.FileName);
        var (from, to) = reason == "kill-switch"
            ? ("\"launch\":{\"enabled\":true}", "\"launch\":{\"enabled\":false}")
            : ("\"allowAllLaunch\":true", "\"allowAllLaunch\":false");
        var flipped = false;
        void Flip() { flipped = true; var text = File.ReadAllText(path); Assert.Contains(from, text); File.WriteAllText(path, text.Replace(from, to)); }
        if (reason == "scope") { File.WriteAllText(path, File.ReadAllText(path).Replace("\"permissions\":\"ask\"", "\"permissions\":\"ask\",\"allowAllLaunch\":true")); }
        if (atDispatch) { launcher.BeforePrepare = Flip; } else { Flip(); }
        var receipt = await GrantedLaunch(pipe, Ungranted(reason == "scope" ? "allowAll" : "ask"));
        var refused = reason == "kill-switch";
        Assert.Equal((refused ? LaunchOutcome.Refused : LaunchOutcome.Started, refused ? reason : null, refused ? 0 : 1, true),
            (receipt.Result.Outcome, receipt.Reason, launcher.Launches, flipped));
        if (refused && !atDispatch) { Assert.NotEmpty(AuditRows()); }
    }

    // #9067: a settings problem that turns agent launch off still refuses, and says "settings", not "policy".
    [Fact]
    public async Task A_settings_problem_that_turns_agent_launch_off_refuses_an_ungranted_launch_as_settings()
    {
        using var key = P256KeyPair.Generate();
        var pipe = Open(grantKey: key, grantOnly: true);
        var path = Path.Combine(folder, HostSettings.FileName);
        var text = File.ReadAllText(path);
        Assert.Contains("\"launch\":{\"enabled\":true}", text);
        File.WriteAllText(path, text.Replace("\"launch\":{\"enabled\":true}", "\"launch\":true"));
        var receipt = await GrantedLaunch(pipe, Ungranted());
        Assert.Equal((LaunchOutcome.Refused, "settings", 0), (receipt.Result.Outcome, receipt.Reason, launcher.Launches));
    }

    // An ungranted launch has no counter row: its repeat is told the first refusal's code from the request's record.
    [Theory]
    [InlineData("the launch could not be recorded (auditUnwritable)", "audit-unavailable")]
    [InlineData("fleetName is held by another session", "name-gate")]
    [InlineData("the launch service refused", "policy")]
    [InlineData("diskLow", "diskLow")]
    public async Task Phase1_a_repeat_of_an_ungranted_refusal_is_told_its_first_code(string text, string code)
    {
        using var key = P256KeyPair.Generate();
        var pipe = Open(grantKey: key, grantOnly: true);
        launcher.Answer = new(LaunchOutcome.Refused, text);
        var first = await GrantedLaunch(pipe, Ungranted());
        Assert.Equal((LaunchOutcome.Refused, code), (first.Result.Outcome, first.Reason));
        launcher.Answer = null;
        var again = await GrantedLaunch(pipe, Ungranted());
        Assert.Equal((LaunchOutcome.Refused, code, 0), (again.Result.Outcome, again.Reason, launcher.Launches));
    }

    [Fact]
    public async Task An_unavailable_shared_request_store_does_not_change_the_ordinary_legacy_route()
    {
        var pipe = Open(store: (null, "not open"), grantOnly: true);
        Assert.Contains("for the person", await Refusal(pipe, LaunchProtocol.Launch, Body()));
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_wait_confirms_only_the_grant_receipt_not_a_launched_request_without_process_evidence(bool confirmed)
    {
        using var key = P256KeyPair.Generate();
        var session = Guid.NewGuid().ToString("D");
        var started = DateTimeOffset.UtcNow;
        var source = new FleetPublisherTests.Source { Binding = id => confirmed && id == session ? new(123, started) : null };
        source.Sessions.Add(FleetPublisherTests.NewSession(4) with { Id = session });
        launcher.RegisteredSession = session;
        var (pipe, grant, _) = Granted(key, grantOnly: true, source: source);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var watches = 0;
        var exit = await FleetLaunchCommands.RunAsync(["fleet", "launch", "--json", "-", "--wait"], folder, output, error,
            "fixture", async (op, data) =>
            {
                if (op is Ops.Hello or AgentProtocol.Hello) { return JsonSerializer.SerializeToElement(new { }); }
                if (op == LaunchWatch.Op) { watches++; }
                return JsonSerializer.SerializeToElement(await pipe.Handle(pipe.Channel, op,
                    JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options);
            }, new StringReader(GrantBody(grant).GetRawText()));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(confirmed ? 0 : 7, exit);
        Assert.Equal(confirmed, result.RootElement.GetProperty("registered").GetBoolean());
        Assert.Equal(!confirmed, result.RootElement.GetProperty("uncertain").GetBoolean());
        Assert.Equal(confirmed ? "started" : "pending", result.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(confirmed ? 0 : 1, watches);
        Assert.Equal("launched", pipe.Launch.Status(pipe.Credentials.Of(pipe.Channel)!, StatusBody()).State);
        Assert.Equal(1, launcher.Launches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Grant_registration_requires_its_matching_durable_terminal(bool late, bool terminalSucceeds)
    {
        using var key = P256KeyPair.Generate();
        var session = Guid.NewGuid().ToString("D");
        var started = DateTimeOffset.UtcNow;
        var discovery = new FleetPublisherTests.Source { Binding = id => id == session ? new(123, started) : null };
        discovery.Sessions.Add(FleetPublisherTests.NewSession(4) with { Id = session });
        launcher.RegisteredSession = session;
        launcher.LateRegistration = late;
        if (!terminalSucceeds)
        {
            launcher.TerminalFailure = () => new BlockedAuditFile(
                Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single());
        }
        var (pipe, grant, _) = Granted(key, grantOnly: true, source: discovery);
        var body = GrantBody(grant);
        var first = await GrantedLaunch(pipe, body);
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Result.Outcome);
        if (late) { launcher.RegisterPending!(); }
        var retry = await GrantedLaunch(pipe, body);
        Assert.Equal(terminalSucceeds ? LaunchOutcome.Started : LaunchOutcome.Unconfirmed, retry.Result.Outcome);
        Assert.Equal(terminalSucceeds, retry.Registered);
        Assert.Equal(new GrantUsage(1, 1, 1), retry.Usage);
        Assert.Equal(1, launcher.Launches);
        var (rows, complete) = GateAuditProjection.Load(folder);
        Assert.True(complete);
        Assert.Single(rows, row => row.Action == "session.launch" && row.Gate?.Phase == "intent");
        Assert.Equal(terminalSucceeds ? 1 : 0,
            rows.Count(row => row.Action == "session.launch" && row.Gate?.Phase == "terminal"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Grant_refusals_share_the_legacy_per_principal_audit_limit(bool wired)
    {
        using var key = P256KeyPair.Generate();
        var pipe = Open(grantKey: wired ? key : null, auditTime: new FrozenAuditClock());
        var malformed = JsonSerializer.SerializeToElement(new { grant = "x" });
        var missing = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.NewGuid(),
            "SG Builder 266", "App", "claude", Model: "small", Effort: "medium", Context: "default",
            Permissions: "ask", Prompt: "hello"), ProtocolJson.Options);
        for (var i = 0; i < 150; i++)
        {
            Assert.Equal(LaunchOutcome.Refused, (await GrantedLaunch(pipe, i % 2 == 0 ? malformed : missing)).Result.Outcome);
        }
        Assert.Equal(60, AuditRows().Length);
        await Refusal(pipe, LaunchProtocol.Launch, JsonSerializer.SerializeToElement(new { }));
        Assert.Equal(60, AuditRows().Length);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_grant_refusal_with_an_unavailable_launch_record_is_audited_only_once()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, launchStore: (null, "fixture"));
        Assert.Equal(LaunchOutcome.Refused, (await GrantedLaunch(pipe, GrantBody(grant))).Result.Outcome);
        Assert.Single(AuditRows());
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData("workspace", "scope")]
    [InlineData("caller", "scope")]
    [InlineData("name", "settings")]
    public async Task Grant_scope_and_excluded_sessions_are_checked_on_the_receiver(string why, string reason)
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key);
        if (why != "workspace")
        {
            var path = Path.Combine(folder, HostSettings.FileName);
            var entry = why == "caller" ? grant.Subjects[0].Session : "SG Builder 266";
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"inbound\":{", "\"inbound\":{\"exclude\":{\"sessions\":[\"" + entry + "\"]},"));
        }
        Assert.Equal(reason, (await GrantedLaunch(pipe, GrantBody(grant, why == "workspace" ? "Private" : "App"))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task Revocation_while_queued_refuses_before_start_and_a_non_grant_launch_stays_unchanged()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, store) = Granted(key);
        launcher.BeforeDispatch = () => Assert.True(store.Revoke(grant.Id, 1).Usable);
        Assert.Equal("grant-revoked", (await GrantedLaunch(pipe, GrantBody(grant))).Reason);
        Assert.Equal(0, launcher.Launches);
        Assert.Equal(LaunchOutcome.Started, (await Launch(pipe, Body(Guid.NewGuid().ToString()))).Outcome);
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Exact_grant_duplicates_replay_after_revocation_but_changed_payloads_refuse()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        var first = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Started, first.Result.Outcome);
        Assert.Equal("ask", first.Permissions);
        Assert.True(store.Revoke(grant.Id, 1).Usable);
        var duplicate = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(first.Result.Session, duplicate.Result.Session);
        Assert.Equal(first.Permissions, duplicate.Permissions);
        Assert.Equal(first.Result.Outcome, duplicate.Result.Outcome);
        Assert.Equal(1, launcher.Launches);
        Assert.Equal("duplicate-id", (await GrantedLaunch(pipe, GrantBody(grant, prompt: "different"))).Reason);
        var process = Assert.IsType<AgentBridge.Host.Core.SessionProcess>(source.ProcessOf(first.Result.Session!));
        var target = new StopTarget(first.Result.Session!, new(process.Id, Assert.IsType<DateTimeOffset>(process.StartedAt)));
        Assert.True(new GrantCounters(store).Commit(Guid.Parse(request), target, "ask").Accepted);
        source.Sessions.Clear();
        source.Binding = _ => null;
        Assert.True((await GrantedLaunch(pipe, GrantBody(grant))).Registered);
        Assert.Equal(1, launcher.Launches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Receiver_all_launch_needs_both_flags_and_never_changes_ordinary_legacy_launch(bool flag, bool enabled)
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key, grantOnly: true, allScope: true, allowAllLaunch: flag);
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"permissions\":\"ask\"",
            "\"permissions\":\"ask\",\"allowAllLaunch\":" + enabled.ToString().ToLowerInvariant()));
        Assert.Contains("for the person", await Refusal(pipe, LaunchProtocol.Launch, Body(permissions: "allowAll")));
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Permissions = "allowAll" };
        var result = await GrantedLaunch(pipe, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        Assert.Equal(flag && enabled ? 1 : 0, launcher.Launches);
        if (!flag || !enabled) { Assert.Equal("scope", result.Reason); }
    }

    [Fact]
    public async Task A_grant_with_unavailable_audit_never_starts_a_process()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key);
        File.WriteAllText(Path.Combine(folder, AgentAuditLog.FolderName, $"launches-{DateTime.UtcNow:yyyy-MM-dd}.jsonl"), "{ damaged");
        var receipt = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal((false, "audit-unavailable"), (receipt.Registered, receipt.Reason));
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task Reviewer_receiver_caps_are_retained_in_the_receipt()
    {
        using var key = P256KeyPair.Generate();
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"liveAgentLaunched\":6", "\"liveAgentLaunched\":2"));
        var (pipe, grant, _) = Granted(key, new(10, 10, 10));
        var receipt = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(new GrantCaps(3, 10, 2), receipt.Caps);
    }

    [Fact]
    public async Task Reviewer_existing_uncertain_reservations_obey_receiver_live_cap_after_restart()
    {
        using var key = P256KeyPair.Generate();
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"liveAgentLaunched\":6", "\"liveAgentLaunched\":2"));
        var (pipe, grant, store) = Granted(key, new(10, 10, 10));
        var counters = new GrantCounters(store);
        foreach (var id in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            Assert.True(counters.Reserve(grant.Id, 1, id, grant.Subjects[0], new('b', 64)).Accepted);
            Assert.True(counters.Abandon(id, false).Accepted);
        }
        var receipt = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal("grant-exhausted", receipt.Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task Reviewer_recovery_does_not_bind_a_foreign_principals_status()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        var counters = new GrantCounters(store);
        Assert.True(counters.Reserve(grant.Id, 1, input.Request, grant.Subjects[0], binding).Accepted);
        Assert.True(counters.Abandon(input.Request, false).Accepted);
        var foreign = Guid.NewGuid().ToString("D");
        source.Sessions.Add(source.Sessions[0] with { Id = foreign });
        source.Binding = id => id == foreign ? new(int.MaxValue, DateTimeOffset.UtcNow) : null;
        launcher.Statuses.Add(new(input.Request.ToString("D"), "started", foreign, "ask", false, DateTimeOffset.UtcNow)
        { Principal = "agent:machine/another-session", SourceRequest = Guid.NewGuid().ToString("D") });
        var service = new SessionService(source, new("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        var kernel = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher);
        await kernel.PrepareAsync(pipe.Credentials.Of(pipe.Channel)!, input with { Request = Guid.NewGuid() });
        var replay = counters.Lookup(grant.Id, input.Request, grant.Subjects[0], binding);
        Assert.Equal(GrantLaunchOutcome.Unconfirmed, replay.Reservation!.Outcome);
        Assert.Null(replay.Reservation.Target);
    }

    // #2771 (part b), through the real grant path: a grant-launched fleet worker is tracked by the live limit but never listed for idle end.
    [Fact]
    public async Task A_grant_launched_fleet_worker_is_never_listed_for_idle_end()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, _) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        var result = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Started, result.Result.Outcome);
        var gate = pipe.Credentials.LaunchGate;
        gate.ObserveSession(result.Result.Session!, DateTimeOffset.UtcNow.AddHours(-3), personTyped: false);
        Assert.DoesNotContain(result.Result.Session!, gate.IdleSessions());
    }

    // #2771: a grant launch under 1 GiB free on the profile's disk is refused with diskLow before anything is reserved or started.
    [Fact]
    public async Task Under_1_GiB_free_refuses_a_grant_launch_with_diskLow()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key);
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        var caller = pipe.Credentials.Of(pipe.Channel)!;
        var low = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher, new ProfileDisk(folder, _ => 1L));
        var denied = await Assert.ThrowsAsync<FleetLaunchDenied>(() => low.PrepareAsync(caller, input));
        Assert.Equal("diskLow", denied.Message);
        var roomy = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher, new ProfileDisk(folder, _ => 5L << 30));
        Assert.NotNull(await roomy.PrepareAsync(caller, input with { Request = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Reviewer_recovery_does_not_substitute_the_current_process_for_the_launched_process()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        var input = GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        var principal = pipe.Credentials.PrincipalOf(pipe.Credentials.Of(pipe.Channel)!);
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        var counters = new GrantCounters(store);
        Assert.True(counters.Reserve(grant.Id, 1, input.Request, grant.Subjects[0], binding).Accepted);
        Assert.True(counters.Abandon(input.Request, false).Accepted);
        RegistrationEvidence(pipe, source);
        var launch = new LaunchRequest { Request = AgentPipeLaunch.LaunchId(principal, request).ToString("D"),
            Agent = input.Agent, Workspace = input.Workspace, FleetName = input.Name, Permissions = input.Permissions,
            Model = input.Model, Effort = input.Effort, Context = input.Context, Prompt = input.Prompt };
        var started = await GateLaunchAudit.LaunchAsync(launcher, launch, principal, new AgentAuditLog(folder) { DeviceKey = key },
            new("local", "agent", principal, null, grant.Id.ToString("D")));
        Assert.Equal(LaunchOutcome.Started, started.Outcome);
        var launchedAt = source.ProcessOf(started.Session!)?.StartedAt ?? throw new InvalidOperationException("fixture lost the launched process");
        source.Binding = id => id == started.Session ? new(int.MaxValue - 1, launchedAt.AddSeconds(1)) : null;
        var service = new SessionService(source, new("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        var kernel = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher);
        await kernel.PrepareAsync(pipe.Credentials.Of(pipe.Channel)!, input with { Request = Guid.NewGuid() });
        var replay = counters.Lookup(grant.Id, input.Request, grant.Subjects[0], binding);
        Assert.Equal(GrantLaunchOutcome.Unconfirmed, replay.Reservation!.Outcome);
        Assert.Null(replay.Reservation.Target);
        Assert.Equal(1, replay.Usage!.Live);
    }

    [Fact]
    public async Task Recovery_preserves_the_audited_launched_generation_after_the_session_process_changes()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        var body = GrantBody(grant);
        var input = body.Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        var receipt = await GrantedLaunch(pipe, body);
        Assert.Equal(LaunchOutcome.Started, receipt.Result.Outcome);
        var counters = new GrantCounters(store);
        var launched = counters.Lookup(grant.Id, input.Request, grant.Subjects[0], binding).Reservation!.Target!;
        Assert.True(store.Transaction(state => (GrantStore.Next(state with { Counters = state.Counters! with
            { Reservations = state.Counters.Reservations.Select(r => r.Request == input.Request
                ? r with { State = GrantReservationState.Abandoned, Target = null, Permissions = null } : r).ToArray() } },
            grant.Id, "grant.update"), new(GrantStoreProblem.None)), false).Usable);
        source.Binding = id => id == launched.Session ? new(int.MaxValue - 1, launched.ProcessInstance.StartedAt.AddSeconds(1)) : null;
        var service = new SessionService(source, new("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        var kernel = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher);
        await kernel.PrepareAsync(pipe.Credentials.Of(pipe.Channel)!, input with { Request = Guid.NewGuid() });
        var replay = counters.Lookup(grant.Id, input.Request, grant.Subjects[0], binding);
        Assert.Equal(GrantLaunchOutcome.Started, replay.Reservation!.Outcome);
        Assert.Equal(launched, replay.Reservation.Target);
    }

    void RegistrationEvidence(Pipe pipe, FleetPublisherTests.Source source)
    {
        launcher.BeforeTerminal = (launch, principal, session) =>
        {
            var startedAt = DateTimeOffset.UtcNow;
            source.Sessions.Add(source.Sessions[0] with { Id = session });
            source.Binding = id => id == session ? new(int.MaxValue, startedAt) : null;
            launcher.Statuses.Add(new(launch.Request, "started", session, launch.Permissions, false, DateTimeOffset.UtcNow)
            { Principal = principal });
            launcher.Statuses.Add(new(request, "started", session, launch.Permissions, false, DateTimeOffset.UtcNow)
            { Principal = principal, SourceRequest = launch.Request });
        };
        launcher.AfterTerminal = (launch, _, session) => pipe.Launch.Registered(Guid.Parse(launch.Request), session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewer_registration_without_terminal_audit_never_replays_started(bool reconcile)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, _) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        launcher.SkipTerminal = true;
        var first = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Result.Outcome);
        Assert.DoesNotContain(GateAuditProjection.Load(folder).Rows,
            row => row.Action == "session.launch" && row.Gate?.Phase == "terminal");
        if (reconcile)
        {
            var kernel = new FleetGrantLaunch(folder, key, () => "123", new('a', 32), pipe.Credentials, launcher);
            await kernel.PrepareAsync(pipe.Credentials.Of(pipe.Channel)!, GrantBody(grant).Deserialize<FleetLaunchInput>(ProtocolJson.Options)! with { Request = Guid.NewGuid() });
        }
        var duplicate = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Unconfirmed, duplicate.Result.Outcome);
    }

    [Fact]
    public async Task Reviewer_confirmed_permission_replay_uses_registered_process_evidence()
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        var first = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Started, first.Result.Outcome);
        Assert.Equal("ask", first.Permissions);
        Assert.True(store.Revoke(grant.Id, 1).Usable);
        var duplicate = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(first.Result.Session, duplicate.Result.Session);
        Assert.Equal("ask", duplicate.Permissions);
        Assert.Equal(LaunchOutcome.Started, duplicate.Result.Outcome);
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task A_missing_persisted_policy_snapshot_refuses_dispatch_and_duplicate_replay()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, store) = Granted(key);
        launcher.BeforeDispatch = () => Assert.True(store.Transaction(state =>
            (GrantStore.Next(state with { Counters = state.Counters! with
                { Reservations = state.Counters.Reservations.Select(r => r with { Caps = null }).ToArray() } },
                grant.Id, "grant.update"), new(GrantStoreProblem.None)), false).Usable);
        Assert.Equal("policy", (await GrantedLaunch(pipe, GrantBody(grant))).Reason);
        Assert.Equal("policy", (await GrantedLaunch(pipe, GrantBody(grant))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    // #9088: an admitted grant's first Copilot account refusal keeps its cause for the CLI; a repeat is told the kept code only.
    [Fact]
    public async Task A_granted_copilot_account_refusal_keeps_its_cause_on_the_first_answer_only()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key);
        const string why = "COPILOT_GITHUB_TOKEN on Lab was rejected by GitHub (401): it is expired or revoked";
        launcher.Answer = new(LaunchOutcome.Refused, why) { Code = "copilot-account" };
        var first = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal((LaunchOutcome.Refused, "copilot-account", why), (first.Result.Outcome, first.Reason, first.Result.Reason));
        Assert.Equal(why, FleetLaunchCommands.Detail(first.Reason, first.Result.Reason));
        var repeat = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(("copilot-account", (string?)null), (repeat.Reason, repeat.Result.Reason));
    }

    [Fact]
    public async Task Policy_narrowing_after_admission_refuses_at_the_execution_slot()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, store) = Granted(key);
        Assert.True(new GrantCounters(store).Reserve(grant.Id, 1, Guid.NewGuid(), grant.Subjects[0], new('b', 64)).Accepted);
        var path = Path.Combine(folder, HostSettings.FileName);
        launcher.BeforeDispatch = () => File.WriteAllText(path,
            File.ReadAllText(path).Replace("\"launchesPerOriginPerHour\":3", "\"launchesPerOriginPerHour\":1"));
        Assert.Equal("grant-exhausted", (await GrantedLaunch(pipe, GrantBody(grant))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData(false, "ask")]
    [InlineData(false, null)]
    [InlineData(true, "ask")]
    [InlineData(true, null)]
    public async Task A_legacy_started_replay_without_caps_keeps_its_session_and_recorded_permission(bool exited, string? permissions)
    {
        using var key = P256KeyPair.Generate();
        var source = new FleetPublisherTests.Source();
        var (pipe, grant, store) = Granted(key, source: source);
        RegistrationEvidence(pipe, source);
        var first = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(LaunchOutcome.Started, first.Result.Outcome);
        Assert.True(store.Transaction(state =>
            (GrantStore.Next(state with { Counters = state.Counters! with
                { Reservations = state.Counters.Reservations.Select(r => r with
                    { Caps = null, Permissions = permissions, State = exited ? GrantReservationState.Exited : GrantReservationState.Committed,
                        FinishedAt = exited ? r.AdmittedAt : null }).ToArray() } },
                grant.Id, "grant.update"), new(GrantStoreProblem.None)), false).Usable);
        Assert.True(store.Revoke(grant.Id, 1).Usable);

        var replay = await GrantedLaunch(pipe, GrantBody(grant));

        Assert.Equal(LaunchOutcome.Started, replay.Result.Outcome);
        Assert.Equal(first.Result.Session, replay.Result.Session);
        Assert.Equal(permissions, replay.Permissions);
        Assert.Equal(permissions is not null, replay.Registered);
        Assert.Null(replay.Caps);
        Assert.Equal("policy", replay.Reason);
        Assert.Equal(exited ? 0 : 1, replay.Usage!.Live);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetLaunchCommands.RunAsync(["fleet", "launch", "--json", "-"], folder, output, error, "fixture",
            async (op, data) => op is Ops.Hello or AgentProtocol.Hello ? JsonSerializer.SerializeToElement(new { })
                : JsonSerializer.SerializeToElement(await pipe.Handle(pipe.Channel, op,
                    JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options),
            new StringReader(GrantBody(grant).GetRawText()));
        using var shown = JsonDocument.Parse(output.ToString());
        Assert.Equal(permissions is null ? 7 : 0, exit);
        Assert.Equal(permissions is null ? "unconfirmed" : "started", shown.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(permissions is not null, shown.RootElement.GetProperty("registered").GetBoolean());
        Assert.Equal(Guid.Parse(first.Result.Session!).ToString("D"), shown.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal(permissions, shown.RootElement.TryGetProperty("permissions", out var shownPermissions) ? shownPermissions.GetString() : null);
        Assert.False(shown.RootElement.TryGetProperty("remaining", out _));
        Assert.Equal(1, launcher.Launches);
        Assert.Equal("duplicate-id", (await GrantedLaunch(pipe, GrantBody(grant, prompt: "different"))).Reason);
    }

    [Theory]
    [InlineData(GrantLaunchOutcome.Unconfirmed, LaunchOutcome.Unconfirmed)]
    [InlineData(GrantLaunchOutcome.Failed, LaunchOutcome.Failed)]
    [InlineData(GrantLaunchOutcome.Refused, LaunchOutcome.Refused)]
    public async Task Missing_snapshot_replay_preserves_uncertainty_and_definitive_failure(GrantLaunchOutcome terminal, LaunchOutcome expected)
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, store) = Granted(key);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await GrantedLaunch(pipe, GrantBody(grant))).Result.Outcome);
        if (terminal != GrantLaunchOutcome.Unconfirmed)
        { Assert.True(new GrantCounters(store).Complete(Guid.Parse(request), terminal, "policy").Accepted); }
        Assert.True(store.Transaction(state =>
            (GrantStore.Next(state with { Counters = state.Counters! with
                { Reservations = state.Counters.Reservations.Select(r => r with { Caps = null }).ToArray() } },
                grant.Id, "grant.update"), new(GrantStoreProblem.None)), false).Usable);
        var replay = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal(expected, replay.Result.Outcome);
        Assert.False(replay.Registered);
        Assert.Equal(1, launcher.Launches);
    }

    // A granted start that failed completes its grant once, as start-failed, and a repeat is told the same.
    [Fact]
    public async Task A_granted_launch_that_failed_to_start_is_start_failed_and_its_repeat_too()
    {
        using var key = P256KeyPair.Generate();
        var (pipe, grant, _) = Granted(key);
        launcher.Answer = new(LaunchOutcome.Failed, "Access is denied.") { Code = "accessDenied" };
        var receipt = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal((LaunchOutcome.Failed, "start-failed"), (receipt.Result.Outcome, receipt.Reason));
        launcher.Answer = null;
        var again = await GrantedLaunch(pipe, GrantBody(grant));
        Assert.Equal((LaunchOutcome.Failed, "start-failed"), (again.Result.Outcome, again.Reason));
        Assert.Equal(0, launcher.Launches); // the repeat is told from the record, never launched
    }

    sealed class FrozenAuditClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    // A directory blocks writes on Unix too, without relying on Windows file-sharing enforcement.
    sealed class BlockedAuditFile : IDisposable
    {
        readonly string path;

        public BlockedAuditFile(string path)
        {
            this.path = path;
            File.Move(path, path + ".held");
            Directory.CreateDirectory(path);
        }

        public void Dispose()
        {
            Directory.Delete(path);
            File.Move(path + ".held", path);
        }
    }

    // G9b1: a verified remote subject prepares through the same grant gate; a local, foreign-account or malformed one never does.
    static readonly string RemoteHost = new('b', 32), RemoteSession = "6f1c2d3e-4a5b-4c6d-8e7f-0a1b2c3d4e5f";
    (FleetGrantLaunch Launch, GrantDocument Grant, GrantSubject Subject) RemoteGrant(P256KeyPair key, string? tupleHost = null)
    {
        var now = DateTimeOffset.UtcNow;
        var subject = new GrantSubject("123", tupleHost ?? RemoteHost, RemoteSession, "AQEBAQEBAQEBAQEBAQEBAQ", new(4242, now.AddMinutes(-5)));
        var scope = new GrantScope([new('a', 32)], ["App"], ["claude"], ["small"], ["default"], ["medium"], ["default"], ["ask"]);
        var store = new GrantStore(folder, key, new(folder), scope);
        var grant = new GrantDocument(1, Guid.NewGuid(), "123", new("123", new('a', 32), "AQ", now, new('a', 64)),
            new(new('a', 32), Path.GetFileName(folder)), [subject], ["launch"], scope, new(3, 3, 2), now, 1, now.AddHours(8));
        Assert.True(store.Issue(grant).Usable);
        launcher.FleetConfig ??= Running();
        return (new FleetGrantLaunch(folder, key, () => "123", new('a', 32), new AgentCredentials(folder, "machine"), launcher), grant, subject);
    }
    FleetLaunchInput RemoteInput(GrantDocument grant) => new(1, Guid.Parse(request), grant.Id, "SG Builder 266", "App", "claude",
        Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: "hello");

    [Fact]
    public async Task A_verified_remote_subject_prepares_under_its_own_grant_and_a_remote_principal()
    {
        using var key = P256KeyPair.Generate();
        var (launch, grant, subject) = RemoteGrant(key);
        var context = await launch.PrepareRemoteAsync(subject, RemoteInput(grant) with { DisplayRole = "builder" });
        Assert.Equal(subject, context.Subject);
        Assert.NotNull(context.Request);
        Assert.Equal("builder", context.Request.DisplayRole);
        Assert.Equal(new GrantCaps(3, 3, 2), context.Caps);
        launch.Admit(context);
        Assert.True(context.Admitted);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("account")]
    [InlineData("short-host")]
    [InlineData("pid")]
    public async Task A_local_foreign_account_or_malformed_remote_subject_refuses_before_any_grant_read(string bad)
    {
        using var key = P256KeyPair.Generate();
        var (launch, grant, subject) = RemoteGrant(key);
        var broken = bad switch
        {
            "local" => subject with { SourceHost = new('a', 32) },
            "account" => subject with { Account = "other" },
            "short-host" => subject with { SourceHost = "bbbb" },
            _ => subject with { ProcessInstance = new(0, subject.ProcessInstance.StartedAt) },
        };
        var denied = await Assert.ThrowsAsync<FleetLaunchDenied>(() => launch.PrepareRemoteAsync(broken, RemoteInput(grant)));
        Assert.Equal(bad == "account" ? "account" : "policy", denied.Message);
    }

    [Fact]
    public async Task A_remote_subject_the_grant_does_not_name_is_refused_by_scope()
    {
        using var key = P256KeyPair.Generate();
        var (launch, grant, subject) = RemoteGrant(key);
        var denied = await Assert.ThrowsAsync<FleetLaunchDenied>(() =>
            launch.PrepareRemoteAsync(subject with { Session = Guid.NewGuid().ToString("D") }, RemoteInput(grant)));
        Assert.Equal("scope", denied.Message);
    }

    // G9b2a: the remote subject launches through the same queue, name gate, counters and audit, with no local credential.
    [Fact]
    public async Task A_remote_subject_launches_once_through_the_shared_pipeline_and_a_retry_replays_the_receipt()
    {
        using var key = P256KeyPair.Generate();
        var (_, grant, subject) = RemoteGrant(key);
        var pipe = Open(grantKey: key, grantOnly: true);
        var first = await pipe.Launch.LaunchGrantedRemoteAsync(subject, RemoteInput(grant));
        Assert.Equal(1, launcher.Launches);
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Result.Outcome);
        Assert.Equal(grant.Id, first.Grant);
        var again = await pipe.Launch.LaunchGrantedRemoteAsync(subject, RemoteInput(grant));
        Assert.Equal(1, launcher.Launches);
        Assert.Equal(first.Request, again.Request);
    }

    // #5551 S3 row 3b: a remote launch that must prove its source at the slot is refused, nothing launched, on a launcher that cannot
    // run that proof; it never launches on the admission attestation alone.
    [Fact]
    public async Task A_remote_launch_needing_a_slot_proof_is_refused_by_a_launcher_that_cannot_run_one()
    {
        using var key = P256KeyPair.Generate();
        var (_, grant, subject) = RemoteGrant(key);
        var pipe = Open(grantKey: key, grantOnly: true);
        var asked = 0;
        pipe.Launch.RemoteSlotProof = (_, _, _) => { asked++; return Task.FromResult(new SlotProof(null)); };
        var receipt = await pipe.Launch.LaunchGrantedRemoteAsync(subject, RemoteInput(grant));
        Assert.Equal((LaunchOutcome.Refused, 0, 0), (receipt.Result.Outcome, launcher.Launches, asked));
    }

    [Theory]
    [InlineData("local", "policy")]
    [InlineData("unnamed", "scope")]
    public async Task A_bad_or_unnamed_remote_subject_is_refused_before_any_launch_side_effect(string bad, string reason)
    {
        using var key = P256KeyPair.Generate();
        var (_, grant, subject) = RemoteGrant(key);
        var pipe = Open(grantKey: key, grantOnly: true);
        var broken = bad == "local" ? subject with { SourceHost = new('a', 32) } : subject with { Session = Guid.NewGuid().ToString("D") };
        var receipt = await pipe.Launch.LaunchGrantedRemoteAsync(broken, RemoteInput(grant));
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal(reason, receipt.Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_revoked_grant_stops_a_remote_launch_at_execution_time_without_launching()
    {
        using var key = P256KeyPair.Generate();
        var (_, grant, subject) = RemoteGrant(key);
        var pipe = Open(grantKey: key, grantOnly: true);
        var store = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        Assert.True(store.Revoke(grant.Id, grant.Generation).Usable);
        var receipt = await pipe.Launch.LaunchGrantedRemoteAsync(subject, RemoteInput(grant));
        Assert.Equal("grant-revoked", receipt.Reason);
        Assert.Equal(0, launcher.Launches);
    }

    // G9b2b: Untrusted -> per-peer RateCap -> Verify -> replay -> grant lookup/subject match -> the shared pipeline.
    sealed record Remote(FleetRemoteLaunch Receiver, LiteChannel Channel, GrantDocument Grant, GrantSubject Subject, ECDsa Sign,
        Func<FleetRemoteLaunch> Restart)
    {
        public JsonElement Data(FleetLaunchInput? input = null, FleetActionBody? body = null, string? subject = null, string? prompt = null, string? audience = null,
            GrantSubject? stated = null)
        {
            var launch = input ?? new FleetLaunchInput(1, Guid.Parse(Request), Grant.Id, "SG Builder 266", "App", "claude",
                Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: "hello");
            var signedFor = launch with { Prompt = prompt ?? launch.Prompt };
            var sent = body ?? new FleetActionBody("123", Channel.PeerId, subject ?? FleetActionEnvelope.SubjectDigest(Subject.Account,
                Subject.SourceHost, Subject.Session, Subject.Credential, Subject.ProcessInstance.Pid, Subject.ProcessInstance.StartedAt.UtcTicks),
                audience ?? Channel.Self, "fleet.launch", launch.Grant.ToString("D"), Grant.Generation, launch.Request, FleetActionEnvelope.NewNonce(),
                DateTimeOffset.UtcNow.AddSeconds(60), FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(signedFor, ProtocolJson.Options)));
            var q = Sign.ExportParameters(false).Q;
            var envelope = FleetActionEnvelope.Seal(sent, new EcdsaEnvelopeSigner(Sign));
            var point = AgentBridge.Roster.Codec.Base64Url([4, .. q.X!, .. q.Y!]);
            return JsonSerializer.SerializeToElement(stated is null ? new { envelope, launch, signPoint = point }
                : (object)new { envelope, launch, signPoint = point, subject = FleetGrantLaunch.StatedSubject.Of(stated) }, ProtocolJson.Options);
        }
        public string Request = "";
    }

    sealed class Mode(bool on) : ILiteMode
    { public bool On { get; set; } = on; public long KillEpoch => 0; public void TurnOff(string why) { On = false; } public void RaiseEpoch(long epoch) { } }

    Remote OpenRemote(P256KeyPair key, bool trusted = true, string audience = "", bool warm = true, bool? on = null, Func<string?>? account = null,
        FleetPublisherTests.Source? source = null, Action<string>? log = null)
    {
        var statik = RandomNumberGenerator.GetBytes(32);
        var peer = Wire.DeviceId(statik);
        var (_, grant, subject) = RemoteGrant(key, peer);
        var pipe = Open(grantKey: key, grantOnly: true, currentAccount: account, source: source);
        pipe.Launch.Log = log;
        if (source is not null) { RegistrationEvidence(pipe, source); }
        var store = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        var channel = new LiteChannel(peer, "host", statik, audience == "" ? new('a', 32) : audience, "123", trusted);
        var mode = new Mode(on ?? true);
        return new(new FleetRemoteLaunch(pipe.Launch, store, mode, startedAt: warm ? DateTimeOffset.UtcNow.AddMinutes(-10) : null) { Log = log }, channel, grant,
            subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), () => new FleetRemoteLaunch(pipe.Launch, store, mode)) { Request = request };
    }

    [Fact]
    public async Task A_trusted_signed_launch_for_a_named_subject_starts_once_and_its_nonce_cannot_be_replayed()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var data = r.Data();
        var first = await r.Receiver.ReceiveAsync(r.Channel, data);
        Assert.Equal(1, launcher.Launches);
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Result.Outcome);
        var replayed = await r.Receiver.ReceiveAsync(r.Channel, data);
        Assert.Equal((LaunchOutcome.Refused, "policy"), (replayed.Result.Outcome, replayed.Reason));
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Phase1_a_signed_ungranted_remote_launch_starts_under_the_senders_session_and_an_unsigned_subject_is_scope()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key, source: new FleetPublisherTests.Source());
        var input = new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty, "SG Builder 271", "App", "claude", Permissions: "ask", Prompt: "hello");
        foreach (var bad in new GrantSubject?[] { null, r.Subject with { Session = Guid.NewGuid().ToString("D") } })
        {
            var refused = await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: bad));
            Assert.Equal((LaunchOutcome.Refused, "scope", 0), (refused.Result.Outcome, refused.Reason, launcher.Launches));
        }
        launcher.RegisteredSession = Guid.NewGuid().ToString("D");
        var started = await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject));
        Assert.Equal((LaunchOutcome.Started, true, Guid.Empty, (string?)null), (started.Result.Outcome, started.Registered, started.Grant, started.Reason));
        Assert.Equal(AgentProtocol.Principal(r.Subject.SourceHost, r.Subject.Session), Assert.Single(launcher.Peers));
    }

    // One VM (Dec 14): a remote launch refused as "policy" left no line on the target. The target now logs the request, the peer and the cause.
    [Theory]
    [InlineData("App", true, "the stated subject is not of this host's account")]
    public async Task A_remote_launch_refused_as_policy_is_logged_on_the_target_with_its_request_and_cause(string workspace, bool otherAccount, string cause)
    {
        using var key = P256KeyPair.Generate();
        var lines = new List<string>();
        var r = OpenRemote(key, source: new FleetPublisherTests.Source(), account: otherAccount ? () => "another-account" : null, log: lines.Add);
        var input = new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty, "SG Builder 271", workspace, "claude", Permissions: "ask", Prompt: "hello");
        var refused = await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject));
        Assert.Equal((LaunchOutcome.Refused, "account", 0), (refused.Result.Outcome, refused.Reason, launcher.Launches));
        Assert.Contains($"fleet launch refused: request={request} principal={AgentProtocol.Principal(r.Subject.SourceHost, r.Subject.Session)} reason=account cause={cause}", lines);
        Assert.Contains(lines, l => l.StartsWith($"fleet remote launch received: request={request} peer={r.Channel.PeerId[..8]} outcome=refused reason=account ms=", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("hello", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failing_host_log_leaves_a_remote_refusal_and_its_receipt_unchanged()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key, source: new FleetPublisherTests.Source(), account: () => "another-account", log: _ => throw new IOException("console gone"));
        var input = new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty, "SG Builder 271", "App", "claude", Permissions: "ask", Prompt: "hello");
        var refused = await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject));
        Assert.Equal((LaunchOutcome.Refused, "account", 0), (refused.Result.Outcome, refused.Reason, launcher.Launches));
    }

    [Fact]
    public void A_logged_principal_is_one_line_even_with_unicode_line_separators()
    {
        Assert.Equal("agent:h/a b c d", AgentPipeLaunch.Clean("agent:h/a\u2028b\u2029c\nd"));
        Assert.Equal(200, AgentPipeLaunch.Clean(new string('x', 300)).Length);
        var cut = AgentPipeLaunch.Clean(new string('x', 199) + "\U0001F600" + "\uD800");
        Assert.DoesNotContain(cut, char.IsSurrogate);
        Assert.Equal(new string('x', 199) + " ", cut);
    }

    [Fact]
    public async Task Requests_refused_before_their_envelope_verifies_are_logged_at_most_at_the_rate_cap_pace()
    {
        using var key = P256KeyPair.Generate();
        var lines = new List<string>();
        var r = OpenRemote(key, source: new FleetPublisherTests.Source(), log: lines.Add);
        for (var i = 0; i < RateCap.PerMinute + 3; i++) { Assert.Equal(LaunchOutcome.Refused, (await r.Receiver.ReceiveAsync(r.Channel, default)).Result.Outcome); }
        Assert.Equal(RateCap.PerMinute, lines.Count(l => l.StartsWith("fleet remote launch received: request=none ", StringComparison.Ordinal)));
        // A verified request is still logged after the unverified budget is spent.
        var input = new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty, "SG Builder 271", "Nowhere", "claude", Permissions: "ask", Prompt: "hello");
        await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject));
        Assert.Contains(lines, l => l.StartsWith($"fleet remote launch received: request={request} ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("admission")]
    [InlineData("prepare")]
    [InlineData("dispatch")]
    public async Task Phase1_a_remote_account_switch_refuses_before_launching(string stage)
    {
        using var key = P256KeyPair.Generate();
        var account = "123";
        var r = OpenRemote(key, account: () => account);
        if (stage == "admission") { account = "456"; }
        else if (stage == "prepare") { launcher.BeforePrepare = () => account = "456"; }
        else { launcher.BeforeDispatch = () => account = "456"; }
        var input = new FleetLaunchInput(1, Guid.Parse(request), Guid.Empty, "SG Builder 271", "App", "claude", Permissions: "ask", Prompt: "hello");
        var receipt = await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject));
        Assert.Equal((LaunchOutcome.Refused, "account", 0), (receipt.Result.Outcome, receipt.Reason, launcher.Launches));
    }

    // G9c2 (Quality R4zzB536 P2): the lite kill switches remote launch off, before any parse or side effect.
    [Fact]
    public async Task A_receiver_whose_lite_kill_is_off_refuses_a_valid_signed_launch_before_any_side_effect()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key, on: false);
        var receipt = await r.Receiver.ReceiveAsync(r.Channel, r.Data());
        Assert.Equal((LaunchOutcome.Refused, "kill-switch"), (receipt.Result.Outcome, receipt.Reason));
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task An_untrusted_peer_or_wrong_audience_is_refused_before_any_side_effect()
    {
        using var key = P256KeyPair.Generate();
        var untrusted = OpenRemote(key, trusted: false);
        Assert.Equal("policy", (await untrusted.Receiver.ReceiveAsync(untrusted.Channel, untrusted.Data())).Reason);
        var wrong = OpenRemote(key);
        Assert.Equal("policy", (await wrong.Receiver.ReceiveAsync(wrong.Channel, wrong.Data(audience: new string('c', 32)))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_launch_body_that_differs_from_what_was_signed_or_a_malformed_request_is_refused()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        // The signed payload hash covers a different prompt than the launch body that arrived.
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(prompt: "something else"))).Reason);
        Assert.Equal("bad-argument", (await r.Receiver.ReceiveAsync(r.Channel, JsonSerializer.SerializeToElement(new { launch = 1 }))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_subject_the_grant_does_not_name_is_scope_and_the_senders_generation_is_not_authority()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var other = FleetActionEnvelope.SubjectDigest("123", r.Channel.PeerId, Guid.NewGuid().ToString("D"), "AQEBAQEBAQEBAQEBAQEBAQ", 4242, 1);
        Assert.Equal("scope", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason);
        var stale = r.Data(body: new FleetActionBody("123", r.Channel.PeerId, FleetActionEnvelope.SubjectDigest(r.Subject.Account,
            r.Subject.SourceHost, r.Subject.Session, r.Subject.Credential, r.Subject.ProcessInstance.Pid, r.Subject.ProcessInstance.StartedAt.UtcTicks),
            r.Channel.Self, "fleet.launch", r.Grant.Id.ToString("D"), r.Grant.Generation + 1, Guid.Parse(request), FleetActionEnvelope.NewNonce(),
            DateTimeOffset.UtcNow.AddSeconds(60), FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(
                new FleetLaunchInput(1, Guid.Parse(request), r.Grant.Id, "SG Builder 266", "App", "claude", Model: "small", Effort: "medium",
                    Context: "default", Permissions: "ask", Prompt: "hello"), ProtocolJson.Options))));
        // A different claimed generation changes nothing: the receiving host's own current grant decides.
        Assert.Equal(LaunchOutcome.Unconfirmed, (await r.Receiver.ReceiveAsync(r.Channel, stale)).Result.Outcome);
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Authenticated_grantless_remote_launches_and_watches_do_not_spend_the_peer_rate_cap()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        for (var i = 0; i < 6; i++)
        { Assert.Equal("bad-argument", (await r.Receiver.ReceiveAsync(r.Channel, JsonSerializer.SerializeToElement(new { }))).Reason); }
        for (var i = 0; i < 7; i++)
        {
            var input = RemoteInput(r.Grant) with { Grant = Guid.Empty, Request = Guid.NewGuid() };
            // #7524: with no terminal proof in this rig, each grantless launch that started still says started (its audit pending).
            Assert.Equal(LaunchOutcome.Started, (await r.Receiver.ReceiveAsync(r.Channel, r.Data(input, stated: r.Subject))).Result.Outcome);
            Assert.Equal(LaunchOutcome.Started, (await r.Receiver.ReceiveAsync(r.Channel,
                r.Data(input with { WatchUntil = DateTimeOffset.UtcNow }, stated: r.Subject))).Result.Outcome);
        }
        Assert.Equal(7, launcher.Launches);
    }

    [Fact]
    public async Task Revoking_the_grant_between_prepare_and_dispatch_refuses_a_remote_launch_as_grant_revoked()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var store = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        launcher.BeforeDispatch = () => Assert.True(store.Revoke(r.Grant.Id, r.Grant.Generation).Usable);
        Assert.Equal("grant-revoked", (await r.Receiver.ReceiveAsync(r.Channel, r.Data())).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task An_envelope_already_accepted_before_a_restart_is_refused_by_the_restarted_receiver()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var data = r.Data();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await r.Receiver.ReceiveAsync(r.Channel, data)).Result.Outcome);
        Assert.Equal(1, launcher.Launches);
        // The restart loses the in-memory replay cache. The same live envelope must still not start a second launch: the warm-up
        // refuses it (it cannot tell a replay from a fresh envelope, so it says only that it is warming up), and it expires before the end.
        var restarted = r.Restart();
        var again = await restarted.ReceiveAsync(r.Channel, data);
        Assert.Equal((LaunchOutcome.Refused, "warming-up"), (again.Result.Outcome, again.Reason));
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Fleet_launch_is_never_served_on_this_machines_own_pipe()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var sessions = new SessionService(new FleetPublisherTests.Source(), new MachineInfo("machine", "Test", "windows", "0.1.0"),
            launcher: launcher) { FleetRemoteLaunch = r.Receiver };
        Assert.Null(await sessions.HandleAsync(new Chan(), FleetRemoteLaunch.Op, r.Data()));
        Assert.Equal(0, launcher.Launches);
    }

    // G9c2 (review P1): the receiver must be constructed in production. Program calls FleetRemoteLaunch.Wire once, after grantPipe, with liteMode (the kill and the fleet flags);
    // this runs that same method on a real SessionService and a real pipeline, and reads Program.cs to prove the one call and its order.
    [Fact]
    public async Task The_host_wires_one_shared_receiver_into_the_session_service_gated_by_the_lite_kill()
    {
        using var key = P256KeyPair.Generate();
        var pipe = Open(grantKey: key, grantOnly: true);
        var store = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        var mode = new Mode(false);
        var sessions = new SessionService(new FleetPublisherTests.Source(), new MachineInfo("machine", "Test", "windows", "0.1.0"), launcher: launcher);
        Assert.Null(sessions.FleetRemoteLaunch);
        var wired = FleetRemoteLaunch.Wire(sessions, pipe.Launch, store, mode);
        Assert.Same(wired, sessions.FleetRemoteLaunch);
        Assert.Same(wired, FleetRemoteLaunch.Wire(sessions, pipe.Launch, store, mode));
        Assert.Throws<ArgumentNullException>(() => FleetRemoteLaunch.Wire(sessions, pipe.Launch, store, null!));
        var channel = new LiteChannel(Wire.DeviceId(RandomNumberGenerator.GetBytes(32)), "host", RandomNumberGenerator.GetBytes(32), new string('a', 32), "123", true);
        Assert.Equal("kill-switch", (await wired.ReceiveAsync(channel, default)).Reason);
        mode.On = true;
        Assert.NotEqual("kill-switch", (await wired.ReceiveAsync(channel, default)).Reason); // past the kill gate (a fresh receiver then refuses on its own rules)
        var flags = new FleetFlags(folder, new string('a', 32));
        flags.Set(false, true, DateTimeOffset.UtcNow, new string('a', 32));
        Assert.Equal("kill-switch", (await new FleetRemoteLaunch(pipe.Launch, store, new FleetMode(mode, flags)).ReceiveAsync(channel, default)).Reason);
        Assert.Equal(0, launcher.Launches);

        var program = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AgentBridge.Host", "Program.cs"));
        var call = System.Text.RegularExpressions.Regex.Matches(program, @"FleetRemoteLaunch\.Wire\(service, grantPipe, [^;]*\bliteMode\);");
        Assert.Single(call);
        Assert.True(call[0].Index > program.IndexOf("grantPipe = new AgentPipeLaunch(", StringComparison.Ordinal), "the receiver is wired after grantPipe is built");
        Assert.Empty(System.Text.RegularExpressions.Regex.Matches(program, @"new FleetRemoteLaunch\(")); // only Wire constructs it
    }

    internal static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        return root.FullName;
    }

    [Fact]
    public async Task A_freshly_started_receiver_refuses_every_envelope_as_warming_up_until_the_replay_warm_up_has_passed()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key, warm: false);
        Assert.Equal((LaunchOutcome.Refused, "warming-up"), ((await r.Receiver.ReceiveAsync(r.Channel, r.Data())) is var x ? (x.Result.Outcome, x.Reason) : default));
        // The truthful reason never vouches for a bad envelope: a payload that does not match its signature is still policy.
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(prompt: "signed for another prompt"))).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    // #6839 (owner ruling a): the sender resends a `warming-up` refusal with a fresh envelope and the same request id until the warm-up has passed.
    [Fact]
    public async Task A_peer_warming_up_after_a_restart_is_resent_with_a_fresh_envelope_and_the_same_request_until_it_starts()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, audited: true, clock: clock);
        var input = SenderInput(s.Grant);
        var bodies = new List<(string Nonce, string Request, string Hash, string Launch)>();
        s.Link.ServeCt = (data, _) =>
        {
            Assert.True(AgentBridge.Roster.Codec.TryBase64Url(data.GetProperty("envelope").GetProperty("body").GetString()!, out var raw));
            using var body = JsonDocument.Parse(raw);
            bodies.Add((body.RootElement.GetProperty("nonce").GetString()!, body.RootElement.GetProperty("requestId").GetString()!,
                body.RootElement.GetProperty("payloadSha256").GetString()!, data.GetProperty("launch").GetRawText()));
            return Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null, bodies.Count < 3 ? new(LaunchOutcome.Refused)
                : new(LaunchOutcome.Started) { Session = Guid.NewGuid().ToString("D") }, input, bodies.Count < 3 ? "warming-up" : null), ProtocolJson.Options));
        };
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, input, CancellationToken.None), clock);
        Assert.Equal((LaunchOutcome.Started, 3), (receipt.Result.Outcome, s.Link.Calls));
        Assert.Equal(3, bodies.Select(b => b.Nonce).Distinct().Count());
        Assert.Single(bodies.Select(b => (b.Request, b.Hash, b.Launch)).Distinct());
        Assert.Equal(request, bodies[0].Request);
        Assert.DoesNotContain(AuditRows(), row => row.Contains(request)); // no refusal row for a warming-up answer that was retried
    }

    [Fact]
    public async Task A_freshly_restarted_receiver_starts_the_retried_launch_once_after_its_warm_up()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, clock: clock, startedAt: clock.GetUtcNow());
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None), clock);
        Assert.Equal(LaunchOutcome.Unconfirmed, receipt.Result.Outcome); // as A_sender_host_seals_a_launch_the_receiving_host_verifies_and_starts_once
        Assert.Equal(1, launcher.Launches);
        // Refused at 0, 60 and 120 s (the warm-up ends at 150 s); the send at 180 s is accepted.
        Assert.Equal(4, s.Link.Calls);
    }

    // Retries are scheduled from the first send (+60, +120, +180 s), so slow attempts never push the last one past the budget.
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(30)]
    public async Task Slow_attempts_to_a_freshly_restarted_receiver_still_reach_it_after_its_warm_up_and_start_once(int seconds)
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, clock: clock, startedAt: clock.GetUtcNow());
        s.Link.Sending = () => clock.Advance(TimeSpan.FromSeconds(seconds));
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None), clock);
        Assert.Equal((LaunchOutcome.Unconfirmed, 1), (receipt.Result.Outcome, launcher.Launches));
        Assert.Equal(seconds < 30 ? 4 : 3, s.Link.Calls); // the 30 s attempt at +120 s arrives at 150 s, the end of the warm-up
    }

    // The cooldown runs from each received refusal, so slow pre-send work (a 20 s first signing here) never puts two refusals in one RateCap window.
    [Fact]
    public async Task Six_concurrent_launches_with_slow_first_pre_send_work_all_start_once_after_the_warm_up()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var signs = 0;
        var s = OpenSender(key, clock: clock, startedAt: clock.GetUtcNow(), duringSign: (_, _) => { if (++signs <= 6) { clock.Advance(TimeSpan.FromSeconds(20)); } });
        var sending = Enumerable.Range(0, 6).Select(_ => s.Sender.SendAsync(s.Caller, SenderInput(s.Grant) with { Grant = Guid.Empty, Request = Guid.NewGuid() },
            CancellationToken.None)).ToArray();
        await Retrying(clock, sending);
        Assert.All(sending, x => Assert.Equal(LaunchOutcome.Unconfirmed, x.Result.Result.Outcome));
        Assert.Equal(6, launcher.Launches);
    }

    // The Chief launches several readers right after an update: the retries of four launches stay under the receiver's per-peer refusal cap.
    [Fact]
    public async Task Four_concurrent_launches_to_a_freshly_restarted_receiver_all_start_once_after_its_warm_up()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, clock: clock, startedAt: clock.GetUtcNow());
        var sending = Enumerable.Range(0, 4).Select(_ => s.Sender.SendAsync(s.Caller, SenderInput(s.Grant) with { Grant = Guid.Empty, Request = Guid.NewGuid() },
            CancellationToken.None)).ToArray();
        await Retrying(clock, sending);
        Assert.All(sending, x => Assert.Equal(LaunchOutcome.Unconfirmed, x.Result.Result.Outcome)); // the fixture's started launch, never a refusal
        Assert.Equal(4, launcher.Launches);
        // At most the sender's own schedule (a send at 0, 60, 120 and 180 s) per launch; one whose wait registered after the shared clock moved
        // can land a retry after the warm-up and need fewer. Only the upper bound keeps the peer under its refusal cap (#7071 ubuntu 1/4 flake).
        Assert.InRange(s.Link.Calls, 4, 4 * (1 + (int)(FleetRemoteLaunchSender.WarmUpRetryBudget / FleetRemoteLaunchSender.WarmUpRetryEvery)));
    }
    [Fact]
    public async Task A_peer_still_warming_up_when_the_retry_budget_runs_out_reaches_the_caller_as_warming_up_not_policy()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, clock: clock);
        var input = SenderInput(s.Grant);
        s.Link.ServeCt = (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null,
            new(LaunchOutcome.Refused), input, "warming-up"), ProtocolJson.Options));
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, input, CancellationToken.None), clock);
        Assert.Equal((LaunchOutcome.Refused, "warming-up"), (receipt.Result.Outcome, receipt.Reason));
        Assert.Equal(1 + (int)(FleetRemoteLaunchSender.WarmUpRetryBudget / FleetRemoteLaunchSender.WarmUpRetryEvery), s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("credential")]
    [InlineData("account")]
    public async Task A_kill_a_revoked_credential_or_a_new_account_between_warm_up_retries_sends_nothing_more(string change)
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var mode = new Mode(true);
        var s = OpenSender(key, mode: mode, audited: true, clock: clock);
        var input = SenderInput(s.Grant);
        s.Link.ServeCt = (_, _) =>
        {
            if (change == "kill") { mode.On = false; }
            else if (change == "credential") { s.Pipe.Credentials.Revoke(s.Caller.Session, "test"); }
            else { s.Link.Account = "456"; }
            return Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), input, "warming-up"),
                ProtocolJson.Options));
        };
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, input, CancellationToken.None), clock);
        Assert.Equal((LaunchOutcome.Refused, change == "kill" ? "kill-switch" : "policy", 1), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
        Assert.Single(AuditRows(), row => row.Contains(request));
    }

    [Fact]
    public async Task A_cancel_while_waiting_to_retry_a_warming_up_peer_sends_nothing_more()
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        using var cancel = new CancellationTokenSource();
        var s = OpenSender(key, clock: clock);
        var input = SenderInput(s.Grant);
        s.Link.ServeCt = (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null,
            new(LaunchOutcome.Refused), input, "warming-up"), ProtocolJson.Options));
        var sending = s.Sender.SendAsync(s.Caller, input, cancel.Token);
        while (Volatile.Read(ref clock.Waits) == 0 && !sending.IsCompleted) { await Task.Delay(5); }
        cancel.Cancel();
        var receipt = await sending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((LaunchOutcome.Refused, "warming-up", 1), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
    }

    [Theory]
    [InlineData(LaunchOutcome.Refused, "policy")]
    [InlineData(LaunchOutcome.Unconfirmed, null)]
    public async Task Only_warming_up_is_retried_never_another_refusal_or_an_unconfirmed_answer(LaunchOutcome outcome, string? reason)
    {
        using var key = P256KeyPair.Generate();
        var clock = new RetryClock();
        var s = OpenSender(key, clock: clock);
        var input = SenderInput(s.Grant);
        s.Link.ServeCt = (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null, new(outcome), input, reason),
            ProtocolJson.Options));
        var receipt = await Retrying(s.Sender.SendAsync(s.Caller, input, CancellationToken.None), clock);
        Assert.Equal((outcome, reason, 1, 0), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls, clock.Waits));
    }

    sealed class RetryClock() : Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow)
    {
        public int Waits;
        readonly List<DateTimeOffset> dues = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > TimeSpan.Zero && dueTime <= FleetRemoteLaunchSender.WarmUpRetryEvery && period == Timeout.InfiniteTimeSpan)
            { lock (dues) { dues.Add(GetUtcNow() + dueTime); } Interlocked.Increment(ref Waits); }
            return timer;
        }
        public DateTimeOffset[] Pending() { lock (dues) { return [.. dues.Where(d => d > GetUtcNow())]; } }
    }

    // Once every unfinished send is waiting to retry, advances the fake clock to the earliest retry, so no real time passes.
    static async Task<T> Retrying<T>(Task<T> sending, RetryClock clock) { await Retrying(clock, sending); return await sending; }
    static async Task Retrying(RetryClock clock, params Task[] sending)
    {
        var bound = System.Diagnostics.Stopwatch.StartNew();
        while (sending.Any(s => !s.IsCompleted) && bound.Elapsed < TimeSpan.FromSeconds(60))
        {
            var pending = clock.Pending();
            if (pending.Length > 0 && pending.Length >= sending.Count(s => !s.IsCompleted)) { clock.Advance(pending.Min() - clock.GetUtcNow()); }
            else { await Task.WhenAny(Task.WhenAll(sending), Task.Delay(5)); }
        }
        await Task.WhenAll(sending).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task An_envelope_whose_source_device_is_not_the_authenticated_peer_is_refused()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var forged = r.Data(body: new FleetActionBody("123", new string('d', 32), FleetActionEnvelope.SubjectDigest(r.Subject.Account,
            r.Subject.SourceHost, r.Subject.Session, r.Subject.Credential, r.Subject.ProcessInstance.Pid, r.Subject.ProcessInstance.StartedAt.UtcTicks),
            r.Channel.Self, "fleet.launch", r.Grant.Id.ToString("D"), 0, Guid.Parse(request), FleetActionEnvelope.NewNonce(),
            DateTimeOffset.UtcNow.AddSeconds(60), FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(
                new FleetLaunchInput(1, Guid.Parse(request), r.Grant.Id, "SG Builder 266", "App", "claude", Model: "small", Effort: "medium",
                    Context: "default", Permissions: "ask", Prompt: "hello"), ProtocolJson.Options))));
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, forged)).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_peer_over_its_rate_cap_is_refused_before_envelope_verification()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        for (var i = 0; i < RateCap.PerMinute; i++)
        { Assert.Equal("bad-argument", (await r.Receiver.ReceiveAsync(r.Channel, JsonSerializer.SerializeToElement(new { launch = 1 }))).Reason); }
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, r.Data())).Reason);
        Assert.Equal(0, launcher.Launches);
    }

    // G9c1: the sender host seals what the receiver verifies; offline/own-host/stale credential send nothing; no retry.
    sealed class Link(string self, IReadOnlyList<PresenceEntry> presence, Func<JsonElement, Task<JsonElement>> serve) : IFleetLaunchLink
    {
        public int Calls;
        public string Self => self;
        public string Account { get; set; } = "123";
        public IReadOnlyList<PresenceEntry> Presence => presence;
        public Func<JsonElement, CancellationToken, Task<JsonElement>>? ServeCt;
        public Action? Sending;
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        { Calls++; Sending?.Invoke(); Assert.Equal(FleetRemoteLaunch.Op, op); return ServeCt is { } s ? s(request, ct) : serve(request); }
    }

    (FleetRemoteLaunchSender Sender, Link Link, Pipe Pipe, GrantDocument Grant, AgentCredential Caller) OpenSender(P256KeyPair key,
        Func<JsonElement, Task<JsonElement>>? serve = null, bool present = true, ILiteMode? mode = null, bool audited = false,
        Action<AgentCredentials, AgentCredential>? duringSign = null, Func<JsonElement, CancellationToken, Task<JsonElement>>? serveCt = null,
        FleetPublisherTests.Source? source = null, TimeProvider? clock = null, DateTimeOffset? startedAt = null, Action<string>? log = null)
    {
        var statik = RandomNumberGenerator.GetBytes(32);
        var self = Wire.DeviceId(statik);
        var pipe = Open(session: Guid.NewGuid().ToString(), grantKey: key, grantOnly: true, source: source);
        var caller = pipe.Credentials.Of(pipe.Channel)!;
        var now = DateTimeOffset.UtcNow;
        var scope = new GrantScope([new('a', 32)], ["App"], ["claude"], ["small"], ["default"], ["medium"], ["default"], ["ask"]);
        var grant = new GrantDocument(1, Guid.NewGuid(), "123", new("123", new('a', 32), "AQ", now, new('a', 64)),
            new(new('a', 32), Path.GetFileName(folder)), [new("123", self, caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc))],
            ["launch"], scope, new(3, 3, 2), now, 1, now.AddHours(8));
        Assert.True(new GrantStore(folder, key, new(folder), scope).Issue(grant).Usable);
        var receiverStore = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        var receiver = new FleetRemoteLaunch(pipe.Launch, receiverStore, new Mode(true), clock, startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-10));
        var channel = new LiteChannel(self, "host", statik, new('a', 32), "123", true);
        var sign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = sign.ExportParameters(false).Q;
        var link = new Link(self, present ? [new(new('a', 32), "Target", "host", now)] : [], serve ?? (async data =>
            JsonSerializer.SerializeToElement(await receiver.ReceiveAsync(channel, data), ProtocolJson.Options)));
        link.ServeCt = serveCt;
        var sender = new FleetRemoteLaunchSender(link, pipe.Credentials, mode ?? new Mode(true), () => { duringSign?.Invoke(pipe.Credentials, caller); return (new EcdsaEnvelopeSigner(sign), [4, .. q.X!, .. q.Y!]); },
            clock, audited ? new AgentAuditLog(folder) { DeviceKey = key } : null, watchEvery: TimeSpan.FromMilliseconds(20)) { Log = log };
        return (sender, link, pipe, grant, caller);
    }
    FleetLaunchInput SenderInput(GrantDocument grant, string? target = null) => new(1, Guid.Parse(request), grant.Id, "SG Builder 266", "App",
        "claude", Target: target ?? new string('a', 32), Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: "hello");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remote_grantless_watch_rechecks_its_credential_and_account_after_waiting(bool changeAccount)
    {
        using var key = P256KeyPair.Generate();
        var sender = OpenSender(key);
        var input = SenderInput(sender.Grant) with { Grant = Guid.Empty, WatchUntil = DateTimeOffset.UtcNow.AddMinutes(10) };
        sender.Link.ServeCt = (_, _) =>
        {
            if (changeAccount) { sender.Link.Account = "456"; } else { sender.Pipe.Credentials.Revoke(sender.Caller.Session, "test"); }
            return Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null,
                new(LaunchOutcome.Started) { Session = Guid.NewGuid().ToString("D") }, input, null), ProtocolJson.Options));
        };
        var receipt = await sender.Sender.SendAsync(sender.Caller, input, CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "policy"), (receipt.Result.Outcome, receipt.Reason));
        Assert.Equal(1, sender.Link.Calls);
    }

    [Fact]
    public async Task A_remote_grantless_watch_cancels_the_relay_request_when_its_CLI_channel_closes()
    {
        using var key = P256KeyPair.Generate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = OpenSender(key, serveCt: async (_, ct) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled.TrySetResult(); throw; }
            return default;
        });
        var pipe = Open(grantKey: key, grantOnly: true, credentials: sender.Pipe.Credentials, remoteLaunch: sender.Sender,
            scope: AgentProtocol.ScopeReadReply, depth: 1);
        var input = SenderInput(sender.Grant) with { Grant = Guid.Empty, WatchUntil = DateTimeOffset.UtcNow.AddMinutes(10) };
        var watching = pipe.Handle(pipe.Channel, FleetLaunchCommands.WatchOp, JsonSerializer.SerializeToElement(input, ProtocolJson.Options));
        // Reaching the relay signs an envelope and may wait on file locks; a slow CI host gets a wide bound, and an early answer fails with that answer.
        await Task.WhenAny(entered.Task, watching).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(watching.IsCompleted, watching.IsCompleted ? JsonSerializer.Serialize(await watching, ProtocolJson.Options) : null);
        pipe.Channel.Gone.SetResult();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(LaunchOutcome.Unconfirmed, Assert.IsType<FleetLaunchReceipt>(await watching.WaitAsync(TimeSpan.FromSeconds(30))).Result.Outcome);
        Assert.Equal(1, sender.Link.Calls);
    }

    [Fact]
    public async Task A_sender_host_seals_a_launch_the_receiving_host_verifies_and_starts_once()
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key);
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal(1, launcher.Launches);
        Assert.Equal(LaunchOutcome.Unconfirmed, receipt.Result.Outcome);
        Assert.Equal(1, s.Link.Calls);
    }

    // Chief P0 (Dec 13): the first remote launch request waits long enough for the target's start and ready wait (a 20 s ready wait alone
    // overran the old 30 s), a watch waits for its own deadline, and every other host request keeps 30 s.
    [Fact]
    public void A_remote_launch_request_without_a_watch_waits_90_seconds_and_other_host_requests_keep_30()
    {
        Assert.Equal(TimeSpan.FromSeconds(90), RelayLiteLink.RequestTimeout(FleetRemoteLaunch.Op, null));
        Assert.Equal(Timeout.InfiniteTimeSpan, RelayLiteLink.RequestTimeout(FleetRemoteLaunch.Op, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.Equal(TimeSpan.FromSeconds(30), RelayLiteLink.RequestTimeout(LiteReceiver.Op, null));
        // A caller without --wait holds a remote launch for its worst case: four attempts of roster read, relay open and request, three retry gaps.
        Assert.True(FleetRemoteLaunchSender.CallerWait >= 4 * (TimeSpan.FromSeconds(40) + FleetRemoteLaunchSender.RequestWait) + 3 * FleetRemoteLaunchSender.WarmUpRetryEvery);
    }

    // The sending host logs each remote launch attempt with fixed codes only: its outcome, reason code or failure type, never free text.
    [Theory]
    [InlineData("lost")]
    [InlineData("refused")]
    public async Task The_sending_host_logs_each_remote_launch_attempt_with_fixed_codes(string answer)
    {
        using var key = P256KeyPair.Generate();
        var lines = new List<string>();
        FleetLaunchInput? sent = null;
        var s = OpenSender(key, log: lines.Add, serveCt: (data, _) =>
        {
            sent = data.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options);
            return answer == "lost" ? throw new TimeoutException("private relay detail")
                : Task.FromResult(JsonSerializer.SerializeToElement(FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), sent, "scope"), ProtocolJson.Options));
        });
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        var line = Assert.Single(lines);
        Assert.StartsWith($"fleet remote launch: request={request} target=aaaaaaaa attempt=1 ", line);
        Assert.Contains(answer == "lost" ? "outcome=unconfirmed cause=TimeoutException" : "outcome=refused reason=scope", line);
        Assert.DoesNotContain("private", line);
        Assert.Equal(answer == "lost" ? LaunchOutcome.Unconfirmed : LaunchOutcome.Refused, receipt.Result.Outcome);
    }

    // G9c2: a granted launch that names another host's node id goes to the remote sender; nothing is started on this host.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_granted_launch_naming_another_host_is_sent_once_and_never_started_here(bool remote)
    {
        using var key = P256KeyPair.Generate();
        var statik = RandomNumberGenerator.GetBytes(32);
        var credentials = new AgentCredentials(folder, "machine");
        var sign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = sign.ExportParameters(false).Q;
        var link = new Link(Wire.DeviceId(statik), [new(new('b', 32), "Target", "host", DateTimeOffset.UtcNow)], data =>
        {
            var input = data.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
            return Task.FromResult(JsonSerializer.SerializeToElement(
                FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), input, "scope"), ProtocolJson.Options));
        });
        var sender = new FleetRemoteLaunchSender(link, credentials, new Mode(true), () => (new EcdsaEnvelopeSigner(sign), [4, .. q.X!, .. q.Y!]));
        var pipe = Open(session: Guid.NewGuid().ToString(), grantKey: key, grantOnly: true, credentials: credentials, remoteLaunch: sender);
        var body = JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.Parse(request), Guid.NewGuid(), "SG Builder 266", "App", "claude",
            Target: remote ? new string('b', 32) : null, Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: "hello"), ProtocolJson.Options);

        var receipt = await GrantedLaunch(pipe, body);

        Assert.Equal(remote ? 1 : 0, link.Calls);
        Assert.Equal(0, launcher.Launches);
        if (remote) { Assert.Equal("scope", receipt.Reason); }
    }

    // Chief P0 (Dec 14): a fleet launch, targeted or local, from a caller the grant paths do not take (not seen as an agent with a live
    // session credential) is refused with a receipt the CLI reads; it is never sent and never started here as a plain, unrecorded launch.
    [Theory]
    [InlineData(CallerKind.App, LaunchProtocol.Launch, "remote", false)]
    [InlineData(CallerKind.HostCli, LaunchProtocol.Launch, "remote", false)]
    [InlineData(CallerKind.HostCli, LaunchProtocol.Launch, "remote", true)]
    [InlineData(CallerKind.HostCli, LaunchProtocol.Launch, "auto", true)]
    [InlineData(CallerKind.HostCli, FleetLaunchCommands.WatchOp, "remote", true)]
    [InlineData(CallerKind.App, LaunchProtocol.Launch, "auto", true)]
    [InlineData(CallerKind.HostCli, LaunchProtocol.Launch, null, true)]
    [InlineData(CallerKind.App, LaunchProtocol.Launch, null, false)]
    public async Task A_fleet_launch_the_grant_paths_do_not_take_is_refused_and_starts_nothing_here(CallerKind kind, string op, string? target, bool grantless)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key);
        var pipe = Open(grantKey: key, grantOnly: true, credentials: s.Pipe.Credentials, remoteLaunch: s.Sender, caller: kind);
        var input = SenderInput(s.Grant)
            with { Grant = grantless ? Guid.Empty : s.Grant.Id, Target = target is null ? null : target == "auto" ? "auto" : new string('b', 32), WatchUntil = op == FleetLaunchCommands.WatchOp ? DateTimeOffset.UtcNow.AddMinutes(1) : null };

        var receipt = Assert.IsType<FleetLaunchReceipt>(await pipe.Handle(pipe.Channel, op, JsonSerializer.SerializeToElement(input, ProtocolJson.Options)));

        Assert.Equal((LaunchOutcome.Refused, "scope", false), (receipt.Result.Outcome, receipt.Reason, receipt.Registered));
        Assert.Equal((input.Request, input.Grant), (receipt.Request, receipt.Grant));
        Assert.Equal(0, s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_fleet_launch_body_that_does_not_parse_is_still_refused_and_starts_nothing_here()
    {
        var pipe = Open(caller: CallerKind.HostCli);
        var body = JsonSerializer.SerializeToElement(new { request, agent = "claude", workspace = "App", target = new string('b', 32) });
        Assert.Contains("fleetUnrouted", await Refusal(pipe, LaunchProtocol.Launch, body));
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("own-host")]
    [InlineData("revoked")]
    public async Task An_offline_or_own_host_target_or_stale_credential_sends_nothing(string case_)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, present: case_ != "absent");
        var target = case_ == "own-host" ? s.Link.Self : null;
        if (case_ == "revoked") { s.Pipe.Credentials.Revoke(s.Caller.Session, "test"); }
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant, target), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal(case_ == "absent" ? "target-offline" : "policy", receipt.Reason);
        Assert.Equal(0, s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_response_or_an_unreadable_one_is_unconfirmed_and_never_retried(bool unreadable)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, serve: _ => unreadable ? Task.FromResult(JsonSerializer.SerializeToElement(new { nope = 1 }))
            : Task.FromException<JsonElement>(new IOException("lost")));
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Unconfirmed, receipt.Result.Outcome);
        Assert.Equal(1, s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
    }

    [Theory]
    [InlineData("valid", 0)]
    [InlineData("mixed-case", 0)]
    [InlineData("zero-usage", 0)]
    [InlineData("legacy-replay", 0)]
    [InlineData("grantless", 0)]
    [InlineData("no-caps", 7)]
    [InlineData("bad-hourly-cap", 7)]
    [InlineData("bad-daily-cap", 7)]
    [InlineData("bad-live-cap", 7)]
    [InlineData("unknown-legacy-reason", 7)]
    [InlineData("refused", 5)]
    [InlineData("outcome", 7)]
    [InlineData("usage", 7)]
    [InlineData("empty-usage", 7)]
    [InlineData("hourly", 7)]
    [InlineData("daily", 7)]
    [InlineData("live", 7)]
    [InlineData("duplicate-outcome", 7)]
    [InlineData("duplicate-usage", 7)]
    [InlineData("duplicate-root", 7)]
    public async Task Remote_receipts_reach_the_cli_without_invented_confirmation_or_capacity(string shape, int expected)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, serve: data =>
        {
            var sent = data.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
            var peer = new FleetLaunchReceipt(sent.Request, sent.Grant, 1,
                new(LaunchOutcome.Started) { Session = sent.Request.ToString("D") }, "ask", true,
                shape == "zero-usage" ? new(0, 0, 0) : new(1, 2, 1), new(3, 10, 6));
            if (shape == "refused") { peer = peer with { Result = new(LaunchOutcome.Refused), Registered = false,
                Permissions = null, Usage = null, Caps = null, Reason = "scope" }; }
            if (shape is "legacy-replay" or "no-caps") { peer = peer with { Caps = null, Reason = shape == "legacy-replay" ? "policy" : null }; }
            if (shape == "unknown-legacy-reason") { peer = peer with { Caps = null, Reason = "private peer text" }; }
            if (shape == "grantless") { peer = peer with { Generation = 0, Usage = null, Caps = null, Reason = null }; }
            if (shape.StartsWith("bad-", StringComparison.Ordinal)) { peer = peer with { Reason = "policy" }; }
            var raw = JsonNode.Parse(JsonSerializer.Serialize(peer, ProtocolJson.Options))!.AsObject();
            if (shape == "bad-hourly-cap") { raw["caps"]!["hourly"] = 0; }
            else if (shape == "bad-daily-cap") { raw["caps"]!["daily"] = 5001; }
            else if (shape == "bad-live-cap") { raw["caps"]!["live"] = -1; }
            else if (shape == "outcome") { raw["result"]!.AsObject().Remove("outcome"); }
            else if (shape == "usage") { raw.Remove("usage"); }
            else if (shape == "empty-usage") { raw["usage"] = new JsonObject(); }
            else if (shape is "hourly" or "daily" or "live") { raw["usage"]!.AsObject().Remove(shape); }
            else if (shape == "duplicate-outcome")
            {
                raw["result"]!["outcome"] = "refused";
                raw["result"]!["Outcome"] = "started";
            }
            else if (shape == "duplicate-usage") { raw["usage"]!["Hourly"] = 0; }
            else if (shape == "duplicate-root") { raw["Registered"] = true; }
            else if (shape == "mixed-case")
            {
                foreach (var fields in new[] { raw["result"]!.AsObject(), raw["usage"]!.AsObject(), raw })
                {
                    foreach (var field in fields.ToArray())
                    {
                        fields.Remove(field.Key);
                        fields.Add(field.Key.ToUpperInvariant(), field.Value);
                    }
                }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(raw));
        });
        var input = shape == "grantless" ? SenderInput(s.Grant) with { Grant = Guid.Empty } : SenderInput(s.Grant);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var submissions = 0;
        FleetLaunchReceipt? received = null;
        var exit = await FleetLaunchCommands.RunAsync(["fleet", "launch", "--json", "-"], folder, output, error,
            "fixture", async (op, data) =>
            {
                if (op != LaunchProtocol.Launch) { return JsonSerializer.SerializeToElement(new { }); }
                submissions++;
                received = await s.Sender.SendAsync(s.Caller, Assert.IsType<FleetLaunchInput>(data), CancellationToken.None);
                return JsonSerializer.SerializeToElement(received, ProtocolJson.Options);
            }, new StringReader(JsonSerializer.Serialize(input, ProtocolJson.Options)));
        using var parsed = JsonDocument.Parse(output.ToString());
        var result = parsed.RootElement;
        Assert.Equal(expected, exit);
        Assert.Equal(expected == 0 ? "started" : expected == 7 ? "unconfirmed" : "refused", result.GetProperty("outcome").GetString());
        Assert.Equal(expected == 7, result.GetProperty("uncertain").GetBoolean());
        Assert.Equal(expected == 0, result.GetProperty("registered").GetBoolean());
        if (shape.StartsWith("bad-", StringComparison.Ordinal) || shape is "no-caps" or "unknown-legacy-reason")
        { Assert.Equal(LaunchOutcome.Unconfirmed, received!.Result.Outcome); }
        if (expected == 0)
        {
            Assert.Equal(input.Request.ToString("D"), result.GetProperty("sessionId").GetString());
            Assert.Equal("ask", result.GetProperty("permissions").GetString());
        }
        Assert.Equal(1, submissions);
        Assert.Equal(1, s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
        if (expected == 0 && shape is not ("legacy-replay" or "grantless")) { Assert.Equal(shape == "zero-usage" ? 3 : 2, result.GetProperty("remaining").GetProperty("hour").GetInt32()); }
        else { Assert.False(result.TryGetProperty("remaining", out _)); }
    }

    [Fact]
    public async Task A_peer_the_relay_calls_offline_is_target_offline_and_not_retried()
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, serve: _ => Task.FromException<JsonElement>(new LitePeerOfflineException("gone")));
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "target-offline"), (receipt.Result.Outcome, receipt.Reason));
        Assert.Equal(1, s.Link.Calls);
    }

    // G9c2 (R10 / Quality R4zzB559): the sender is gated like AgentLiteSender: the lite kill and the settings switch are checked before AND after signing,
    // the credential is rechecked after the signer, a cancel after the send is unconfirmed, and the source host audits its own refusals.
    [Fact]
    public async Task A_sender_whose_lite_mode_is_off_signs_and_sends_nothing_and_audits_the_refusal()
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, mode: new Mode(false), audited: true);
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "kill-switch", 0, 0), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls, launcher.Launches));
        Assert.Contains(AuditRows(), row => row.Contains(request) && row.Contains("kill-switch"));
    }

    // G9c2 (R4zzB583 P2-2): each refusal writes exactly ONE source-side row, the signer is not asked when the mode starts off, and an unwritable
    // audit is its own refusal.
    [Fact]
    public async Task A_sender_whose_mode_starts_off_never_asks_the_signer_and_writes_one_row()
    {
        using var key = P256KeyPair.Generate();
        var signs = 0;
        var s = OpenSender(key, mode: new Mode(false), audited: true, duringSign: (_, _) => signs++);
        await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal(0, signs);
        Assert.Single(AuditRows(), row => row.Contains(request));
    }

    [Theory]
    [InlineData("peer-not-trusted")]
    [InlineData("target-offline")]
    public async Task A_peer_refusal_writes_one_source_row_with_its_code(string reason)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, audited: true, serve: _ => Task.FromException<JsonElement>(reason == "target-offline"
            ? new LitePeerOfflineException("gone") : new LitePeerNotTrustedException("not the same account")));
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, reason), (receipt.Result.Outcome, receipt.Reason));
        Assert.Single(AuditRows(), row => row.Contains(request) && row.Contains(reason));
    }

    [Fact]
    public async Task An_unwritable_refusal_audit_keeps_the_refusal_reason_and_nothing_is_sent()
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, mode: new Mode(false), audited: true);
        await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        using var blocked = new BlockedAuditFile(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single());
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "kill-switch", 0), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("credential")]
    public async Task A_kill_or_a_lapsed_credential_during_signing_sends_nothing(string change)
    {
        using var key = P256KeyPair.Generate();
        var mode = new Mode(true);
        var s = OpenSender(key, mode: mode, audited: true, duringSign: (credentials, caller) =>
        {
            if (change == "kill") { mode.On = false; } else { credentials.Revoke(caller.Session, "test"); }
        });
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, change == "credential" ? "policy" : "kill-switch", 0), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
        Assert.Contains(AuditRows(), row => row.Contains(request));
    }

    [Fact]
    public async Task A_cancel_or_a_kill_after_the_send_is_unconfirmed_never_an_exception_or_a_refusal()
    {
        using var key = P256KeyPair.Generate();
        using var cancel = new CancellationTokenSource();
        var s = OpenSender(key, serveCt: (_, ct) => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult(default(JsonElement)); });
        var cancelled = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), cancel.Token);
        Assert.Equal((LaunchOutcome.Unconfirmed, 1), (cancelled.Result.Outcome, s.Link.Calls));

        var mode = new Mode(true);
        var killed = OpenSender(key, mode: mode, serveCt: async (_, ct) => { mode.On = false; await Task.Delay(Timeout.Infinite, ct); return default; });
        var receipt = await killed.Sender.SendAsync(killed.Caller, SenderInput(killed.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Unconfirmed, 1), (receipt.Result.Outcome, killed.Link.Calls));
    }

    [Fact]
    public async Task A_peer_receipt_is_normalized_to_fixed_codes_with_no_free_text_cwd_or_trust_passed_through()
    {
        using var key = P256KeyPair.Generate();
        var session = Guid.NewGuid();
        var s = OpenSender(key, serve: data =>
        {
            var sent = data.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options)!;
            var peer = new FleetLaunchReceipt(sent.Request, sent.Grant, 1,
                new(LaunchOutcome.Started, "free text from the peer") { Session = session.ToString("N"),
                    Launched = new LaunchedWith { Agent = "claude", Cwd = @"C:\peer\secret", Permissions = "ask" } },
                "ask", true, new(1, 2, 1), new(3, 10, 6), null);
            return Task.FromResult(JsonSerializer.SerializeToElement(peer, ProtocolJson.Options));
        });
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Started, true, "ask"), (receipt.Result.Outcome, receipt.Registered, receipt.Permissions));
        Assert.Equal(session.ToString("D"), receipt.Result.Session);
        Assert.Null(receipt.Result.Reason);
        Assert.Null(receipt.Result.Launched);
        Assert.Null(receipt.Result.Trust);
        Assert.Null(receipt.Reason);
    }

    [Theory]
    [InlineData(LaunchOutcome.Refused, "made-up-code", "policy")]
    [InlineData(LaunchOutcome.Unconfirmed, "made-up-code", "unconfirmed")]
    [InlineData(LaunchOutcome.Unconfirmed, "target-not-ready", "target-not-ready")]
    public async Task A_peer_reply_with_a_reason_outside_the_fixed_codes_gets_the_generic_code_of_its_outcome(LaunchOutcome outcome, string code, string shown)
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, serve: data => Task.FromResult(JsonSerializer.SerializeToElement(
            FleetGrantLaunch.Receipt(null, new(outcome), data.GetProperty("launch").Deserialize<FleetLaunchInput>(ProtocolJson.Options), code), ProtocolJson.Options)));
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((outcome, shown, 1), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
    }

    // G9c2: a present host that is not a trusted own-account peer is peer-not-trusted (CLI doc refusal table), not target-offline.
    [Fact]
    public async Task A_peer_that_is_not_a_trusted_own_host_is_peer_not_trusted_and_not_retried()
    {
        using var key = P256KeyPair.Generate();
        var s = OpenSender(key, serve: _ => Task.FromException<JsonElement>(new LitePeerNotTrustedException("not the same account")));
        var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "peer-not-trusted"), (receipt.Result.Outcome, receipt.Reason));
        Assert.Equal(1, s.Link.Calls);
        Assert.Equal(0, launcher.Launches);
    }

    // #4170 (G9 receiver): fleet-grants.md says every refused use is audited. Once the envelope has verified, the caller is the authenticated
    // peer device, and each refusal from there (binding or replay, grant missing or revoked, scope) writes one refused row for it.
    string[] PeerRows(Remote r) => AuditRows().Where(l => l.Contains(r.Channel.PeerId)).ToArray();

    [Fact]
    public async Task A_remote_launch_refused_for_scope_writes_one_audit_row_for_the_peer()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var other = FleetActionEnvelope.SubjectDigest("123", r.Channel.PeerId, Guid.NewGuid().ToString("D"), "AQEBAQEBAQEBAQEBAQEBAQ", 4242, 1);
        Assert.Equal("scope", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason);
        var row = Assert.Single(PeerRows(r));
        Assert.Contains("scope", row);
        Assert.Contains(r.Request, row);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_remote_launch_for_a_revoked_or_unknown_grant_writes_an_audit_row_with_the_receipt_reason()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var store = new GrantStore(folder, key, new(folder), new([], [], [], [], [], [], [], []));
        Assert.True(store.Revoke(r.Grant.Id, r.Grant.Generation).Usable);
        Assert.Equal("grant-revoked", (await r.Receiver.ReceiveAsync(r.Channel, r.Data())).Reason);
        Assert.Contains("grant-revoked", Assert.Single(PeerRows(r)));

        var unknown = Guid.NewGuid();
        var input = new FleetLaunchInput(1, Guid.Parse(r.Request), unknown, "SG Builder 266", "App", "claude", Model: "small", Effort: "medium", Context: "default", Permissions: "ask", Prompt: "hello");
        var body = new FleetActionBody("123", r.Channel.PeerId, FleetActionEnvelope.SubjectDigest(r.Subject.Account, r.Subject.SourceHost, r.Subject.Session,
            r.Subject.Credential, r.Subject.ProcessInstance.Pid, r.Subject.ProcessInstance.StartedAt.UtcTicks), r.Channel.Self, "fleet.launch",
            unknown.ToString("D"), 1, input.Request, FleetActionEnvelope.NewNonce(), DateTimeOffset.UtcNow.AddSeconds(60),
            FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        var missing = (await r.Receiver.ReceiveAsync(r.Channel, r.Data(input: input, body: body))).Reason;
        Assert.NotNull(missing);
        Assert.NotEqual("grant-revoked", missing);
        Assert.Equal(2, PeerRows(r).Length);
        Assert.Contains(missing!, PeerRows(r)[1]);
        Assert.Equal(0, launcher.Launches);
    }

    [Fact]
    public async Task A_verified_replay_is_audited_but_a_refusal_before_verification_is_not()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var data = r.Data();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await r.Receiver.ReceiveAsync(r.Channel, data)).Result.Outcome);
        Assert.Empty(PeerRows(r));
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, data)).Reason);
        Assert.Contains("policy", Assert.Single(PeerRows(r)));

        // The caller is not yet authenticated for these, so no row names it.
        var untrusted = OpenRemote(key, trusted: false);
        Assert.Equal("policy", (await untrusted.Receiver.ReceiveAsync(untrusted.Channel, untrusted.Data())).Reason);
        Assert.Equal("bad-argument", (await r.Receiver.ReceiveAsync(r.Channel, JsonSerializer.SerializeToElement(new { launch = 1 }))).Reason);
        Assert.Equal("policy", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(audience: new string('c', 32)))).Reason);
        Assert.Single(PeerRows(r));
        Assert.Empty(PeerRows(untrusted));
    }

    [Fact]
    public async Task A_remote_refusal_that_cannot_be_audited_says_audit_unavailable()
    {
        using var key = P256KeyPair.Generate();
        var r = OpenRemote(key);
        var other = FleetActionEnvelope.SubjectDigest("123", r.Channel.PeerId, Guid.NewGuid().ToString("D"), "AQEBAQEBAQEBAQEBAQEBAQ", 4242, 1);
        Assert.Equal("scope", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason);
        using (new BlockedAuditFile(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single()))
        { Assert.Equal("audit-unavailable", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason); }
        Assert.Equal(0, launcher.Launches);
    }

    // #8426: a failed log write never changes a refusal whose audit row could not be written; the line goes through the guarded Write.
    [Theory]
    [InlineData("local")]
    [InlineData("remote")]
    [InlineData("sender")]
    public async Task A_throwing_log_sink_never_escapes_a_refusal_that_could_not_be_audited(string route)
    {
        using var key = P256KeyPair.Generate();
        var broken = false;
        Action<string> log = _ => { if (broken) { throw new IOException("log sink"); } };
        string Rows() => Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl").Single();
        if (route == "local")
        {
            var source = new FleetPublisherTests.Source();
            var pipe = Open(session: Guid.NewGuid().ToString(), depth: 1, grantKey: key, source: source);
            pipe.Launch.Log = log;
            RegistrationEvidence(pipe, source);
            JsonElement Unapproved() => JsonSerializer.SerializeToElement(new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty,
                "SG Builder unapproved", "repos", "claude", Permissions: "ask"), ProtocolJson.Options);
            Assert.Equal(LaunchService.WorkspaceUnknownCode, (await GrantedLaunch(pipe, Unapproved())).Reason);
            using var blocked = new BlockedAuditFile(Rows());
            broken = true;
            Assert.Equal(LaunchService.WorkspaceUnknownCode, (await GrantedLaunch(pipe, Unapproved())).Reason);
        }
        else if (route == "remote")
        {
            var r = OpenRemote(key, log: log);
            var other = FleetActionEnvelope.SubjectDigest("123", r.Channel.PeerId, Guid.NewGuid().ToString("D"), "AQEBAQEBAQEBAQEBAQEBAQ", 4242, 1);
            Assert.Equal("scope", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason);
            using var blocked = new BlockedAuditFile(Rows());
            broken = true;
            Assert.Equal("audit-unavailable", (await r.Receiver.ReceiveAsync(r.Channel, r.Data(subject: other))).Reason);
        }
        else
        {
            var s = OpenSender(key, mode: new Mode(false), audited: true, log: log);
            await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
            using var blocked = new BlockedAuditFile(Rows());
            broken = true;
            var receipt = await s.Sender.SendAsync(s.Caller, SenderInput(s.Grant), CancellationToken.None);
            Assert.Equal((LaunchOutcome.Refused, "kill-switch", 0), (receipt.Result.Outcome, receipt.Reason, s.Link.Calls));
        }
        Assert.Equal(0, launcher.Launches);
    }

    sealed class FakeLauncher : ISessionLauncher
    {
        public int Launches;
        // What every launch answers, when set: an outcome the launch service decided before starting anything.
        public LaunchResult? Answer;
        public List<string> Peers { get; } = [];
        public LaunchConfig? FleetConfig { get; set; }
        public bool Available => true;
        public Action? BeforeDispatch, BeforePrepare;
        public string? RegisteredSession, ObservedSession;
        public bool LateRegistration;
        public Func<IDisposable>? TerminalFailure;
        // #10503 S2 (Q37): the session role a launch record gives the seat eligibility, when a test records one.
        public Func<string, SessionProcess?, string?>? RecordedSessionRole;
        public bool LaunchedSession(string session, SessionProcess? process) => RecordedSessionRole is not null && process is not null;
        public string? SessionRoleOf(string session, SessionProcess? process) => RecordedSessionRole?.Invoke(session, process);
        public Action? RegisterPending, StopFollowingPending;
        public event Action<Guid, string>? RequestRegistered;
        public event Action<Guid, string?>? RequestFollowingEnded;
        public List<LaunchStatus> Statuses { get; } = [];
        public LaunchStatusLedger? Ledger;
        public IReadOnlyList<LaunchStatus> LaunchStatuses() => Ledger?.Read() ?? Statuses;
        public void PublishAlias(string principal, string request, LaunchRequest source, LaunchResult result) =>
            Ledger?.Publish(new(request, result.Outcome.ToString().ToLowerInvariant(), result.Session, result.Launched?.Permissions, false, DateTimeOffset.UtcNow)
                { Principal = principal, SourceRequest = source.Request });
        public Action<LaunchRequest, string, string>? BeforeTerminal, AfterTerminal;
        public Func<string, SessionProcess?>? ProcessOf;
        (Guid Request, string Session, SessionProcess? Process)? registration;
        public bool RegisteredLaunch(Guid request, string session, SessionProcess? process) =>
            registration is { } seen && seen.Request == request && seen.Session == session
            && process is { Id: > 0, StartedAt: not null } && seen.Process == process;
        public bool FirstRegisteredLaunch(Guid request, string session, SessionProcess? process) => RegisteredLaunch(request, session, process);
        public bool SkipTerminal;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new LaunchOptions
        { Agents = [new() { Id = "claude", Label = "Claude", Kind = AgentKind.Claude, Models = ["small"], Efforts = ["medium"], Contexts = ["default"] },
            new() { Id = "agency", Label = "Agency", Kind = AgentKind.Copilot, Profiles = ["allowed"] },
            new() { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot }],
            Workspaces = [new() { Label = "App", Path = "unused", Isolate = true }], Defaults = new() { Permissions = "ask" } });
        public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            Func<string?> dispatch, CancellationToken cancellationToken = default)
        {
            BeforeDispatch?.Invoke();
            return dispatch() is { } denied ? Task.FromResult(new LaunchResult(LaunchOutcome.Refused, denied))
                : LaunchAuditedAsync(request, peer, prepare, cancellationToken);
        }
        public int Workers;
        public Task<LaunchResult> LaunchWorkerAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            Func<string?> dispatch, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Workers);
            return LaunchAuditedAsync(request, peer, prepare, dispatch, cancellationToken);
        }
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("only the audited path launches");
        public LaunchResult? Remembered;
        public Task<LaunchResult>? ReplayAuditedAsync(LaunchRequest request, string peer) => Remembered is { } r ? Task.FromResult(r) : null;
        public LaunchResult? Reconciled;
        public bool? ReconciledWorker;
        public bool Bound;
        public Task<LaunchResult>? ReconcileHeadlessAsync(LaunchRequest request, string peer, bool worker = false, Func<string?>? dispatch = null)
        {
            if (Reconciled is not { } r) { return null; }
            ReconciledWorker = worker;
            return Task.FromResult(r);
        }
        public bool BoundTo(Guid request, string session, SessionProcess? process) => Bound;

        public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            CancellationToken cancellationToken = default)
        {
            BeforePrepare?.Invoke();
            if (Answer is { } answer) { return Task.FromResult(answer); }
            if (prepare(Guid.Parse(request.Request)) is not { } registered) { return Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "audit")); }
            var count = Interlocked.Increment(ref Launches);
            var session = RegisteredSession ?? (BeforeTerminal is null ? $"session-{count}" : Guid.NewGuid().ToString("D"));
            Peers.Add(peer);
            void Register()
            {
                if (RegisteredSession is not null)
                { var status = new LaunchStatus(request.Request!, "started", session, request.Permissions, true, DateTimeOffset.UtcNow) { Principal = peer };
                  Statuses.Add(status); Ledger?.Publish(status); }
                BeforeTerminal?.Invoke(request, peer, session);
                using var held = TerminalFailure?.Invoke();
                registration = (Guid.Parse(request.Request), session, ProcessOf?.Invoke(session));
                try
                {
                    if (!SkipTerminal) { registered(session); }
                    AfterTerminal?.Invoke(request, peer, session);
                    if (RegisteredSession is not null) { RequestRegistered?.Invoke(Guid.Parse(request.Request), session); }
                }
                finally { registration = null; }
            }
            if (LateRegistration)
            {
                RegisterPending = Register;
                StopFollowingPending = () => RequestFollowingEnded?.Invoke(Guid.Parse(request.Request), ObservedSession);
                return Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed));
            }
            Register();
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = session });
        }
    }

    internal sealed class Chan : IProtocolChannel
    {
        public string PeerId => "untrusted-wire-id";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public readonly TaskCompletionSource Gone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Closed => Gone.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
