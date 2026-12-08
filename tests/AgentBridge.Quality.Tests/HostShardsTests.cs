using System.Text.Json;
using AgentBridge.Quality;

public sealed class HostShardsTests
{
    static string Weights => Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
        "quality", "baselines", "host-test-class-seconds.json");

    static string Filter(int shard, int of, string? weights = null)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["host-shards", "--shard", $"{shard}", "--of", $"{of}",
            "--weights", weights ?? Weights], output));
        return output.ToString();
    }

    static bool Runs(string filter, string test) => filter.Trim().Split('|').Any(or =>
        or.Split('&').All(term => term.StartsWith("FullyQualifiedName!~", StringComparison.Ordinal)
            ? !test.Contains(term["FullyQualifiedName!~".Length..], StringComparison.Ordinal)
            : test.Contains(term["FullyQualifiedName~".Length..], StringComparison.Ordinal)));

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void No_listed_new_or_suffix_matching_test_is_lost_or_run_twice(int of)
    {
        using var data = JsonDocument.Parse(File.ReadAllText(Weights));
        var tests = data.RootElement.GetProperty("classes").EnumerateObject()
            .SelectMany(p => new[] { $"{p.Name}.First", $"{p.Name}.Second(x: 1)" })
            .Concat(["NewlyAddedTests.Works", "ZzzTests.Works", "AgentReplyFlowTests.Works",
                "AgentBridge.Host.Tests.OtherTests.Works"]);
        var filters = Enumerable.Range(1, of).Select(s => Filter(s, of)).ToArray();
        Assert.All(tests, test => Assert.Single(filters, f => Runs(f, test)));
    }

    [Fact]
    public void Suffix_collisions_stay_together_and_the_split_is_stable_and_balanced()
    {
        var filters = Enumerable.Range(1, 3).Select(s => Filter(s, 3)).ToArray();
        var answer = Assert.Single(filters, f => Runs(f, "AnswerFlowTests.First"));
        Assert.True(Runs(answer, "AgentAnswerFlowTests.First"));
        Assert.Equal(filters, Enumerable.Range(1, 3).Select(s => Filter(s, 3)));
        using var data = JsonDocument.Parse(File.ReadAllText(Weights));
        var classes = data.RootElement.GetProperty("classes").EnumerateObject().ToArray();
        var seconds = filters.Select(f => classes.Where(p => Runs(f, $"{p.Name}.X")).Sum(p => p.Value.GetDouble())).ToArray();
        var biggest = classes.Where(p => p.Name.EndsWith("AnswerFlowTests", StringComparison.Ordinal)).Sum(p => p.Value.GetDouble());
        Assert.True(seconds.Max() <= Math.Max(biggest, seconds.Sum() / 3 * 1.15));
    }

    [Fact]
    public void One_shard_prints_an_empty_line_and_does_not_read_weights() =>
        Assert.Equal(Environment.NewLine, Filter(1, 1, Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.missing")));

    [Theory]
    [InlineData(0, 3)]
    [InlineData(4, 3)]
    [InlineData(1, 0)]
    public void Invalid_shard_numbers_are_refused(int shard, int of) =>
        Assert.Equal($"Shard must be 1..{of}.",
            Assert.Throws<ArgumentException>(() => Filter(shard, of)).Message);

    [Theory]
    [InlineData(65)]
    [InlineData(int.MaxValue)]
    public void Excessive_shard_counts_are_refused_before_reading_weights(int of) =>
        Assert.Equal("Shard count must be 1..64.",
            Assert.Throws<ArgumentException>(() =>
                Filter(1, of, Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.missing"))).Message);

    [Fact]
    public void The_64_shard_boundary_runs_each_listed_and_new_class_exactly_once()
    {
        var file = Path.Combine(Path.GetTempPath(), $"host-weights-{Guid.NewGuid():N}.json");
        try
        {
            var classes = Enumerable.Range(0, 64).Select(i => $"Class{i:D2}Tests").ToArray();
            File.WriteAllText(file, JsonSerializer.Serialize(new { classes = classes.ToDictionary(c => c, _ => 1) }));
            var filters = Enumerable.Range(1, 64).Select(s => Filter(s, 64, file)).ToArray();
            Assert.All(classes.Append("NewTests"), name =>
                Assert.Single(filters, f => Runs(f, $"{name}.Works")));
            Assert.True(Runs(filters[^1], "NewTests.Works"));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("--weights", "--weights needs a value.")]
    [InlineData("--other", "Unexpected argument '--other'.")]
    public void Command_options_are_validated_before_reading_weights(string option, string expected) =>
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            Program.Run(["host-shards", "--shard", "1", option], TextWriter.Null)).Message);

    [Fact]
    public void Rest_load_ties_and_sorted_filter_lines_match_the_original_contract()
    {
        var file = Path.Combine(Path.GetTempPath(), $"host-weights-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{"rest":20,"classes":{"ZTests":10,"BTests":10,"ATests":10}}""");
            Assert.Equal($"FullyQualifiedName~ATests.|FullyQualifiedName~ZTests.{Environment.NewLine}", Filter(1, 3, file));
            Assert.Equal($"FullyQualifiedName~BTests.{Environment.NewLine}", Filter(2, 3, file));
            Assert.Equal($"FullyQualifiedName!~ATests.&FullyQualifiedName!~BTests.&FullyQualifiedName!~ZTests.{Environment.NewLine}",
                Filter(3, 3, file));
            File.WriteAllText(file, """{"rest":0,"classes":{"OnlyTests":10}}""");
            Assert.Equal("Shard 2 of 3 would have no filter; the weights file lists too few classes.",
                Assert.Throws<InvalidOperationException>(() => Filter(2, 3, file)).Message);
            File.WriteAllText(file, """{"classes":{"ATests":10,"BTests":20}}""");
            Assert.Equal($"FullyQualifiedName~BTests.{Environment.NewLine}", Filter(1, 2, file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Default_weights_and_default_shard_count_match_explicit_options()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["host-shards", "--shard", "1", "--repo",
            ChangedFiles.RepoRoot(AppContext.BaseDirectory)], output));
        Assert.Equal(Filter(1, 3), output.ToString());
    }
}
