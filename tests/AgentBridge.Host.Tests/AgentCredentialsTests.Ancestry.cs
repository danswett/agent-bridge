using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #7427: a tokenless agent.hello is attributed by the caller's process ancestry to exactly one live Copilot session's own process.
public sealed partial class AgentCredentialsTests
{
    const string Sess = "0b5c2e6a-1d4f-4a7e-9c3b-2f8d6e1a7b40";

    static (string, SessionProcess)[] Live(params (string Session, int Pid, DateTimeOffset At)[] s) =>
        [.. s.Select(x => (x.Session, new SessionProcess(x.Pid, x.At)))];

    static ProcessAncestry Under(int pid, DateTimeOffset started, bool complete = true, string image = "copilot.exe") =>
        new([new PeerProcess(300, Started.AddMinutes(5), "agent-bridge-host.exe"), new PeerProcess(pid, started, image)], complete);

    [Fact]
    public void A_caller_inside_one_live_session_gets_a_record_bound_to_that_process_once_and_then_holds_it()
    {
        var store = Store();
        var first = store.Attribute(Under(100, Started.AddMilliseconds(400)), Live((Sess, 100, Started)), agentCaller: true);
        Assert.True(first.Issued);
        Assert.Equal((Sess, AgentCredentials.AncestryLaunch, 100, AgentProtocol.ScopeReadReplyLaunch, 0),
            (first.Accepted!.Session, first.Accepted.LaunchId, first.Accepted.RootPid, first.Accepted.Scope, first.Accepted.Depth));
        var again = new AgentCredentials(root, "machine1").Attribute(Under(100, Started), Live((Sess, 100, Started)), agentCaller: true);
        Assert.False(again.Issued);
        Assert.Equal(first.Accepted.Id, again.Accepted!.Id);
        // No token answers to it.
        Assert.Null(store.Check(AgentProtocol.TokenPrefix + new string('A', 43), Under(100, Started)).Accepted);
    }

    [Fact]
    public void A_reused_pid_a_partial_or_unreadable_chain_two_sessions_a_non_agent_and_a_caller_outside_are_refused()
    {
        var store = Store();
        var live = Live((Sess, 100, Started), ("sess-2", 200, Started));
        Assert.Equal("outside-session", store.Attribute(Under(100, Started.AddHours(1), image: "node.exe"), live, true).Refusal);
        Assert.Equal("ancestry-unreadable", store.Attribute(Under(100, Started, complete: false), live, true).Refusal);
        Assert.Equal("ancestry-unreadable", store.Attribute(new ProcessAncestry([new PeerProcess(100, null, "copilot.exe")], true), live, true).Refusal);
        Assert.Equal("ancestry-ambiguous", store.Attribute(new ProcessAncestry([new PeerProcess(200, Started, "copilot.exe"), new PeerProcess(100, Started, "copilot.exe")], true), live, true).Refusal);
        Assert.Equal("outside-session", store.Attribute(Under(100, Started), live, agentCaller: false).Refusal);
        Assert.Equal("outside-session", store.Attribute(Under(400, Started, image: "pwsh.exe"), live, true).Refusal);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void A_copilot_cli_whose_session_is_not_discovered_yet_is_pending_and_so_is_an_unbound_launch()
    {
        var store = Store();
        var pending = store.Attribute(Under(100, Started), [], true);
        Assert.Equal((null, AgentCredentials.PendingRetryMs, null), (pending.Accepted, pending.RetryAfterMs, pending.Refusal));
        store.PrepareScoped(Sess, "launch-1", AgentProtocol.ScopeReadReplyLaunch);
        Assert.NotNull(store.Attribute(Under(100, Started), Live((Sess, 100, Started)), true).RetryAfterMs);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void A_launched_session_keeps_its_own_credential_and_a_resume_replaces_the_binding()
    {
        var store = Store();
        var token = store.Mint(Sess, "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var own = store.Attribute(Under(100, Started), Live((Sess, 100, Started)), true);
        Assert.False(own.Issued);
        Assert.Equal(("launch-1", AgentProtocol.ScopeRead), (own.Accepted!.LaunchId, own.Accepted.Scope));
        var resumed = store.Attribute(Under(500, Started.AddHours(1)), Live((Sess, 500, Started.AddHours(1))), true);
        Assert.True(resumed.Issued);
        Assert.Equal(1, store.Count);
        Assert.Null(store.Check(token, Under(100, Started)).Accepted);
    }

    [Fact]
    public void A_revoked_incarnation_stays_refused_across_a_restart_until_it_is_resumed_or_adopted_again()
    {
        var store = Store();
        var live = Live((Sess, 100, Started));
        Assert.True(store.Attribute(Under(100, Started), live, true).Issued);
        Assert.True(store.Revoke(Sess, "revoked by a person", new SessionProcess(100, Started)));
        Assert.Equal(0, store.Count);
        Assert.Equal("revoked", store.Attribute(Under(100, Started), live, true).Refusal);
        var restarted = new AgentCredentials(root, "machine1");
        Assert.Equal("revoked", restarted.Attribute(Under(100, Started), live, true).Refusal);
        Assert.True(restarted.Attribute(Under(500, Started.AddHours(1)), Live((Sess, 500, Started.AddHours(1))), true).Issued);
        restarted.Revoke(Sess, "revoked by a person", new SessionProcess(500, Started.AddHours(1)));
        restarted.Adopt(Sess, 500, Started.AddHours(1), AgentProtocol.ScopeRead);
        Assert.True(restarted.Attribute(Under(500, Started.AddHours(1)), Live((Sess, 500, Started.AddHours(1))), true).Issued);
    }

    [Fact]
    public void A_wrapper_holding_a_lock_in_another_sessions_folder_never_attributes_the_caller_to_that_session()
    {
        // Seen live: ROSTER's chain was its CLI (42120) under a self-relaunch wrapper (7100) that discovery tied to another session.
        var store = Store();
        var chain = new ProcessAncestry([new PeerProcess(300, Started.AddMinutes(5), "agent-bridge-host.exe"), new PeerProcess(42120, Started.AddSeconds(30), "copilot.exe"),
            new PeerProcess(7100, Started, "copilot.exe"), new PeerProcess(29692, Started.AddSeconds(-5), "copilot.exe")], true);
        Assert.NotNull(store.Attribute(chain, Live(("sess-other", 7100, Started)), true).RetryAfterMs);
        Assert.Equal("ancestry-ambiguous", store.Attribute(chain, Live(("sess-other", 7100, Started), (Sess, 42120, Started.AddSeconds(30))), true).Refusal);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void A_revocation_that_cannot_be_saved_still_ends_the_credential_and_blocks_this_run_but_says_so()
    {
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.RevokedFileName));
        var store = Store();
        var live = Live((Sess, 100, Started));
        Assert.True(store.Attribute(Under(100, Started), live, true).Issued);
        var e = Assert.Throws<InvalidOperationException>(() => store.Revoke(Sess, "revoked by a person", new SessionProcess(100, Started)));
        Assert.Contains("until the host restarts", e.Message);
        Assert.Equal(0, store.Count);
        Assert.Equal("revoked", store.Attribute(Under(100, Started), live, true).Refusal);
        Assert.Throws<InvalidOperationException>(() => store.Revoke(Sess, "again", new SessionProcess(100, Started)));
        Directory.Delete(Path.Combine(root, AgentCredentials.RevokedFileName));
        store.Revoke(Sess, "again", new SessionProcess(100, Started));
        Assert.Equal("revoked", new AgentCredentials(root, "machine1").Attribute(Under(100, Started), live, true).Refusal);
    }

    [Fact]
    public void An_unreadable_revocation_record_attributes_nothing()
    {
        File.WriteAllText(Path.Combine(root, AgentCredentials.RevokedFileName), "{not json");
        Assert.Equal("revoked", Store().Attribute(Under(100, Started), Live((Sess, 100, Started)), true).Refusal);
    }
}
