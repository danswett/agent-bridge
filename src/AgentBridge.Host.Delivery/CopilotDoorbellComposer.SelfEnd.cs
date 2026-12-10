using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal sealed partial class CopilotDoorbellComposer
{
    internal static async Task<(InjectionResult Typing, bool UncertainEnter, string? Refusal)> EndSelfAsync(
        IConsoleInjector injector, AgentKind agent, int pid, Func<string?> proceed,
        Func<Exception, InjectionResult> failed, CancellationToken cancellationToken)
    {
        async Task<InjectionResult> InjectAsync(KeyPlan keys)
        {
            try { return await injector.InjectAsync(pid, keys, cancellationToken); }
            catch (Exception e) { return failed(e); }
        }

        async Task<(CopilotInputBox? Box, CopilotInputBoxState? State)> ReadBoxAsync()
        {
            ConsoleScreen? screen = null;
            try { screen = agent == AgentKind.Copilot ? await injector.ReadScreenAsync(pid, cancellationToken) : null; }
            catch (Exception e) when (e is not OperationCanceledException || cancellationToken.IsCancellationRequested) { }
            // A read that finishes after the deadline cannot authorize an Enter.
            if (cancellationToken.IsCancellationRequested) { return default; }
            return screen?.Rows is { } rows && CopilotInputBoxReader.Read(rows) is var read ? (read.Box, read.State) : default;
        }

        static ScreenRowCheck[] Mode(CopilotInputBox box)
        {
            var footer = box.Rows[^1].Row + 1;
            return
            [
                new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                .. CopilotInputBoxReader.Narrow(box) ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
                new(footer + 1, ScreenCheck.BlankFrom, []),
            ];
        }

        if ((await ReadBoxAsync()).Box is not { Empty: true } box)
        {
            return (new(InjectionStatus.NothingTyped, "composer-unverified"), false,
                "the session's input box is not empty or could not be read; nothing was done");
        }
        var typing = await InjectAsync(new KeyPlan(
            [new KeySend("/exit", false, 0, CopilotPlanner.ReplyEnterDelayMs, box.Rows, Mode(box))])
            { Proceed = proceed, Final = proceed });
        if (typing.Status != InjectionStatus.Typed) { return (typing, false, null); }

        // The command menu can relocate the box. Submit only a fresh, exact /exit in a safe mode.
        if ((await ReadBoxAsync()).State is not { Lines: 1, Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal } state
            || !ReplyService.Exact(state, "/exit"))
        {
            return (typing, false,
                "the session's input box changed or could not be read after /exit was typed, so it was not submitted; nothing was ended");
        }
        var exit = new CopilotInputBox(state.Rows, state.Content);
        typing = await InjectAsync(new KeyPlan(
            [new KeySend("", true, 0, 0, exit.Rows, [.. Mode(exit), new(exit.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)])])
            { Proceed = proceed, Final = proceed });
        return (typing, typing.Status == InjectionStatus.Interrupted, null);
    }
}
