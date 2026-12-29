namespace AgentBridge.App.Core;

// The Fleet name box's suggestion and duplicate check (ui.md 6.15 rule 5, #7713). A new session's box starts with a name made from its agent and
// workspace, past every name a live session holds as the roster last read says, and every name this page has sent since. The person may edit or
// clear it; an edit stays until a launch takes it. The host checks again: the roster may be absent (read only while the Fleet page is shown) or old.
public sealed partial class LaunchViewModel
{
    const int MaxFleetName = 64;
    // Whether the person typed in the box since it was last suggested; a suggestion never overwrites that.
    bool fleetNameEdited;
    bool suggesting;
    // The agent and workspace the box was last suggested for: a redraw for the same pair leaves it as it is.
    string? suggestedFor;
    // Names this page's launches took, until the roster lists them.
    readonly HashSet<string> sentFleetNames = new(StringComparer.Ordinal);

    // Said under the box while its name can't be launched. The name is checked as typed: a space at either end is refused, not trimmed.
    public string FleetNameError => ShowFleetName && !string.IsNullOrWhiteSpace(fleetName) && FleetNameProblem(fleetName) is { } p ? Sentence(p) : "";

    public string FleetNamesOffText => options?.FleetNames == false && Resumed is null && Brought is null ? $"Fleet names are off on {Name}." : "";

    IReadOnlySet<string> TakenFleetNames()
    {
        var taken = new HashSet<string>(main.LiveFleetNames(), StringComparer.Ordinal);
        // Once the roster lists a sent name it alone says, so the name is free again when that session leaves it. Every roster read calls this, so
        // the prune happens however the box stands.
        sentFleetNames.ExceptWith(taken);
        taken.UnionWith(sentFleetNames);
        return taken;
    }

    string? FleetNameProblem(string name) =>
        name.StartsWith(' ') || name.EndsWith(' ') ? "a fleet name has no space at either end"
        : !ValidFleetName(name) ? "a fleet name is 1 to 64 letters, digits, spaces or _.+()- characters"
        : TakenFleetNames().Contains(name) ? $"a live session is already named {name}; pick another fleet name" : null;

    void SuggestFleetName()
    {
        if (!ShowFleetName || options is null || InspectOnly || agent is null || fleetNameEdited) { return; }
        var key = $"{agent.Value}\n{workspace?.Value}";
        if (key == suggestedFor) { return; }
        suggestedFor = key;
        var label = AgentOf(agent.Value)?.Label ?? agent.Label;
        suggesting = true;
        try { FleetName = Suggestion(label, workspace?.Value, TakenFleetNames()) ?? ""; }
        finally { suggesting = false; }
    }

    // "<agent> <workspace>", kept to the host's characters, then " 2" to " 99" past a taken name; none when all are taken.
    internal static string? Suggestion(string agentLabel, string? workspace, IReadOnlySet<string> taken)
    {
        var chars = $"{agentLabel} {workspace}".Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '(' or ')' or '-' ? c : ' ');
        var stem = string.Join(' ', new string([.. chars]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        stem = stem[..Math.Min(stem.Length, MaxFleetName - 3)].Trim();
        if (stem.Length == 0) { return null; }
        if (!taken.Contains(stem)) { return stem; }
        for (var i = 2; i <= 99; i++)
        {
            if (!taken.Contains($"{stem} {i}")) { return $"{stem} {i}"; }
        }
        return null;
    }

    // A started launch holds its name now: the box, if it still shows it, gets a fresh suggestion past it. A launch sent with none took the
    // clear the same way: a box still blank is suggested again. Typed since the launch went, the box stays.
    void FleetNameWent(string? held)
    {
        if (held is not null) { sentFleetNames.Add(held); }
        if (fleetName == (held ?? ""))
        {
            suggesting = true;
            try { FleetName = ""; }
            finally { suggesting = false; }
            fleetNameEdited = false;
            suggestedFor = null;
            SuggestFleetName();
        }
        Raise(nameof(FleetNameError));
    }
}