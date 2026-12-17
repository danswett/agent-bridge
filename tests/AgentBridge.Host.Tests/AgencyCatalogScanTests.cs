using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class AgencyCatalogScanTests
{
    const string OlderId = "11111111-1111-4111-8111-111111111111";
    const string NewerId = "22222222-2222-4222-8222-222222222222";
    static readonly CommandResult FailedScan = new(true, false, 1, "");
    static CommandResult Sessions(string? id) => new(true, false, 0,
        id is null ? """{"sessions":[]}""" : $$"""{"sessions":[{"session_id":"{{id}}","can_resume":true}]}""");

    sealed class OrderedRunner : ICommandRunner
    {
        int scans;
        public readonly TaskCompletionSource[] Started = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        public readonly TaskCompletionSource<CommandResult>[] Results = Enumerable.Range(0, 2)
            .Select(_ => new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        public async Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var scan = Interlocked.Increment(ref scans) - 1;
            Started[scan].SetResult();
            return scan < Results.Length ? await Results[scan].Task.WaitAsync(cancellationToken) : FailedScan;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task An_older_scan_cannot_resurrect_sessions_dropped_by_a_newer_successful_scan(bool foregroundFirst, bool emptyNewer)
    {
        var (catalog, foreground) = await CompleteNewerScanFirst(foregroundFirst, Sessions(emptyNewer ? null : NewerId));
        string[] expected = emptyNewer ? [] : [NewerId];
        var cached = catalog.CachedSessions("agency");
        Assert.True(cached.Ready);
        Assert.Equal(expected, cached.Entries.Select(e => e.Id));
        Assert.Equal(expected, foreground.Select(e => e.Id));
        Assert.Equal(expected, (await catalog.SessionsAsync("agency")).Select(e => e.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_newer_failed_scan_does_not_discard_an_older_successful_result(bool foregroundFirst)
    {
        var (catalog, foreground) = await CompleteNewerScanFirst(foregroundFirst, FailedScan);
        var cached = catalog.CachedSessions("agency");
        Assert.True(cached.Ready);
        Assert.Equal(OlderId, Assert.Single(cached.Entries).Id);
        if (foregroundFirst) { Assert.Equal(OlderId, Assert.Single(foreground).Id); }
        else { Assert.Empty(foreground); }
    }

    static async Task<(AgencyCatalog Catalog, IReadOnlyList<ResumeEntry> Foreground)> CompleteNewerScanFirst(bool foregroundFirst, CommandResult newer)
    {
        var runner = new OrderedRunner();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<IReadOnlyList<ResumeEntry>>? foreground = null;
        try
        {
            if (foregroundFirst) { foreground = catalog.SessionsAsync("agency", timeout.Token); }
            else { catalog.Refresh("agency"); }
            await runner.Started[0].Task.WaitAsync(timeout.Token);
            if (foregroundFirst) { catalog.Refresh("agency"); }
            else { foreground = catalog.SessionsAsync("agency", timeout.Token); }
            await runner.Started[1].Task.WaitAsync(timeout.Token);

            if (foregroundFirst)
            {
                catalog.Refresh("agency");
                runner.Results[1].SetResult(newer);
                // The coalesced scan starts only after the background result has been published, and the rescan gap.
                await PastGapAsync(time, runner.Started[2].Task);
                runner.Results[0].SetResult(Sessions(OlderId));
            }
            else
            {
                runner.Results[1].SetResult(newer);
                await foreground!;
                catalog.Refresh("agency");
                runner.Results[0].SetResult(Sessions(OlderId));
                await PastGapAsync(time, runner.Started[2].Task);
            }
            return (catalog, await foreground!);
        }
        finally
        {
            foreach (var result in runner.Results) { result.TrySetResult(FailedScan); }
            if (foreground is not null) { await foreground; }
        }
    }

    // A background scan asked for while one ran waits out AgencyCatalog.RescanGap on the clock. A second at a time,
    // so the minute a waited scan is kept for does not run out meanwhile.
    static async Task PastGapAsync(FakeTimeProvider time, Task reached)
    {
        for (var i = 0; i < 400 && !reached.IsCompleted; i++) { time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(25); }
        await reached.WaitAsync(TimeSpan.FromSeconds(10));
    }

    sealed class SlowRunner : ICommandRunner
    {
        public int Scans;
        public readonly SemaphoreSlim Started = new(0);
        public readonly SemaphoreSlim Finish = new(0);

        public async Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Scans);
            Started.Release();
            await Finish.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return new CommandResult(true, false, 0, $$"""{"sessions":[{"session_id":"{{Guid.NewGuid():D}}","can_resume":true,"summary":"s"}]}""");
        }
    }

    [Fact]
    public async Task A_never_scanned_catalog_answers_at_once_as_not_ready_and_the_finished_scan_is_there_on_the_next_ask()
    {
        var runner = new SlowRunner();
        var catalog = new AgencyCatalog(runner);

        var first = catalog.CachedSessions("agency");

        Assert.False(first.Ready);
        Assert.Empty(first.Entries);
        await runner.Started.WaitAsync(TimeSpan.FromSeconds(10));
        runner.Finish.Release();
        for (var i = 0; i < 100 && !catalog.CachedSessions("agency").Ready; i++) { await Task.Delay(50); }
        var next = catalog.CachedSessions("agency");
        Assert.True(next.Ready);
        Assert.Single(next.Entries);
        Assert.Equal(1, runner.Scans);
    }

    [Fact]
    public async Task An_event_during_a_scan_makes_one_more_scan_after_it_and_a_held_list_is_served_meanwhile()
    {
        var runner = new SlowRunner();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);
        catalog.Refresh("agency");
        await runner.Started.WaitAsync(TimeSpan.FromSeconds(10));
        runner.Finish.Release();
        for (var i = 0; i < 100 && !catalog.CachedSessions("agency").Ready; i++) { await Task.Delay(50); }
        var held = catalog.CachedSessions("agency").Entries.Single().Id;

        catalog.Refresh("agency");
        catalog.Refresh("agency");
        await PastGapAsync(time, runner.Started.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(held, catalog.CachedSessions("agency").Entries.Single().Id);
        runner.Finish.Release();
        await PastGapAsync(time, runner.Started.WaitAsync(TimeSpan.FromSeconds(20)));
        runner.Finish.Release();
        for (var i = 0; i < 100 && catalog.CachedSessions("agency").Entries.Single().Id == held; i++) { await Task.Delay(50); }

        Assert.Equal(3, runner.Scans);
        Assert.NotEqual(held, catalog.CachedSessions("agency").Entries.Single().Id);
    }
}
