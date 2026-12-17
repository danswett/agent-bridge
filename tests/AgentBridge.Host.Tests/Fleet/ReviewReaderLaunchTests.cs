using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReviewReaderLaunchTests : IDisposable
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    readonly FakeTimeProvider time = new(DateTimeOffset.UnixEpoch);
    readonly List<(FleetLaunchInput Input, Func<string?> Holds)> launches = [];
    readonly List<(Guid Request, DateTimeOffset Until)> watched = [];
    readonly string root = Path.Combine(Path.GetTempPath(), "abrrl-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<Guid, string> bound = [];
    readonly List<(Guid Request, string Session)> ends = [];
    bool unknown;
    string? chief = "chief-1";
    FleetLaunchReceipt receipt = Receipt(LaunchOutcome.Started, "reader-1", registered: true);

    static FleetLaunchReceipt Receipt(LaunchOutcome outcome, string? session, bool registered, string? reason = null) =>
        new(Guid.NewGuid(), Guid.Empty, 0, new(outcome) { Session = session }, null, registered, null, null, reason);

    public ReviewReaderLaunchTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, recursive: true);
    string Ledger => Path.Combine(root, ReviewReaderLaunch.LedgerFile);

    ReviewReaderLaunch Make(bool tracked = false, string? ledger = null) => new((input, holds) => { launches.Add((input, holds)); return Task.FromResult(receipt); },
        (request, until, _) => { watched.Add((request, until)); return Task.FromResult<string?>("reader-late"); },
        () => chief, "reviews", new Dictionary<string, string> { ["gpt"] = "gpt-6.1-sol", ["claude"] = "claude-sonnet-5.5" }, time,
        ledger: tracked ? ledger ?? Ledger : null,
        readerOf: tracked ? request => { lock (bound) { return unknown ? throw new InvalidOperationException() : bound.GetValueOrDefault(request); } } : null,
        end: tracked ? (request, session, _) => { lock (ends) { ends.Add((request, session)); } return Task.FromResult(false); } : null);

    void Bind(int launch, string session) { lock (bound) { bound[launches[launch].Input.Request] = session; } }
    void Unbind() { lock (bound) { bound.Clear(); } }
    int Ends() { lock (ends) { return ends.Count; } }
    Guid[] Kept() => [.. File.ReadAllLines(Ledger).Select(l => Guid.Parse(l.Split(' ')[0]))];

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
    public async Task A_start_stays_counted_past_its_hour_while_its_reader_still_runs()
    {
        var launch = Make(tracked: true);
        await launch.LaunchAsync(Reader(), default);
        await launch.LaunchAsync(Reader(), default);
        Bind(0, "reader-1");
        time.Advance(TimeSpan.FromMinutes(61));
        await launch.LaunchAsync(Reader(), default);
        Assert.Equal([launches[0].Input.Request, launches[2].Input.Request], Kept());
        // Unknown is kept; once it is known gone, it goes.
        unknown = true;
        time.Advance(TimeSpan.FromMinutes(1));
        await launch.SweepAsync(default);
        Assert.Equal(2, Kept().Length);
        unknown = false;
        Unbind();
        await launch.SweepAsync(default);
        Assert.Equal([launches[2].Input.Request], Kept());
    }

    [Fact]
    public async Task At_most_MaxReaders_run_at_once_counting_starts_not_yet_registered()
    {
        var launch = Make(tracked: true);
        for (var i = 0; i < ReviewReaders.MaxReaders; i++) { Assert.NotNull(await launch.LaunchAsync(Reader(), default)); }
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        Bind(0, "reader-1");
        time.Advance(TimeSpan.FromMinutes(39));
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 1; i < ReviewReaders.MaxReaders; i++) { Assert.NotNull(await launch.LaunchAsync(Reader(), default)); }
        Assert.Null(await launch.LaunchAsync(Reader(), default));
        Assert.Equal(2 * ReviewReaders.MaxReaders - 1, launches.Count);
    }

    [Fact]
    public async Task A_reader_still_running_at_its_limit_is_ended_each_round_until_it_has_gone()
    {
        var launch = Make(tracked: true);
        await launch.LaunchAsync(Reader(), default);
        await launch.LaunchAsync(Reader(), default);
        Bind(0, "reader-1");
        time.Advance(ReviewReaderLaunch.Longest - TimeSpan.FromMinutes(1));
        await launch.SweepAsync(default);
        Assert.Equal(0, Ends());
        time.Advance(TimeSpan.FromMinutes(1));
        await launch.SweepAsync(default);
        await launch.SweepAsync(default);
        Assert.Equal([(launches[0].Input.Request, "reader-1"), (launches[0].Input.Request, "reader-1")], ends);
        unknown = true;
        await launch.SweepAsync(default);
        unknown = false;
        Unbind();
        await launch.SweepAsync(default);
        Assert.Equal(2, Ends());
    }

    [Fact]
    public async Task A_restart_keeps_the_caps_and_ends_a_reader_that_registered_after_its_launch_was_followed()
    {
        receipt = Receipt(LaunchOutcome.Unconfirmed, null, registered: false);
        var before = Make(tracked: true);
        for (var i = 0; i < ReviewReaders.MaxReaders; i++) { await before.LaunchAsync(Reader(), default); }
        Bind(3, "reader-late-1");
        var after = Make(tracked: true);
        Assert.Null(await after.LaunchAsync(Reader(), default));
        Assert.Equal(ReviewReaders.MaxReaders, launches.Count);
        time.Advance(ReviewReaderLaunch.Longest);
        using var stop = new CancellationTokenSource();
        var running = after.RunAsync(stop.Token);
        for (var i = 0; i < 500 && Ends() == 0; i++) { await Task.Delay(10); }
        stop.Cancel();
        await running;
        Assert.Equal((launches[3].Input.Request, "reader-late-1"), Assert.Single(ends));
    }

    [Fact]
    public async Task No_reader_starts_when_the_ledger_cannot_be_read_or_written()
    {
        File.WriteAllText(Ledger, "not a start\n");
        Assert.Null(await Make(tracked: true).LaunchAsync(Reader(), default));
        Assert.Equal("not a start\n", File.ReadAllText(Ledger));
        Assert.Null(await Make(tracked: true, Path.Combine(root, "absent", ReviewReaderLaunch.LedgerFile)).LaunchAsync(Reader(), default));
        Assert.Empty(launches);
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
