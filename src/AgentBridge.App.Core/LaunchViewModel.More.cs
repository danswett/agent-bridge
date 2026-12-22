using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// The short form's More options (ui.md 6.15 rule 1, #7719): one disclosure for Resume, Profile, Model, Effort, Context, Permissions,
// Headless, May start agents and Role, closed the first time and remembered open or closed for every machine (the app's preferences).
// While it is closed, a choice in it that differs from the machine's default for the agent is named on one line beside it.
public sealed partial class LaunchViewModel
{
    // Room for the line beside the disclosure; past it the line ends "· and n more", and the whole line is the disclosure's description.
    internal const int SummaryRoom = 80;
    static readonly HashSet<string> SummaryInputs =
    [
        nameof(Resume), nameof(Profile), nameof(Model), nameof(Effort), nameof(Context), nameof(Permissions), nameof(Headless),
        nameof(ShowHeadless), nameof(Plan), nameof(ShowPlan), nameof(MayStartAgents), nameof(ShowMayStartAgents), nameof(CoordinatorRole), nameof(ShowForm),
    ];

    bool? moreOpen;

    // Where the open or closed state is kept: the app's settings file. Unset (tests, self-test), it lasts while the app runs.
    public Func<AppPreferences>? Prefs { get; init; }
    public Action<AppPreferences>? SavePrefs { get; init; }

    public bool MoreOpen
    {
        get => moreOpen ??= Prefs?.Invoke().LaunchMoreOpen ?? false;
        set
        {
            if (value == MoreOpen) { return; }
            moreOpen = value;
            if (Prefs?.Invoke() is { } p && SavePrefs is { } save) { save(p with { LaunchMoreOpen = value }); }
            Raise();
            RaiseSummary();
        }
    }

    // "Resume a session", under Workspace: opens More options at Resume, so resuming stays one step. The view moves focus to Resume.
    public void ResumeASession() => MoreOpen = true;

    public string MoreDescription => string.Join(" · ", Differences());
    public string MoreSummary => Shorten(Differences(), SummaryRoom);
    public bool ShowMoreSummary => !MoreOpen && MoreSummary.Length > 0;

    void WatchSummary() => PropertyChanged += (_, e) => { if (e.PropertyName is { } n && SummaryInputs.Contains(n)) { RaiseSummary(); } };
    void RaiseSummary() { Raise(nameof(MoreSummary)); Raise(nameof(MoreDescription)); Raise(nameof(ShowMoreSummary)); }

    // In More options' order. The defaults themselves (Allow all, the agent's own Headless default, the default profile) are never listed.
    List<string> Differences()
    {
        if (options is not { } o || !ShowForm) { return []; }
        var a = AgentOf(agent?.Value);
        var list = new List<string>();
        if (Resumed is { } r) { list.Add($"Resume: {r.Title}"); }
        else if (Brought is { } b) { list.Add($"Bring over: {b.Session.Title}"); }
        if (ShowProfile && profile is { } p && p.Value != (a?.Defaults?.Profile ?? AgentDefault)) { list.Add($"Profile {p.Label}"); }
        if (ShowModel && model is { } m && m.Value != (a?.Defaults?.Model ?? AgentDefault)) { list.Add($"Model {m.Label}"); }
        if (ShowEffort && effort is { } e && e.Value != (a?.Defaults?.Effort ?? AgentDefault)) { list.Add($"Effort {e.Label}"); }
        if (ShowContext && context is { } c && c.Value != (a?.Defaults?.Context ?? AgentDefault)) { list.Add($"Context {c.Label}"); }
        var allow = o.Defaults.Permissions == LaunchProtocol.AllowAll;
        if (permissions is { } pm && (pm.Value == LaunchProtocol.AllowAll) != allow) { list.Add(pm.Label); }
        // Against the picked agent's own default: Copilot's Headless is ticked by default, Codex's unticked (asked for each launch).
        if (ShowHeadless && Headless == ForCodex) { list.Add(Headless ? "Headless on" : "Headless off"); }
        if (ShowPlan && plan) { list.Add("Plan mode"); }
        if (ShowMayStartAgents && !mayStartAgents) { list.Add("May not start agents"); }
        if (ShowCoordinatorRole && coordinatorRole.Trim() is { Length: > 0 } role) { list.Add($"Role {role}"); }
        return list;
    }

    internal static string Shorten(IReadOnlyList<string> parts, int room)
    {
        var line = string.Join(" · ", parts);
        if (line.Length <= room) { return line; }
        for (var n = parts.Count - 1; n >= 1; n--)
        {
            var cut = $"{string.Join(" · ", parts.Take(n))} · and {parts.Count - n} more";
            if (cut.Length <= room) { return cut; }
        }
        return $"{parts.Count} choices differ from the defaults";
    }
}
