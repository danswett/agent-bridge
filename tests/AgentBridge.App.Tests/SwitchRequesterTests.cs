using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// U4 N5a: a host-only switch is asked for by starting the committer helper from the root image with its ask, and asking
// the root observer to admit it; the watchdog is started first when none is ready.
public sealed class SwitchRequesterTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("switch-requester-").FullName;
    readonly List<ProcessStartInfo> started = [];
    readonly List<string> released = [];
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    int helperExit;
    bool helperEnds = true, watchdogReadies = true;

    public void Dispose() => Directory.Delete(root, recursive: true);

    static UpdateObserver.Identity Me()
    {
        using var me = Process.GetCurrentProcess();
        return new(me.Id, me.StartTime.ToUniversalTime().Ticks);
    }

    SwitchRequester.Started Start(ProcessStartInfo info)
    {
        started.Add(info);
        if (info.ArgumentList[0] == "--update-watchdog-v1" && watchdogReadies) { new UpdateObserver(root).Ready(Me(), Me(), "work"); }
        var n = started.Count;
        return new(700 + n, 7000 + n, async ct =>
        {
            if (!helperEnds) { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return helperExit;
        }, () => released.Add(info.ArgumentList[0]));
    }

    SwitchRequester Requester => new(root, "work", Start) { ReadinessWait = TimeSpan.FromMilliseconds(500), Poll = TimeSpan.FromMilliseconds(20), HelperWait = TimeSpan.FromSeconds(2) };

    UpdateRequest.Request? Asked => File.Exists(Path.Combine(root, UpdateRequest.FileName))
        ? JsonSerializer.Deserialize<UpdateRequest.Request>(File.ReadAllBytes(Path.Combine(root, UpdateRequest.FileName))) : null;

    [Fact]
    public async Task The_helper_is_started_with_its_ask_and_the_observer_asked_to_admit_it()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");

        Assert.Null(await Requester.RequestAsync(Next));

        var helper = Assert.Single(started);
        Assert.Equal(Path.Combine(root, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), helper.FileName);
        Assert.Equal(["--update-commit-v1", "--profile", "work", "--ask"], helper.ArgumentList.Take(4));
        var ask = CommitHelper.Decode(helper.ArgumentList[4])!;
        Assert.Equal((1L, (long?)null, Next), (ask.Generation, ask.OldGeneration, ask.Next));
        Assert.Equal(new UpdateRequest.Request(ask.Transaction, 1, null, Next, 701, 7001), Asked);
    }

    // The generation after every one used: the pointer's, and a legacy restoration's mark.
    [Fact]
    public async Task The_generation_is_the_one_after_every_one_used()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");
        File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":4}""");
        File.WriteAllText(Path.Combine(root, "slot-generation.json"), """{"Generation":6}""");

        Assert.Null(await Requester.RequestAsync(Next));

        Assert.Equal((7L, (long?)4), (Asked!.Generation, Asked.OldGeneration));
    }

    [Fact]
    public async Task Without_a_ready_watchdog_it_is_started_first()
    {
        Assert.Null(await Requester.RequestAsync(Next));

        Assert.Equal(["--update-watchdog-v1", "--update-commit-v1"], started.Select(s => s.ArgumentList[0]));
        Assert.Equal(["--update-watchdog-v1", "--profile", "work"], started[0].ArgumentList);
        // Its handle let go at once: the watchdog is never waited for.
        Assert.Equal(["--update-watchdog-v1"], released);
    }

    [Fact]
    public async Task A_watchdog_that_never_gets_ready_starts_no_helper()
    {
        watchdogReadies = false;

        Assert.StartsWith("watchdog-not-ready", await Requester.RequestAsync(Next));
        Assert.Equal(["--update-watchdog-v1"], started.Select(s => s.ArgumentList[0]));
        Assert.Null(Asked);
    }

    [Theory]
    [InlineData(true, 1, "not-committed: helper exited 1")]
    [InlineData(false, 0, "helper-did-not-end")]
    public async Task A_helper_that_did_not_commit_says_so(bool ends, int exit, string why)
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");
        (helperEnds, helperExit) = (ends, exit);

        Assert.Equal(why, await Requester.RequestAsync(Next));
    }

    // A request that cannot be written leaves the helper unasked (it is never admitted and leaves by itself): its handle
    // is let go once, and the failure is the caller's.
    [Fact]
    public async Task A_request_that_cannot_be_written_lets_the_helper_go()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");
        Directory.CreateDirectory(Path.Combine(root, UpdateRequest.FileName));

        // Windows refuses the move onto a folder with UnauthorizedAccessException; Unix (rename onto a directory: EISDIR) with IOException.
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => Requester.RequestAsync(Next));
        Assert.True(failed is IOException or UnauthorizedAccessException, failed.GetType().Name);

        Assert.Equal(["--update-commit-v1"], released);
    }

    // No generation follows long.MaxValue: nothing is started or asked.
    [Fact]
    public async Task An_exhausted_generation_starts_nothing()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");
        File.WriteAllText(Path.Combine(root, "slot-generation.json"), $$"""{"Generation":{{long.MaxValue}}}""");

        Assert.Equal("generation-exhausted", await Requester.RequestAsync(Next));
        Assert.Empty(started);
        Assert.Null(Asked);
    }

    // The observer a watchdog keeps is bound to its profile; another profile's is refused before anything starts.
    [Fact]
    public async Task Another_profiles_observer_is_refused()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "home");

        Assert.Equal("observer-profile-mismatch", await Requester.RequestAsync(Next));
        Assert.Empty(started);
        Assert.Null(Asked);
    }

    [Fact]
    public async Task A_cancelled_request_starts_no_helper()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Requester.RequestAsync(Next, new CancellationToken(true)));
        Assert.Empty(started);
        Assert.Null(Asked);
    }

    // The helper's deadline is the injected clock's.
    [Fact]
    public async Task The_helper_deadline_follows_the_injected_clock()
    {
        new UpdateObserver(root).Ready(Me(), Me(), "work");
        helperEnds = false;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var requester = new SwitchRequester(root, "work", Start, clock) { HelperWait = TimeSpan.FromMinutes(5) };

        var asked = requester.RequestAsync(Next);
        while (Asked is null) { await Task.Delay(10); }
        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal("helper-did-not-end", await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

