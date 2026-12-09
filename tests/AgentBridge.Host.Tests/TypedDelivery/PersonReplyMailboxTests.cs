using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class PersonReplyMailboxTests
{
    [Fact]
    public async Task An_expired_typed_route_does_not_prevent_mail_on_the_first_delayed_retry()
    {
        var service = Service();
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        mode = MessageDeliverySettings.Off;
        await Reply(service, "phone", data);
        time.Advance(TimeSpan.FromHours(25));
        mode = MessageDeliverySettings.All;

        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", data));
        Assert.Equal(ReplyStage.Mailboxed, retry.Stage);
        Assert.Single(replier.Typed);
        Assert.Single(Mail());
    }
}
