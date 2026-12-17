using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// A prompt the person didn't type (#489, ui.md §6.4): a schedule's, another agent's, or one the
// host knows only as not the person's (activity.userMessageFrom). It is never drawn as the
// person's bubble, but as a line of its own in agent colour, collapsed; the person's own prompt,
// is unchanged. A strict old envelope without provenance is only a neutral, unverified hint.
// The PWA's
// pwa/js/prompt-origin.js follows the same rules, case for case.
//   Schedule: a clock, then the label line's facts ("Scheduled prompt", "#4", "same as last time").
//   Driven: the driven-badge diamond (an agent's, or other).
//   By: secondary text after the facts (the agent driving, when the host knows).
//   Spoken: what the label reads as aloud, before the disclosure's words.
//   Preview: the prompt on one line, for the two-line preview; Text: all of it, for Show prompt.
// Every word an agent chose has gone through Fact or HiddenText.Reveal: no hidden or bidi
// character is drawn as nothing, and no label can read as the person's or the main agent's.
public sealed record PromptOrigin(UserMessageFrom From, IReadOnlyList<string> Facts, string? By, string Spoken, bool Repeat, string Text, string Preview)
{
    // The protocol's cap on userMessageLabel, held here too: an agent's text, from a host that
    // might not.
    public const int LabelMaxBytes = 64;

    public bool Schedule => From == UserMessageFrom.Schedule;
    public bool HasText => Text.Length > 0;
    public bool Unverified { get; init; }
    public string Label => string.Join(" · ", Facts);

    // The disclosure's name (ui.md §9): whose prompt, then the words on it, "Scheduled prompt 4,
    // Show prompt"; the Expander says collapsed or expanded after it. The words shown stay in the
    // name (WCAG 2.5.3, label in name), and the state is said once.
    public string DisclosureName(bool open) => $"{Spoken}, {(open ? "Hide prompt" : "Show prompt")}";

    // The prompt of a turn in the stored conversation, drawn as the live one is (#1611); the
    // session's driver isn't known of an earlier turn, so no "by".
    public static PromptOrigin? OfHistory(HistoryPrompt? prompt, bool allowLegacy = true, TurnKind? kind = null, Func<string, string?>? machineNameOf = null) => prompt is { Text.Length: > 0 } || kind is TurnKind.Notification or TurnKind.Scheduled
        ? Build(FromOf(prompt?.From, kind), prompt?.Text ?? "", Named(prompt?.Label, prompt?.From, machineNameOf), null, false,
            allowLegacy && prompt?.From is null && prompt?.Label is null && kind is not (TurnKind.Notification or TurnKind.Scheduled), kind)
        : null;

    public static PromptOrigin? Of(Session s, bool repeat = false, Func<string, string?>? machineNameOf = null)
    {
        var a = s.Activity;
        var by = s.Driver == DriverKind.Agent ? s.DriverPrincipal : null;
        return string.IsNullOrEmpty(a.UserMessage) && a.Kind is not (TurnKind.Notification or TurnKind.Scheduled) ? null
            : Build(FromOf(a.UserMessageFrom, a.Kind), a.UserMessage ?? "", Named(a.UserMessageLabel, a.UserMessageFrom, machineNameOf), by, repeat,
                a.UserMessageFrom is null && a.UserMessageLabel is null && a.Kind is not (TurnKind.Notification or TurnKind.Scheduled), a.Kind);
    }

    // The host labels an agent's message "<session> on <machine>" with the sender's relay device id, cut to the label's
    // 64 bytes, so often only its start. The person reads the name the app shows for that machine; an id it does not
    // know stays as it is.
    static string? Named(string? label, UserMessageFrom? from, Func<string, string?>? machineNameOf)
    {
        if (from != UserMessageFrom.Agent || machineNameOf is null || label is null) { return label; }
        var at = label.LastIndexOf(" on ", StringComparison.Ordinal);
        return at > 0 && machineNameOf(label[(at + 4)..].Trim()) is { Length: > 0 } name ? $"{label[..at]} on {name}" : label;
    }

    internal static UserMessageFrom FromOf(UserMessageFrom? from, TurnKind? kind) => from ?? kind switch
    {
        TurnKind.Notification => UserMessageFrom.Notification,
        TurnKind.Scheduled => UserMessageFrom.Schedule,
        _ => UserMessageFrom.Person,
    };

    // The line the host types ahead of another agent's message (LiteDeliver.Frame):
    //   [Slipgates · from an agent on DESK · session s-9 · request r-1 · not typed by your user] words
    // The session and request are optional. The host strips brackets and middle dots from the
    // fields and neutralises a second "[Slipgates" in the words, so only the first line can be it.
    static readonly Regex Envelope = new(
        $@"^\[{Regex.Escape(Product.Name)} · from an agent on ([^\]·]+)(?: · session ([^\]·]+))?(?: · request [^\]·]+)? · not typed by your user\] ?(.*)\z",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);
    const int SessionMaxBytes = 32;
    const int MachineMaxBytes = 28;

    // The sender, as "<session> on <machine>" ("an agent on <machine>" with no session), and the
    // words of a relayed message; null for text without a readable envelope (the person's own, or
    // one naming no machine). Each part is cleaned and capped like any agent label.
    internal static (string Label, string Body)? Relay(string message)
    {
        if (Envelope.Match(message) is not { Success: true } m) { return null; }
        var machine = Fact(m.Groups[1].Value, MachineMaxBytes);
        if (machine.Length == 0) { return null; }
        var session = m.Groups[2].Success ? Fact(m.Groups[2].Value, SessionMaxBytes) : "";
        return (Fact($"{(session.Length == 0 ? "an agent" : session)} on {machine}"), m.Groups[3].Value);
    }

    static PromptOrigin? Build(UserMessageFrom from, string message, string? label, string? driver, bool repeat, bool legacy, TurnKind? kind)
    {
        // What the person reads: the host's delivery headers are not words of the prompt (DeliveryEnvelope.ForDisplay).
        message = DeliveryEnvelope.ForDisplay(message);
        var relay = from == UserMessageFrom.Agent || legacy ? Relay(message) : null;
        if (legacy && relay is { } hint)
        {
            var original = HiddenText.Reveal(message);
            var claim = $"Unverified sender: {hint.Label}";
            return new(UserMessageFrom.Other, [claim], null, DelegateLabel.Aloud(claim), false, original,
                string.Join(' ', original.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))) { Unverified = true };
        }
        if (from == UserMessageFrom.Person) { return null; }
        if (relay is { } verified) { message = verified.Body; }
        var text = HiddenText.Reveal(message);
        var preview = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        switch (from)
        {
            case UserMessageFrom.Schedule:
                var name = ScheduleName(label);
                var scheduled = kind == TurnKind.Scheduled ? "Scheduled" : "Scheduled prompt";
                var facts = new List<string> { scheduled };
                if (name is not null) { facts.Add(name); }
                if (repeat) { facts.Add("same as last time"); }
                return new(from, facts, null, DelegateLabel.Aloud(name is null ? scheduled : $"{scheduled} {name.TrimStart('#')}"), repeat, text, preview);
            case UserMessageFrom.Notification:
                return new(from, ["Notification"], null, "Notification", false, text, preview);
            case UserMessageFrom.Agent:
                var by = driver is not null && Fact(driver, 128) is { Length: > 0 } p ? p : null;
                var sender = Fact(label);
                var agentLabel = sender.Length == 0 ? "Sent by an agent" : $"From: {sender}";
                var spoken = sender.Length == 0 ? "Prompt sent by an agent" : $"Prompt sent by an agent, From: {DelegateLabel.Aloud(sender)}";
                return new(from, [agentLabel], by, spoken, false, text, preview);
            default:
                return new(UserMessageFrom.Other, ["Automatic prompt"], null, "Automatic prompt", false, text, preview);
        }
    }

    // A schedule's label as drawn: "#4" for a number, and anything else in quotes, so no label of
    // an agent's reads as words of the line's own ("Scheduled prompt · “Main agent”"), whatever
    // letters it draws.
    internal static string? ScheduleName(string? raw)
    {
        var label = Fact(raw);
        return label.Length == 0 ? null : label.All(char.IsAsciiDigit) ? $"#{label}" : DelegateLabel.Quoted(label);
    }

    // An agent's short text, drawn as a fact on a label line: nothing hidden or steering, on one
    // line, no middle dot of its own (which would add a fact: "4 · same as last time"), and cut to
    // max UTF-8 bytes at a whole character, the ellipsis included.
    public static string Fact(string? text, int max = LabelMaxBytes)
    {
        var clean = DelegateLabel.WithoutDots(DelegateLabel.Clean(text, int.MaxValue));
        if (Encoding.UTF8.GetByteCount(clean) <= max) { return clean; }
        var b = new StringBuilder();
        var e = StringInfo.GetTextElementEnumerator(clean);
        while (e.MoveNext())
        {
            var g = e.GetTextElement();
            if (Encoding.UTF8.GetByteCount(b + g + "…") > max) { break; }
            b.Append(g);
        }
        return b.ToString().TrimEnd() + "…";
    }
}

// What a session's view remembers of its prompts, to fold a schedule's repeats and date them. A
// session carries only its latest prompt, so "the same as last time" is what this view saw. A new
// prompt is one whose words or sender changed, or, with the same words, a finished turn more than
// this view saw once that prompt had settled (been seen idle, its own turn counted). turnCount is
// read only while idle, where it is every prompt sent; while a turn runs it can be one less or
// not (a turn no prompt started, such as Claude's for a notice, takes none off). So a schedule
// sending the same text again shows once its turn is done, and turns that end before a prompt
// has settled are never put down to it, since they can be its own or an earlier prompt's whose end
// this view missed. It repeats when its schedule's previous prompt, seen here, had the same text.
// Seen for the first time, nothing is folded: a wrong "same as last time" would hide a prompt
// that changed. Its age is when its turn began (statusSince when it started running, seen here);
// a prompt first seen after its turn has no age to show. pwa/js/prompt-origin.js, case for case.
public sealed class PromptMemory
{
    // The prompt shown.
    (UserMessageFrom From, string? Label, string Text)? current;
    bool repeat;
    bool settled;
    DateTimeOffset? at;
    // The most turns seen finished, while idle; whether the session ran when last seen; the turn
    // count last seen, in any state; and the turns seen beginning, each with the count it ran at,
    // until a turn's end is accounted for.
    int? idle;
    bool wasRunning;
    int? lastCount;
    readonly List<(int? Count, DateTimeOffset At)> starts = [];
    readonly Dictionary<string, string> bySchedule = [];

    public readonly record struct Seen(bool Repeat, DateTimeOffset? At, bool Fresh);

    public Seen Observe(Session s)
    {
        var a = s.Activity;
        var from = PromptOrigin.FromOf(a.UserMessageFrom, a.Kind);
        var text = a.UserMessage;
        var running = s.Status is SessionStatus.Working or SessionStatus.Waiting;
        int? count = a.TurnCount is >= 0 and int c ? c : null;
        // A turn begins when the session starts running, not at a question answered or a resume
        // within it; and when the count rises while it runs, its idle between missed here. That
        // later turn can be a prompt's or one no prompt started (Claude's for a notice), which only
        // the count at its end tells apart.
        var later = wasRunning && count > lastCount;
        if (running && (!wasRunning || later))
        {
            if (starts.Count == 16) { starts.RemoveAt(0); }
            starts.Add((count, s.StatusSince));
        }
        wasRunning = running;
        if (count is not null) { lastCount = count; }
        // A host that omits the words (SessionBudget can) says nothing of which prompt this is: the
        // one shown stays it, and the turns that end meanwhile wait to be put down to the words
        // that return.
        if (text is null) { return new(false, null, false); }
        int? turns = s.Status == SessionStatus.Idle && a.TurnCount is >= 0 and int n ? n : null;
        var more = 0;
        if (turns is { } t)
        {
            if (idle is { } before) { more = Math.Max(0, t - before); }
            idle = Math.Max(idle ?? -1, t);
        }
        // The latest prompt's turn ran one short of every prompt counted at its end; a turn seen at
        // any other count wasn't its, and with none, its start wasn't seen.
        DateTimeOffset? began = turns is { } done && starts.FindLast(x => x.Count == done - 1) is { Count: not null } match ? match.At : null;
        if (turns is not null) { starts.Clear(); }
        DateTimeOffset? when;
        bool nowSettled;
        var key = (from, a.UserMessageLabel, text);
        if (current != key)
        {
            when = running ? s.StatusSince : null;
            // Seen idle, its own turn is among those counted.
            nowSettled = turns is not null;
        }
        else
        {
            if (!settled || more == 0)
            {
                if (turns is not null) { settled = true; }
                return new(repeat, at, false);
            }
            // The same words sent again, its turn over now: dated by when that turn began.
            when = began;
            nowSettled = true;
        }
        repeat = false;
        if (from == UserMessageFrom.Schedule)
        {
            // By the label as drawn: two an agent wrote apart but drawn alike are one to the person,
            // and "same as last time" means the words last shown under it.
            var label = $"{from}\n{PromptOrigin.ScheduleName(a.UserMessageLabel)}";
            repeat = bySchedule.TryGetValue(label, out var last) && last == text;
            bySchedule[label] = text;
        }
        at = when;
        settled = nowSettled;
        var fresh = current is not null;
        current = key;
        return new(repeat, at, fresh);
    }
}
