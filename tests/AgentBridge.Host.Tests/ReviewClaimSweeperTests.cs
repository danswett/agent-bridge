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

    public void Dispose() => Directory.Delete(folder, true);

    ReviewClaimSweeper Sweeper(string? verdicts) => new(() => records, placed.Contains, () => live, () => (TimeSpan.FromMinutes(45), verdicts), time, lines.Add);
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