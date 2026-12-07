using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AgentLiteDeliveryTests
{
    // A refusal keeps its wire code, but one the replier does not prove NoKeysSent may have typed, so its receipt never says refused (#3891).
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task A_refusal_is_marked_may_have_typed_unless_the_replier_proves_no_keys_were_sent(bool keysGo, bool injectorStops, bool mayHaveTyped)
    {
        var f = new Fixture { Outcome = AnswerOutcome.Busy, KeysGo = keysGo, InjectorStops = injectorStops }; f.Launch(LaunchProtocol.Ask);
        Assert.Equal(new LiteDelivery(false, LiteCodes.Busy) { MayHaveTyped = mayHaveTyped }, await Send(f));
    }
}
