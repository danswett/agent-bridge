using AgentBridge.Host;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1454: a remote restart is blocked by a sign-in flow that is running, not by the entrypoint being on.
public sealed class RemoteRestartEligibilityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Update_recovery_reads_current_remote_management_read_only_and_sign_in_authority(bool batch, bool uncheckedPolicy)
    {
        using var folder = new Fixture();
        using var key = P256KeyPair.Generate();
        await using var sessions = folder.Source();
        var (enabled, signingIn, readOnly) = (true, false, false);
        var composed = ManageComposition.For(new HostSettings(true), key, folder.Root, new DeliveryGate(),
            () => readOnly ? "read-only" : null, null, () => { }, null, "fake");
        composed.Manage.Enabled = () => enabled;
        composed.Eligibility.BindSignIn(() => signingIn);
        var updates = new UpdateService("0.1.0") { Now = composed.UpdateNow(sessions, folder.Root), ReadOnly = () => throw new InvalidOperationException("status already sampled read-only") };
        bool CanRecover() => updates.RecoveryEligible(readOnly ? "read-only" : null);
        Assert.False(new UpdateService("0.1.0").RecoveryEligible(null));
        Assert.True(CanRecover());
        enabled = false; Assert.False(CanRecover());
        enabled = true; signingIn = true; Assert.False(CanRecover());
        signingIn = false; readOnly = true; Assert.False(CanRecover());
        readOnly = false; Assert.True(CanRecover());
        var terms = new UpdateNowAsk("0.2.0", null, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(15), batch, uncheckedPolicy);
        HaltPolicySnapshot protection = new(new(1, "{}", []), DateTimeOffset.UtcNow, true);
        var policyUpdates = new UpdateService("0.1.0")
        {
            Now = composed.UpdateNow(sessions, folder.Root),
            ReadOnly = () => null,
            ReadHaltPolicy = _ => Task.FromResult(protection),
        };
        Assert.True((await policyUpdates.RecoveryForAppAsync(terms)).Allowed);
        foreach (var stale in new[] { true, false })
        {
            protection = stale ? protection with { At = DateTimeOffset.UtcNow.AddHours(-7) } : new(null, null, false);
            var answer = await policyUpdates.RecoveryForAppAsync(terms);
            Assert.Equal(!batch && uncheckedPolicy, answer.Allowed);
            Assert.Equal(answer.Allowed ? null : "policy-unreadable", answer.Code);
        }
        protection = new(new(1, "{}", ["0.2.0"]), null, false);
        Assert.Equal("halted", (await policyUpdates.RecoveryForAppAsync(terms)).Code);
    }

    sealed class Flow(Func<bool> running) : IAgentSignInDeparture
    {
        public bool BlocksDeparture => running();
    }

    static (RemoteRestartEligibility Eligibility, FakeTimeProvider Time) Make(Func<bool> running)
    {
        var time = new FakeTimeProvider();
        return (new RemoteRestartEligibility(() => null, () => true, new Flow(running), time), time);
    }

    [Fact]
    public void An_idle_sign_in_does_not_block_update_now_or_the_commit()
    {
        var (e, _) = Make(() => false);
        e.Refresh();

        Assert.False(e.SignInPending);
        Assert.False(e.IsBlocking());
    }

    [Fact]
    public void A_running_flow_blocks_both()
    {
        var (e, _) = Make(() => true);
        e.Refresh();

        Assert.True(e.SignInPending);
        Assert.True(e.IsBlocking());
    }

    [Fact]
    public void A_flow_that_ends_lifts_the_block_on_the_next_refresh()
    {
        var running = true;
        var (e, _) = Make(() => running);
        e.Refresh();
        Assert.True(e.IsBlocking());

        running = false;
        e.Refresh();

        Assert.False(e.SignInPending);
        Assert.False(e.IsBlocking());
    }

    [Fact]
    public void A_flow_that_starts_after_the_snapshot_still_blocks_the_commit()
    {
        var running = false;
        var (e, time) = Make(() => running);
        e.Refresh();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(e.IsBlocking());

        running = true;

        Assert.True(e.IsBlocking());
    }

    [Fact]
    public void An_unreadable_answer_blocks_whether_checked_now_or_at_the_commit()
    {
        var broken = false;
        var (e, _) = Make(() => broken ? throw new InvalidOperationException() : false);
        e.Refresh();
        Assert.False(e.IsBlocking());

        broken = true;

        Assert.True(e.SignInPending);
        Assert.True(e.IsBlocking());
        e.Refresh();
        Assert.True(e.IsBlocking());
    }
}