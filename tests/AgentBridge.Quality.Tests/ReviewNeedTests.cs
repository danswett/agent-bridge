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

    sealed class FakeRelay(ReviewNeed.RelayAnswer answer) : ReviewNeed.IRelay
    {
        public int Reads;
        public ReviewNeed.RelayAnswer Read(string repo, int pr, string head) { Reads++; return answer; }
    }

    static FakeRelay Relay(params object[] records) =>
        new(new(System.Text.Json.JsonSerializer.SerializeToElement(records), null));

    (int Code, string Text) RunRelay(FakeRelay relay, params string[] extra)
    {
        using var output = new StringWriter();
        var code = ReviewNeed.Run(["--repo", "danswett/agent-bridge", "--pr", "7205", "--head", Head, .. extra], output, _ => relay);
        return (code, output.ToString());
    }

    // The relay names the Claude family claude; a sonnet requirement counts a claude record only when its model is a sonnet.
    [Fact]
    public void The_relay_source_reads_final_and_claimed_records_and_needs_no_verdict_folder()
    {
        var relay = Relay(new { family = "gpt", state = "final", verdict = "NOT CLEAN", model = "gpt-6.1-sol", readerSession = "r1" }, new { family = "claude", state = "claimed" });
        var text = RunRelay(relay, "--source", "relay").Text;
        Assert.Contains($"danswett/agent-bridge#7205@{Head}/gpt not-clean relay:r1", text, StringComparison.Ordinal);
        Assert.Contains("/sonnet claimed relay:?", text, StringComparison.Ordinal);
        Assert.Contains("launch: none", text, StringComparison.Ordinal);

        var opus = RunRelay(Relay(new { family = "claude", state = "final", verdict = "CLEAN", model = "claude-opus-5.5" }), "--source", "relay", "--families", "sonnet,claude").Text;
        Assert.Contains("/sonnet invalid relay:?: its model claude-opus-5.5 is not of the sonnet family", opus, StringComparison.Ordinal);
        Assert.Contains("/claude clean", opus, StringComparison.Ordinal);
        Assert.Contains("/gemini needed", RunRelay(Relay(new { family = "claude", state = "claimed" }), "--source", "relay", "--families", "gemini").Text, StringComparison.Ordinal);
    }

    // Until cutover: a family the relay has only as needed takes the verdict folder's answer; the relay's other answers stand.
    [Fact]
    public void Auto_takes_the_relays_answer_unless_it_is_only_needed()
    {
        Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 NOT CLEAN");
        Write(".", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol NOT CLEAN");
        var json = RunRelay(Relay(new { family = "gpt", state = "final", verdict = "CLEAN", model = "gpt-6.1-sol" }), "--source", "auto", "--verdicts", root, "--json").Text;
        Assert.Contains("\"family\":\"gpt\",\"state\":\"clean\"", json, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"relay\"", json, StringComparison.Ordinal);
        Assert.Contains("\"family\":\"sonnet\",\"state\":\"not-clean\"", json, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"files\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relay_that_cannot_answer_falls_back_to_the_folder_in_auto_fails_in_relay_and_is_never_asked_for_files()
    {
        var down = new FakeRelay(new(null, "unavailable"));
        var text = RunRelay(down, "--source", "auto", "--verdicts", root).Text;
        Assert.Contains("relay: unavailable; the verdict folder alone was read", text, StringComparison.Ordinal);
        Assert.Contains("launch: gpt,sonnet", text, StringComparison.Ordinal);
        Assert.Contains("unavailable", Assert.Throws<InvalidOperationException>(() => RunRelay(down, "--source", "relay")).Message, StringComparison.Ordinal);
        Assert.Contains("needs --verdicts", Assert.Throws<ArgumentException>(() => RunRelay(down, "--source", "auto")).Message, StringComparison.Ordinal);
        Assert.Contains("reads no verdict folder", Assert.Throws<ArgumentException>(() => RunRelay(Relay(), "--source", "relay", "--verdicts", root)).Message, StringComparison.Ordinal);
        var reads = down.Reads;
        RunRelay(down, "--verdicts", root);
        Assert.Equal(reads, down.Reads);
        // The real host adapter: a host that cannot be started is a relay that cannot answer.
        Assert.Contains("relay: the host could not be read", Run("--source", "auto", "--host", Path.Combine(root, "no-such-host.exe")).Text, StringComparison.Ordinal);
    }

    (int Code, string Text) Shadow()
    {
        using var output = new StringWriter();
        var code = Program.Run(["review-shadow", "--repo", "danswett/agent-bridge", "--verdicts", root], output);
        return (code, output.ToString());
    }

    void Age(string path, TimeSpan age) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);

    string ClaimAt(string family, TimeSpan age, string folder = "claims", string suffix = "")
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, $"agent-bridge-7205-{Head[..8]}-{family}{suffix}.claim");
        File.WriteAllText(path, "");
        Age(path, age);
        return path;
    }

    // The watcher launched both readers before any verdict existed: agreement, logged once, and a re-run adds nothing.
    [Fact]
    public void A_launch_review_need_would_also_make_agrees_and_is_compared_once()
    {
        ClaimAt("gpt", TimeSpan.FromHours(3));
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromHours(2));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 NOT CLEAN"), TimeSpan.FromHours(2));
        Assert.Contains("compared now: 2 decisions (0 disagree); all: 2 decisions, 1 heads (0 disagree); agreeing heads in a row: 1", Shadow().Text, StringComparison.Ordinal);
        var log = Assert.Single(Directory.GetFiles(Path.Combine(root, "shadow"), "*.txt"));
        Assert.Equal(2, File.ReadAllLines(log).Count(l => l.Contains($"#7205@{Head}/", StringComparison.Ordinal) && l.Contains(" AGREE", StringComparison.Ordinal)));
        Assert.Contains("compared now: 0 decisions", Shadow().Text, StringComparison.Ordinal);
    }

    // A launch for a family that already had a whole read of this exact head is a disagreement, named with the record.
    [Fact]
    public void A_launch_after_this_heads_read_exists_disagrees()
    {
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromHours(4));
        ClaimAt("gpt", TimeSpan.FromHours(3));
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 FULL CLEAN"), TimeSpan.FromHours(2));
        var text = Shadow().Text;
        Assert.Contains("(1 disagree)", text, StringComparison.Ordinal);
        Assert.Contains($"DISAGREE danswett/agent-bridge#7205@{Head}/gpt", text, StringComparison.Ordinal);
        Assert.Contains("says clean where the watcher launched it", text, StringComparison.Ordinal);
        Assert.Contains("agreeing heads in a row: 0", text, StringComparison.Ordinal);
    }

    // A family review-need needs that the watcher never launched disagrees, once the head's first launch is a claim's life old;
    // a claim later moved aside under claims/ still counts as a launch.
    [Fact]
    public void A_needed_family_the_watcher_never_launched_disagrees_unless_a_moved_claim_shows_it_did()
    {
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 FULL CLEAN"), TimeSpan.FromHours(2));
        Assert.Contains("review-need needs it; the watcher never launched it", Shadow().Text, StringComparison.Ordinal);

        // A later launch for a newer head of the same pull request means a push superseded this one: not a miss.
        Directory.Delete(Path.Combine(root, "shadow"), recursive: true);
        var newer = Path.Combine(root, "claims", $"agent-bridge-7205-{Older[..8]}-gpt.claim");
        File.WriteAllText(newer, "");
        Age(newer, TimeSpan.FromHours(1));
        Assert.DoesNotContain("never launched", Shadow().Text, StringComparison.Ordinal);
        File.Delete(newer);

        Directory.Delete(Path.Combine(root, "shadow"), recursive: true);
        ClaimAt("gpt", TimeSpan.FromHours(3), Path.Combine("claims", "stale-S52"), "-1937");
        Assert.Contains("(0 disagree); agreeing heads in a row: 1", Shadow().Text, StringComparison.Ordinal);
    }

    // A relaunch while an earlier claim in claims/ (any name) still held disagrees; one whose earlier claim was moved aside
    // (declared dead) agrees. A launch older than the reporting window still counts as a launch.
    [Fact]
    public void A_relaunch_over_a_live_claim_disagrees_over_a_moved_one_agrees_and_an_old_launch_is_not_a_miss()
    {
        ClaimAt("gpt", TimeSpan.FromHours(3), Path.Combine("claims", "stale-S52"), "-0100");
        ClaimAt("gpt", TimeSpan.FromHours(2.8));
        ClaimAt("gpt", TimeSpan.FromHours(2.5), suffix: "-2");
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromHours(2));
        ClaimAt("sonnet", TimeSpan.FromHours(50), Path.Combine("claims", "stale-S51"));
        var text = Shadow().Text;
        Assert.Contains("compared now: 3 decisions (1 disagree)", text, StringComparison.Ordinal);
        Assert.Contains("says claimed where the watcher launched it: agent-bridge-7205-3adab36a-gpt.claim", text, StringComparison.Ordinal);
        Assert.DoesNotContain("never launched", text, StringComparison.Ordinal);
        Assert.All(File.ReadAllLines(Path.Combine(root, "shadow", "compared.tsv")), l => Assert.StartsWith("danswett/agent-bridge|7205|", l, StringComparison.Ordinal));
    }

    // As review-need's folder source reads it: a claim exactly a life old has expired, and a claim renamed aside (-HHMM) is not
    // claims/repo-pr-head8-family.claim, so neither holds a later launch. A launch for a head no verdict names yet waits.
    [Fact]
    public void An_expired_or_renamed_earlier_claim_does_not_hold_a_relaunch_and_an_unnamed_head_waits()
    {
        var start = DateTime.UtcNow - TimeSpan.FromHours(3);
        void At(string path, DateTime when) { File.WriteAllText(path, ""); File.SetLastWriteTimeUtc(path, when); }
        var claims = Directory.CreateDirectory(Path.Combine(root, "claims")).FullName;
        At(Path.Combine(claims, $"agent-bridge-7205-{Head[..8]}-gpt.claim"), start);
        At(Path.Combine(claims, $"agent-bridge-7205-{Head[..8]}-gpt-2.claim"), start.AddMinutes(120));
        At(Path.Combine(claims, $"agent-bridge-7205-{Head[..8]}-sonnet-0915.claim"), start);
        At(Path.Combine(claims, $"agent-bridge-7205-{Head[..8]}-sonnet.claim"), start.AddMinutes(30));
        At(Path.Combine(claims, $"agent-bridge-7206-{Older[..8]}-gpt.claim"), start);
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromMinutes(30));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 FULL CLEAN"), TimeSpan.FromMinutes(30));
        var text = Shadow().Text;
        Assert.Contains("compared now: 4 decisions (0 disagree)", text, StringComparison.Ordinal);
        Assert.Contains("waiting for a verdict naming the head: 1 decisions", text, StringComparison.Ordinal);
    }

    // A family never launched for a head is judged as the records stood a claim's life after the head's first launch: a
    // verdict that turned up only later does not excuse the miss.
    [Fact]
    public void A_never_launched_family_is_judged_as_of_a_claim_life_after_the_first_launch()
    {
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 FULL CLEAN"), TimeSpan.FromHours(2));
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromMinutes(30));
        Assert.Contains("review-need needs it; the watcher never launched it", Shadow().Text, StringComparison.Ordinal);
        Assert.Contains("--families needs one value", Assert.Throws<ArgumentException>(() => Program.Run(
            ["review-shadow", "--repo", "danswett/agent-bridge", "--verdicts", root, "--families", "gpt", "--families", "sonnet"], TextWriter.Null)).Message, StringComparison.Ordinal);
    }

    string ShadowRelay(FakeRelay relay)
    {
        using var output = new StringWriter();
        ReviewNeed.RunShadow(["--repo", "danswett/agent-bridge", "--verdicts", root, "--relay"], output, _ => relay);
        return output.ToString();
    }

    string ShadowRelayFor(FakeRelay relay, string families)
    {
        using var output = new StringWriter();
        ReviewNeed.RunShadow(["--repo", "danswett/agent-bridge", "--verdicts", root, "--relay", "--families", families], output, _ => relay);
        return output.ToString();
    }

    // A head whose families all have a final verdict in the folder is read once from the relay, and each family's state must
    // match; until then it is never read. A relay that cannot answer records nothing, so the head is tried again.
    [Fact]
    public void The_relay_is_read_once_per_finished_head_and_must_match_the_folder()
    {
        ClaimAt("gpt", TimeSpan.FromHours(3));
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromHours(2));
        var unread = Relay();
        Assert.Contains("relay: compared now: 0 heads", ShadowRelay(unread), StringComparison.Ordinal);
        Assert.Equal(0, unread.Reads);

        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 NOT CLEAN"), TimeSpan.FromHours(2));
        Assert.Contains("stopped, the relay could not answer: unavailable", ShadowRelay(new FakeRelay(new(null, "unavailable"))), StringComparison.Ordinal);
        var disagree = ShadowRelay(Relay(new { family = "gpt", state = "final", verdict = "CLEAN", model = "gpt-6.1-sol" }, new { family = "claude", state = "claimed" }));
        Assert.Contains("relay: compared now: 1 heads (1 disagree)", disagree, StringComparison.Ordinal);
        Assert.Contains("sonnet files=not-clean relay=claimed", disagree, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt files=", disagree, StringComparison.Ordinal);
        var again = Relay();
        Assert.Contains("relay: compared now: 0 heads", ShadowRelay(again), StringComparison.Ordinal);
        Assert.Equal(0, again.Reads);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "shadow"), "relay-*.txt"));
    }

    [Fact]
    public void A_relay_that_matches_the_folder_agrees()
    {
        ClaimAt("gpt", TimeSpan.FromHours(3));
        ClaimAt("sonnet", TimeSpan.FromHours(3));
        Age(Write("processed", Head[..8], "gpt", $"VERDICT agent-bridge#7205 {Head} gpt-6.1-sol FULL CLEAN"), TimeSpan.FromHours(2));
        Age(Write("processed", Head[..8], "sonnet", $"VERDICT agent-bridge#7205 {Head} claude-sonnet-5.5 NOT CLEAN"), TimeSpan.FromHours(2));
        var relay = Relay(new { family = "gpt", state = "final", verdict = "CLEAN", model = "gpt-6.1-sol" },
            new { family = "claude", state = "final", verdict = "NOT CLEAN", model = "claude-sonnet-5.5" });
        // A run for gpt alone records gpt; a later run that also requires sonnet reads the head again for it.
        ReviewNeed.RunShadow(["--repo", "danswett/agent-bridge", "--verdicts", root, "--relay", "--families", "gpt"], TextWriter.Null, _ => relay);
        var text = ShadowRelay(relay);
        Assert.Equal(2, relay.Reads);
        Assert.Contains("relay: compared now: 1 heads (0 disagree); all: 1 heads (0 disagree); agreeing heads in a row: 1", text, StringComparison.Ordinal);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(root, "shadow", "relay.tsv")).Length);
        // A streak counts a head only once it is read for every family required now.
        Assert.Contains("all: 0 heads (0 disagree); agreeing heads in a row: 0; not yet read for every family: 1 heads",
            ShadowRelayFor(relay, "gpt,sonnet,gemini"), StringComparison.Ordinal);
        // ...including a head recorded for none of them yet.
        Assert.Contains("all: 0 heads (0 disagree); agreeing heads in a row: 0; not yet read for every family: 1 heads",
            ShadowRelayFor(relay, "gemini"), StringComparison.Ordinal);
        Assert.Contains("only read with --relay", Assert.Throws<ArgumentException>(() => Program.Run(["review-shadow", "--repo", "danswett/agent-bridge", "--verdicts", root, "--host", "x"], TextWriter.Null)).Message, StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
