using System.Text.Json;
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
        public readonly List<string> Asked = [];
        // An Agency from before --limit: refuses it as clap does, exit 2 and nothing on stdout.
        public bool NoLimit;
        public FakeTimeProvider? Clock;
        public TimeSpan RefusalTakes;
        public readonly List<TimeSpan> Timeouts = [];

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            Asked.Add(string.Join(' ', arguments));
            Timeouts.Add(timeout);
            if (NoLimit && arguments.Contains("--limit"))
            {
                Clock?.Advance(RefusalTakes);
                return Task.FromResult(new CommandResult(true, false, 2, ""));
            }
            return Task.FromResult(new CommandResult(true, false, 0, outputs.Dequeue()));
        }
    }

    sealed class GatedRunner : ICommandRunner
    {
        public int Scans;
        public readonly SemaphoreSlim Started = new(0);

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Scans);
            Started.Release();
            return Task.FromResult(new CommandResult(true, false, 0, Valid));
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

    sealed class HeldScanRunner : ICommandRunner
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<CommandResult> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? InitialSessions;
        public int Scans, ProfileCalls;
        public TimeSpan ScanTimeout;

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (arguments[0] == "config")
            {
                ProfileCalls++;
                return Task.FromResult(new CommandResult(true, false, 0, "Profiles:\n  work\n"));
            }
            ScanTimeout = timeout;
            if (++Scans == 1 && InitialSessions is { } initial) { return Task.FromResult(new CommandResult(true, false, 0, initial)); }
            Reached.TrySetResult();
            return Release.Task;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Profile_lookup_never_queues_behind_a_resume_scan_with_29_cached_sessions(bool cachedProfiles)
    {
        var sessions = Enumerable.Range(1, 29).Select(i => new
        {
            session_id = $"{i:D8}-4444-4444-8444-444444444444", can_resume = true,
        });
        var runner = new HeldScanRunner { InitialSessions = JsonSerializer.Serialize(new { sessions }) };
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);
        var held = await catalog.SessionsAsync("agency");
        Assert.Equal(29, held.Count);
        if (cachedProfiles) { Assert.Equal(["work"], await catalog.ProfilesAsync("agency")); }
        time.Advance(TimeSpan.FromMinutes(1));
        var scan = catalog.SessionsAsync("agency");
        await runner.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var profiles = catalog.ProfilesAsync("agency");
        try
        {
            Assert.True(profiles.IsCompletedSuccessfully, "Profiles must not wait for the session scan.");
            Assert.Equal(["work"], await profiles);
            Assert.Equal(held, catalog.CachedSessions("agency").Entries);
            Assert.False(scan.IsCompleted);
            Assert.Equal(1, runner.ProfileCalls);
        }
        finally
        {
            runner.Release.TrySetResult(new CommandResult(true, true, -1, ""));
            await scan.WaitAsync(TimeSpan.FromSeconds(10));
            await profiles.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false, "unknown")]
    [InlineData(true, "1")]
    public async Task A_scan_timeout_names_the_limit_and_cached_count_without_claiming_the_host_is_offline(bool cached, string count)
    {
        var runner = new HeldScanRunner { InitialSessions = cached ? Valid : null };
        var time = new FakeTimeProvider();
        var logs = new List<string>();
        var catalog = new AgencyCatalog(runner, time, logs.Add);
        if (cached) { await catalog.SessionsAsync("agency"); time.Advance(TimeSpan.FromMinutes(1)); }
        var scan = catalog.SessionsAsync("agency");
        await runner.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(20));
        runner.Release.SetResult(new CommandResult(true, true, -1, "private-session-data"));

        var entries = await scan.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(cached ? 1 : 0, entries.Count);
        Assert.Equal(TimeSpan.FromSeconds(20), runner.ScanTimeout);
        Assert.Equal($"launch.options: sessions scan timed out in 20000 ms (cached {count} sessions, limit 20000 ms)", logs[^1]);
        Assert.DoesNotContain(logs, line => line.Contains("private-session-data", StringComparison.Ordinal));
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

    // #7471: Agency rebuilds its catalog on every list, so only the newest the host could offer are asked for.
    [Fact]
    public async Task A_scan_asks_Agency_only_for_its_newest_sessions()
    {
        var runner = new Runner(Valid);
        var catalog = new AgencyCatalog(runner, new FakeTimeProvider());

        Assert.Single(await catalog.SessionsAsync("agency"));
        Assert.Equal([$"hub list-local-sessions --json --limit {ResumableStore.ScanLimit}"], runner.Asked);
    }

    [Fact]
    public async Task An_Agency_without_limit_is_listed_in_full_and_not_asked_with_it_again()
    {
        var runner = new Runner(Valid, Valid) { NoLimit = true };
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);

        Assert.Single(await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Single(await catalog.SessionsAsync("agency"));

        Assert.Equal([$"hub list-local-sessions --json --limit {ResumableStore.ScanLimit}", "hub list-local-sessions --json", "hub list-local-sessions --json"], runner.Asked);
    }

    // The refused --limit and the full list share one 20 s budget, so a resume never waits past the cap.
    [Theory]
    [InlineData(5, 15)]
    [InlineData(20, 0)]
    public async Task An_Agency_without_limit_is_listed_within_one_scan_budget(int refusalSeconds, int leftSeconds)
    {
        var time = new FakeTimeProvider();
        var runner = new Runner(Valid) { NoLimit = true, Clock = time, RefusalTakes = TimeSpan.FromSeconds(refusalSeconds) };
        var catalog = new AgencyCatalog(runner, time);

        var sessions = await catalog.SessionsAsync("agency");

        if (leftSeconds > 0)
        {
            Assert.Single(sessions);
            Assert.Equal([TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(leftSeconds)], runner.Timeouts);
        }
        else
        {
            Assert.Empty(sessions);
            Assert.Equal([TimeSpan.FromSeconds(20)], runner.Timeouts);
        }
    }

    // #7471: a burst of sessions registering and ending asks for scan after scan; the next waits out the gap.
    [Fact]
    public async Task Background_scans_are_spaced_by_the_rescan_gap()
    {
        var runner = new GatedRunner();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);
        catalog.Refresh("agency");
        Assert.True(await runner.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await WaitUntilAsync(() => catalog.CachedSessions("agency").Ready);
        // The first scan has published; let its loop finish before the next event.
        await Task.Delay(100);

        catalog.Refresh("agency");
        Assert.False(await runner.Started.WaitAsync(TimeSpan.FromMilliseconds(300)));
        time.Advance(AgencyCatalog.RescanGap - TimeSpan.FromSeconds(1));
        Assert.False(await runner.Started.WaitAsync(TimeSpan.FromMilliseconds(300)));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await runner.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, runner.Scans);
    }

    static async Task WaitUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(20); }
        Assert.True(done());
    }

    [Fact]
    public async Task An_invalid_background_refresh_keeps_the_last_good_list()
    {
        var runner = new RefreshRunner();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        AgencyCatalog? catalog = null;
        var time = new FakeTimeProvider();
        catalog = new AgencyCatalog(runner, time, _ =>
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
            // The refresh asked for during the second scan waits out the rescan gap.
            for (var i = 0; i < 500 && !runner.NextScan.Task.IsCompleted; i++) { time.Advance(AgencyCatalog.RescanGap); await Task.Delay(20); }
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
