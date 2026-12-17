using System.Text.Json;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionScanCommandRunnerTests
{
    static readonly string[] Scan = ["hub", "list-local-sessions", "--json"];
    static readonly TimeSpan Requested = TimeSpan.FromSeconds(20);
    static readonly CommandResult Failed = new(true, true, -1, "private scan output");
    static CommandResult Sessions(int count) => new(true, false, 0, JsonSerializer.Serialize(new
    {
        sessions = Enumerable.Range(1, count).Select(i => new
        {
            session_id = $"{i:D8}-4444-4444-8444-444444444444", can_resume = true,
        }),
    }));

    static (TaskCompletionSource<CommandResult>, Runner) Blocked() { var r = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously); return (r, new Runner { Next = () => r.Task }); }

    sealed class Runner : ICommandRunner
    {
        public int Calls;
        public string? Command; public TimeSpan Timeout; public string? Directory; public CancellationToken Token;
        public Func<Task<CommandResult>> Next = () => Task.FromResult(Failed);
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            RunAsync(program, arguments, "", timeout, cancellationToken);

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, string directory, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            (Command, Timeout, Directory, Token) = ($"{program} {string.Join(' ', arguments)}", timeout, directory, cancellationToken);
            var result = Next();
            Started.TrySetResult();
            return result;
        }
    }

    [Theory, InlineData(1150), InlineData(2200), InlineData(3000)]
    public async Task Large_synthetic_catalogs_are_published_and_answered_from_cache(int count)
    {
        var inner = new Runner { Next = () => Task.FromResult(Sessions(count)) };
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);

        Assert.Equal(count, (await catalog.SessionsAsync("agency")).Count);
        Assert.Equal(Requested, inner.Timeout);
        Assert.Equal(count, catalog.CachedSessions("agency").Entries.Count);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Timeout_backoff_keeps_the_last_good_catalog_and_does_not_repeat_the_process_every_thirty_seconds()
    {
        var inner = new Runner { Next = () => Task.FromResult(Sessions(1)) };
        var time = new FakeTimeProvider();
        var logs = new List<string>();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time, logs.Add), time);
        var held = await catalog.SessionsAsync("agency");
        inner.Next = () => Task.FromResult(Failed);
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(held, await catalog.SessionsAsync("agency"));

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(held, await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(held, await catalog.SessionsAsync("agency"));

        Assert.Equal(2, inner.Calls);
        Assert.Contains(logs, line => line.Contains("backoff", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("private scan output", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromMinutes(5));
        inner.Next = () => Task.FromResult(Sessions(0));
        Assert.Empty(await catalog.SessionsAsync("agency"));
        Assert.Equal(3, inner.Calls);
    }

    // An Agency from before --limit refuses it (exit 2); that refusal must not back off the immediate full list.
    [Fact]
    public async Task A_refused_limit_is_decorated_and_falls_back_to_the_full_list_without_backoff()
    {
        var inner = new Runner();
        var limitedDecorated = false;
        inner.Next = () =>
        {
            if (!inner.Command!.Contains("--limit", StringComparison.Ordinal)) { return Task.FromResult(Sessions(1)); }
            limitedDecorated = inner.Token.CanBeCanceled;
            return Task.FromResult(new CommandResult(true, false, 2, ""));
        };
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);

        Assert.Single(await catalog.SessionsAsync("agency"));

        Assert.Equal(2, inner.Calls);
        Assert.Equal("agency hub list-local-sessions --json", inner.Command);
        // Only the decorator's own budget token can be cancelled; the catalog scans with none.
        Assert.True(limitedDecorated);
        Assert.True(inner.Token.CanBeCanceled);
    }

    [Theory]
    [InlineData(0, """{"error":"private scan output"}""")]
    [InlineData(1, "private scan output")]
    public async Task Malformed_or_failed_scans_back_off_without_caching_empty_success(int exit, string output)
    {
        var inner = new Runner { Next = () => Task.FromResult(new CommandResult(true, false, exit, output)) };
        var time = new FakeTimeProvider();
        var runner = new SessionScanCommandRunner(inner, time);
        await runner.RunAsync("agency", Scan, Requested);
        time.Advance(TimeSpan.FromSeconds(30));

        var skipped = await runner.RunAsync("agency", Scan, Requested);

        Assert.Equal(1, inner.Calls);
        Assert.False(skipped.Ran);
        Assert.False(skipped.TimedOut);
        time.Advance(TimeSpan.FromMinutes(5));
        inner.Next = () => Task.FromResult(Sessions(1));
        Assert.Equal(0, (await runner.RunAsync("agency", Scan, Requested)).ExitCode);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData(60, 20)]
    [InlineData(2, 2)]
    public async Task A_noncooperating_scan_times_out_once_and_cannot_accumulate_replacement_processes(int requested, int limit)
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var runner = new SessionScanCommandRunner(inner, time);
        var scan = runner.RunAsync("agency", Scan, TimeSpan.FromSeconds(requested));
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(new AgencyCatalog(runner, time).CachedSessions("agency").Ready);
            time.Advance(TimeSpan.FromSeconds(limit));
            Assert.True((await scan.WaitAsync(TimeSpan.FromSeconds(5))).TimedOut);
            Assert.True(inner.Token.IsCancellationRequested);
            time.Advance(TimeSpan.FromMinutes(6));
            Assert.False((await runner.RunAsync("agency", Scan, Requested).WaitAsync(TimeSpan.FromSeconds(5))).Ran);
            Assert.Equal(1, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await scan.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task A_refresh_during_a_foreground_scan_guarantees_a_post_event_scan()
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);
        var foreground = catalog.SessionsAsync("agency");
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            catalog.Refresh("agency");
            inner.Next = () => Task.FromResult(Sessions(0));
            release.SetResult(Sessions(1));
            Assert.Empty(await foreground.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(catalog.CachedSessions("agency").Ready);
            Assert.Empty(catalog.CachedSessions("agency").Entries);
            Assert.Equal(2, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await foreground.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task A_foreground_request_for_another_executable_waits_for_its_own_catalog()
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);
        Assert.False(catalog.CachedSessions("agency-a").Ready);
        await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var foreground = catalog.SessionsAsync("agency-b");
        try
        {
            inner.Next = () => Task.FromResult(Sessions(1));
            release.SetResult(Sessions(0));
            Assert.Single(await foreground.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await foreground.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task A_cold_foreground_wait_is_bounded_but_a_slower_background_scan_still_populates_the_catalog()
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);
        var foreground = catalog.SessionsAsync("agency");
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(4));
            Assert.Empty(await foreground.WaitAsync(TimeSpan.FromSeconds(5)));
            time.Advance(TimeSpan.FromSeconds(6));
            Assert.False(inner.Token.IsCancellationRequested);
            var recovered = catalog.SessionsAsync("agency");
            release.SetResult(Sessions(1));
            Assert.Single(await recovered.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(catalog.CachedSessions("agency").Ready);
            Assert.Equal(1, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await foreground.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Concurrent_cold_callers_each_wait_at_most_four_seconds()
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);
        var first = catalog.SessionsAsync("agency");
        var second = catalog.SessionsAsync("agency");
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(4));
            Assert.Empty(await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(await second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task A_cached_list_held_through_a_failure_backoff_is_rescanned_when_it_ends_despite_an_event_during_it()
    {
        var inner = new Runner { Next = () => Task.FromResult(Sessions(1)) };
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(new SessionScanCommandRunner(inner, time), time);
        Assert.Single(await catalog.SessionsAsync("agency"));
        inner.Next = () => Task.FromResult(Failed);
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Single(await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromSeconds(299)); catalog.Refresh("agency"); // a second failure renews the deadline; a skipped register/end event or ask must not drop or push it on
        Assert.Single(catalog.CachedSessions("agency").Entries);
        Assert.Single(await catalog.SessionsAsync("agency"));
        time.Advance(TimeSpan.FromSeconds(2)); inner.Next = () => Task.FromResult(Sessions(0));
        for (var i = 0; i < 100 && catalog.CachedSessions("agency").Entries.Count > 0; i++) { await Task.Delay(50); }
        Assert.Empty(catalog.CachedSessions("agency").Entries);
        Assert.Equal(4, inner.Calls);
    }

    [Fact]
    public async Task A_shorter_joining_timeout_does_not_cancel_or_back_off_the_shared_scan()
    {
        var (release, inner) = Blocked();
        var time = new FakeTimeProvider();
        var runner = new SessionScanCommandRunner(inner, time);
        var first = runner.RunAsync("agency", Scan, Requested);
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var joining = runner.RunAsync("agency", Scan, TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromSeconds(2));
            Assert.True((await joining.WaitAsync(TimeSpan.FromSeconds(5))).TimedOut);
            Assert.False(inner.Token.IsCancellationRequested);
            release.SetResult(Sessions(1));
            Assert.Equal(0, (await first.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
            inner.Next = () => Task.FromResult(Sessions(0));
            Assert.Equal(0, (await runner.RunAsync("agency", Scan, Requested)).ExitCode);
            Assert.Equal(2, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await first.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Cancelling_one_waiter_does_not_cancel_the_shared_scan()
    {
        var (release, inner) = Blocked();
        var runner = new SessionScanCommandRunner(inner, new FakeTimeProvider());
        using var cancel = new CancellationTokenSource();
        var first = runner.RunAsync("agency", Scan, Requested, cancel.Token);
        var second = runner.RunAsync("agency", Scan, Requested);
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(inner.Token.IsCancellationRequested);
            release.SetResult(Sessions(0));
            Assert.Equal(0, (await second.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
            Assert.Equal(1, inner.Calls);
        }
        finally { release.TrySetResult(Failed); await second.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData("config", "")]
    [InlineData("probe", "workspace")]
    public async Task Profiles_and_safety_probes_keep_their_arguments_directory_timeout_and_cancellation(string verb, string directory)
    {
        var inner = new Runner();
        var runner = new SessionScanCommandRunner(inner, new FakeTimeProvider());
        using var cancel = new CancellationTokenSource();

        await runner.RunAsync("agency", [verb, "profiles"], directory, Requested, cancel.Token);

        Assert.Equal(($"agency {verb} profiles", Requested), (inner.Command, inner.Timeout));
        Assert.Equal(directory, inner.Directory);
        Assert.Equal(cancel.Token, inner.Token);
    }

    [Fact]
    public async Task Different_executables_never_share_a_scan_result_or_erase_each_others_backoff()
    {
        var (release, inner) = Blocked();
        var runner = new SessionScanCommandRunner(inner, new FakeTimeProvider());
        var first = runner.RunAsync("agency-a", Scan, Requested);
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False((await runner.RunAsync("agency-b", Scan, Requested).WaitAsync(TimeSpan.FromSeconds(5))).Ran);
        }
        finally { release.TrySetResult(Failed); await first.WaitAsync(TimeSpan.FromSeconds(5)); }
        inner.Next = () => Task.FromResult(Sessions(0));
        Assert.Equal(0, (await runner.RunAsync("agency-b", Scan, Requested)).ExitCode);
        Assert.False((await runner.RunAsync("agency-a", Scan, Requested)).Ran);
        Assert.Equal(2, inner.Calls);
    }
}
