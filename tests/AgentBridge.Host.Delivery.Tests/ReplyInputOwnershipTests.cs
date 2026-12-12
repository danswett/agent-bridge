using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// r-0 (console-input-retirement.md): a session the shared gate names as inbox-owned never takes console input; any other is unchanged.
public sealed class ReplyInputOwnershipTests : IDisposable
{
    readonly Fixture f = new();

    public void Dispose() => f.Dispose();

    sealed class Owners(params string[] inbox) : IInputOwnership
    {
        public readonly List<string> Asked = [];
        public bool InboxOwns(string sessionId) { Asked.Add(sessionId); return inbox.Contains(sessionId); }
    }

    sealed class NoBridge : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class NoGuard : ITargetGuard { public string? Refuse(int processId) => null; }
    sealed class Untouched : IConsoleInjector
    {
        public int Calls;
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("an inbox-owned session must never be typed into");
        }
    }

    [Fact]
    public async Task An_inbox_owned_session_is_refused_console_retired_before_anything_is_typed_or_remembered()
    {
        var session = Guid.NewGuid().ToString();
        f.CopilotSession(session, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var (injector, owners) = (new Untouched(), new Owners(session));
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = owners });
        var request = new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello" };

        var result = await replies.ReplyAsync(request);

        Assert.Equal((AnswerOutcome.Refused, IInputOwnership.ConsoleRetired), (result.Outcome, result.Reason));
        Assert.Equal((0, session), (injector.Calls, Assert.Single(owners.Asked)));
        Assert.Equal(result, await replies.ReplyAsync(request)); // asked again, the gate answers again: nothing remembered from the console path
        Assert.Equal(0, injector.Calls);
    }
}
