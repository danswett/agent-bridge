using System.Net;
using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReviewClaimRelaunchTests : IDisposable
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    const string Key = "review:danswett/agent-bridge#6894@" + Head + "/gpt";
    readonly string folder = Directory.CreateTempSubdirectory("ab-review-relaunch-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    readonly List<LaunchRequestRecord> records = [];
    readonly List<string> lines = [];
    readonly Actions actions = new();

    sealed class Actions : IReviewClaimActions
    {
        public string? Head = ReviewClaimRelaunchTests.Head;
        public readonly List<(string Key, string Prompt)> Relaunches = [];
        public readonly List<string> Sends = [];
        public Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct) => Task.FromResult(Head);
        public Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct)
        { Relaunches.Add((claim.Key, prompt)); return Task.FromResult<string?>("req-" + Relaunches.Count); }
        public Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct) { Sends.Add(text); return Task.FromResult(true); }
    }

    public void Dispose() => Directory.Delete(folder, true);

    string LedgerPath => Path.Combine(folder, ReviewRelaunchLedger.FileName);
    ReviewClaimSweeper Sweeper() => new(() => records, _ => false, () => [], () => (TimeSpan.FromMinutes(45), folder), time, lines.Add,
        new ReviewRelaunchLedger(LedgerPath, time), actions);

    void Launch(string id) => records.Add(new(id, LaunchRequestState.Failed, "hash", time.GetUtcNow(), time.GetUtcNow()) { Claim = Key });

    async Task Pass(ReviewClaimSweeper sweeper)
    {
        foreach (var claim in sweeper.Sweep()) { await sweeper.FollowAsync(claim, CancellationToken.None); }
    }

    [Fact]
    public async Task A_dead_claim_is_relaunched_once_with_the_same_key_and_a_second_death_escalates_once_even_after_a_restart()
    {
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        var (key, prompt) = Assert.Single(actions.Relaunches);
        Assert.Equal(Key, key);
        Assert.Contains(Head, prompt);
        Assert.Contains(lines, l => l == $"review-claim relaunched claim={Key} new=req-1");

        Launch("r2");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Contains(Key, Assert.Single(actions.Sends));
        Assert.Contains(lines, l => l == $"review-claim escalated claim={Key} sent=True new=-");

        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Single(actions.Sends);
    }

    // The in-memory released set starts empty after a restart, so the same dead launch is released again; the durable ledger alone
    // must then escalate it rather than relaunch it a second time.
    [Fact]
    public async Task After_a_restart_the_same_dead_claim_is_escalated_by_the_ledger_and_never_relaunched_again()
    {
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);

        time.Advance(TimeSpan.FromMinutes(5));
        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Contains(Key, Assert.Single(actions.Sends));
        Assert.Equal(2, lines.Count(l => l.StartsWith($"review-claim released claim={Key} ", StringComparison.Ordinal)));

        await Pass(Sweeper());
        Assert.Single(actions.Relaunches);
        Assert.Single(actions.Sends);
    }

    [Theory]
    [InlineData("fedcba9876543210fedcba9876543210fedcba98", "moved")]
    [InlineData(null, "head-unread")]
    public async Task A_moved_or_unread_head_is_released_with_no_relaunch_and_no_ledger_entry(string? live, string reason)
    {
        actions.Head = live;
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Empty(actions.Relaunches);
        Assert.Contains(lines, l => l == $"review-claim not relaunched claim={Key} reason={reason}");
        Assert.False(File.Exists(LedgerPath));
    }

    [Fact]
    public async Task An_unreadable_ledger_relaunches_and_escalates_nothing()
    {
        File.WriteAllText(LedgerPath, "{not json");
        Launch("r1");
        time.Advance(TimeSpan.FromMinutes(46));
        await Pass(Sweeper());
        Assert.Empty(actions.Relaunches);
        Assert.Empty(actions.Sends);
        Assert.Contains(lines, l => l == $"review-claim not relaunched claim={Key} reason=ledger-unreadable");
    }

    sealed class Reply(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public Uri? Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Asked = request.RequestUri; return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) }); }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"head\":{\"sha\":\"" + Head + "\"}}", Head)]
    [InlineData(HttpStatusCode.OK, "{\"head\":{\"sha\":\"not-a-sha\"}}", null)]
    [InlineData(HttpStatusCode.Forbidden, "{}", null)]
    public async Task The_live_head_is_read_from_the_pull_request(HttpStatusCode code, string body, string? expected)
    {
        var reply = new Reply(code, body);
        using var http = new HttpClient(reply);
        Assert.Equal(expected, await ReviewClaimSweeper.LiveHeadAsync(http, ReviewClaimSweeper.Parse(Key)!, CancellationToken.None));
        Assert.Equal("https://api.github.com/repos/danswett/agent-bridge/pulls/6894", reply.Asked!.ToString());
    }
}
