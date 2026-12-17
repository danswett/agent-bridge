using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class CopilotBatchLaunchTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData(".cmd", false)]
    [InlineData(".bat", false)]
    [InlineData(".cmd", true)]
    [InlineData(".bat", true)]
    public async Task An_unrepresentable_batch_prompt_names_the_resolution_and_length_before_start(string extension, bool oneShot)
    {
        locator.Installed["copilot"] = Path.Combine(app, "copilot" + extension);
        starter.Registers = false;
        starter.ExitsAtOnce = true;
        var prompt = "PRIVATE-PROMPT" + new string('%', 5000);
        var launcher = Launcher(Config());

        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(),
            Agent = "copilot",
            Workspace = "App",
            Prompt = prompt,
            OneShot = oneShot,
        }, "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains($"Copilot resolved to a {extension} launcher", result.Reason);
        Assert.Contains($"prompt length {prompt.Length} characters", result.Reason);
        Assert.Contains("cmd.exe takes at most 8191", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.DoesNotContain("PRIVATE-PROMPT", result.Reason);
        Assert.DoesNotContain("PRIVATE-PROMPT", string.Join('\n', logged));
    }

    [Theory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public async Task A_multiline_batch_prompt_is_flattened_before_the_fake_agent_starts(string extension)
    {
        locator.Installed["copilot"] = Path.Combine(app, "copilot" + extension);
        var launcher = Launcher(Config());
        const string prompt = "Read\r\nthe\tpacket\u2028carefully";

        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(),
            Agent = "copilot",
            Workspace = "App",
            Prompt = prompt,
        }, "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var spec = Assert.Single(starter.Specs);
        Assert.Equal(LaunchProtocol.Flatten(prompt), spec.Arguments[^1]);
        Assert.DoesNotContain(spec.Arguments[^1], char.IsControl);
    }

    [Theory]
    [InlineData("-i")]
    [InlineData("-p")]
    public void Raw_control_characters_still_refuse_without_logging_prompt_contents(string flag)
    {
        Assert.Null(WindowsCommandLine.For("copilot.cmd", [flag, "PRIVATE\nPROMPT"], out var problem));

        Assert.Contains("Copilot resolved to a .cmd launcher", problem);
        Assert.Contains("prompt length 14 characters", problem);
        Assert.Contains("control character", problem);
        Assert.DoesNotContain("PRIVATE", problem);
    }
}
