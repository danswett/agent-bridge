using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReviewReaderLaunchTests
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    readonly FakeTimeProvider time = new(DateTimeOffset.UnixEpoch);
    readonly List<(FleetLaunchInput Input, Func<string?> Holds)> launches = [];
    readonly List<(Guid Request, DateTimeOffset Until)> watched = [];
    string? chief = "chief-1";
    FleetLaunchReceipt receipt = Receipt(LaunchOutcome.Started, "reader-1", registered: true);

    static FleetLaunchReceipt Receipt(LaunchOutcome outcome, string? session, bool registered, string? reason = null) =>
        new(Guid.NewGuid(), Guid.Empty, 0, new(outcome) { Session = session }, null, registered, null, null, reason);

    ReviewReaderLaunch Make() => new((input, holds) => { launches.Add((input, holds)); return Task.FromResult(receipt); },
        (request, until, _) => { watched.Add((request, until)); return Task.FromResult<string?>("reader-late"); },
        () => chief, "reviews", new Dictionary<string, string> { ["gpt"] = "gpt-6.1-sol", ["claude"] = "claude-sonnet-5.5" }, time);

    static ReviewReaders.Launch Reader(string family = "gpt", string model = "gpt-6.1-sol", string coordinator = "chief-1") =>
        new("danswett/agent-bridge", 7400, Head, family, model, "read it", coordinator);

    [Fact]
    public async Task A_reader_starts_as_an_ungranted_idle_ending_reviewer_in_the_review_workspace_with_the_claimed_model()
    {
        Assert.Equal("reader-1", await Make().LaunchAsync(Reader(), default));
        var input = Assert.Single(launches).Input;
        Assert.Equal((Guid.Empty, "review-gpt-7400-0123456789ab", "reviews", "copilot", "gpt-6.1-sol", "reviewer", true, "read it"),
            (input.Grant, input.Name, input.Workspace, input.Agent, input.Model, input.DisplayRole, input.EndWhenIdle, input.Prompt));
        Assert.Null(input.WatchUntil);
        Assert.Empty(watched);
    }

    [Fact]
    public async Task Nothing_starts_unless_the_coordinator_holds_the_chief_seat_and_the_model_is_the_familys()
    {
        var launch = Make();
        Assert.Null(await launch.LaunchAsync(Reader(coordinator: "chief-2"), default));
        Assert.Null(await launch.LaunchAsync(Reader(model: "gpt-other"), default));
        Assert.Null(await launch.LaunchAsync(Reader(family: "opus"), default));
        chief = null;
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        Assert.Empty(launches);
    }

    [Fact]
    public async Task The_seat_is_checked_again_at_dispatch()
    {
        await Make().LaunchAsync(Reader(), default);
        var holds = Assert.Single(launches).Holds;
        Assert.Null(holds());
        chief = "chief-2";
        Assert.Equal("policy", holds());
        chief = null;
        Assert.Equal("policy", holds());
    }

    [Fact]
    public async Task At_most_PerHour_readers_start_in_any_rolling_hour()
    {
        var launch = Make();
        for (var i = 0; i < ReviewReaderLaunch.PerHour; i++) { Assert.NotNull(await launch.LaunchAsync(Reader(), default)); }
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        Assert.Equal(ReviewReaderLaunch.PerHour, launches.Count);
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(await launch.LaunchAsync(Reader(), default));
    }

    [Fact]
    public async Task An_unconfirmed_start_is_watched_for_its_registration_and_a_refused_one_is_not()
    {
        receipt = Receipt(LaunchOutcome.Unconfirmed, null, registered: false);
        Assert.Equal("reader-late", await Make().LaunchAsync(Reader(), default));
        var (request, until) = Assert.Single(watched);
        Assert.Equal(Assert.Single(launches).Input.Request, request);
        Assert.Equal(time.GetUtcNow() + ReviewReaders.HandoverWindow, until);

        watched.Clear();
        foreach (var refused in new[]
        {
            Receipt(LaunchOutcome.Unconfirmed, null, registered: false, "audit-unavailable"), Receipt(LaunchOutcome.Refused, null, false, "policy"),
            Receipt(LaunchOutcome.Failed, null, false), Receipt(LaunchOutcome.Started, "unregistered", registered: false),
        })
        {
            receipt = refused;
            Assert.Null(await Make().LaunchAsync(Reader(), default));
        }
        Assert.Empty(watched);
    }
}
