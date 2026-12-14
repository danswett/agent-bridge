using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchGrantDispatchTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task A_grant_revoked_while_queued_is_checked_before_any_worktree_or_audit_prepare()
    {
        ISessionLauncher launcher = Launcher(Config(c => c with { Workspaces = [new("App", app, true)] }));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => launcher.LaunchAuditedAsync(Request(), "agent:first", _ => _ => { }, () =>
        {
            reached.TrySetResult();
            release.Task.WaitAsync(Patience).GetAwaiter().GetResult();
            return "test-finished";
        }));
        Task<LaunchResult>? queued = null;
        var revoked = false;
        var checkedAfterWait = false;
        var prepared = false;
        try
        {
            await Task.WhenAny(reached.Task, first).WaitAsync(Patience);
            Assert.True(reached.Task.IsCompleted, "The concrete launcher did not call the fenced grant dispatch overload.");
            queued = launcher.LaunchAuditedAsync(Request(), "agent:second", _ =>
            {
                prepared = true;
                return _ => { };
            }, () =>
            {
                checkedAfterWait = true;
                return revoked ? "grant-revoked" : null;
            });
            Assert.False(checkedAfterWait);
            revoked = true;
            release.TrySetResult();
            var result = await queued.WaitAsync(Patience);
            Assert.True(checkedAfterWait);
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Equal("grant-revoked", result.Reason);
            Assert.False(prepared);
            Assert.Empty(starter.Specs);
            Assert.False(Directory.Exists(Path.Combine(f.Root, "wt")));
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(Patience);
            if (queued is not null) { await queued.WaitAsync(Patience); }
        }
    }

    [Fact]
    public async Task An_audited_launch_without_a_grant_keeps_the_existing_path()
    {
        var prepared = false;
        var result = await Launcher(Config()).LaunchAuditedAsync(Request(), "phone", _ =>
        {
            prepared = true;
            return _ => { };
        });
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.True(prepared);
        Assert.Single(starter.Specs);
    }

    // #6382: an ungranted launch (agents.restrictions off) is recorded as a fleet worker, so the by-record end
    // (FleetStopCommands.ByRecord, IsFleetWorker) covers it; a grant's launch through the same fenced dispatch is not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_an_ungranted_worker_launch_is_recorded_as_a_fleet_worker(bool ungranted)
    {
        ISessionLauncher launcher = Launcher(Config());
        var result = ungranted ? await launcher.LaunchWorkerAuditedAsync(Request(), "phone", _ => _ => { }, () => null)
            : await launcher.LaunchAuditedAsync(Request(), "phone", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Started, (string?)null), (result.Outcome, result.Reason));
        Assert.Equal(ungranted, launcher.IsFleetWorker(result.Session!, source.ProcessOf(result.Session!)));
    }

    // Owner, Dec 13 16:24 (Phase 1): an ungranted fleet worker may start in an approved plain workspace, as a person's launch does; no
    // worktree is made, so none is checked. Any other agent launch still needs a fresh isolated worktree.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_an_ungranted_worker_starts_in_an_approved_plain_workspace(bool ungranted)
    {
        var checkedTree = false;
        ISessionLauncher launcher = Launcher(Config(), agentWorktreeCheck: (_, _, _) => { checkedTree = true; return "checked"; });
        const string agent = "agent:machine/55555555-5555-4555-8555-555555555555";
        var result = ungranted ? await launcher.LaunchWorkerAuditedAsync(Request(), agent, _ => _ => { }, () => null)
            : await launcher.LaunchAuditedAsync(Request(), agent, _ => _ => { }, () => null);
        Assert.False(checkedTree);
        if (!ungranted)
        {
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Contains("fresh isolated worktree", result.Reason);
            Assert.Empty(starter.Specs);
            return;
        }
        Assert.Equal((LaunchOutcome.Started, (string?)null), (result.Outcome, result.Reason));
        Assert.Equal(app, Assert.Single(starter.Specs).WorkingDirectory);
        Assert.True(launcher.IsFleetWorker(result.Session!, source.ProcessOf(result.Session!)));
    }

    // #5612: HA admission read the policy once; a request queued behind another start then started after native fleet launch was
    // enabled, or its policy became unreadable, on the no-audit, audited and audit-failure fallback paths alike.
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("audited", false)]
    [InlineData("audited", true)]
    [InlineData("unwritable", false)]
    [InlineData("unwritable", true)]
    public async Task An_HA_fleet_request_queued_before_a_policy_change_is_refused_when_it_reaches_dispatch(string audit, bool unreadable)
    {
        ISessionLauncher launcher = Launcher(Config());
        var profile = Directory.CreateDirectory(Path.Combine(f.Root, "ha-profile")).FullName;
        if (audit == "unwritable") { File.WriteAllText(Path.Combine(profile, AgentBridge.Host.AgentAuditLog.FolderName), "not a directory"); }
        var policy = (Policy: new AgentBridge.Host.FleetRoleLaunchPolicy { Enabled = false }, Problem: (string?)null);
        var launch = AgentBridge.Host.HaRunning.LaunchDelegate(launcher, audit == "none" ? null : new(profile), () => policy);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => launcher.LaunchAuditedAsync(Request(), "agent:first", _ => _ => { }, () =>
        {
            reached.TrySetResult();
            release.Task.WaitAsync(Patience).GetAwaiter().GetResult();
            return "test-finished";
        }));
        Task<LaunchResult>? queued = null;
        try
        {
            await Task.WhenAny(reached.Task, first).WaitAsync(Patience);
            Assert.True(reached.Task.IsCompleted);
            queued = launch(Request() with { SessionRole = "one-shot" }, CancellationToken.None);
            policy = unreadable ? (policy.Policy, "agents: unreadable") : (policy.Policy with { Enabled = true }, null);
            release.TrySetResult();
            var result = await queued.WaitAsync(Patience);
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Contains(unreadable ? "ha-fleet-launch-policy-unavailable" : "ha-fleet-launch-disabled", result.Reason);
            Assert.Empty(starter.Specs);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(Patience);
            if (queued is not null) { await queued.WaitAsync(Patience); }
        }
    }

    static LaunchRequest Request() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App" };
}
