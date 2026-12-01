namespace AgentBridge.Protocol;

public sealed record DeliveryBacklog(int Depth, double OldestAgeSeconds, int DistinctSenders, string Pressure)
{
    public static readonly DeliveryBacklog Empty = new(0, 0, 0, "normal");
}
