namespace AgentBridge.Quality.Tests;

public sealed class CommandRegistryTests : GitRepoTestBase
{
    [Theory]
    [InlineData(null, 2)]
    [InlineData("-h", 0)]
    [InlineData("--help", 0)]
    public void Full_help_and_its_exit_codes_are_unchanged(string? flag, int expected)
    {
        var commands = CommandPinTests.Commands;
        var newline = CommandPinTests.SourceNewLine(commands[0]);
        var expectedUsage = "agent-bridge-quality: test selection from quality/catalog.yml (quality/README.md §4)." +
            newline + newline + string.Concat(commands.Select((command, index) =>
            {
                var block = string.Join(CommandPinTests.SourceNewLine(command), CommandPinTests.Load(command).Usage);
                return block + (index == commands.Length - 1 || block.EndsWith('\n') ? "" : "\n");
            }));
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(expected, Program.Run(flag is null ? [] : [flag], output));
        Assert.Equal(expectedUsage + "\n", output.ToString());
    }

    [Theory]
    [MemberData(nameof(DispatchPins))]
    public void Every_existing_verb_dispatches_to_its_original_handler(string verb, string[] pinnedArgs, int? expectedCode, string expectedText)
    {
        Directory.CreateDirectory(Path.Combine(Repo, "quality"));
        File.WriteAllText(Path.Combine(Repo, "quality", "catalog.yml"),
            "no_test_paths: ['docs/**']\nsuites: [{id: probe, kind: static, ring: 0, select: affected, validation_plan: native, " +
            "platforms: [linux-x64], runner: local, status: planned, triggers: ['other/**']}]");
        // check fails any repository without the typed-delivery contract guard (#4791), so the fixture carries the real one.
        var guard = Path.Combine(Repo, Completeness.ContractGuardFile);
        Directory.CreateDirectory(Path.GetDirectoryName(guard)!);
        File.Copy(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), Completeness.ContractGuardFile), guard);
        var args = pinnedArgs.Select(arg => arg == "$REPO" ? Repo : arg).ToArray();
        using var output = new StringWriter();
        int? code = null;
        var error = Record.Exception(() => code = Program.Run([verb, .. args], output));
        Assert.Equal(expectedCode, code);
        if (expectedCode is null) Assert.IsType<ArgumentException>(error);
        else Assert.Null(error);
        Assert.Contains(expectedText, error?.Message ?? output.ToString(), StringComparison.Ordinal);
    }

    public static IEnumerable<object?[]> DispatchPins() => CommandPinTests.Commands.Select(command =>
    {
        var pin = CommandPinTests.Load(command);
        return new object?[] { command.Name, pin.Args, pin.Code, pin.Text };
    });

    [Fact]
    public void Equal_order_commands_use_ordinal_verbs_regardless_of_discovery_order()
    {
        foreach (Type[] types in new[] { new[] { typeof(Zulu), typeof(Alpha) }, new[] { typeof(Alpha), typeof(Zulu) } })
        {
            var registry = new CommandRegistry(types);
            Assert.Equal("first\nZulu\nalpha", registry.Usage);
            Assert.True(registry.TryGet("alpha", out var run));
            using var output = new StringWriter();
            Assert.Equal(7, run(["--new-option", "value"], output));
            Assert.Equal("--new-option,value", output.ToString());
            Assert.False(registry.TryGet("ALPHA", out _));
        }
    }

    [Fact]
    public void Duplicate_verbs_and_incompatible_handlers_fail_at_discovery()
    {
        Assert.Throws<ArgumentException>(() => new CommandRegistry([typeof(Alpha), typeof(Duplicate)]));
        Assert.Throws<ArgumentException>(() => new CommandRegistry([typeof(Invalid)]));
    }

    static class Alpha
    {
        [QualityCommand("alpha", "alpha")]
        static int Run(IReadOnlyList<string> args, TextWriter output) { output.Write(string.Join(',', args)); return 7; }
        [QualityCommand("first", "first", -1)]
        static int First(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Zulu
    {
        [QualityCommand("Zulu", "Zulu")]
        static int Run(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Duplicate
    {
        [QualityCommand("alpha", "duplicate")]
        static int Run(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Invalid
    {
        [QualityCommand("invalid", "invalid")]
        static void Run() { }
    }
}
