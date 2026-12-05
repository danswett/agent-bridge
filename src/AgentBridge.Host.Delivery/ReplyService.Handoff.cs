using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

public sealed partial class ReplyService
{
    async Task<InjectionResult> InjectHandoffAsync(string session, int pid, KeyPlan keys, string words, bool requireIdle, bool allowBackgroundWait)
    {
        var pasted = await injector.InjectAsync(pid, keys with { Sends = [keys.Sends[0]] });
        if (pasted.Status != InjectionStatus.Typed) { return pasted; }
        var (_, _, _, box) = await InputBoxAsync(pid);
        var noTurn = box is not null && CopilotInputBoxReader.Narrow(new(box.Rows, box.Content));
        if (box is not { Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal }
            || noTurn && box.Working
            || requireIdle && (source.GetForDelivery(session) is not { } live || !SubmitGuard.Ready(live, box, allowBackgroundWait))
            || !Holds(box.Content, words))
        { return pasted with { Status = InjectionStatus.Interrupted, Detail = WorkerInjector.ScreenChangedPartway }; }

        var footerShift = box.Rows[^1].Row - keys.Sends[0].Expect![^1].Row;
        var submit = keys.Sends[1] with
        {
            Expect = box.Rows,
            Checks =
            [
                .. keys.Sends[1].Checks!.Select(c => c with
                { Row = c.Kind == ScreenCheck.NotStartingWith ? box.Rows[1].Row : c.Row + footerShift }),
                .. requireIdle ? SubmitGuard.IdleChecks(box, box.Rows[^1].Row + 1) : Array.Empty<ScreenRowCheck>(),
                .. noTurn ? [new ScreenRowCheck(box.Rows[^1].Row + 1, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
            ],
        };
        var result = (await injector.InjectAsync(pid, keys with { Sends = [submit] })) with { TextWritten = pasted.TextWritten, TextFingerprint = pasted.TextFingerprint };
        return result.Status == InjectionStatus.Typed ? result : result with
        {
            Status = InjectionStatus.Interrupted,
            Detail = result.Detail is WorkerInjector.ScreenChanged or WorkerInjector.ScreenChangedPartway
                ? WorkerInjector.ScreenChangedPartway : result.Status == InjectionStatus.NothingTyped
                    ? "the final delivery check stopped Enter after the reply text was pasted; no further keys will be typed"
                    : "the Enter attempt ended after the reply text was pasted; submission is uncertain and no further keys will be typed",
        };
    }

    internal static bool Holds(string content, string words)
    {
        var remaining = words.AsSpan();
        foreach (var row in content.Split('\n'))
        {
            if (!remaining.StartsWith(row, StringComparison.Ordinal)) { return false; }
            // The screen reader removes renderer padding at wrap edges only, not spaces inside a row.
            remaining = remaining[row.Length..].TrimStart(' ');
        }
        return remaining.Length == 0;
    }

    Func<Task<string?>> ResumeHandoff(Session session, ReplyRequest request, KeyPlan keys, string words, InjectionResult write)
    {
        var recovery = new HandoffRecovery(words, write, () => InputBoxAsync(session.ProcessId!.Value),
            plan => injector.InjectAsync(session.ProcessId!.Value, plan),
            () => gate.WorkersExited && keys.Proceed is { } fence && fence() is null && source.GetForDelivery(session.Id) is { Status: SessionStatus.Idle, Question: null },
            request.Request, log);
        return async () =>
        {
            var key = Guid.Parse(request.Request);
            if (!gate.TryClaim(session.Id, key)) { return "composer-unverified"; }
            try
            {
                await gate.WaitToTypeAsync();
                try { return gate.WorkersExited ? await recovery.TryAsync() : "composer-unverified"; }
                finally { gate.DoneTyping(); }
            }
            finally { gate.Release(session.Id, key); }
        };
    }
}
internal sealed class HandoffRecovery(string words, InjectionResult write, Func<Task<SubmitScreen>> read, Func<KeyPlan, Task<InjectionResult>> inject, Func<bool> current, string request, Action<string> log)
{
    string? owned = (write.SubmitWritten ?? write.EnterWritten) == false && write.TextWritten is > 0
        && write.TextWritten <= words.Length && write.TextFingerprint == InjectionResult.Fingerprint(words[..write.TextWritten.Value])
            ? words[..write.TextWritten.Value] : null;
    bool attempted, foreign;
    public async Task<string?> TryAsync()
    {
        var screen = await read();
        if (screen.Box is not null) { owned = null; return null; }
        if (screen.State is not { Main: true, Complete: true, Shell: false,
            Vim: not Copilot.CopilotVimMode.Normal, Content.Length: > 0 } box || !current())
        { owned = null; return "composer-unverified"; }
        if (owned is null || attempted) { return foreign ? "foreign-draft" : "composer-unverified"; }
        if (!ReplyService.Holds(box.Content, owned))
        { owned = null; foreign = true; return "foreign-draft"; }
        if (box.Working) { return "composer-unverified"; }
        var footer = box.Rows[^1].Row + 1;
        var plan = new KeyPlan([new KeySend("", SubmitKey.Enter, 0, 0, box.Rows,
        [
            new(footer, ScreenCheck.WithAny, Copilot.CopilotInputBoxReader.FooterSigns),
            new(footer, ScreenCheck.WithoutParts, Copilot.CopilotInputBoxReader.UnsafeFooter),
            new(footer, ScreenCheck.WithNone, Copilot.CopilotInputBoxReader.TurnSigns),
            new(footer + 1, ScreenCheck.BlankFrom, []),
            new(box.Rows[1].Row, ScreenCheck.NotStartingWith, Copilot.CopilotInputBoxReader.Bang),
        ])]) { Proceed = () => current() ? null : "recovery authority changed" };
        attempted = true;
        if ((await inject(plan)).Status == InjectionStatus.Typed) { log($"lane recovered {request}"); }
        return "composer-unverified";
    }
}
