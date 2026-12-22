using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// T5b: the launch form's brief pickers (docs/design/shared-launch-brief.md). The host composes; the form shows its preview and sends back the
// digest it showed, role and provider together, for a new session only.
[Trait("Category", "Network")]
public sealed class LaunchBriefTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly HoldingDispatcher ui = new();
    readonly List<JsonElement> launched = [];
    HostConnection connection = null!;
    MainViewModel main = null!;
    LaunchViewModel launch = null!;
    Func<JsonElement, object> outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
    int pack = 1, previews;
    Func<BriefPreviewRequest, BriefPreviewResult>? preview;

    static string Pack(BriefPreviewRequest asked, int pack) => $"{asked.Role} on {asked.Provider}, pack {pack}";
    // As the host binds them: role, provider and the standing text, joined by newlines.
    static string Digest(string role, string provider, string text) => "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{role}\n{provider}\n{text}")));

    public async Task InitializeAsync()
    {
        host.Capabilities.Add(LaunchProtocol.Capability);
        host.Capabilities.Add(LaunchProtocol.BriefCapability);
        host.On(LaunchProtocol.Options, _ => new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot }],
            Workspaces = [new LaunchWorkspace { Label = "bridge", Path = @"C:\src\bridge" }],
            Resumable = [new ResumableSession { Id = "old-1", Agent = AgentKind.Copilot, Launcher = "copilot", Title = "Old", Workspace = "bridge" }],
            Defaults = new LaunchDefaults { Agent = "copilot", Workspace = "bridge", Permissions = LaunchProtocol.Ask },
        });
        host.On(LaunchProtocol.BriefPreview, data =>
        {
            Interlocked.Increment(ref previews);
            var asked = data.Deserialize<BriefPreviewRequest>(ProtocolJson.Options)!;
            if (preview is { } answer) { return answer(asked); }
            var text = Pack(asked, pack);
            return new BriefPreviewResult(text, Digest(asked.Role!, asked.Provider!, text));
        });
        host.On(LaunchProtocol.Launch, data => { lock (launched) { launched.Add(data.Clone()); } return outcome(data); });
        host.Start();
        connection = host.Connect(ui);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
        main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui) { RetryDelay = TimeSpan.FromMilliseconds(100) }, Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel());
        launch = new LaunchViewModel(main, ui);
        launch.Opened();
        await Wait.UntilAsync(() => launch.ShowForm, "the machine's choices");
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        await host.DisposeAsync();
    }

    JsonElement[] Sent() { lock (launched) { return [.. launched]; } }

    static Choice Pick(IReadOnlyList<Choice> list, string value) => list.Single(c => c.Value == value);

    [Fact]
    public async Task A_picked_brief_is_previewed_and_its_digest_goes_with_the_launch()
    {
        Assert.True(launch.ShowBrief);
        Assert.Equal(["", .. LaunchProtocol.BriefRoles], launch.BriefRoleChoices.Select(c => c.Value));
        Assert.Null(launch.BriefProvider);
        ui.Post(() => launch.BriefRole = Pick(launch.BriefRoleChoices, "builder"));
        Assert.Equal("Pick a provider to see the brief.", launch.BriefNote);
        ui.Post(() => launch.BriefProvider = Pick(launch.BriefProviderChoices, "github"));
        await Wait.UntilAsync(() => launch.BriefText == "builder on github, pack 1", "the preview");

        ui.Post(() => { launch.Prompt = "Fix #1"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var brief = Assert.Single(Sent()).GetProperty("launchBrief");
        Assert.Equal(("builder", "github", Digest("builder", "github", "builder on github, pack 1")), (brief.GetProperty("role").GetString(), brief.GetProperty("provider").GetString(), brief.GetProperty("shownDigest").GetString()));
        Assert.Equal("Fix #1", Sent()[0].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task A_brief_without_its_provider_or_its_assignment_is_not_sent_and_none_sends_no_brief()
    {
        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, "reviewer"); launch.Prompt = "Read #2"; launch.Launch(); });
        Assert.Contains("pick a provider", launch.Problem, StringComparison.OrdinalIgnoreCase);
        ui.Post(() => launch.BriefProvider = Pick(launch.BriefProviderChoices, "ado"));
        await Wait.UntilAsync(() => launch.BriefText != "", "the preview");
        ui.Post(() => { launch.Prompt = ""; launch.Launch(); });
        Assert.Contains("assignment in the first message", launch.Problem, StringComparison.Ordinal);
        Assert.Empty(Sent());

        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, ""); launch.Launch(); });
        Assert.Equal("", launch.BriefText);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(Assert.Single(Sent()).TryGetProperty("launchBrief", out _));
    }

    [Fact]
    public async Task A_resume_hides_the_brief_and_sends_none()
    {
        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, "lead"); launch.BriefProvider = Pick(launch.BriefProviderChoices, "github"); });
        await Wait.UntilAsync(() => launch.BriefText != "", "the preview");
        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        Assert.False(launch.ShowBrief);
        Assert.Equal("", launch.BriefText);
        Assert.Null(launch.Settings().LaunchBrief);
    }

    [Fact]
    public async Task A_stale_refusal_shows_the_machines_new_brief_and_the_next_press_sends_its_digest()
    {
        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, "quality"); launch.BriefProvider = Pick(launch.BriefProviderChoices, "github"); });
        await Wait.UntilAsync(() => launch.BriefText.EndsWith("pack 1", StringComparison.Ordinal), "the first pack");
        pack = 2;
        outcome = data => data.GetProperty("launchBrief").GetProperty("shownDigest").GetString() == Digest("quality", "github", "quality on github, pack 2")
            ? new LaunchResult(LaunchOutcome.Started) { Session = "new-2" } : new LaunchResult(LaunchOutcome.Refused, LaunchProtocol.BriefStale);
        ui.Post(() => { launch.Prompt = "Gate #3"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.Contains("brief changed on the machine. Its new text is being read", launch.StatusText, StringComparison.Ordinal);
        await Wait.UntilAsync(() => launch.BriefText.EndsWith("pack 2", StringComparison.Ordinal), "the new pack shown");

        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal(Digest("quality", "github", "quality on github, pack 2"), Sent()[^1].GetProperty("launchBrief").GetProperty("shownDigest").GetString());
    }

    // Copilot review (#8475): a preview that failed, or one the machine has changed since, is read again when the choices are reloaded.
    [Fact]
    public async Task Reloading_the_choices_reads_a_failed_or_changed_preview_again()
    {
        preview = _ => new BriefPreviewResult("", "sha256:none");
        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, "builder"); launch.BriefProvider = Pick(launch.BriefProviderChoices, "github"); });
        await Wait.UntilAsync(() => launch.BriefNote.StartsWith("Couldn't read the brief", StringComparison.Ordinal), "the preview failed");
        preview = null;
        await launch.RefreshAsync();
        await Wait.UntilAsync(() => launch.BriefText == "builder on github, pack 1", "the preview read again");
        pack = 2;
        await launch.RefreshAsync();
        await Wait.UntilAsync(() => launch.BriefText == "builder on github, pack 2", "the changed preview read again");
    }

    // Q16 on #8475: the digest goes back as what the person saw, so a preview whose text is missing, empty or not the text the digest is of
    // is not shown and cannot launch, even when the digest itself is the machine's genuine one; nor is the right text under a digest bound to another role.
    [Theory]
    [InlineData("empty")]
    [InlineData("other")]
    [InlineData("missing")]
    [InlineData("other role")]
    public async Task A_preview_whose_text_is_not_what_its_digest_is_of_is_not_shown_and_does_not_launch(string kind)
    {
        var genuine = Digest("builder", "github", "builder on github, pack 1");
        if (kind == "missing") { host.On(LaunchProtocol.BriefPreview, _ => new { digest = genuine }); }
        else if (kind == "other role") { preview = _ => new BriefPreviewResult("builder on github, pack 1", Digest("quality", "github", "builder on github, pack 1")); }
        else { preview = _ => new BriefPreviewResult(kind == "empty" ? "" : "something else entirely", genuine); }
        ui.Post(() => { launch.BriefRole = Pick(launch.BriefRoleChoices, "builder"); launch.BriefProvider = Pick(launch.BriefProviderChoices, "github"); });
        await Wait.UntilAsync(() => launch.BriefNote.StartsWith("Couldn't read the brief", StringComparison.Ordinal), "the preview refused");
        Assert.Equal("", launch.BriefText);
        ui.Post(() => { launch.Prompt = "Fix #4"; launch.Launch(); });
        Assert.Contains("not shown yet", launch.Problem, StringComparison.Ordinal);
        Assert.Null(launch.Settings().LaunchBrief?.ShownDigest);
        Assert.Empty(Sent());
    }
}