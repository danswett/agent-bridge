using AgentBridge.Quality;
using Xunit;

// Audit B2 (#6331): the plan rots as new classes land unlisted in the remainder shard. shard-verify warns above --max-remainder-share and fails only above --fail-remainder-share.
public sealed class ShardRemainderGuardTests
{
    static readonly string Dll = typeof(ShardRemainderGuardTests).Assembly.Location;
    static readonly string Project = Path.GetFileNameWithoutExtension(Dll);

    static (int Code, string Output) Verify(string planJson, params string[] extra)
    {
        var dir = Directory.CreateTempSubdirectory("remainder-").FullName;
        try
        {
            var plan = Path.Combine(dir, "plan.json");
            File.WriteAllText(plan, planJson);
            var output = new StringWriter();
            return (Program.Run(["shard-verify", "--plan", plan, "--dll", Dll, .. extra], output), output.ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    // Nothing listed: every method of this assembly lands in the remainder, shard 3.
    static readonly string Unlisted = """{ "shards": 3, "projects": {} }""";
    static readonly string Listed = $$"""{ "shards": 3, "whole": { "1": ["{{Project}}"] } }""";

    [Fact]
    public void A_remainder_above_the_threshold_warns_with_the_counts_and_the_fix_but_passes()
    {
        var (code, output) = Verify(Unlisted, "--max-remainder-share", "0.4");

        Assert.Equal(0, code);
        Assert.Contains("::warning title=Shard plan drift::the remainder shard (shard 3) runs ", output, StringComparison.Ordinal);
        Assert.Contains("(100.0%) because the plan does not list them, above the 40.0% threshold", output, StringComparison.Ordinal);
        Assert.Contains("regenerate quality/test-shards.json with shard-plan", output, StringComparison.Ordinal);
        Assert.Contains("quality/README.md S4", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_remainder_above_the_failure_ceiling_fails()
    {
        var (code, output) = Verify(Unlisted, "--max-remainder-share", "0.4", "--fail-remainder-share", "0.6");

        Assert.Equal(1, code);
        Assert.Contains("FAIL: the remainder shard (shard 3)", output, StringComparison.Ordinal);
        Assert.Contains("above the 60.0% failure ceiling", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_remainder_below_the_threshold_passes_quietly()
    {
        var (code, output) = Verify(Listed, "--max-remainder-share", "0.4", "--fail-remainder-share", "0.6");

        Assert.Equal(0, code);
        Assert.Contains("; 0 run in the remainder", output, StringComparison.Ordinal);
        Assert.DoesNotContain("::warning", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_options_a_full_remainder_passes_as_before()
    {
        var (code, output) = Verify(Unlisted);

        Assert.Equal(0, code);
        Assert.DoesNotContain("::warning", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("-0.1")]
    [InlineData("forty")]
    public void A_share_that_is_not_a_fraction_is_refused(string share) =>
        Assert.Contains("--max-remainder-share needs a fraction from 0 to 1", Assert.Throws<ArgumentException>(() => Verify(Listed, "--max-remainder-share", share)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData(40, null, null)]      // exactly at the threshold: within it
    [InlineData(41, false, null)]     // above the threshold: a warning
    [InlineData(60, false, null)]     // at the ceiling: still a warning
    [InlineData(61, true, null)]      // above the ceiling: a failure
    [InlineData(99, true, "only")]    // a ceiling without a threshold still fails
    public void The_guard_compares_the_share_strictly_against_each_bound(int remainder, bool? fails, string? ceilingOnly)
    {
        var guard = ShardVerify.RemainderGuard(remainder, 100, 4, ceilingOnly is null ? 0.4 : null, 0.6);

        Assert.Equal(fails, guard?.Fails);
    }
}
