using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class AgencySessionScanTests
{
    const string Session = "44444444-4444-4444-8444-444444444444";
    const string Valid = $$"""
        Agency banner
        {"sessions":[{"session_id":"{{Session}}","can_resume":true,"summary":"Ship it","folder":"C:\\repos\\app"}]}
        """;

    public static TheoryData<string> InvalidScans => new()
    {
        "Agency could not read private-session-data",
        """{"sessions":["private-session-data" """,
        """{"error":"private-session-data"}""",
        """{"sessions":null,"private":"private-session-data"}""",
        """{"sessions":{},"private":"private-session-data"}""",
        "[]",
    };

    sealed class Runner(params string[] outputs) : ICommandRunner
    {
        readonly Queue<string> outputs = new(outputs);
        public int Calls { get; private set; }

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new CommandResult(true, false, 0, outputs.Dequeue()));
        }
    }

    sealed class RefreshRunner : ICommandRunner
    {
        int calls;
        public readonly TaskCompletionSource NextScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<CommandResult> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref calls);
            if (call <= 2) { return Task.FromResult(new CommandResult(true, false, 0, call == 1 ? Valid : "invalid")); }
            NextScan.TrySetResult();
            return Release.Task;
        }
    }

    [Theory]
    [MemberData(nameof(InvalidScans))]
    public async Task An_invalid_successful_scan_keeps_the_last_good_sessions_and_logs_no_payload(string invalid)
    {
        var runner = new Runner(Valid, invalid);
        var time = new FakeTimeProvider();
        var logs = new List<string>();
        var catalog = new AgencyCatalog(runner, time, logs.Add);
        var held = await catalog.SessionsAsync("agency");
        time.Advance(TimeSpan.FromSeconds(61));

        Assert.Equal(held, await catalog.SessionsAsync("agency"));
        Assert.Equal(held, catalog.CachedSessions("agency").Entries);
        Assert.Equal(2, runner.Calls);
        Assert.StartsWith("launch.options: sessions scan returned invalid data in ", logs[^1]);
        Assert.DoesNotContain(logs, line => line.Contains("private-session-data", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(InvalidScans))]
    public async Task An_invalid_first_scan_does_not_cache_empty_success_and_the_next_resume_scans_again(string invalid)
    {
        var runner = new Runner(invalid, Valid);
        var catalog = new AgencyCatalog(runner, new FakeTimeProvider());

        Assert.Empty(await catalog.SessionsAsync("agency"));
        Assert.Equal(Session, Assert.Single(await catalog.SessionsAsync("agency")).Id);
        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public async Task A_valid_empty_list_replaces_held_sessions_and_is_cached_as_success()
    {
        var runner = new Runner(Valid, """
            Agency banner
            {"sessions":[]}
            """);
        var time = new FakeTimeProvider();
        var logs = new List<string>();
        var catalog = new AgencyCatalog(runner, time, logs.Add);
        Assert.Single(await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromSeconds(61));

        Assert.Empty(await catalog.SessionsAsync("agency"));
        Assert.Empty(await catalog.SessionsAsync("agency"));
        Assert.True(catalog.CachedSessions("agency").Ready);
        Assert.Equal(2, runner.Calls);
        Assert.StartsWith("launch.options: sessions scan found 0 in ", logs[^1]);
    }

    [Fact]
    public async Task An_invalid_background_refresh_keeps_the_last_good_list()
    {
        var runner = new RefreshRunner();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        AgencyCatalog? catalog = null;
        catalog = new AgencyCatalog(runner, new FakeTimeProvider(), _ =>
        {
            var scan = Interlocked.Increment(ref scans);
            // The next runner entry proves the previous refresh finished publishing.
            if (scan == 2) { catalog!.Refresh("agency"); }
            if (scan == 3) { finished.TrySetResult(); }
        });
        var held = await catalog.SessionsAsync("agency");
        catalog.Refresh("agency");
        try
        {
            await runner.NextScan.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var cached = catalog.CachedSessions("agency");
            Assert.True(cached.Ready);
            Assert.Equal(held, cached.Entries);
        }
        finally
        {
            runner.Release.TrySetResult(new CommandResult(true, false, 1, ""));
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
