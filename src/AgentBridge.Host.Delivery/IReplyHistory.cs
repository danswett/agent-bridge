using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

public interface IReplyHistory
{
    string Binding(ReplyRequest request, string peer);
    ReplyResult? Find(ReplyRequest request, string peer, bool person);
    Task<ReplyResult> DeliverAsync(ReplyRequest request, string peer, Func<Task<ReplyResult>> deliver, bool queued = false);
}
