using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// ui.md 6.15 rule 8 (#7712): a refusal or failure in the person's words, with what to do next. Read
// only from what the host already says (its reason, and a code where it gives one); a reason not
// recognised is shown as the host wrote it, and none at all says so, never a guess.
public sealed partial class LaunchViewModel
{
    public enum Refusal { Other, NoFolder, NotOffered, Off }

    // The host's NotOffered ("model not offered by Desk: 'x' for Copilot; it offers …") and its older
    // "Unknown effort 'x' for Copilot; …" form. A value may hold an apostrophe ('Bob's work'), so its
    // closing quote is the one the host's suffix follows. A machine name may hold ": '" too, so the
    // name shown is taken off first; one that is not, with the value still in doubt, keeps the host's words.
    static readonly Regex NotOfferedReason = new(@"^(?<what>agent|workspace|profile|model|effort|context) not offered by (?<rest>.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline);
    static readonly Regex NotOfferedTail = new(@"^(?:: '(?<value>.*)')?(?: for [^;]*)?; it offers", RegexOptions.CultureInvariant | RegexOptions.Singleline);
    static readonly Regex NotOfferedGuess = new(@"^.*?(?<tail>(?:: '.*')?(?: for [^;]*)?; it offers.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline);
    static readonly Regex UnknownReason = new(@"^Unknown (?<what>agent|workspace|profile|model|effort|context) '(?<value>.*)'(?: for [^;]*?)?(?:;| -) ", RegexOptions.CultureInvariant);

    public static (Refusal Kind, string? Control, string? Value) Classify(string? reason, string? code, string? machineName = null)
    {
        // agents.launch.enabled off refuses only a launch giving the agent launch scope, with the same code: the host's words, not "off".
        if (reason is not null && reason.StartsWith("agent launch is off", StringComparison.Ordinal)) { return (Refusal.Other, null, null); }
        if (code == "kill-switch" || reason is not null && reason.StartsWith("launching is turned off", StringComparison.Ordinal))
        {
            return (Refusal.Off, null, null);
        }
        if (reason is null) { return (Refusal.Other, null, null); }
        if (reason.StartsWith("no workspace is approved", StringComparison.Ordinal)) { return (Refusal.NoFolder, "workspace", null); }
        if (NotOfferedReason.Match(reason) is { Success: true } n)
        {
            var rest = n.Groups["rest"].Value;
            var named = !string.IsNullOrEmpty(machineName) && rest.StartsWith(machineName, StringComparison.Ordinal)
                && NotOfferedTail.IsMatch(rest[machineName.Length..]);
            var tail = named ? rest[machineName!.Length..] : NotOfferedGuess.Match(rest) is { Success: true } g ? g.Groups["tail"].Value : null;
            if (tail is null || NotOfferedTail.Match(tail) is not { Success: true } t) { return (Refusal.Other, null, null); }
            var value = t.Groups["value"] is { Success: true, Length: > 0 } v ? v.Value : null;
            if (!named && value is not null && value.Contains("': '", StringComparison.Ordinal)) { return (Refusal.Other, null, null); }
            return (Refusal.NotOffered, n.Groups["what"].Value, value);
        }
        if (UnknownReason.Match(reason) is { Success: true } m)
        {
            return (Refusal.NotOffered, m.Groups["what"].Value, m.Groups["value"] is { Success: true, Length: > 0 } u ? u.Value : null);
        }
        return (Refusal.Other, null, null);
    }

    static string Refused(Delivery e, string? machineName)
    {
        var code = Result(e)?.Code;
        return Classify(e.Reason, code, machineName) switch
        {
            (Refusal.NoFolder, _, _) => $"Not launched: no approved folder on {NameOr(machineName, "this machine")}.",
            (Refusal.NotOffered, var what, var value) => $"Not launched: {NameOr(machineName)} doesn't offer {value ?? $"that {what}"}.",
            (Refusal.Off, _, _) => $"{NameOr(machineName)} isn't taking launches: {Sentence(e.Reason ?? "launching is off there")}",
            _ => e.Reason is { Length: > 0 } r ? $"Not launched: {Sentence(r)}" : $"Not launched: {NameOr(machineName)} gave no reason. Nothing was started.",
        };
    }

    static string Failed(Delivery e, string? machineName, string? agentLabel)
    {
        var agent = agentLabel ?? (e.Payload as LaunchRequest)?.Agent ?? "the agent";
        return Result(e)?.Code == "executableNotFound"
            ? $"Couldn't start {agent}: {NameOr(machineName)} couldn't find a program it needs to start it."
            : $"Couldn't start {agent}{(e.Reason is { Length: > 0 } f ? $": {Sentence(f)}" : ". Check at the machine.")}";
    }

    // The next step for a refusal of the last launch: choices read again (a folder approved or a value
    // dropped since they were), and a value no longer offered has its control focused.
    public event Action<string>? FocusRequested;

    void NextStep(Machine m, Delivery d)
    {
        var (kind, control, _) = Classify(d.Reason, Result(d)?.Code, lastName);
        // Only for the machine still shown on a page still open: nothing is opened or focused for one left.
        if (kind is not (Refusal.NoFolder or Refusal.NotOffered) || m != machine || !shown) { return; }
        _ = NextStepAsync(m, kind == Refusal.NotOffered ? control : null);
    }

    // Focus waits for the choices read again: a picker the new listing shows is there only once it is applied.
    async Task NextStepAsync(Machine m, string? control)
    {
        await RefreshAsync();
        if (control is null) { return; }
        ui.Post(() =>
        {
            if (m != machine || !shown) { return; }
            if (control is "profile" or "model" or "effort" or "context") { MoreOpen = true; }
            FocusRequested?.Invoke(control);
        });
    }

    static string NameOr(string? name, string fallback = "The machine") => string.IsNullOrEmpty(name) ? fallback : name;
}
