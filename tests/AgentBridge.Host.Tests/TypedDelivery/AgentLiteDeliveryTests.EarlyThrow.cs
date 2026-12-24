using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #6061 item 4 typed-delivery contract: a throw after the busy-Claude slot is claimed but before any key goes frees the slot at once,
// never holding it for the 150 s record window; a throw after the keys went still holds it.
public sealed partial class AgentLiteDeliveryTests
{
    [Fact]
    public async Task A_throw_before_any_key_frees_the_claimed_slot_at_once()
    {
        var f = BusyClaude(ReplyStage.Queued); var lite = f.Build();
        f.FilesThrows = new IOException("discovery");
        await Assert.ThrowsAsync<IOException>(() => SendNew(lite));
        Assert.Empty(f.Typed);
        Assert.Empty(f.Store.Records());
        f.FilesThrows = null;
        Assert.Equal(new LiteDelivery(false, null) { Outcome = LiteKind.Queued }, await SendNew(lite));   // no 150 s wait
    }
    [Fact]
    public async Task A_throw_after_the_keys_went_still_holds_the_slot()
    {
        var f = BusyClaude(ReplyStage.Queued); f.ThrowAfterKeys = new IOException("injector"); var lite = f.Build();
        await Assert.ThrowsAsync<IOException>(() => SendNew(lite));
        f.ThrowAfterKeys = null;
        Assert.Equal(new LiteDelivery(false, "queueHeld"), await SendNew(lite));
    }
}
