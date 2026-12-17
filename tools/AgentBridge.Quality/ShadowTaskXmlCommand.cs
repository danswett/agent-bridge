using System.Security;

namespace AgentBridge.Quality;

static class ShadowTaskXmlCommand
{
    const string Usage = """
          shadow-task-xml --user USER --launcher PATH --description TEXT [--delay DURATION]
                          [-- ARGUMENT...]
              Prints the shadow logon task XML offline; never registers or starts a task,
              reads profile config, or runs the host. Arguments after -- retain their order.
              Staged port of shadow-week's XML generation only, not an installer replacement.
        """;

    [QualityCommand("shadow-task-xml", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        for (; index < args.Count && args[index] != "--"; index += 2)
        {
            var name = args[index];
            if (name is not ("--user" or "--launcher" or "--description" or "--delay")
                || index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal)
                || !options.TryAdd(name, args[index + 1]))
                throw new ArgumentException($"shadow-task-xml: invalid or duplicate option.\n{Usage}");
        }
        foreach (var name in new[] { "--user", "--launcher", "--description" })
            if (!options.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"shadow-task-xml requires {name}.\n{Usage}");

        var arguments = args.Skip(index + 1).ToArray();
        var xml = Build(options["--user"], options["--launcher"], options["--description"],
            arguments, options.GetValueOrDefault("--delay"));
        output.WriteLine(xml.Replace("encoding=\"UTF-16\"",
            $"encoding=\"{output.Encoding.WebName.ToUpperInvariant()}\"", StringComparison.Ordinal));
        return 0;
    }

    internal static string Build(string user, string launcher, string description,
        IReadOnlyList<string> arguments, string? delay = null)
    {
        static string X(string value) => SecurityElement.Escape(value) ?? "";
        // App.Core's task template differs in layout, delay and empty-argument quoting.
        // Preserve shadow-week's output until its installer and callers are ported together.
        static string Quote(string value) => value.Any(c => char.IsWhiteSpace(c) || c == '"')
            ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
        var quoted = string.Join(" ", arguments.Select(Quote));
        var wait = string.IsNullOrEmpty(delay) ? "" : $"<Delay>{X(delay)}</Delay>";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{X(description)}</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{X(user)}</UserId>{wait}</LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{X(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author"><Exec><Command>"{X(launcher)}"</Command><Arguments>{X(quoted)}</Arguments></Exec></Actions>
            </Task>
            """.ReplaceLineEndings(Environment.NewLine);
    }
}
