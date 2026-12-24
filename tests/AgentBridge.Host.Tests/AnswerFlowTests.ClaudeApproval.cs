using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #1003 C1: sessions.answer for a Claude permission prompt the host holds, end to end through the relay. The broker settles it, never the answer
// service: a person's device through the relay may; this machine's pipe may not, and the prompt keeps waiting.
public abstract partial class AnswerFlowTests
{
    public sealed partial class Early : AnswerFlowTests
    {
        [Fact]
        public async Task A_held_Claude_approval_is_settled_by_a_persons_device_through_the_relay_and_never_from_the_pipe()
        {
            var approvals = new ClaudeApprovalQuestions(new ClaudeApprovalBroker());
            var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), answers: Answerer()) { ReadOnly = () => probe.Reason, ClaudeApprovals = approvals };
            // Through RemoteAuthorization (pins off) as on a host, so the phone is a person by the relay's listing of its kind.
            using var authorization = new RemoteAuthorization(false, new TrustedPeerStore(Path.Combine(f.Root, "trust"), host.Key.Public, () => host.Relay.AccountId));
            host.Hub.Handler = authorization.Handler(service);
            var wait = approvals.Register(Id, "r-1", "Bash: git push", [])!;
            var question = approvals.For(Id)!.Id;

            var piped = await service.HandleAsync(new PipeChannel(), Ops.SessionAnswer, JsonSerializer.SerializeToElement(new { id = Id, question, request = Guid.NewGuid().ToString(), fields = new { decision = "approve" } }));
            var refused = Assert.IsType<AnswerResult>(piped);
            Assert.Equal((AnswerOutcome.Refused, AnswerService.AnswerRequiresPerson), (refused.Outcome, refused.Reason));
            Assert.False(wait.IsCompleted);

            var ch = await OpenAsync();
            Assert.Equal("delivered", (await AnswerAsync(ch, new { decision = "approve" }, question: question)).Outcome);
            Assert.Equal("allow", await wait.WaitAsync(Patience));
            Assert.Empty(injector.Plans);
        }

        [Fact]
        public async Task A_Claude_approval_answer_without_a_uuid_is_refused_and_one_delivered_takes_the_session_back_from_an_agent()
        {
            var approvals = new ClaudeApprovalQuestions(new ClaudeApprovalBroker());
            var drivers = new SessionDrivers();
            var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), answers: Answerer()) { ReadOnly = () => probe.Reason, ClaudeApprovals = approvals, Drivers = drivers };
            using var authorization = new RemoteAuthorization(false, new TrustedPeerStore(Path.Combine(f.Root, "trust"), host.Key.Public, () => host.Relay.AccountId));
            host.Hub.Handler = authorization.Handler(service);
            var wait = approvals.Register(Id, "r-1", "Bash: git push", [])!;
            var question = approvals.For(Id)!.Id;
            drivers.For(Id).ArmDriver(SessionDrivers.Agent, DateTimeOffset.UtcNow, "homeassistant:0f1e2d3c");
            var ch = await OpenAsync();

            Assert.Equal(("refused", "request must be a UUID"), await AnswerAsync(ch, new { decision = "approve" }, question: question, request: "7"));
            Assert.False(wait.IsCompleted);
            Assert.Equal(DriverKind.Agent, drivers.Shown(Id).Kind);

            Assert.Equal("delivered", (await AnswerAsync(ch, new { decision = "approve" }, question: question)).Outcome);
            Assert.Equal("allow", await wait.WaitAsync(Patience));
            Assert.Null(drivers.Shown(Id).Kind);
        }

        sealed class PipeChannel : IProtocolChannel
        {
            public string PeerId => "local-1234";
            public string PeerName => "agent";
            public string PeerKind => "local";
            public bool IsOpen => true;
            public Task Closed => Task.Delay(Timeout.Infinite);
            public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        }
    }
}
