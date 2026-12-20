using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #3891 typed-delivery contract: a Lite refusal keeps its wire code, but only a replier that proves NoKeysSent permits a
// definitive refused receipt; any other refusal may have typed, so its receipt and rate never treat it as untyped.
public sealed partial class AgentLiteDeliveryTests
{
    // A refusal keeps its wire code, but only proven NoKeysSent permits a definitive refused receipt.
    [Theory, InlineData(true, false, true)]
    [InlineData(false, false, false), InlineData(true, true, false)]
    public async Task TypedDelivery_A_refusal_is_marked_may_have_typed_unless_the_replier_proves_no_keys_were_sent(bool keysGo, bool injectorStops, bool mayHaveTyped)
    {
        var f = new Fixture { Outcome = AnswerOutcome.Busy, KeysGo = keysGo, InjectorStops = injectorStops }; f.Launch(LaunchProtocol.Ask);
        Assert.Equal(new LiteDelivery(false, LiteCodes.Busy) { MayHaveTyped = mayHaveTyped }, await Send(f));
    }
}
