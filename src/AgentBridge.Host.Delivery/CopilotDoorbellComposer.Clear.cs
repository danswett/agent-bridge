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
        return Wipe(session, p, state, fence, out var sent) switch
        {
            false => Refused("the input box or session changed; nothing was typed"),
            true => new(ClearInputOutcome.Cleared, Chars: state.Content.Length),
            null => new(ClearInputOutcome.Failed, sent ? "the input box did not read empty afterward" : "the clear may not have finished; look at the session"),
        };
    }

    // Chief S54 P0 (Dec 16, leads idle for hours behind "submit deferred reason=composerNotEmpty idle=true"): a ring or probe cut short
    // in the paste, or whose Enter the CLI never took, sat in an idle box with no key left to try, and every later delivery waited on it.
    // Its own words are cleared, with the person's clear keys and never Esc or Enter, only when a fresh read of the bound incarnation
    // (`incarnation`, a journal ring's, when given) shows an idle box holding on one exact row a start of `text`, the caller's own line.
    // More, other or longer words get no key. True: cleared and read empty; false: no key; null: unknown. Its keys take the final-effect
    // fence's fresh proof, as a recovered Enter does: a restart or one refused key loses the paste's anchor, and a clear must still end it.
    public bool? ClearOwn(string session, string text, Func<bool> fence, (int Pid, long StartedAt)? incarnation = null)
    {
        if (AgentBound(session) is ({ } bound, var agent)) { return AgentClearOwn(session, bound, agent, text, fence, incarnation); }
        if (Bound(session) is not ({ } now, { } p)) { return false; }
        if (incarnation is { } ring && (ring.Pid != p.Id || ring.StartedAt != p.StartedAt!.Value.UtcTicks)) { return false; }
        if (Read(p.Id) is not { State: { Main: true, Complete: true, Shell: false, Vim: CopilotVimMode.None or CopilotVimMode.Insert } state }
            || !SubmitGuard.Ready(now, state) || state.Content.Length == 0 || !Exact(state, state.Content) || !text.StartsWith(state.Content, StringComparison.Ordinal))
        { return false; }
        return Wipe(session, p, state, fence, out _, fresh: true);
    }

    // Ctrl+End then Ctrl+U on the exact box as read (one row: Ctrl+U takes only the cursor's line). False: no key; `sent`: the keys went.
    bool? Wipe(string session, SessionProcess p, CopilotInputBoxState state, Func<bool> fence, out bool sent, bool fresh = false)
    {
        sent = false;
        var footer = state.Rows[^1].Row + 1;
        var typed = Inject(p.Id, new KeySend("\u001b[1;5F\u0015", SubmitKey.None, 0, 0, state.Rows, [.. Mode(footer, state, held: true)]), Held(session, p, state, fence, paste: fresh));
        if (typed?.Status == InjectionStatus.NothingTyped) { return false; }
        owned.TryRemove(session, out _); entered.TryRemove(session, out _);
        if (typed?.Status != InjectionStatus.Typed) { return null; }
        sent = true;
        var started = Stopwatch.GetTimestamp();
        for (var empty = 0; Stopwatch.GetElapsedTime(started) < Redraw; Thread.Sleep(50))
        {
            empty = Read(p.Id)?.Empty == true ? empty + 1 : 0;
            if (empty == 2) { return true; }
        }
        return null;
    }

    // Binds a confirmation to the incarnation and its box as read, without sending the words.
    static string Digest(string session, SessionProcess p, string content) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{session}\n{p.Id}\n{p.StartedAt?.UtcTicks}\n{content}")))[..16];
}
