using AgentBridge.Host;
using Xunit;

public sealed class UnpushedWorkStartInfoTests
{
    [Fact]
    public void The_scrub_keeps_the_no_lock_and_no_prompt_settings_the_check_sets_itself()
    {
        var inherited = new Dictionary<string, string>
        {
            ["GIT_OPTIONAL_LOCKS"] = "1", ["GIT_TERMINAL_PROMPT"] = "1",
            ["GIT_DIR"] = "another-repository", ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "core.fsmonitor", ["GIT_CONFIG_VALUE_0"] = "unexpected-command",
            ["AB_UNPUSHED_FIXTURE"] = "kept",
        };
        var before = inherited.Keys.Select(Environment.GetEnvironmentVariable).ToArray();

        var start = UnpushedWork.StartInfo("fixture-repository", inherited, "status", "--porcelain");

        Assert.Equal("0", start.Environment["GIT_OPTIONAL_LOCKS"]);
        Assert.Equal("0", start.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal(["GIT_OPTIONAL_LOCKS", "GIT_TERMINAL_PROMPT"],
            start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal));
        Assert.Equal("kept", start.Environment["AB_UNPUSHED_FIXTURE"]);
        Assert.Equal(["-C", "fixture-repository", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "status", "--porcelain"], start.ArgumentList);
        Assert.Equal(before, inherited.Keys.Select(Environment.GetEnvironmentVariable).ToArray());
        Assert.Equal("1", inherited["GIT_OPTIONAL_LOCKS"]);
        Assert.Equal("1", inherited["GIT_TERMINAL_PROMPT"]);
    }
}
