using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class DotnetTestCommand
{
    const string Usage = """
          dotnet-test-command COMMAND
              Adds --blame-crash once to a leading dotnet test command, otherwise unchanged.
              Prints a JSON string preserving whitespace and quoting; never executes COMMAND.
        """;

    [QualityCommand("dotnet-test-command", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count != 1)
        {
            output.WriteLine("dotnet-test-command requires one command argument.");
            return 2;
        }
        var command = args[0];
        if (Regex.IsMatch(command, @"^\s*dotnet\s+test\b", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(command, @"(?:^|\s)--blame-crash(?:\s|$)", RegexOptions.IgnoreCase))
            command += " --blame-crash";
        output.WriteLine(JsonSerializer.Serialize(command));
        return 0;
    }
}
