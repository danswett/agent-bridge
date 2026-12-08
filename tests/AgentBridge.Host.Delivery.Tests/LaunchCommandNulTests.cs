using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed class LaunchCommandNulTests
{
    [Theory]
    [InlineData(".exe")]
    [InlineData(".cmd")]
    public void An_executable_path_with_NUL_is_refused_without_echoing_its_contents(string extension)
    {
        var line = WindowsCommandLine.For("private\0agent" + extension, [], out var problem);

        Assert.Null(line);
        Assert.Contains("NUL", problem);
        Assert.DoesNotContain("private", problem);
    }

    [Theory]
    [InlineData(".exe", "\0private")]
    [InlineData(".exe", "pri\0vate")]
    [InlineData(".exe", "private\0")]
    [InlineData(".cmd", "\0private")]
    [InlineData(".cmd", "pri\0vate")]
    [InlineData(".cmd", "private\0")]
    public void A_NUL_argument_is_refused_instead_of_truncating_the_remaining_launch(string extension, string argument)
    {
        var line = WindowsCommandLine.For("agent" + extension, ["--extra", argument, "-i", "opening prompt"], out var problem);

        Assert.Null(line);
        Assert.Contains("NUL", problem);
        Assert.DoesNotContain("private", problem);
    }

    [Theory]
    [InlineData(".exe", false)]
    [InlineData(".exe", true)]
    [InlineData(".cmd", false)]
    [InlineData(".cmd", true)]
    public void The_console_planner_propagates_the_refusal_before_any_process_starts(string extension, bool hidden)
    {
        var spec = new StartSpec("agent" + extension, ["--extra", "pri\0vate", "-i", "opening prompt"], "unused");

        Assert.Null(ConsoleStartup.Command(spec, "unused", hidden, out var problem));
        Assert.Contains("NUL", problem);
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".cmd")]
    public void Valid_empty_quoted_and_trailing_slash_arguments_keep_the_opening_prompt(string extension)
    {
        var line = WindowsCommandLine.For("agent" + extension, ["", "a \"quoted\" value", @"C:\folder with space\", "-i", "opening prompt"], out var problem);

        Assert.NotNull(line);
        Assert.Null(problem);
        Assert.Contains("-i \"opening prompt\"", line.Value.CommandLine);
        Assert.DoesNotContain('\0', line.Value.CommandLine);
    }
}
