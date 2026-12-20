using AgentBridge.Host.Lite;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AuditStorageBoundTests
{
    [WindowsFact("priority run keys use DPAPI")]
    public void TypedDelivery_Protected_priority_bytes_at_the_cap_refuse_normal_delivery_without_discarding_evidence()
    {
        var priority = Directory.CreateDirectory(Path.Combine(root, "priority")).FullName;
        var evidence = Path.Combine(priority, "unknown-evidence");
        using (var file = new FileStream(evidence, FileMode.CreateNew)) { file.SetLength(PriorityRun.MaxBytes); }
        using var lane = Lane(root);
        Assert.Equal(DeliveryOfferState.Refused,
            lane.Offer(Guid.NewGuid(), "target", new("agent"), "body", () => true).State);
        Assert.Equal(LaneStatus.Refused, lane.Resolve().Status);
        Assert.Equal(PriorityRun.MaxBytes, new FileInfo(evidence).Length);
        Assert.Empty(Directory.GetDirectories(priority));
        Assert.Contains(messages, m => m.StartsWith("priority journal quota is full;", StringComparison.Ordinal));
    }
}
