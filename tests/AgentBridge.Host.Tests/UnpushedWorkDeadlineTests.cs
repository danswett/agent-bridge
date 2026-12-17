using System.Diagnostics;
using AgentBridge.Host;
using Xunit;

public sealed class UnpushedWorkDeadlineTests
{
    sealed class GitProcess : UnpushedWork.IGitProcess
    {
        public Task<string> Output { get; init; } = Task.FromResult("");
        public Task<string> Error { get; init; } = Task.FromResult("");
        public Task Exited { get; init; } = Task.CompletedTask;
        public int ExitCode { get; init; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }
        public void Kill() => Killed = true;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void A_spent_deadline_refuses_before_starting_git()
    {
        var expired = false;
        Assert.True(UnpushedWork.Pending("fixture", null, TimeSpan.Zero, () => expired = true,
            startGit: _ => throw new Xunit.Sdk.XunitException("git must not start")));
        Assert.True(expired);
    }

    [Fact]
    public void An_overdue_finite_budget_is_not_the_infinite_wait_sentinel()
    {
        Assert.False(UnpushedWork.WaitForGit(Task.CompletedTask, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5001)));
        Assert.True(UnpushedWork.WaitForGit(Task.CompletedTask, Timeout.InfiniteTimeSpan, TimeSpan.FromMilliseconds(5001)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_git_descendant_holding_either_pipe_is_refused_at_the_deadline(bool holdsError)
    {
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new GitProcess
        {
            Output = holdsError ? Task.FromResult("") : held.Task,
            Error = holdsError ? held.Task : Task.FromResult(""),
        };
        try { AssertExpired(git); }
        finally { held.SetResult(""); }
    }

    [Fact]
    public void A_git_still_running_at_the_deadline_is_killed_and_disposed()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new GitProcess { Exited = held.Task };
        try { AssertExpired(git); }
        finally { held.SetResult(); }
    }

    static void AssertExpired(GitProcess git)
    {
        var expired = false;
        Assert.True(UnpushedWork.Pending("fixture", null, TimeSpan.FromMilliseconds(10), () => expired = true,
            startGit: _ => git, elapsed: () => TimeSpan.Zero));
        Assert.True(expired);
        Assert.True(git.Killed);
        Assert.True(git.Disposed);
    }

    [Fact]
    public void Completed_git_tasks_return_clean_without_reporting_a_deadline()
    {
        var processes = new List<GitProcess>();
        Assert.False(UnpushedWork.Pending("fixture", null, TimeSpan.FromMilliseconds(10),
            deadlineExpired: () => throw new Xunit.Sdk.XunitException("completed git must not expire"),
            startGit: info =>
            {
                var git = new GitProcess { Output = Task.FromResult(info.ArgumentList.Contains("rev-list") ? "0" : "") };
                processes.Add(git);
                return git;
            }, elapsed: () => TimeSpan.Zero));
        Assert.Equal(4, processes.Count);
        Assert.All(processes, git => { Assert.False(git.Killed); Assert.True(git.Disposed); });
    }

    [Fact]
    public void Every_git_call_spends_the_same_overall_budget()
    {
        var elapsed = TimeSpan.Zero;
        var calls = 0;
        var expired = false;
        var processes = new List<GitProcess>();
        Assert.True(UnpushedWork.Pending("fixture", null, deadlineExpired: () => expired = true,
            startGit: _ =>
            {
                calls++;
                elapsed += TimeSpan.FromSeconds(3);
                var git = new GitProcess();
                processes.Add(git);
                return git;
            }, elapsed: () => elapsed));
        Assert.Equal(2, calls);
        Assert.True(expired);
        Assert.False(processes[0].Killed);
        Assert.True(processes[1].Killed);
        Assert.All(processes, git => Assert.True(git.Disposed));
    }

    [Fact]
    public void An_infinite_budget_allows_all_git_calls_after_the_normal_deadline()
    {
        var calls = 0;
        Assert.False(UnpushedWork.Pending("fixture", null, Timeout.InfiniteTimeSpan,
            deadlineExpired: () => throw new Xunit.Sdk.XunitException("no deadline"),
            startGit: info =>
            {
                calls++;
                return new GitProcess { Output = Task.FromResult(info.ArgumentList.Contains("rev-list") ? "0" : "") };
            }, elapsed: () => TimeSpan.FromHours(1)));
        Assert.Equal(4, calls);
    }

    [Fact]
    public void A_failed_git_exit_is_pending_without_reporting_a_deadline()
    {
        var git = new GitProcess { ExitCode = 1 };
        Assert.True(UnpushedWork.Pending("fixture", null,
            deadlineExpired: () => throw new Xunit.Sdk.XunitException("not a deadline"),
            startGit: _ => git, elapsed: () => TimeSpan.Zero));
        Assert.False(git.Killed);
        Assert.True(git.Disposed);
    }

    // Only git's own "not a git repository" (exit 128) is a folder with no git work; any other failure, even with that exit code, is pending.
    [Theory]
    [InlineData(128, "fatal: not a git repository (or any of the parent directories): .git", false)]
    [InlineData(128, "fatal: detected dubious ownership in repository at 'C:/x'", true)]
    [InlineData(1, "fatal: not a git repository (or any of the parent directories): .git", true)]
    [InlineData(128, "fatal: not a git repository: C:/gone/.git/worktrees/x", true)]
    public void Only_a_folder_git_says_is_not_a_repository_is_clean(int exit, string error, bool pending)
    {
        var calls = 0;
        // A folder outside this repository's checkout: with a .git above it, a failure is never "no repository".
        var outside = Path.Combine(Path.GetTempPath(), "unpushed-none-" + Guid.NewGuid().ToString("N")[..8]);
        // #7424 (#7564 P3): a machine whose temp folder sits under a .git (fail closed) answers pending even for git's "no repository".
        pending |= GitEntryAbove(outside);
        Assert.Equal(pending, UnpushedWork.Pending(outside, null, deadlineExpired: () => throw new Xunit.Sdk.XunitException("not a deadline"),
            startGit: _ => { calls++; return new GitProcess { ExitCode = exit, Error = Task.FromResult(error) }; }, elapsed: () => TimeSpan.Zero));
        Assert.Equal(1, calls);
    }

    // Self-review: the walk for a .git above the folder spends the same one deadline; past it, "no repository" is never believed.
    [Fact]
    public void A_no_repository_answer_past_the_deadline_is_pending()
    {
        var expired = false;
        var elapsed = TimeSpan.Zero;
        var outside = Path.Combine(Path.GetTempPath(), "unpushed-none-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.True(UnpushedWork.Pending(outside, null, TimeSpan.FromSeconds(5), () => expired = true,
            startGit: _ => { elapsed = TimeSpan.FromSeconds(6); return new GitProcess { ExitCode = 128, Error = Task.FromResult("fatal: not a git repository (or any of the parent directories): .git") }; },
            elapsed: () => elapsed));
        Assert.True(expired || GitEntryAbove(outside));
    }

    static bool GitEntryAbove(string folder)
    {
        for (var dir = new DirectoryInfo(folder).Parent; dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".git")) || Directory.Exists(Path.Combine(dir.FullName, ".git"))) { return true; }
        }
        return false;
    }

    // #7424 (#7564 P3): walks stalled past the deadline are left running, at most MaxWalks of them; past that the answer is pending at once,
    // with no new walk, and a slot freed is used again.
    [Fact]
    public async Task At_most_MaxWalks_stalled_walks_are_left_running_and_past_that_the_answer_is_pending_at_once()
    {
        var walks = new UnpushedWork.WalkCount();
        using var stalled = new ManualResetEventSlim();
        var started = 0;
        bool Stall(string _) { Interlocked.Increment(ref started); stalled.Wait(TimeSpan.FromSeconds(30)); return true; }
        var expired = 0;
        for (var i = 0; i < UnpushedWork.MaxWalks; i++)
        {
            Assert.False(UnpushedWork.NoGitEntryAbove("x", TimeSpan.FromMilliseconds(50), () => TimeSpan.Zero, () => expired++, walks, Stall));
        }
        Assert.Equal(UnpushedWork.MaxWalks, expired);

        Assert.False(UnpushedWork.NoGitEntryAbove("x", TimeSpan.FromSeconds(30), () => TimeSpan.Zero, () => expired++, walks, Stall));
        Assert.Equal(UnpushedWork.MaxWalks, expired);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref started) == UnpushedWork.MaxWalks, TimeSpan.FromSeconds(10)));
        await Task.Delay(100);
        Assert.Equal(UnpushedWork.MaxWalks, Volatile.Read(ref started));

        stalled.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref walks.Value) == 0, TimeSpan.FromSeconds(10)));
        Assert.True(UnpushedWork.NoGitEntryAbove("x", TimeSpan.FromSeconds(30), () => TimeSpan.Zero, null, walks, _ => true));
    }

    [Fact]
    public void A_failed_pipe_is_pending_and_cleans_up_git()
    {
        var git = new GitProcess { Error = Task.FromException<string>(new IOException("failed pipe")) };
        Assert.True(UnpushedWork.Pending("fixture", null,
            deadlineExpired: () => throw new Xunit.Sdk.XunitException("not a deadline"),
            startGit: _ => git, elapsed: () => TimeSpan.Zero));
        Assert.True(git.Killed);
        Assert.True(git.Disposed);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task The_git_deadline_does_not_wait_for_a_busy_thread_pool()
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(AgentBridge.Host.Tests.Program).Assembly.Location);
        start.ArgumentList.Add("unpushed-work-deadline-child");
        using var child = Process.Start(start)!;
        try
        {
            var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(child.ExitCode == 0, await error);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    public static int WithBusyThreadPool()
    {
        if (!ThreadPool.SetMinThreads(1, 1) || !ThreadPool.SetMaxThreads(1, 1)) { return 1; }
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            entered.Set();
            try { release.Wait(); }
            finally { finished.Set(); }
        });
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(5))) { return 1; }
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var git = new GitProcess { Exited = held.Task };
            var expired = false;
            try
            {
                // Exercise the synchronous finite wait with the only pool worker held; no real git or timer races.
                Assert.True(UnpushedWork.Pending("fixture", null, TimeSpan.FromMilliseconds(10), () => expired = true,
                    startGit: _ => git, elapsed: () => TimeSpan.Zero));
                Assert.True(expired);
                Assert.True(git.Killed);
                Assert.True(git.Disposed);
            }
            finally { held.SetResult(); }
            return finished.IsSet ? 1 : 0;
        }
        finally
        {
            release.Set();
            if (!finished.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException("The child worker did not stop."); }
        }
    }
}
