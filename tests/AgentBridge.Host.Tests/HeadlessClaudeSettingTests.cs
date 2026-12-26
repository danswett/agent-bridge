using AgentBridge.Host;
using Xunit;

// CK2: agents.headless.claude, the person's switch for headless Claude launches. Off unless stated true, and its own: it never
// follows agents.enabled and never moves Copilot's switch.
public sealed class HeadlessClaudeSettingTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-ck2-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    [Theory]
    [InlineData("""{"version":1}""", false, true)]
    [InlineData("""{"agents":{}}""", false, true)]
    [InlineData("""{"agents":{"enabled":true}}""", false, true)]
    [InlineData("""{"agents":{"headless":{"copilot":true}}}""", false, true)]
    [InlineData("""{"agents":{"headless":{"claude":true}}}""", true, true)]
    [InlineData("""{"agents":{"headless":{"claude":false}}}""", false, true)]
    [InlineData("""{"agents":{"headless":{"claude":true,"copilot":false}}}""", true, false)]
    // Stating Claude's leaves Copilot's unstated, still following agents.enabled.
    [InlineData("""{"agents":{"enabled":false,"headless":{"claude":true}}}""", true, false)]
    [InlineData("""{"agents":{"restrictions":"on","headless":{"claude":true}}}""", true, false)]
    public void It_is_off_unless_stated_true_and_never_moves_Copilots(string config, bool claude, bool copilot)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        var (policy, problem) = HostSettings.CurrentAgents(root);
        Assert.Null(problem);
        Assert.Equal((claude, copilot), (policy.HeadlessClaude, policy.HeadlessCopilot));
    }

    [Fact]
    public void The_default_policy_has_it_off() => Assert.False(AgentPolicy.Default.HeadlessClaude);

    [Theory]
    [InlineData("""{"agents":{"headless":{"claude":"yes"}}}""")]
    [InlineData("""{"agents":{"headless":{"claude":1}}}""")]
    [InlineData("""{"agents":{"headless":{"gemini":true}}}""")]
    public void A_value_that_is_not_a_boolean_or_an_agent_it_does_not_know_is_a_problem_and_leaves_it_off(string config)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        var (policy, problem) = HostSettings.CurrentAgents(root);
        Assert.NotNull(problem);
        Assert.False(policy.HeadlessClaude);
    }

    [Fact]
    public void A_person_turns_it_on_and_off_with_config_set_and_it_applies_with_no_restart()
    {
        Directory.CreateDirectory(root);
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.claude", "true"], root, output, TextWriter.Null));
        Assert.Contains("no restart is needed", output.ToString());
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy: { HeadlessClaude: true, HeadlessCopilot: true } });
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.headless.claude"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy: { HeadlessClaude: false, HeadlessCopilot: true } });
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "agents.headless.claude", "yes"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.CurrentAgents(root).Policy.HeadlessClaude);
    }
}
