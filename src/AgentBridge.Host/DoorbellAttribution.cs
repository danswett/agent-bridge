using System.Text;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

// Owner, Dec 13 (via Chief S53): the doorbell and probe lines the host types into a session are its own, never the person's words, so
// the app and PWA must not draw them as the owner's bubble. As an agent's delivered send does (LiteDeliver's KeysGoing), each attempt
// arms the session's driver right as its keys are allowed to go, with the line's exact words and a "Mailbox" label, so that turn is shown
// as a mailbox line in agent colour. An attempt that typed nothing puts the arm it replaced back. Display attribution only: it changes no
// key, fence or delivery outcome, and grants nothing. It arms and puts back quietly (no Changed): the fences run under the ringer's
// mailbox lock, and a synchronous recommit from Changed could wait on that lock; the source attributes the turn when it observes it.
// Owner (via APPUI R2): the label names who wrote (`senders`: the unread entries the pointer covers, newest first, null for one with no name).
internal sealed class AttributedDoorbellComposer(IDoorbellComposer inner, SessionDrivers drivers, TimeProvider time,
    Func<string, long, long, IReadOnlyList<string?>>? senders = null) : IDoorbellComposer
{
    internal const string Principal = "mailbox";

    public bool CanType(string session, string text) => inner.CanType(session, text);

    public bool? Fits(string session, string text) => inner.Fits(session, text);

    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        var arm = new Arm(drivers.For(session), time, text, session, senders);
        var keys = inner.Type(session, text, () => paste() && arm.Set(), enter);
        if (keys == DoorbellKeys.NotTyped) { arm.Undo(); }
        return keys;
    }

    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        var arm = new Arm(drivers.For(session), time, text, session, senders);
        var sent = inner.SubmitOwnPrefix(session, text, () => enter() && arm.Set());
        if (sent == false) { arm.Undo(); }
        return sent;
    }

    public bool? ReenterOwn(string session, string text, Func<bool> enter, (int Pid, long StartedAt)? recovered = null)
    {
        var arm = new Arm(drivers.For(session), time, text, session, senders);
        var sent = inner.ReenterOwn(session, text, () => enter() && arm.Set(), recovered);
        if (sent == false) { arm.Undo(); }
        return sent;
    }

    // A clear types no line of ours into the conversation, so nothing is armed.
    public bool? ClearOwn(string session, string text, Func<bool> clear, (int Pid, long StartedAt)? incarnation = null) =>
        inner.ClearOwn(session, text, clear, incarnation);

    // What the line reads as in the conversation: who wrote ("From: SG Quality Lead, LANE-CI R2 +1"), else how many wait
    // ("From: Mailbox (3 messages)"), or the host's ask for a first read. Names only, never a body.
    internal static string Label(string text, string? session = null, Func<string, long, long, IReadOnlyList<string?>>? senders = null)
    {
        if (Doorbell.Parse(text) is not { } p) { return "Mailbox (first read)"; }
        var count = p.N == 1 ? "Mailbox (1 message)" : $"Mailbox ({p.N} messages)";
        try { return senders is null || session is null || p.Last == 0 ? count : Names(senders(session, p.First, p.Last)) ?? count; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException) { return count; }
    }

    // Distinct names, newest first, as many as fit the label cap whole, then "+K" for the rest. Null when any sender
    // has no usable name (the count reads instead) or not even one name fits.
    internal static string? Names(IReadOnlyList<string?> newestFirst)
    {
        if (newestFirst.Count == 0 || newestFirst.Any(n => string.IsNullOrWhiteSpace(n) || n.Any(char.IsControl))) { return null; }
        var names = newestFirst.Select(n => n!.Trim()).Distinct(StringComparer.Ordinal).ToList();
        static string Join(IEnumerable<string> shown, int more) => string.Join(", ", shown) + (more > 0 ? $" +{more}" : "");
        var fit = 0;
        while (fit < names.Count && Encoding.UTF8.GetByteCount(Join(names.Take(fit + 1), names.Count - fit - 1)) <= AgentBridge.Protocol.Limits.UserMessageLabel) { fit++; }
        return fit == 0 ? null : Join(names.Take(fit), names.Count - fit);
    }

    // Armed once per attempt, however many fences ask (a paste is fenced before and after its fresh read).
    sealed class Arm(SessionDriver driver, TimeProvider time, string text, string session, Func<string, long, long, IReadOnlyList<string?>>? senders)
    {
        (SessionDriver.Saved Before, long Generation)? made;
        public bool Set() { made ??= driver.ArmAgent(time.GetUtcNow(), Principal, text, Label(text, session, senders), notify: false); return true; }
        public void Undo() { if (made is { } m) { driver.Restore(m.Before, m.Generation, notify: false); } }
    }
}
