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

    static string Digest(char c) => "sha256:" + new string(c, 64);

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
            return new BriefPreviewResult($"{asked.Role} on {asked.Provider}, pack {pack}", Digest(pack == 1 ? 'a' : 'b'));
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
        Assert.Equal(("builder", "github", Digest('a')), (brief.GetProperty("role").GetString(), brief.GetProperty("provider").GetString(), brief.GetProperty("shownDigest").GetString()));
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
        outcome = data => data.GetProperty("launchBrief").GetProperty("shownDigest").GetString() == Digest('b')
            ? new LaunchResult(LaunchOutcome.Started) { Session = "new-2" } : new LaunchResult(LaunchOutcome.Refused, LaunchProtocol.BriefStale);
        ui.Post(() => { launch.Prompt = "Gate #3"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.Contains("brief changed on the machine", launch.StatusText, StringComparison.Ordinal);
        await Wait.UntilAsync(() => launch.BriefText.EndsWith("pack 2", StringComparison.Ordinal), "the new pack shown");

        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal(Digest('b'), Sent()[^1].GetProperty("launchBrief").GetProperty("shownDigest").GetString());
    }
}
