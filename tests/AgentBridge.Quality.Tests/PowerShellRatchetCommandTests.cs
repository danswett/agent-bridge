namespace AgentBridge.Quality.Tests;

public sealed class PowerShellRatchetCommandTests
{
    const string CeilingPath = "quality/powershell-ceiling.txt";

    static string Paths(int scripts, bool ceiling = true) =>
        string.Join('\0', Enumerable.Range(0, scripts).Select(i => $"scripts/{i}.ps1")
            .Concat(ceiling ? [CeilingPath] : []).Append(""));

    static (int Code, string Text) Run(int count, string ceiling, int baseCount,
        string? baseCeiling = null, bool trackedCeiling = true)
    {
        string Git(string root, string[] args) => args switch
        {
            ["rev-parse", "--show-toplevel"] => Path.GetTempPath(),
            ["merge-base", "--", "origin/main", "HEAD"] => "base",
            ["ls-files", "-z"] => Paths(count, trackedCeiling),
            ["ls-tree", "-r", "--name-only", "-z", "base"] => Paths(baseCount, baseCeiling is not null),
            ["show", "base:quality/powershell-ceiling.txt"] => baseCeiling!,
            _ => throw new InvalidOperationException("unexpected git command")
        };
        using var output = new StringWriter();
        var code = PowerShellRatchetCommand.Run([], output, Git, path =>
        {
            Assert.Equal(Path.Combine(Path.GetTempPath(), "quality", "powershell-ceiling.txt"), path);
            return ceiling;
        });
        return (code, output.ToString());
    }

    [Theory]
    [InlineData(100, "100\n", 100, null)]
    [InlineData(99, "99\r\n", 100, "100\n")]
    [InlineData(0, "0", 1, "1\n")]
    public void Matching_or_lowered_ceiling_passes(int count, string ceiling, int baseCount, string? baseCeiling) =>
        Assert.Equal(0, Run(count, ceiling, baseCount, baseCeiling).Code);

    [Fact]
    public void Added_script_fails_when_the_ceiling_is_unchanged()
    {
        var result = Run(101, "100\n", 100, "100\n");
        Assert.Equal(1, result.Code);
        Assert.Contains("tracked .ps1 count 101 exceeds ceiling 100", result.Text);
    }

    [Fact]
    public void Deletion_requires_lowering_the_ceiling_in_the_same_change()
    {
        var result = Run(99, "100\n", 100, "100\n");
        Assert.Equal(1, result.Code);
        Assert.Contains("lower the ceiling to 99", result.Text);
    }

    [Fact]
    public void Raising_both_count_and_ceiling_cannot_reset_the_ratchet()
    {
        var result = Run(101, "101\n", 100, "100\n");
        Assert.Equal(1, result.Code);
        Assert.Contains("ceiling 101 exceeds base limit 100", result.Text);
    }

    [Fact]
    public void Bootstrap_cannot_raise_the_base_script_count() =>
        Assert.Equal(1, Run(101, "101\n", 100).Code);

    [Fact]
    public void Recorded_base_ceiling_remains_binding_even_when_base_count_is_higher() =>
        Assert.Equal(1, Run(100, "100\n", 100, "99\n").Code);

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("+100")]
    [InlineData(" 100")]
    [InlineData("100 ")]
    [InlineData("100\n99\n")]
    [InlineData("100\n\n")]
    [InlineData("2147483648")]
    public void Malformed_current_or_base_ceiling_fails_closed(string malformed)
    {
        var current = Run(100, malformed, 100, "100\n");
        var baseline = Run(100, "100\n", 100, malformed);
        Assert.Equal(1, current.Code);
        Assert.Equal(1, baseline.Code);
        Assert.Contains("must contain one nonnegative integer line", current.Text);
        Assert.Contains("must contain one nonnegative integer line", baseline.Text);
    }

    [Fact]
    public void Untracked_ceiling_is_not_accepted() =>
        Assert.Equal(1, Run(100, "100\n", 100, trackedCeiling: false).Code);

    [Fact]
    public void Explicit_repository_and_base_are_used_without_fetching()
    {
        var root = Path.GetTempPath();
        string Git(string directory, string[] args)
        {
            Assert.Equal(root, directory);
            return args switch
            {
                ["rev-parse", "--show-toplevel"] => root,
                ["merge-base", "--", "release", "HEAD"] => "base",
                ["ls-files", "-z"] => Paths(1),
                ["ls-tree", "-r", "--name-only", "-z", "base"] => Paths(2, false),
                _ => throw new InvalidOperationException("unexpected git command")
            };
        }
        using var output = new StringWriter();
        Assert.Equal(0, PowerShellRatchetCommand.Run(["--base", "release", "--repo", root],
            output, Git, _ => "1\n"));
    }

    [Fact]
    public void Nul_paths_count_case_insensitively_without_counting_modules_or_directory_names()
    {
        const string paths = "a\nb.ps1\0UPPER.PS1\0module.psm1\0dir.ps1/file.txt\0quality/powershell-ceiling.txt\0";
        string Git(string root, string[] args) => args switch
        {
            ["rev-parse", "--show-toplevel"] => Path.GetTempPath(),
            ["merge-base", "--", "origin/main", "HEAD"] => "base",
            ["ls-files", "-z"] => paths,
            ["ls-tree", "-r", "--name-only", "-z", "base"] => paths,
            ["show", "base:quality/powershell-ceiling.txt"] => "2\n",
            _ => throw new InvalidOperationException("unexpected git command")
        };
        using var output = new StringWriter();
        Assert.Equal(0, PowerShellRatchetCommand.Run([], output, Git, _ => "2\n"));
        Assert.Contains("tracked .ps1 count 2", output.ToString());
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--base")]
    [InlineData("--base", "--bad")]
    [InlineData("--repo", "")]
    [InlineData("--base", "main", "--base", "other")]
    public void Invalid_options_fail_before_reading(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, PowerShellRatchetCommand.Run(args, output,
            (_, _) => throw new Exception("must not call git"),
            _ => throw new Exception("must not read files")));
    }

    [Fact]
    public void Unreadable_git_or_ceiling_reports_failure()
    {
        using var output = new StringWriter();
        Assert.Equal(1, PowerShellRatchetCommand.Run([], output,
            (_, _) => throw new InvalidOperationException("missing base"),
            _ => throw new Exception("must not read files")));
        Assert.Contains("missing base", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(1, PowerShellRatchetCommand.Run([], output,
            (_, args) => args[0] == "rev-parse" ? Path.GetTempPath() : Paths(1),
            _ => throw new IOException("missing ceiling")));
        Assert.Contains("missing ceiling", output.ToString());
    }

    [Fact]
    public void Git_process_start_failure_reports_evidence_failure()
    {
        using var output = new StringWriter();
        Assert.Equal(1, PowerShellRatchetCommand.Run([], output,
            (_, _) => throw new System.ComponentModel.Win32Exception("git did not start"),
            _ => throw new Exception("must not read files")));
        Assert.Contains("git did not start", output.ToString());
    }

    [Fact]
    public void Command_is_self_registered_with_offline_help()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["powershell-ratchet", "--help"], output));
        Assert.Contains("--base REF", output.ToString());
    }
}
