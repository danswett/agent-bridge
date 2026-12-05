using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Windows;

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
            || requireIdle && (source.Get(session) is not { } live || !SubmitGuard.Ready(live, box, allowBackgroundWait))
            || !Holds(box.Content, words))
        { return new(InjectionStatus.Interrupted, WorkerInjector.ScreenChangedPartway); }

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
        var result = await injector.InjectAsync(pid, keys with { Sends = [submit] });
        return result.Status == InjectionStatus.Typed ? result : result with
        {
            Status = InjectionStatus.Interrupted,
            Detail = result.Detail is WorkerInjector.ScreenChanged or WorkerInjector.ScreenChangedPartway
                ? WorkerInjector.ScreenChangedPartway : result.Status == InjectionStatus.NothingTyped
                    ? "the final delivery check stopped Enter after the reply text was pasted; no further keys will be typed"
                    : "the Enter attempt ended after the reply text was pasted; submission is uncertain and no further keys will be typed",
        };
    }

    static bool Holds(string content, string words)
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
}
