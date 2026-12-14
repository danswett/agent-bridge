namespace AgentBridge.Quality.Tests;

public sealed class ReviewNeedTests : IDisposable
{
    const string Head = "3adab36a10bc8834958a9c82f2b61e06a7295003";
    const string Older = "850e64ed82433ae0c9db52b2d5555bc2e9cc6c41";
    readonly string root = Directory.CreateTempSubdirectory("review-need-").FullName;

    string Write(string folder, string head8, string family, string header)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        var path = Path.Combine(dir, $"agent-bridge-7205-{head8}-{family}.txt");
        File.WriteAllText(path, header + "\nAI-authored by a reader\n");
        return path;
    }

    void Claim(string family, TimeSpan age)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "claims")).FullName, $"agent-bridge-7205-{Head[..8]}-{family}.claim");
        File.WriteAllText(path, "");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
    }

    (int Code, string Text) Run(params string[] extra)
    {
        using var output = new StringWriter();
        var code = Program.Run(["review-need", "--repo", "danswett/agent-bridge", "--pr", "7205", "--head", Head, "--verdicts", root, .. extra], output);
        return (code, output.ToString());
    }

    [Fact]
    public void Each_family_is_needed_until_a_whole_read_of_this_exact_head_exists_and_a_not_clean_one_counts_as_read()
    {
        Assert.Contains("launch: gpt,sonnet", Run().Text, StringComparison.Ordinal);
        Write(".", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN");
        Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 NOT CLEAN");
        var text = Run().Text;
        Assert.Contains($"danswett/agent-bridge#7205@{Head}/gpt clean ", text, StringComparison.Ordinal);
        Assert.Contains($"danswett/agent-bridge#7205@{Head}/sonnet not-clean ", text, StringComparison.Ordinal);
        Assert.Contains("launch: none", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_read_of_an_older_head_makes_the_family_stale_and_a_live_claim_holds_it_until_it_expires()
    {
        Write("processed", Older[..8], "gpt", $"VERDICT agent-bridge#7205 {Older} gpt-6.1-sol FULL CLEAN");
        var stale = Run("--json").Text;
        Assert.Contains("\"family\":\"gpt\",\"state\":\"stale\"", stale, StringComparison.Ordinal);
        Assert.Contains($"\"otherHeads\":[\"{Older[..8]}\"]", stale, StringComparison.Ordinal);
        Claim("gpt", TimeSpan.FromMinutes(5));
        Assert.Contains("\"family\":\"gpt\",\"state\":\"claimed\",", Run("--json").Text, StringComparison.Ordinal);
        Assert.Contains("\"family\":\"gpt\",\"state\":\"stale\"", Run("--json", "--claim-minutes", "4").Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("VERDICT agent-bridge#7205 {0} claude-sonnet-5.5 FULL CLEAN", "not of the gpt family")]
    [InlineData("VERDICT agent-bridge#7205 {0} gpt-6.1-sol PARTIAL CLEAN", "not a whole FULL CLEAN read")]
    [InlineData("VERDICT agent-bridge#7205 {0} gpt-6.1-sol FULL CLEAN SCOPE=A", "not a whole FULL CLEAN read")]
    [InlineData("VERDICT agent-bridge#7206 {0} gpt-6.1-sol FULL CLEAN", "is for agent-bridge#7206")]
    [InlineData("FULL CLEAN", "first line is not")]
    [InlineData("VERDICT agent-bridge#7205 3adab36aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa gpt-6.1-sol FULL CLEAN", "a different commit with the same first 8")]
    [InlineData("VERDICT agent-bridge#7205 " + Older + " gpt-6.1-sol FULL CLEAN", "not the file's 3adab36a")]
    public void A_record_filed_under_this_head_that_does_not_bind_to_it_is_invalid_never_done_or_needed(string header, string why)
    {
        Write(".", Head[..8], "gpt", string.Format(System.Globalization.CultureInfo.InvariantCulture, header, Head));
        var text = Run("--families", "gpt").Text;
        Assert.Contains("/gpt invalid", text, StringComparison.Ordinal);
        Assert.Contains(why, text, StringComparison.Ordinal);
        Assert.Contains("launch: none", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Records_of_one_head_that_disagree_are_invalid()
    {
        Write(".", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN");
        Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol NOT CLEAN");
        Assert.Contains("disagree", Run("--families", "gpt").Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "--head", "3ADAB36A10BC8834958A9C82F2B61E06A7295003" }, "full 40-character lowercase")]
    [InlineData(new[] { "--families", "gpt,gpt" }, "distinct lowercase")]
    [InlineData(new[] { "--claim-minutes", "0" }, "positive number")]
    [InlineData(new[] { "--bogus", "1" }, "Unexpected argument")]
    public void Bad_options_are_refused(string[] extra, string message)
    {
        using var output = new StringWriter();
        var args = new List<string> { "review-need", "--repo", "danswett/agent-bridge", "--pr", "7205", "--verdicts", root };
        if (extra[0] != "--head") args.AddRange(["--head", Head]);
        args.AddRange(extra);
        Assert.Contains(message, Assert.Throws<ArgumentException>(() => Program.Run([.. args], output)).Message, StringComparison.Ordinal);
    }

    sealed class OneClaim(DateTimeOffset written) : ReviewNeed.IRecords
    {
        public IReadOnlyList<ReviewNeed.VerdictFile> Verdicts(string repoName, int pr, string family) => [];
        public IReadOnlyList<ReviewNeed.ClaimFile> Claims(string repoName, int pr, string head8, string family) => [new("claim", written)];
    }

    // A claim is live from 5 minutes ahead (clock skew) until its life ends; one dated further ahead, or exactly a life old, holds nothing.
    [Theory]
    [InlineData(0, true)]
    [InlineData(-5, true)]
    [InlineData(-6, false)]
    [InlineData(-60 * 24 * 30, false)]
    [InlineData(119, true)]
    [InlineData(120, false)]
    public void A_claim_holds_its_family_only_while_its_age_is_within_skew_and_life(int ageMinutes, bool claimed)
    {
        var now = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
        var need = Assert.Single(ReviewNeed.Evaluate("danswett/agent-bridge", 7205, Head, ["gpt"], new OneClaim(now.AddMinutes(-ageMinutes)), now, TimeSpan.FromMinutes(120)));
        Assert.Equal(claimed ? ReviewNeed.State.Claimed : ReviewNeed.State.Needed, need.State);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
