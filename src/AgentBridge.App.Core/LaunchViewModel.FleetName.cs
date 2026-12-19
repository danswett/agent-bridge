using System.Text;

namespace AgentBridge.App.Core;

// ui.md 6.15 rule 5 (#7713): the Fleet name box holds a suggestion from the agent and workspace ("Copilot Bridge", " 2" when that name
// is taken) until the person edits or clears it; no redraw replaces what they did. Taken: a name the cached Fleet roster publishes, a
// session title on a machine this app holds, or a name it launched with; only the roster's names are refused. No read of its own: the
// host stays the authority. Nothing is suggested for a machine with named launches off.
public sealed partial class LaunchViewModel
{
    string fleetName = "";
    bool fleetNameEdited;
    // Names this app launched sessions with: not suggested again, though their sessions may not be listed yet.
    readonly HashSet<string> launchedNames = new(StringComparer.Ordinal);

    // The Fleet name box: the name agents find the new session by (fleet tools, messaging). A headless session gets no other: its title is
    // its first prompt until it has one. A new session only; blank sends nothing. The host checks the rule and duplicates again.
    public string FleetName
    {
        get => fleetName;
        set
        {
            if (!Set(ref fleetName, value ?? "")) { return; }
            fleetNameEdited = true;
            Raise(nameof(FleetNameError));
        }
    }

    public bool ShowFleetName => Resumed is null && Brought is null;

    // Under the box and tied to it: why this name would be refused.
    public string FleetNameError => ShowFleetName && fleetName.Trim() is { Length: > 0 } n ? FleetNameProblem(n) ?? "" : "";

    string? FleetNameProblem(string name) =>
        !ValidFleetName(name) ? "A fleet name is 1 to 64 letters, digits, spaces or _.+()- characters."
        : Listed(name) ? $"A live session is already named {name}." : null;

    // A name is refused under the box only when positively held: published for a current session by the Fleet roster this app last
    // read (a title may be the conversation's own). Session titles and names this app launched with only steer the suggestion.
    bool Listed(string name) => main.RosterNames.Contains(name);

    // A roster read: what is said under the box follows it, whatever the person typed.
    void FleetNamesRead()
    {
        SuggestFleetName();
        Raise(nameof(FleetNameError));
    }

    // A machine with named launches off (fleetNames.launchRule) refuses any fleet name: nothing is suggested for it.
    bool NamesOff => machine?.Host.Status?.Settings.FleetLaunchRule == "off";

    void SuggestFleetName()
    {
        if (fleetNameEdited || options is null) { return; }
        var suggested = ShowFleetName && !NamesOff && AgentOf(agent?.Value)?.Label is { } label ? Unique(Clean($"{label} {workspace?.Value}")) : "";
        if (suggested == fleetName) { return; }
        fleetName = suggested;
        Raise(nameof(FleetName));
        Raise(nameof(FleetNameError));
    }

    // A launch that started holds its name now: the box is suggested afresh, past it.
    void FleetNameWent(string sent)
    {
        launchedNames.Add(sent);
        if (fleetName.Trim() != sent) { return; }
        fleetNameEdited = false;
        fleetName = "";
        SuggestFleetName();
        Raise(nameof(FleetName));
    }

    // The host's characters only, as words; room is kept for a " 99".
    static string Clean(string text)
    {
        var s = new StringBuilder();
        foreach (var c in text) { s.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '(' or ')' or '-' ? c : ' '); }
        var words = string.Join(' ', s.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words.Length <= 61 ? words : words[..61].TrimEnd();
    }

    string Unique(string name)
    {
        if (name.Length == 0) { return ""; }
        bool Taken(string n) => launchedNames.Contains(n) || Listed(n) || main.AllMachines.Any(m => m.Host.Sessions.All.Any(s => s.Title == n));
        if (!Taken(name)) { return name; }
        for (var i = 2; i < 100; i++) { if ($"{name} {i}" is var next && !Taken(next)) { return next; } }
        return "";
    }
}
