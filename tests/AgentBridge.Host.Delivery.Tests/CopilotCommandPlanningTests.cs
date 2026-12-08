using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed class CopilotCommandPlanningTests
{
    [Theory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public void Representable_Copilot_batch_prompts_keep_shell_expansion_and_quote_protections(string extension)
    {
        var line = WindowsCommandLine.For(@"C:\fake\copilot" + extension, ["-i", "%PATH% \"quoted\" & | < > !"], out var problem);

        Assert.NotNull(line);
        Assert.Null(problem);
        Assert.Contains("/e:ON /v:OFF /d /c", line.Value.CommandLine);
        Assert.Contains("-i \"%%cd:~,%PATH%%cd:~,% \"\"quoted\"\" & | < > !\"", line.Value.CommandLine);
    }

    [Theory]
    [InlineData(@"C:\fake\copilot.exe", 33000)]
    [InlineData(@"C:\fake\codex.cmd", 9000)]
    public void Native_and_other_agent_refusals_are_not_mislabeled_as_Copilot_batch_resolution(string file, int length)
    {
        Assert.Null(WindowsCommandLine.For(file, ["-i", new string('a', length)], out var problem));

        Assert.DoesNotContain("Copilot resolved", problem);
        Assert.Contains("takes at most", problem);
    }
}
