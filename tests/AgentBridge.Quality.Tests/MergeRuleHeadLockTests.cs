namespace AgentBridge.Quality.Tests;

// --head-lock: a scoped writer that holds only its own head's lock (merge-rule.yml), beside the global sweeps.
public partial class MergeRuleTests
{
    // Main went red after this run last read it, and a sweep may already have posted failure here: after posting a success,
    // the run reads main again and judges the head again, so the older read never outlasts the newer verdict. Without
    // the head lock (barrier slice 2, under the global lock) the new generation isn't drained, so a sweep judges it again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_scoped_success_is_judged_again_when_main_changed_while_it_was_posted(bool headLock)
    {
        FakeGitHub? github = null;
        var red = MainRuns((5, "completed", "failure", 1));
        github = new FakeGitHub(GraphQLPullRequest(Head), onPost: sha =>
        {
            if (sha == Head && github!.CurrentRuns != red) github.CurrentRuns = red;
        });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            string[] args = ["--sha", Head, "--coalesce", .. headLock ? ["--head-lock"] : Array.Empty<string>(), "--post", "--config", config];
            var recorded = RecordMain(github, config).Count;
            MergeRuleCommand.Run(args, output, github, OnMain);
            Assert.Equal(2, github.Posted.Count);
            Assert.StartsWith($"{Head} success merge-rule ", github.Posted[0], StringComparison.Ordinal);
            Assert.StartsWith($"{Head} failure merge-rule ", github.Posted[1], StringComparison.Ordinal);
            if (headLock)
            {
                Assert.Contains("judging it again", output.ToString(), StringComparison.Ordinal);
                Assert.Equal(recorded, github.Checkpoints.Count);
            }
        }
        finally { File.Delete(config); }
    }

    // While main is red, a head-locked run judges only its own head: the drain of every other head is the sweeps' job, under
    // the global lock, so it never checkpoints a generation or posts on a head it doesn't hold.
    [Theory]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void A_head_locked_run_never_drains_or_checkpoints(string scope)
    {
        const string Success = "Copilot reviewed abcdef0; every check passed; independent review on file";
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, mergeRule: ("success", Success), number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run([scope, scope == "--pr" ? "42" : Head, "--coalesce", "--head-lock", "--post", "--config", config], output, github, OnMain);
            Assert.StartsWith($"{Head} failure merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Empty(github.Checkpoints);
            Assert.DoesNotContain("judging every open pull request", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    // Engineering's fallback: main moving under every one of the 3 judgements never leaves a success judged against a
    // generation it won't merge onto; the head is held (pending) for a sweep under the global lock.
    [Fact]
    public void A_head_whose_main_keeps_moving_is_held_for_a_sweep_after_three_judgements()
    {
        FakeGitHub? github = null;
        var greens = new[] { MainRuns((2, "completed", "success", 1)), MainRuns((3, "completed", "success", 1)) };
        var flips = 0;
        var config = WriteConfig();
        // Each main is recorded as a sweep would record it (barrier slice 3), so every judgement here is a recorded success.
        var records = new List<(string Sha, string State, string Generation)>[2];
        github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: greens[0], onPost: sha =>
        {
            if (sha != Head) return;
            github!.CurrentRuns = greens[++flips % 2];
            github.Checkpoints.Add(records[flips % 2][^1]);
        });
        try
        {
            var output = new StringWriter();
            records[1] = RecordMain(new FakeGitHub(GraphQLPullRequest(Head)), config, greens[1]);
            records[0] = RecordMain(github, config, greens[0]);
            var before = github.Checkpoints.Count;
            Assert.Equal(1, MergeRuleCommand.Run(["--sha", Head, "--coalesce", "--head-lock", "--post", "--config", config], output, github, OnMain));
            Assert.Equal(MergeRuleCommand.HeadLockPasses, github.Posted.Count(p => p.StartsWith($"{Head} success ", StringComparison.Ordinal)));
            Assert.StartsWith($"{Head} pending merge-rule Main changed while this head was judged", github.Posted.Last(), StringComparison.Ordinal);
            // Only this test's records (one per post on the head) were added: a head-locked run checkpoints nothing itself.
            Assert.Equal(before + github.Posted.Count(p => p.StartsWith(Head, StringComparison.Ordinal)), github.Checkpoints.Count);
        }
        finally { File.Delete(config); }
    }

    // Barrier slice 2: a success names its main generation in its target_url; the same success judged against another
    // generation is posted again, never skipped as unchanged.
    [Fact]
    public void A_success_tagged_with_another_generation_is_posted_again()
    {
        const string Success = "Copilot reviewed abcdef0; every check passed; independent review on file";
        static string With(string? url) => GraphQLPullRequest(Head, extraStatuses: url is null ? null :
            [new { context = "merge-rule", state = "SUCCESS", description = Success, createdAt = "2026-11-03T20:09:00Z", targetUrl = url, creator = new { login = "github-actions" } }]);
        var config = WriteConfig();
        try
        {
            string[] args = ["--sha", Head, "--post", "--target-url", "https://run/1", "--config", config];
            var first = new FakeGitHub(With(null));
            RecordMain(first, config);
            MergeRuleCommand.Run(args, new StringWriter(), first, OnMain);
            var url = Assert.Single(first.Posted).Split(' ').Last();
            Assert.NotNull(MergeRuleCommand.GenerationTag(url));

            var same = new FakeGitHub(With(url));
            RecordMain(same, config);
            MergeRuleCommand.Run(args, new StringWriter(), same, OnMain);
            Assert.Empty(same.Posted);

            var stale = new FakeGitHub(With("https://run/0?generation=0123456789abcdef"));
            RecordMain(stale, config);
            MergeRuleCommand.Run(args, new StringWriter(), stale, OnMain);
            Assert.EndsWith(url, Assert.Single(stale.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("https://run/1", "https://run/1?generation=fedcba9876543210")]
    [InlineData("https://run/1?generation=0123456789abcdef", "https://run/1?generation=fedcba9876543210")]
    [InlineData("https://run/1?a=1&generation=0123456789abcdef&b=2#logs", "https://run/1?a=1&b=2&generation=fedcba9876543210#logs")]
    [InlineData("https://run/1?generation=0123456789abcdef#logs", "https://run/1#logs", true)]
    public void A_target_url_carries_exactly_one_generation_before_its_fragment(string url, string tagged, bool retired = false)
    {
        Assert.Equal(tagged, MergeRuleCommand.WithGeneration(url, retired ? null : "fedcba9876543210" + new string('0', 48)));
        Assert.Equal(retired ? null : "fedcba9876543210", MergeRuleCommand.GenerationTag(tagged));
    }

    // Barrier slice 3: a sweep never overwrites a newer hold. Main moving between the sweep's judgement and its POST makes the
    // hold the newer word: nothing is posted, and the head is judged again on the new main. A hold older than the sweep's
    // judgement (main unchanged) is replaced by its success.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_sweep_never_overwrites_a_newer_hold(bool mainMoves)
    {
        var held = GraphQLPullRequest(Head, mergeRule: ("pending", MergeRuleCommand.HoldDescription));
        FakeGitHub? github = null;
        // The sweep's assessment reads the pull request once; publication's re-read, just before the POST, is the 2nd read.
        var byNumber = new OnRead(new Dictionary<int, string> { [42] = held }, 2, () =>
        {
            if (mainMoves) github!.CurrentRuns = MainRuns((2, "completed", "success", 1));
        });
        github = new FakeGitHub(held, listed: [held], byNumber: byNumber);
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--target-url", "https://run/1", "--config", config], output, github, OnMain);
            // Either way only one success lands, judged on the main it stands on: had the sweep posted over the hold with main
            // moved, a stale success would stand until the end-of-drain probe judged it again and posted a second.
            Assert.Equal(mainMoves, output.ToString().Contains("Main evidence changed", StringComparison.Ordinal));
            Assert.StartsWith($"{Head} success merge-rule ", Assert.Single(github.Posted, p => p.StartsWith($"{Head} ", StringComparison.Ordinal)), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    // Chief ruling (Dec 14): an armer that reads only success (the Chief watcher) must never see one judged on a generation
    // main's checkpoint doesn't name. With another main recorded, or none, the verdict is posted pending instead.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_success_on_a_generation_mains_checkpoint_does_not_name_is_posted_pending(bool otherMainRecorded)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            if (otherMainRecorded) RecordMain(github, config, MainRuns((9, "completed", "success", 1)));
            MergeRuleCommand.Run(["--sha", Head, "--post", "--target-url", "https://run/1", "--config", config], new StringWriter(), github, OnMain);
            var posted = Assert.Single(github.Posted, p => p.StartsWith(Head, StringComparison.Ordinal));
            Assert.StartsWith($"{Head} pending merge-rule {MergeRuleCommand.UnrecordedDescription} https://run/1?generation=", posted, StringComparison.Ordinal);
            // The same run on the recorded main posts the success.
            var recorded = new FakeGitHub(GraphQLPullRequest(Head));
            RecordMain(recorded, config);
            MergeRuleCommand.Run(["--sha", Head, "--post", "--target-url", "https://run/1", "--config", config], new StringWriter(), recorded, OnMain);
            Assert.StartsWith($"{Head} success merge-rule ", Assert.Single(recorded.Posted, p => p.StartsWith(Head, StringComparison.Ordinal)), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    sealed class OnRead(IReadOnlyDictionary<int, string> inner, int at, Action then) : IReadOnlyDictionary<int, string>
    {
        int reads;
        void Read() { if (Interlocked.Increment(ref reads) == at) then(); }
        public string this[int key] { get { Read(); return inner[key]; } }
        public bool TryGetValue(int key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value) { Read(); return inner.TryGetValue(key, out value); }
        public IEnumerable<int> Keys => inner.Keys;
        public IEnumerable<string> Values => inner.Values;
        public int Count => inner.Count;
        public bool ContainsKey(int key) => inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<int, string>> GetEnumerator() => inner.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Writers of one head can now run beside each other: a sweep's success read before a hold landed is replaced by
    // the hold as soon as the sweep has posted it, not left until the next event.
    [Fact]
    public void A_sweeps_success_is_read_again_after_posting_and_a_newer_hold_replaces_it()
    {
        var current = new Dictionary<int, string> { [42] = GraphQLPullRequest(Head) };
        FakeGitHub? github = null;
        github = new FakeGitHub(current[42], byNumber: current, onPost: sha =>
        {
            if (sha != Head || current[42].Contains("\"hold\"", StringComparison.Ordinal)) return;
            current[42] = GraphQLPullRequest(Head, labels: ["hold"]);
            github!.CurrentListed = [current[42]];
        });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], output, github, OnMain);
            Assert.StartsWith($"{Head} success merge-rule ", github.Posted[0], StringComparison.Ordinal);
            Assert.StartsWith($"{Head} failure merge-rule Held", github.Posted.Last(), StringComparison.Ordinal);
            Assert.Contains("posted again after a re-read", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    // The re-read after a success rediscovers the head's pull requests: one opened on it meanwhile (here held) counts.
    [Fact]
    public void A_pull_request_opened_on_the_head_meanwhile_replaces_a_sweeps_success()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var held = GraphQLPullRequest(Head, number: 7, labels: ["hold"]);
        var byNumber = new Dictionary<int, string> { [42] = a };
        FakeGitHub? github = null;
        github = new FakeGitHub(a, listed: [a], byNumber: byNumber, onPost: sha =>
        {
            if (sha != Head || byNumber.ContainsKey(7)) return;
            byNumber[7] = held;
            github!.CurrentListed = [a, held];
        });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], new StringWriter(), github, OnMain);
            Assert.StartsWith($"{Head} success merge-rule ", github.Posted[0], StringComparison.Ordinal);
            Assert.StartsWith($"{Head} failure merge-rule #7: Held by the label 'hold'", github.Posted.Last(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("--sha", "--post")]
    [InlineData("--all", "--coalesce")]
    [InlineData("--sha", "--coalesce", "--force-sweep")]
    public void Head_lock_is_only_for_a_coalesced_scoped_writer(params string[] flags)
    {
        var config = WriteConfig();
        try
        {
            string[] args = [flags[0], .. flags[0] == "--all" ? Array.Empty<string>() : [Head], .. flags[1..], "--post", "--head-lock", "--config", config];
            Assert.Contains("--head-lock requires", Assert.Throws<ArgumentException>(() =>
                MergeRuleCommand.Run(args.Distinct().ToArray(), new StringWriter(), new FakeGitHub(GraphQLPullRequest(Head)), OnMain)).Message, StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
}
