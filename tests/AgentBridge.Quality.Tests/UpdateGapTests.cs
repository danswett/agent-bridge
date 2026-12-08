using AgentBridge.Quality;
public sealed class UpdateGapTests
{
    [Fact]
    public void Dispatch_accepts_command_local_options_before_validating_the_runtime()
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["measure-update-gap",
            "--publish", "publish with spaces", "--work", "work with spaces", "--runtime", "invalid",
            "--runs", "2", "--real-hooks", "--vpk", "vpk with spaces"], output));
        Assert.Equal("runtime must be win-x64 or win-arm64.", error.Message);
    }
    [Theory]
    [InlineData("--publish", "--publish needs a value.")]
    [InlineData("--unknown", "Unexpected argument '--unknown'.")]
    public void Dispatch_rejects_missing_values_and_unknown_options(string option, string expected)
    {
        using var output = new StringWriter();
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            Program.Run(["measure-update-gap", option], output)).Message);
    }
    [Fact]
    public void Missing_windows_fail_even_when_the_update_installed_successfully()
    {
        var rows = new[] { new UpdateGap.Sample(1, "1.0.1", null, null, 0) };
        Assert.False(UpdateGap.Passed(rows));
        Assert.Null(UpdateGap.Median(rows.Select(r => r.StartS)));
        Assert.False(UpdateGap.Passed([new(1, "1.0.0", 1, 2, 0)]));
        Assert.False(UpdateGap.Passed([new(1, "1.0.1", 1, 2, 1)]));
        Assert.True(UpdateGap.Passed([new(1, "1.0.1", 1, 2, 0)]));
    }
    [Fact]
    public void Medians_ignore_missing_windows_and_average_the_middle_pair()
    {
        using var output = new StringWriter(); UpdateGap.WriteTable([new(1, "1.0.1", 1.5, 2, 0)], output);
        Assert.Equal(string.Join(Environment.NewLine, "", "Run Installed StartS WindowS UpdateExit", "--- --------- ------ ------- ----------", $"{1,3} {"1.0.1",-9} {1.5,6} {2,7} {0,10}", "", "", ""), output.ToString());
        Assert.Equal(2, UpdateGap.Median([3, null, 1, 2]));
        Assert.Equal(2.5, UpdateGap.Median([4, 1, null, 3, 2]));
        Assert.Equal("update gap (win-arm64, 2 runs, hooks real): median 1.5 s to the new process starting, 3 s to its window",
            UpdateGap.Summary("win-arm64", 2, true, [new(1, "1.0.1", 1, 2, 0), new(2, "1.0.1", 2, 4, 0)]));
    }
    [Fact]
    public void Handoff_keeps_paths_as_single_arguments_and_waits_for_the_old_app()
    {
        Assert.Equal(new[] { "--silent", "apply", "--package", @"C:\scratch space\app.nupkg", "--waitPid", "42",
            "--rootDir", @"C:\scratch space\root", "--packageDir", Path.Combine(@"C:\scratch space\root", "packages"),
            "--log", @"C:\scratch space\update.log", "--", "--demo" },
            UpdateGap.ApplyArguments(@"C:\scratch space\app.nupkg", 42, @"C:\scratch space\root", @"C:\scratch space\update.log"));
    }
}
