using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReviewClaimSweeperTests : IDisposable
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    const string Key = "review:danswett/agent-bridge#6894@" + Head + "/gpt";
    readonly string folder = Directory.CreateTempSubdirectory("ab-review-claims-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    readonly List<LaunchRequestRecord> records = [];
    readonly HashSet<string> live = new(StringComparer.Ordinal);
    readonly HashSet<string> placed = new(StringComparer.Ordinal);
    readonly List<string> lines = [];
    bool discovered = true;

    public void Dispose() => Directory.Delete(folder, true);

    ReviewClaimSweeper Sweeper(string? verdicts, Func<IReadOnlyList<LaunchRequestRecord>>? launches = null) =>
        new(launches ?? (() => records), placed.Contains, () => discovered ? live.ToList() : null, () => (TimeSpan.FromMinutes(45), verdicts), time, lines.Add);
    ReviewClaimSweeper Sweeper() => Sweeper(folder);

    void Launch(string id, LaunchRequestState state, string? session, string claim = Key) =>
        records.Add(new(id, state, "hash", time.GetUtcNow(), time.GetUtcNow()) { Session = session, Claim = claim });

    [Fact]
    public void A_dead_claim_at_46_minutes_is_released_once_and_logged()
    {
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        var sweeper = Sweeper();
        time.Advance(TimeSpan.FromMinutes(46));
        var released = Assert.Single(sweeper.Sweep());
        Assert.Equal(("danswett/agent-bridge", 6894, Head, "gpt"), (released.Repository, released.Pr, released.Head, released.Family));
        Assert.Equal($"review-claim released claim={Key} head={Head} family=gpt age=46m session=s-dead reason=gone new=-", Assert.Single(lines));
        Assert.Empty(sweeper.Sweep());
        Assert.Single(lines);
    }

    [Fact]
    public void A_launch_that_never_registered_is_released()
    {
        Launch("r1", LaunchRequestState.Failed, null);
        time.Advance(TimeSpan.FromMinutes(46));
        Assert.Single(Sweeper().Sweep());
        Assert.Contains("session=none reason=never-registered", Assert.Single(lines));
    }

    [Fact]
    public void A_claim_under_the_timeout_is_kept()
    {
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        time.Advance(TimeSpan.FromMinutes(44));
        Assert.Empty(Sweeper().Sweep());
        Assert.Empty(lines);
    }

    [Fact]
    public void A_live_session_is_never_released()
    {
        Launch("r1", LaunchRequestState.Launched, "s-live");
        live.Add("s-live");
        time.Advance(TimeSpan.FromHours(6));
        Assert.Empty(Sweeper().Sweep());
    }

    [Theory]
    [InlineData("")]
    [InlineData("processed")]
    public void A_posted_verdict_keeps_the_claim(string under)
    {
        var dir = Directory.CreateDirectory(Path.Combine(folder, under)).FullName;
        File.WriteAllText(Path.Combine(dir, "agent-bridge-6894-01234567-gpt.txt"), "VERDICT");
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        time.Advance(TimeSpan.FromMinutes(46));
        Assert.Empty(Sweeper().Sweep());
    }

    [Fact]
    public void Without_a_readable_verdict_folder_nothing_is_released()
    {
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        time.Advance(TimeSpan.FromMinutes(46));
        Assert.Empty(Sweeper(null).Sweep());
        Assert.Empty(Sweeper(Path.Combine(folder, "missing")).Sweep());
        Assert.Single(Sweeper().Sweep());
    }

    [Fact]
    public void A_claim_placed_on_another_host_is_skipped()
    {
        Launch("r1", LaunchRequestState.Launched, "s-elsewhere");
        placed.Add(Key);
        time.Advance(TimeSpan.FromMinutes(46));
        Assert.Empty(Sweeper().Sweep());
    }

    [Fact]
    public void A_queued_launch_and_other_claims_are_left_alone()
    {
        Launch("r1", LaunchRequestState.Queued, null);
        Launch("r2", LaunchRequestState.Launched, "s-dead", "agent-bridge#5073|builder");
        Launch("r3", LaunchRequestState.Launched, "s-dead", "review:danswett/agent-bridge#6894@0123/gpt");
        time.Advance(TimeSpan.FromMinutes(46));
        Assert.Empty(Sweeper().Sweep());
    }

    [Fact]
    public void Only_the_newest_launch_for_a_claim_is_judged()
    {
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        time.Advance(TimeSpan.FromMinutes(50));
        Launch("r2", LaunchRequestState.Launched, "s-new");
        live.Add("s-new");
        time.Advance(TimeSpan.FromMinutes(50));
        Assert.Empty(Sweeper().Sweep());
    }

    // #9810: each release needs every launch under its key proven dead; anything unknown keeps the claim.
    [Fact]
    public void A_newer_refusal_does_not_hide_an_older_live_launch()
    {
        Launch("r1", LaunchRequestState.Launched, "s-live");
        live.Add("s-live");
        time.Advance(TimeSpan.FromMinutes(50));
        Launch("r2", LaunchRequestState.Refused, null);
        time.Advance(TimeSpan.FromMinutes(50));
        Assert.Empty(Sweeper().Sweep());
    }

    [Theory]
    [InlineData(LaunchRequestState.Launching, null)]
    [InlineData(LaunchRequestState.Failed, "restarted")]
    [InlineData(LaunchRequestState.Failed, "unconfirmed")]
    public void A_launch_whose_outcome_is_unknown_is_never_released(LaunchRequestState state, string? code)
    {
        records.Add(new("r1", state, "hash", time.GetUtcNow(), time.GetUtcNow()) { Claim = Key, Code = code });
        time.Advance(TimeSpan.FromHours(6));
        Assert.Empty(Sweeper().Sweep());
    }

    [Fact]
    public void Until_discovery_accounts_for_every_session_no_session_is_gone()
    {
        Launch("r1", LaunchRequestState.Launched, "s-dead");
        time.Advance(TimeSpan.FromMinutes(46));
        discovered = false;
        Assert.Empty(Sweeper().Sweep());
        discovered = true;
        Assert.Single(Sweeper().Sweep());
    }

    [Fact]
    public void A_launch_that_registers_while_the_pass_reads_is_not_gone()
    {
        Launch("r1", LaunchRequestState.Launching, null);
        time.Advance(TimeSpan.FromMinutes(46));
        var sweeper = Sweeper(folder, () =>
        {
            records[0] = records[0] with { State = LaunchRequestState.Launched, Session = "s-late" };
            live.Add("s-late");
            return records;
        });
        Assert.Empty(sweeper.Sweep());
    }

    [Fact]
    public void A_launch_that_registered_within_the_last_interval_is_not_yet_gone()
    {
        Launch("r1", LaunchRequestState.Launching, null);
        time.Advance(TimeSpan.FromMinutes(46));
        records[0] = records[0] with { State = LaunchRequestState.Launched, Session = "s-late", ChangedAt = time.GetUtcNow() };
        Assert.Empty(Sweeper().Sweep());
        time.Advance(ReviewClaimSweeper.Interval);
        Assert.Single(Sweeper().Sweep());
    }

    [Fact]
    public void A_verdict_that_cannot_be_read_is_not_missing()
    {
        var claim = ReviewClaimSweeper.Parse(Key)!;
        Assert.Null(ReviewClaimSweeper.Verdict(folder, claim, _ => throw new IOException("busy")));
        Assert.Null(ReviewClaimSweeper.Verdict(folder, claim, _ => throw new UnauthorizedAccessException()));
        Assert.False(ReviewClaimSweeper.Verdict(folder, claim));
    }

    [Fact]
    public void The_longest_timeout_still_judges_a_refusal_before_its_record_is_pruned()
    {
        Assert.True(TimeSpan.FromMinutes(ReviewClaimSweeper.MaxMinutes) + ReviewClaimSweeper.Interval < LaunchRequestStore.Retention);
        var s = HostSettings.Parse("""{ "agents": { "reviewClaims": { "timeoutMinutes": 1440 } } }""", "config.json").Settings;
        Assert.Equal(ReviewClaimSweeper.DefaultMinutes, s.Agents.ReviewClaimMinutes);
        Assert.NotEmpty(s.AgentsProblems);
    }

    [Fact]
    public void The_timeout_and_verdict_folder_are_agent_settings()
    {
        var folder = Path.Combine(Path.GetTempPath(), "verdicts");
        var json = $$"""{ "agents": { "reviewClaims": { "timeoutMinutes": 60, "verdictFolder": {{System.Text.Json.JsonSerializer.Serialize(folder)}} } } }""";
        var s = HostSettings.Parse(json, "config.json").Settings;
        Assert.Equal((60, folder), (s.Agents.ReviewClaimMinutes, s.Agents.ReviewVerdictFolder));
        Assert.Empty(s.AgentsProblems);
        var unset = HostSettings.Parse("""{ "agents": { } }""", "config.json").Settings.Agents;
        Assert.Equal((ReviewClaimSweeper.DefaultMinutes, null), (unset.ReviewClaimMinutes, unset.ReviewVerdictFolder));
    }
}