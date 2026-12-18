using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

// docs/design/inbox-supervisor-delegation.md §6 2b, host side: the handoff's wait for the relay's acknowledgement.
public partial class SupervisorDelegationTests
{
    [Fact]
    public async Task The_host_delegates_only_the_acknowledged_epoch_while_its_lease_holds_and_renews_the_same_way()
    {
        var clock = new Clock(Now);
        var holds = true;
        var issuer = new SupervisorDelegationIssuer("7", Host, () => roster.Generation, World.Keys("H").Sign.Sign,
            lease => holds && lease == 3, clock);
        Assert.Null(issuer.Delegate(3, SupervisorPoint())); // no acknowledgement yet: the transport stays down

        issuer.Acknowledge(Ack(await SendNotice(issuer.Notice(3))).Lease!.Value);
        var first = issuer.Delegate(3, SupervisorPoint())!;
        await Admit(first);
        Assert.Equal(Now.Add(SupervisorDelegationIssuer.Lifetime).ToUnixTimeSeconds(), first.NotAfter);

        clock.Now = Now.AddMinutes(25);
        var renewed = issuer.Delegate(3, SupervisorPoint())!;
        SupervisorDelegationVerifier.Verify(renewed, "7", roster, 3, Now.AddMinutes(40)); // the renewal outlives the first
        Code("expired", () => SupervisorDelegationVerifier.Verify(first, "7", roster, 3, Now.AddMinutes(40)));

        issuer.Acknowledge(2); // a late reply to an older notice never lowers it
        Assert.Equal(3, issuer.Acknowledged);
        holds = false;
        Assert.Null(issuer.Delegate(3, SupervisorPoint())); // not renewed once the lease is gone
        holds = true;
        issuer.Acknowledge(4); // another notice won: the relay is past this lease
        Assert.Null(issuer.Delegate(3, SupervisorPoint()));
        Assert.Null(issuer.Delegate(4, SupervisorPoint())); // and the lease does not hold at 4
    }
}
