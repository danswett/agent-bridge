using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// T5b (docs/design/shared-launch-brief.md): the launch brief pickers. A host that says launch.brief composes a new session's prompt from
// its own brief pack; this form only names the role and provider, shows the standing text brief.preview gave, and sends back that
// text's digest. Role and provider go together or not at all, and the provider has no default.
public sealed partial class LaunchViewModel
{
    public const string NoBrief = "";
    public IReadOnlyList<Choice> BriefRoleChoices { get; } = [new(NoBrief, "None"), .. LaunchProtocol.BriefRoles.Select(r => new Choice(r, r))];
    public IReadOnlyList<Choice> BriefProviderChoices { get; } = [.. LaunchProtocol.BriefProviders.Select(p => new Choice(p, p))];

    Choice? briefRole, briefProvider;
    BriefPreviewResult? briefShown;
    int briefAsks;
    static readonly TimeSpan BriefTimeout = TimeSpan.FromSeconds(20);
    public Choice? BriefRole { get => briefRole; set { var was = briefRole; Pick(ref briefRole, value); if (briefRole != was) { PreviewBrief(); } } }
    public Choice? BriefProvider { get => briefProvider; set { var was = briefProvider; Pick(ref briefProvider, value); if (briefProvider != was) { PreviewBrief(); } } }
    public string BriefText { get; private set; } = "";
    public string BriefNote { get; private set; } = "";

    // Only for a new session (not a resume or a session brought from another machine) on a host that composes briefs.
    public bool ShowBrief => ShowForm && machine?.Host.Can(LaunchProtocol.BriefCapability) == true && Resumed is null && Brought is null
        && resume is not { Value: ['@', ..] };
    bool BriefPicked => ShowBrief && briefRole is { Value: { Length: > 0 } };

    void PreviewBrief()
    {
        var ask = ++briefAsks;
        briefShown = null;
        var m = machine;
        if (!BriefPicked || m is null) { SetBrief("", ""); return; }
        if (briefProvider is not { } provider) { SetBrief("", "Pick a provider to see the brief."); return; }
        SetBrief("", "Reading the brief…");
        _ = ReadBriefAsync(m, ask, briefRole!.Value, provider.Value);
    }

    async Task ReadBriefAsync(Machine m, int ask, string role, string provider)
    {
        BriefPreviewResult? got = null;
        string? failed = null;
        try { got = await m.Host.ReadAsync<BriefPreviewResult>(LaunchProtocol.BriefPreview, new BriefPreviewRequest(role, provider), timeout: BriefTimeout); }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or JsonException) { failed = e.Message; }
        ui.Post(() =>
        {
            if (ask != briefAsks || m != machine) { return; }
            // Q16: the digest goes back as what the person saw, so only a text the digest is of is shown and can launch.
            briefShown = LaunchBriefDigest.Shows(role, provider, got) ? got : null;
            if (briefShown is { } shown) { SetBrief(shown.Text, ""); }
            else { SetBrief("", $"Couldn't read the brief: {Sentence(failed ?? "the machine's answer was not a brief")}"); }
        });
    }

    void SetBrief(string text, string note)
    {
        BriefText = text;
        BriefNote = note;
        Raise(nameof(BriefText));
        Raise(nameof(BriefNote));
    }

    // Another machine, or its choices read again: a preview that failed, or one the machine has changed since, is asked for again.
    // The choices are compared by reference, since a reload that reads the same values is still a fresh read.
    (Machine?, bool, object?) briefDrawn;
    void DrawBrief()
    {
        Raise(nameof(ShowBrief));
        if (briefDrawn.Item1 == machine && briefDrawn.Item2 == ShowBrief && ReferenceEquals(briefDrawn.Item3, options)) { return; }
        briefDrawn = (machine, ShowBrief, options);
        PreviewBrief();
    }

    LaunchBriefChoice? BriefChoice() => BriefPicked
        ? new LaunchBriefChoice { Role = briefRole!.Value, Provider = briefProvider?.Value, ShownDigest = briefShown?.Digest }
        : null;

    // Why the brief as picked cannot go: the host composes it ahead of the first message, which is its assignment.
    string? BriefProblem(LaunchRequest launch) => launch.LaunchBrief is not { } b ? null
        : b.Provider is null ? "pick a provider for the launch brief, or set Brief role to None"
        : b.ShownDigest is null ? "the launch brief is not shown yet; wait for it, or set Brief role to None"
        : launch.Prompt is null ? "a launch brief needs the session's assignment in the first message"
        : launch.OneShot == true ? "a launch brief is only for a session that stays" : null;

    // The machine's pack changed since the preview: show its text now, so the next press sends what is shown.
    void BriefRefused(Machine m, Delivery d)
    {
        if (m == machine && d.Reason == LaunchProtocol.BriefStale) { PreviewBrief(); }
    }
}
