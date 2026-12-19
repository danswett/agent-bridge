using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;
using Brief = AgentBridge.Blueprint.Briefs.LaunchBrief;

// T5a (docs/design/shared-launch-brief.md): the form shows brief.preview and sends back {role, provider, shownDigest}; session.launch composes
// the prompt from this host's own pack, refuses a stale digest, and nothing else takes a launchBrief.
public sealed partial class LaunchFlowTests
{
    async Task<(SecureChannel Channel, SessionService Service)> ServeBriefs(string folder)
    {
        var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: Launcher(Config(), statusFolder: folder));
        host.Hub.Handler = service.HandleAsync;
        return (await OpenAsync(), service);
    }

    [Fact]
    public async Task A_form_launch_with_the_previewed_digest_starts_with_the_host_composed_prompt_and_records_the_brief()
    {
        var (ch, service) = await ServeBriefs(Path.Combine(f.Root, "status"));
        Assert.Contains(LaunchProtocol.BriefCapability, await CapabilitiesAsync(ch));
        var shown = await RequestAsync(ch, LaunchProtocol.BriefPreview, new { role = "builder", provider = "github" });
        var (text, digest, _) = Brief.Preview("builder", "github");
        Assert.Equal((text, digest), (shown.GetProperty("text").GetString(), shown.GetProperty("digest").GetString()));

        var request = Guid.NewGuid().ToString();
        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt = "Fix #1234", launchBrief = new { role = "builder", provider = "github", shownDigest = digest } }, request);

        Assert.True(o.Outcome_ == "started", o.Reason);
        Assert.Equal(LaunchProtocol.Flatten(Brief.Compose("builder", "github", "Fix #1234").Brief!.Prompt), starter.Specs[0].Arguments[^1]);
        var row = Assert.IsType<LaunchStatus>(service.LaunchStatus(JsonSerializer.SerializeToElement(new { request }), false));
        Assert.Equal(new LaunchBriefDigest("builder", "github", digest!), row.Brief);
    }

    [Fact]
    public async Task A_form_launch_whose_shown_digest_is_not_this_hosts_brief_is_refused_as_stale()
    {
        var (ch, _) = await ServeBriefs(Path.Combine(f.Root, "status"));
        var other = Brief.Preview("builder", "ado").Digest;
        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt = "go", launchBrief = new { role = "builder", provider = "github", shownDigest = other } });
        Assert.Equal(("refused", SessionService.StaleBrief), (o.Outcome_, o.Reason));
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData("builder", null)]
    [InlineData(null, "github")]
    [InlineData("Builder", "github")]
    public async Task A_launch_brief_without_both_a_role_and_a_provider_is_refused_and_preview_names_no_default(string? role, string? provider)
    {
        var (ch, _) = await ServeBriefs(Path.Combine(f.Root, "status"));
        var digest = Brief.Preview("builder", "github").Digest;
        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt = "go", launchBrief = new { role, provider, shownDigest = digest } });
        Assert.Equal("refused", o.Outcome_);
        Assert.Contains("launchBrief needs a role, a provider", o.Reason);
        var preview = await ch.RequestAsync(LaunchProtocol.BriefPreview, new { role, provider }, TimeSpan.FromSeconds(30));
        Assert.False(preview.GetProperty("ok").GetBoolean());
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Only_session_launch_takes_a_launch_brief_and_never_with_a_resume()
    {
        var digest = Brief.Preview("quality", "github").Digest;
        var chosen = new LaunchBriefChoice { Role = "quality", Provider = "github", ShownDigest = digest };
        var direct = await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "API", Prompt = "go", LaunchBrief = chosen }, "agent:machine/x");
        Assert.Equal(LaunchOutcome.Refused, direct.Outcome);
        Assert.Contains("only by a person's session.launch", direct.Reason);
        Assert.Equal("launchBrief is only for a new session, without oneShot",
            LaunchProtocol.Check(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Resume = Guid.NewGuid().ToString("D"), LaunchBrief = chosen }));
        Assert.Empty(starter.Specs);
    }
}
