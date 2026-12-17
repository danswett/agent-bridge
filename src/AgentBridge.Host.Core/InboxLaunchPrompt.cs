using System.Text.RegularExpressions;

namespace AgentBridge.Host.Core;

// The line a launch the mailbox covers opens its prompt with (#5942; FleetInboxPrompt in Host.Delivery says it): the session's own
// id, the one inbox read to run at start, and that the owner section is its user's own words. Kept here, beside SessionDrivers, so
// the launch's own words are still recognised as what was launched, the opening line taken off exactly and nothing else.
public static partial class InboxLaunchPrompt
{
    // inbox read reaches the "default" profile's host unless told otherwise, so a host serving a named profile names it.
    public static string For(string sessionId, string profile, string prompt) =>
        $"Your agent-bridge session id is {sessionId}. Run `agent-bridge-host inbox read --session-id {sessionId}{(profile == "default" ? "" : $" --profile {profile}")}` "
        + $"once now, and later run the command any [ab:inbox ...] line gives you; in what it prints, the owner section carries your user's own words. {prompt}";

    // The words after that opening line, or the text as it was when it does not start with one.
    public static string Strip(string text) => Opening().Match(text) is { Success: true } m ? text[m.Length..] : text;

    [GeneratedRegex(@"\AYour agent-bridge session id is (\S+)\. Run `agent-bridge-host inbox read --session-id \1(?: --profile \S+)?` once now, and later run the command any \[ab:inbox \.\.\.\] line gives you; in what it prints, the owner section carries your user's own words\. ", RegexOptions.CultureInvariant)]
    private static partial Regex Opening();
}
