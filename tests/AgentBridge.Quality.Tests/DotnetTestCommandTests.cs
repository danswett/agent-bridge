using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class DotnetTestCommandTests
{
    [Theory]
    [InlineData("dotnet test tests/Example -c Release", true)]
    [InlineData("dotnet test selected.slnf --blame-crash --filter \"Category!=Process\"", false)]
    [InlineData("dotnet build Example", false)]
    [InlineData("", false)]
    [InlineData(" \tDoTnEt\tTEST \"selected target.slnf\"\r\n", true)]
    [InlineData("dotnet testing Example", false)]
    [InlineData("echo dotnet test Example", false)]
    [InlineData("dotnet test Example --blame-crash-dump-type full", true)]
    [InlineData("dotnet test Example --BLAME-CRASH\t--logger trx", false)]
    public void Transformation_preserves_arguments_and_adds_crash_blame_only_once(string command, bool append)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["dotnet-test-command", command], output));
        var actual = JsonSerializer.Deserialize<string>(output.ToString());
        Assert.Equal(command + (append ? " --blame-crash" : ""), actual);
        using var repeated = new StringWriter();
        Assert.Equal(0, Program.Run(["dotnet-test-command", actual!], repeated));
        Assert.Equal(actual, JsonSerializer.Deserialize<string>(repeated.ToString()));
    }

    [Theory]
    [InlineData("selected.slnf", "Category!=Process&Category!=Network")]
    [InlineData("AgentBridge.slnx", "")]
    public void Selected_and_whole_solution_commands_keep_hang_settings_and_filters(string target, string filter)
    {
        var command = $"dotnet test \"{target}\" -c Release --no-build --nologo --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory \"TestResults\" --logger trx"
            + (filter.Length == 0 ? "" : $" --filter \"{filter}\"");
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["dotnet-test-command", command], output));
        Assert.Equal(command + " --blame-crash", JsonSerializer.Deserialize<string>(output.ToString()));
    }

    [Fact]
    public void Missing_or_extra_command_arguments_fail_explicitly()
    {
        foreach (string[] args in new[] { Array.Empty<string>(), new[] { "dotnet", "test" } })
        {
            using var output = new StringWriter();
            Assert.Equal(2, Program.Run(["dotnet-test-command", .. args], output));
            Assert.Contains("requires one command argument", output.ToString(), StringComparison.Ordinal);
        }
    }
}
