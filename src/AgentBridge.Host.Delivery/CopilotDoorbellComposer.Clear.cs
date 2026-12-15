using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// Owner P0 (Dec 14): the person's remote clear of a Copilot input box, through this one guard. Ctrl+End then Ctrl+U, as the
// reply path's #804 clear; never Esc, which can cancel a turn or rewind one (#6199). Without a confirmation the box must hold
// exactly one row that `doorbell` owns; anything else answers Confirm with a digest of this incarnation's box and its length.
internal sealed partial class CopilotDoorbellComposer
{
    static ClearInputResult Refused(string why) => new(ClearInputOutcome.Refused, why);

    public ClearInputResult Clear(string session, Func<string, bool> doorbell, string? confirm, Func<bool> fence)
    {
        if (AgentBound(session) is not null) { return Refused("only a Copilot session's input box is cleared from here; clear it at the machine"); }
        if (Bound(session) is not ({ } now, { } p)) { return Refused("the session has no current console"); }
        if (Read(p.Id) is not { State: { Main: true, Complete: true, Shell: false, Vim: CopilotVimMode.None or CopilotVimMode.Insert } state } screen)
        { return Refused("the input box could not be read safely"); }
        if (screen.Empty == true) { return new(ClearInputOutcome.Empty); }
        if (!SubmitGuard.Ready(now, state)) { return Refused("the session is busy or asking; nothing was typed"); }
        // Ctrl+U takes only the cursor's line, so a box of more than one row is never partly cleared (ReplyService.Clear's rule).
        if (state.Lines != 1) { return Refused("the input box holds more than one line; clear it at the machine"); }
        var digest = Digest(session, p, state.Content);
        if (!doorbell(state.Content) && confirm != digest)
        {
            return confirm is null ? new(ClearInputOutcome.Confirm, Confirm: digest, Chars: state.Content.Length)
                : new(ClearInputOutcome.Confirm, "the input box changed since it was confirmed; nothing was typed", digest, state.Content.Length);
        }
        var footer = state.Rows[^1].Row + 1;
        var typed = Inject(p.Id, new KeySend("\u001b[1;5F\u0015", SubmitKey.None, 0, 0, state.Rows, [.. Mode(footer, state, held: true)]), Held(session, p, state, fence));
        if (typed?.Status == InjectionStatus.NothingTyped) { return Refused("the input box or session changed; nothing was typed"); }
        owned.TryRemove(session, out _); entered.TryRemove(session, out _);
        if (typed?.Status != InjectionStatus.Typed) { return new(ClearInputOutcome.Failed, "the clear may not have finished; look at the session"); }
        var started = Stopwatch.GetTimestamp();
        for (var empty = 0; Stopwatch.GetElapsedTime(started) < Redraw; Thread.Sleep(50))
        {
            empty = Read(p.Id)?.Empty == true ? empty + 1 : 0;
            if (empty == 2) { return new(ClearInputOutcome.Cleared, Chars: state.Content.Length); }
        }
        return new(ClearInputOutcome.Failed, "the input box did not read empty afterward");
    }

    // Binds a confirmation to the incarnation and its box as read, without sending the words.
    static string Digest(string session, SessionProcess p, string content) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{session}\n{p.Id}\n{p.StartedAt?.UtcTicks}\n{content}")))[..16];
}
