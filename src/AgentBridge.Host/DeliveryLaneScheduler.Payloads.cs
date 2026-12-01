using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal Action<string> PayloadLog { private get; init; } = Console.Error.WriteLine;

    void RetirePayload(string session, DeliveryHeader header, string body)
    {
        if (Guid.TryParseExact(header.Id, "D", out var request) && recoverable.Contains(request))
        { QueueStore?.Retire(journal, session, request, header.From, body, PayloadLog); }
    }
}
