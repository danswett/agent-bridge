namespace AgentBridge.Quality.Tests;

public sealed class RepoGuardsCommandTests
{
    static readonly (string Name, Func<string, IEnumerable<RepoGuardViolation>> Run)[] Guards =
        [("clean", _ => []), ("dirty", _ => [new("50% of a, b\nnext"), new("placed", "src/a:b.cs", 7)])];

    [Fact]
    public void Each_violation_is_an_error_annotation_each_clean_guard_an_OK_line_a_failure_exits_1_and_a_guard_can_run_alone()
    {
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(1, RepoGuardsCommand.Run(["--root", AppContext.BaseDirectory], output, Guards));
        var lines = output.ToString().Split('\n');
        Assert.StartsWith("OK clean (", lines[0], StringComparison.Ordinal);
        Assert.Equal(["::error title=dirty::50%25 of a, b%0Anext", "::error file=src/a%3Ab.cs,line=7,title=dirty::placed", "1 repository guard(s) failed.", ""], lines[1..]);
        using var alone = new StringWriter();
        Assert.Equal(0, RepoGuardsCommand.Run(["--guard", "clean"], alone, Guards));
        Assert.DoesNotContain("dirty", alone.ToString(), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => RepoGuardsCommand.Run(["--guard", "missing"], alone, Guards));
        using var none = new StringWriter();
        Assert.Equal(0, RepoGuardsCommand.Run([], none, []));
        Assert.Equal("no repository guards registered", none.ToString().Trim());
    }
}
