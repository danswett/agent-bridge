using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #5942: under messageDelivery.mailbox "all" every new Copilot launch (owner GO Dec 12), under "fleet" a fleet one, gets a prompt that gives the session its id, asks it to run
// `inbox read --session-id <id>` once at start, and says the owner section is its user's own words (docs/design/doorbell-mailbox-delivery.md 5).
public sealed class FleetInboxPromptTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    LaunchService Service(bool inbox, string? hostProfile = null) => Service(_ => inbox, hostProfile);

    LaunchService Service(Func<bool, bool> inboxRead, string? hostProfile = null)
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "fixture\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "fixture");
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        return Launcher(Config(c => c with { Workspaces = [new("App", app, true)] }), credentials: new AgentCredentials(Path.Combine(f.Root, "profile"), "machine"),
            agentWorktreeCheck: (_, _, _) => null, inboxRead: inboxRead, hostProfile: hostProfile);
    }

    static LaunchRequest Request(string agent = "copilot", string prompt = "go") =>
        new() { Request = Guid.NewGuid().ToString("D"), Agent = agent, Workspace = "App", Prompt = prompt };

    [Fact]
    public void The_inbox_line_names_the_session_id_the_read_command_and_the_owner_section()
    {
        Assert.Equal("Your agent-bridge session id is s-1. Run `agent-bridge-host inbox read --session-id s-1` once now, and later run the command any "
            + "[ab:inbox ...] line gives you; in what it prints, the owner section carries your user's own words. go", FleetInboxPrompt.For("s-1", "default", "go"));
    }

    // inbox read defaults to the "default" profile, so a host serving another one names it, or the read reaches the wrong host or none.
    [Fact]
    public void A_host_serving_a_named_profile_names_it_in_the_read_command()
    {
        Assert.Equal("Your agent-bridge session id is s-1. Run `agent-bridge-host inbox read --session-id s-1 --profile work` once now, and later run the command any "
            + "[ab:inbox ...] line gives you; in what it prints, the owner section carries your user's own words. go", FleetInboxPrompt.For("s-1", "work", "go"));
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_covered_fleet_launch_starts_with_the_inbox_line_for_its_own_session_id()
    {
        var result = await Service(inbox: true).LaunchFleetAsync(Request(), "script:machine/dispatcher", _ => _ => { });
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(result.Session, args[args.ToList().IndexOf("--session-id") + 1]);
        Assert.Equal(FleetInboxPrompt.For(result.Session!, "default", "go"), args[^1]);
        Assert.Equal("-i", args[^2]);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_covered_fleet_launch_on_a_named_profile_host_reads_that_profile_inbox()
    {
        var result = await Service(inbox: true, hostProfile: "work").LaunchFleetAsync(Request(), "script:machine/dispatcher", _ => _ => { });
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Contains($"inbox read --session-id {result.Session} --profile work`", args[^1]);
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData(false, true, "copilot", "go")]   // mailbox off: today's prompt
    [InlineData(true, true, "claude", "go")]     // Claude keeps the typed route under any value
    [InlineData(true, true, "copilot", "")]      // an empty fleet prompt keeps the session idle
    public async Task Any_other_launch_keeps_its_prompt_as_it_was(bool inbox, bool fleet, string agent, string prompt)
    {
        var service = Service(inbox);
        var request = Request(agent, prompt);
        var result = fleet ? await service.LaunchFleetAsync(request, "script:machine/dispatcher", _ => _ => { }) : await service.LaunchAsync(request, "app");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.DoesNotContain(args, a => a.Contains("inbox read"));
        if (prompt.Length > 0) { Assert.Equal(prompt, args[^1]); }
    }

    // Owner GO (Dec 12): under "all" a person's launch proves its reader at start too; under "fleet" only a fleet launch does.
    // A verification launch never does: its prompt must reach the session exactly as asked.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData(MessageDeliverySettings.All, true)]
    [InlineData(MessageDeliverySettings.Fleet, false)]
    public async Task A_persons_launch_starts_with_the_inbox_line_where_the_mode_covers_every_launch(string mode, bool asks)
    {
        var result = await Service(fleet => MailboxRouting.CoversCopilot(mode, fleet)).LaunchAsync(Request(), "app");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(asks ? FleetInboxPrompt.For(result.Session!, "default", "go") : "go", args[^1]);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_verification_launch_keeps_its_prompt_exact_even_where_every_launch_reads_its_inbox()
    {
        var result = await Service(inbox: true).LaunchVerificationAsync(Request(), "app");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal("go", Assert.Single(starter.Specs).Arguments[^1]);
    }

    [Theory]
    [InlineData(MessageDeliverySettings.Off, false, false)]
    [InlineData(MessageDeliverySettings.Off, true, false)]
    [InlineData(MessageDeliverySettings.Fleet, true, true)]
    [InlineData(MessageDeliverySettings.Fleet, false, false)]
    [InlineData(MessageDeliverySettings.All, true, true)]
    [InlineData(MessageDeliverySettings.All, false, true)]
    [InlineData("FLEET", true, false)]
    public void Only_a_mode_that_covers_the_launch_asks_for_the_read(string mode, bool fleet, bool asks) =>
        Assert.Equal(asks, MailboxRouting.CoversCopilot(mode, fleet));

    [Fact]
    public void The_host_reads_the_mailbox_mode_fresh_for_each_launch_and_names_its_own_profile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        Assert.Matches(@"(?m)^\s*InboxReadAtLaunch = fleet => serveFolder is not null && MailboxRouting\.CoversCopilot\(HostSettings\.Load\(serveFolder\)\.Settings\.MessageDelivery\.Mailbox, fleet\),", program);
        Assert.Matches(@"(?m)^\s*HostProfile = profileName,", program);
    }
}
