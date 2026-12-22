using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetRoleLaunchAdapterTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-role-adapter-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly FakeTimeProvider clock = new(new(2026, 12, 10, 20, 0, 0, TimeSpan.Zero));
    readonly List<string> messages = [];
    readonly Launcher launcher = new();
    static readonly FleetRoleCaller Caller = new(new("123", new('a', 32),
        "11111111-1111-4111-8111-111111111111", "AAAAAAAAAAAAAAAAAAAAAA", new(42, DateTimeOffset.UnixEpoch)),
        ["parent"], "Engineering", "");
    FleetRoleLaunchPolicy policy = new() { Enabled = true, LivePerMachine = 1,
        LaunchesPerCallerPerHour = 1, LeadRoles = ["Engineering"] };
    GrantProcessObservation observation = new(GrantProcessStatus.Unknown);
    AgentAuditLog Audit() => new(folder, clock, messages.Add) { DeviceKey = key };
    FleetRoleAccounting Store() => new(Audit(), clock);
    FleetRoleLaunchAdapter Adapter()
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { Id = Launcher.Target.Session }],
            Binding = _ => new(launcher.CurrentTarget.ProcessInstance.Pid, launcher.CurrentTarget.ProcessInstance.StartedAt) };
        launcher.RegisterSession = target => source.Sessions = [FleetPublisherTests.NewSession(1) with { Id = target.Session }];
        var sessions = new SessionService(source, new("machine", "fixture", "windows", "1"), launcher: launcher);
        return new(launcher, sessions, Audit(), _ => new(Caller, policy,
            new("123", new('a', 32), new HashSet<string>([new('a', 32)]), 0, 0), true), clock, _ => observation);
    }
    static LaunchRequest Request() => new() { Request = Guid.NewGuid().ToString("D"),
        Agent = "copilot", Workspace = "API", Permissions = "ask", DisplayRole = "builder", Prompt = "private prompt" };
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public async Task Production_launch_reserves_before_dispatch_and_restart_keeps_spend_after_exact_exit()
    {
        using var adapter = Adapter();
        var request = Request();
        launcher.BeforeStart = () =>
        {
            var held = Store().Reserve(Caller, new(Guid.Parse(request.Request), LaunchProtocol.Launch, "builder"),
                LaunchService.RequestBinding(request), policy);
            Assert.Equal("duplicate", held.Problem);
            Assert.Equal("pending", held.Reservation?.State);
        };
        var started = await adapter.LaunchAsync(request);
        Assert.Equal((LaunchOutcome.Started, (string?)null), (started.Outcome, started.Reason));
        launcher.BeforeStart = null;
        using var restarted = Adapter();
        Assert.Equal(started.Session, (await restarted.LaunchAsync(request)).Session);
        Assert.Equal(1, launcher.Starts);
        observation = new(GrantProcessStatus.Exited);
        Assert.Equal("cap", (await restarted.LaunchAsync(Request())).Reason);
        Assert.Equal("exited", Store().Reserve(Caller, new(Guid.Parse(request.Request), LaunchProtocol.Launch, "builder"),
            LaunchService.RequestBinding(request), policy).Reservation!.State);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(LaunchOutcome.Started, (await restarted.LaunchAsync(Request())).Outcome);
        var rows = GateAuditProjection.Load(folder).Rows;
        Assert.All(rows.Where(r => r.Action == "session.launch"), r => Assert.Equal(Caller.Chain, r.Chain));
        Assert.DoesNotContain("private prompt", string.Join("\n", Directory.GetFiles(
            Path.Combine(folder, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines)));
    }

    [Fact]
    public async Task Uncertain_and_follower_timeout_keep_capacity_and_late_audited_registration_confirms()
    {
        using var adapter = Adapter();
        launcher.Pending = true;
        var request = Request();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await adapter.LaunchAsync(request)).Outcome);
        launcher.EndFollowing(Guid.Parse(request.Request));
        clock.Advance(TimeSpan.FromHours(2));
        using var restarted = Adapter();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await restarted.LaunchAsync(request)).Outcome);
        Assert.Equal("cap", (await restarted.LaunchAsync(Request())).Reason);
        Assert.Equal("binding", (await restarted.LaunchAsync(request with { Prompt = "changed" })).Reason);
        launcher.RegisterLate!();
        Assert.Equal(LaunchOutcome.Started, (await restarted.LaunchAsync(request)).Outcome);
        Assert.Equal(1, launcher.Starts);
    }

    [Fact]
    public async Task An_audited_registration_recovers_after_settlement_lock_contention_without_redispatch()
    {
        using var adapter = Adapter();
        launcher.Pending = true;
        var request = Request();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await adapter.LaunchAsync(request)).Outcome);
        using (var held = new FileStream(Path.Combine(folder, "fleet-role-accounting.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        { launcher.RegisterLate!(); }
        Assert.Contains(messages, m => m.Contains("accounting-unavailable"));
        using var restarted = Adapter();
        Assert.Equal(LaunchOutcome.Started, (await restarted.LaunchAsync(request)).Outcome);
        Assert.Equal(1, launcher.Starts);
        observation = new(GrantProcessStatus.Exited);
        Assert.Equal("cap", (await restarted.LaunchAsync(Request())).Reason);
        clock.Advance(TimeSpan.FromHours(1));
        launcher.Pending = false;
        Assert.Equal(LaunchOutcome.Started, (await restarted.LaunchAsync(Request())).Outcome);
    }

    [Fact]
    public async Task Proven_no_start_refunds_but_changed_process_generation_is_not_an_exit_until_observed()
    {
        using var adapter = Adapter();
        launcher.Fail = true;
        var failed = Request();
        Assert.Equal(LaunchOutcome.Failed, (await adapter.LaunchAsync(failed)).Outcome);
        Assert.Equal(LaunchOutcome.Refused, (await adapter.LaunchAsync(failed)).Outcome);
        launcher.Fail = false;
        var request = Request();
        Assert.Equal(LaunchOutcome.Started, (await adapter.LaunchAsync(request)).Outcome);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("cap", (await adapter.LaunchAsync(Request())).Reason);
        observation = new(GrantProcessStatus.Live, Launcher.Target.ProcessInstance);
        Assert.Equal("cap", (await adapter.LaunchAsync(Request())).Reason);
        observation = new(GrantProcessStatus.Live, new(43, clock.GetUtcNow()));
        Assert.Equal(LaunchOutcome.Started, (await adapter.LaunchAsync(Request())).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_rereads_authority_and_audit_failure_never_starts(bool lowerCap)
    {
        policy = policy with { LivePerMachine = 2 };
        using var adapter = Adapter();
        launcher.BeforeDispatch = () => policy = lowerCap ? policy with { LivePerMachine = 1 } : policy with { Enabled = false };
        Assert.Equal(LaunchOutcome.Refused, (await adapter.LaunchAsync(Request())).Outcome);
        Assert.Equal(0, launcher.Starts);
        launcher.BeforeDispatch = null;
        policy = policy with { Enabled = true };
        var auditFolder = Path.Combine(folder, AgentAuditLog.FolderName);
        var held = auditFolder + ".held";
        Directory.Move(auditFolder, held);
        File.WriteAllText(auditFolder, "blocked");
        try { Assert.Equal(LaunchOutcome.Refused, (await adapter.LaunchAsync(Request())).Outcome); }
        finally { File.Delete(auditFolder); Directory.Move(held, auditFolder); }
        Assert.Equal(0, launcher.Starts);
    }

    [Fact]
    public async Task A_failed_terminal_audit_retains_the_slot_instead_of_claiming_registration()
    {
        using var adapter = Adapter();
        var path = Path.Combine(folder, AgentAuditLog.FolderName);
        var held = path + ".held";
        launcher.BeforeTerminal = () => { Directory.Move(path, held); File.WriteAllText(path, "blocked"); };
        try { Assert.Equal(LaunchOutcome.Unconfirmed, (await adapter.LaunchAsync(Request())).Outcome); }
        finally { File.Delete(path); Directory.Move(held, path); }
        using var restarted = Adapter();
        Assert.Equal("cap", (await restarted.LaunchAsync(Request())).Reason);
        Assert.NotEmpty(messages);
    }

    // #5551: a role launch whose start turn never came started nothing: its slot is refunded, durably, and a replay starts nothing.
    [Fact]
    public async Task A_queue_timeout_starts_nothing_and_refunds_its_slot()
    {
        using var adapter = Adapter();
        launcher.QueueTimeout = true;
        var timedOut = Request();
        var result = await adapter.LaunchAsync(timedOut);
        Assert.Equal((LaunchOutcome.Failed, "queue-timeout"), (result.Outcome, result.Code));
        Assert.Equal(LaunchOutcome.Refused, (await adapter.LaunchAsync(timedOut)).Outcome);
        launcher.QueueTimeout = false;
        using var reopened = Adapter();
        Assert.Equal(LaunchOutcome.Refused, (await reopened.LaunchAsync(timedOut)).Outcome);
        Assert.Equal(LaunchOutcome.Started, (await reopened.LaunchAsync(Request())).Outcome);
        Assert.Equal(1, launcher.Starts);
    }

    // #5551 S3: the looks while a role launch waits for its turn add no allowed row each: it records exactly what a launch that
    // never waited does. A look that finds the kill switch off records that one refusal and starts nothing.
    [Fact]
    public async Task Looks_while_queued_add_no_allowed_rows_and_a_refusal_is_recorded_once()
    {
        policy = policy with { LivePerMachine = 3, LaunchesPerCallerPerHour = 3 };
        using var adapter = Adapter();
        Assert.Equal(LaunchOutcome.Started, (await adapter.LaunchAsync(Request())).Outcome);
        var unqueued = Decisions().Length;
        launcher.Looks = 50;
        Assert.Equal(LaunchOutcome.Started, (await adapter.LaunchAsync(Request())).Outcome);
        Assert.Equal(Enumerable.Repeat("allowed", 2 * unqueued), Decisions());

        launcher.BeforeLook = () => policy = policy with { Enabled = false };
        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "kill-switch"), await adapter.LaunchAsync(Request()));
        Assert.Equal("refused", Decisions()[^1]);
        Assert.Single(Decisions(), d => d == "refused");
        Assert.Equal(2, launcher.Starts);
    }

    string[] Decisions() => Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "*.jsonl").Order()
        .SelectMany(File.ReadAllLines).Where(l => l.Contains("fleet.role.authorize"))
        .Select(l => l.Contains("\"refused\"") ? "refused" : "allowed").ToArray();

    sealed class Launcher : ISessionLauncher
    {
        internal static readonly StopTarget Target = new("22222222-2222-4222-8222-222222222222", new(43, DateTimeOffset.UnixEpoch));
        internal int Starts;
        int registrations;
        internal StopTarget CurrentTarget = Target;
        internal Action<StopTarget>? RegisterSession;
        internal bool Pending, Fail, QueueTimeout;
        internal Action? BeforeStart, BeforeDispatch, BeforeTerminal, RegisterLate, BeforeLook;
        internal int Looks;
        // As LaunchService keeps the process first seen at a request's accepted registration.
        readonly Dictionary<Guid, StopTarget> firstRegistered = [];
        public bool FirstRegisteredLaunch(Guid request, string session, SessionProcess? process) =>
            firstRegistered.TryGetValue(request, out var first) && first.Session == session
            && process == new SessionProcess(first.ProcessInstance.Pid, first.ProcessInstance.StartedAt);
        public bool Available => true;
        public LaunchConfig FleetConfig => LaunchConfig.Default with { Workspaces = [new("API", "unused", true)] };
        public event Action<Guid>? RequestNotStarted;
        public event Action<Guid, string?>? RequestFollowingEnded;
        internal void EndFollowing(Guid id) => RequestFollowingEnded?.Invoke(id, null);
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("only audited launches");
        public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            Func<string?> dispatch, CancellationToken cancellationToken = default)
        {
            // As LaunchService answers a launch whose start turn never came: before dispatch, nothing prepared or started.
            if (QueueTimeout) { return Task.FromResult(new LaunchResult(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" }); }
            // As LaunchService looks again on each poll while the launch waits for its turn.
            for (var look = 0; look < Looks; look++)
            {
                BeforeLook?.Invoke();
                if (LaunchService.LookWhileWaiting(dispatch) is { } lost)
                {
                    RequestNotStarted?.Invoke(Guid.Parse(request.Request));
                    return Task.FromResult(new LaunchResult(LaunchOutcome.Refused, lost));
                }
            }
            BeforeDispatch?.Invoke();
            if (dispatch() is { } problem) { return Task.FromResult(new LaunchResult(LaunchOutcome.Refused, problem)); }
            if (prepare(Guid.Parse(request.Request)) is not { } registered)
            { return Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "audit-unavailable")); }
            BeforeStart?.Invoke();
            Starts++;
            if (Fail)
            {
                RequestNotStarted?.Invoke(Guid.Parse(request.Request));
                return Task.FromResult(new LaunchResult(LaunchOutcome.Failed));
            }
            if (registrations++ != 0) { CurrentTarget = new(Guid.NewGuid().ToString("D"), new(43 + registrations, DateTimeOffset.UnixEpoch)); }
            var target = CurrentTarget;
            var id = Guid.Parse(request.Request);
            RegisterLate = () =>
            {
                RegisterSession?.Invoke(target);
                firstRegistered.TryAdd(id, target);
                BeforeTerminal?.Invoke();
                registered(target.Session);
            };
            if (!Pending) { RegisterLate(); }
            return Task.FromResult(Pending ? new LaunchResult(LaunchOutcome.Unconfirmed)
                : new LaunchResult(LaunchOutcome.Started) { Session = target.Session });
        }
    }
}
