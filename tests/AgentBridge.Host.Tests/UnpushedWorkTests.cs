using System.Diagnostics;
using System.IO.Pipes;
using AgentBridge.Host;
using Xunit;

// Real git, no fakes: the check decides whether an agent's End could lose work (#2741), so each way of losing work
// has a case, and "git failed" must never read as "clean" (a dropped check or a swallowed failure turns these RED).
[Trait("Category", "Process")]
public sealed class UnpushedWorkTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "unpushed-" + Guid.NewGuid().ToString("N")[..8]);
    string Work => Path.Combine(root, "clone");

    public UnpushedWorkTests()
    {
        var remote = Path.Combine(root, "remote.git");
        Directory.CreateDirectory(remote); Directory.CreateDirectory(Work);
        Git(remote, "init", "--bare", "-b", "main");
        Git(Work, "init", "-b", "main");
        File.WriteAllText(Path.Combine(Work, "a.txt"), "a");
        Git(Work, "add", "a.txt"); Git(Work, "commit", "-m", "a");
        Git(Work, "remote", "add", "origin", remote); Git(Work, "push", "-u", "origin", "main");
    }
    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) { File.SetAttributes(file, FileAttributes.Normal); }
        Directory.Delete(root, true);
    }

    static void Git(string folder, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args)) { info.ArgumentList.Add(a); }
        using var git = Process.Start(info)!;
        var output = git.StandardOutput.ReadToEndAsync();
        var error = git.StandardError.ReadToEndAsync();
        try
        {
            Assert.True(Task.WhenAll(output, error, git.WaitForExitAsync()).Wait(TimeSpan.FromSeconds(30)), "fixture git exceeded 30 seconds");
            Assert.True(git.ExitCode == 0, error.Result);
        }
        finally
        {
            if (!git.HasExited) { git.Kill(entireProcessTree: true); }
            Assert.True(git.WaitForExit(5000), "fixture git did not exit after cleanup");
        }
    }

    // Repository-state assertions wait for git; deadline behavior has its own cases below.
    bool Pending(IReadOnlyDictionary<string, string>? inherited = null) => UnpushedWork.Pending(Work, inherited, Timeout.InfiniteTimeSpan);

    [Fact] public void A_clean_pushed_repository_is_not_pending() => Assert.False(Pending());
    [Fact]
    public void A_spent_deadline_refuses_even_a_clean_pushed_repository()
    {
        var expired = false;
        Assert.True(UnpushedWork.Pending(Work, null, TimeSpan.Zero, () => expired = true));
        Assert.True(expired);
    }

    [Fact]
    public void An_overdue_finite_budget_is_not_the_infinite_wait_sentinel()
    {
        Assert.False(UnpushedWork.WaitForGit(Task.CompletedTask, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5001)));
        Assert.True(UnpushedWork.WaitForGit(Task.CompletedTask, Timeout.InfiniteTimeSpan, TimeSpan.FromMilliseconds(5001)));
    }

    [Fact]
    public async Task A_repository_state_check_waits_for_a_held_git_filter_without_a_wall_clock_deadline()
    {
        File.WriteAllText(Path.Combine(Work, ".gitattributes"), "a.txt filter=held\n");
        Git(Work, "add", ".gitattributes"); Git(Work, "commit", "-m", "filter"); Git(Work, "push");
        var pipeName = "git-filter-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        Git(Work, "config", "filter.held.clean", $"'{dotnet}' '{typeof(AgentBridge.Host.Tests.Program).Assembly.Location}' unpushed-work-filter-child {pipeName}");
        Git(Work, "config", "filter.held.required", "true");
        File.SetLastWriteTimeUtc(Path.Combine(Work, "a.txt"), DateTime.UtcNow.AddMinutes(1));
        var connected = pipe.WaitForConnectionAsync();
        var check = Task.Run(() => UnpushedWork.Pending(Work, null, Timeout.InfiniteTimeSpan));
        try
        {
            Assert.Same(connected, await Task.WhenAny(connected, check));
            await connected;
            var ready = new byte[1];
            Assert.Equal(1, await pipe.ReadAsync(ready));
            Assert.False(check.IsCompleted);
            await pipe.WriteAsync(new byte[] { 1 });
            Assert.False(await check);
        }
        finally
        {
            pipe.Dispose();
            await check;
        }
    }
    [Fact] public void An_uncommitted_change_is_pending() { File.WriteAllText(Path.Combine(Work, "a.txt"), "changed"); Assert.True(Pending()); }
    [Fact]
    public void Untracked_work_is_pending_even_when_the_repository_hides_untracked_files()
    {
        Git(Work, "config", "status.showUntrackedFiles", "no");
        File.WriteAllText(Path.Combine(Work, "new.txt"), "work in progress");
        Assert.True(Pending());
    }
    [Fact]
    public void A_commit_not_pushed_is_pending()
    {
        File.WriteAllText(Path.Combine(Work, "b.txt"), "b");
        Git(Work, "add", "b.txt"); Git(Work, "commit", "-m", "b");
        Assert.True(Pending());
    }
    [Fact]
    public void A_commit_on_another_local_branch_is_pending_and_so_is_a_branch_with_no_upstream()
    {
        Git(Work, "checkout", "-b", "side");
        File.WriteAllText(Path.Combine(Work, "c.txt"), "c");
        Git(Work, "add", "c.txt"); Git(Work, "commit", "-m", "c");
        Git(Work, "checkout", "main");
        Assert.True(Pending());
        Git(Work, "push", "-u", "origin", "side");
        Assert.False(Pending());
        Git(Work, "checkout", "side");
        File.AppendAllText(Path.Combine(Work, "c.txt"), "more");
        Git(Work, "commit", "-am", "more"); Git(Work, "checkout", "main");
        Assert.True(Pending());
    }
    [Fact]
    public void A_stash_is_pending()
    {
        File.WriteAllText(Path.Combine(Work, "a.txt"), "stashed");
        Git(Work, "stash");
        Assert.True(Pending());
    }
    [Fact]
    public void A_failing_git_status_alone_is_pending_never_clean()
    {
        // Everything else in this repository is clean and pushed: only the unreadable index can make it pending.
        File.WriteAllText(Path.Combine(Work, ".git", "index"), "not an index");
        Assert.True(Pending());
    }
    [Fact]
    public void A_git_descendant_that_outlives_git_holding_its_pipe_is_refused_within_one_overall_bound()
    {
        // A clean filter that backgrounds a process still holding git's stderr: git itself exits at once, but its
        // stderr pipe stays open for 30 s. Reading it must not outlast the one 5 s bound (the fleet.end lock is held meanwhile).
        File.WriteAllText(Path.Combine(Work, ".gitattributes"), "a.txt filter=slow\n");
        Git(Work, "config", "filter.slow.clean", "cat; (sleep 30 >/dev/null &)");
        File.WriteAllText(Path.Combine(Work, "a.txt"), "b"); // same size as the committed "a", so git must hash it and run the filter
        var expired = false;
        Assert.True(UnpushedWork.Pending(Work, null, deadlineExpired: () => expired = true));
        Assert.True(expired, "the held pipe must be refused by the deadline, not by its eventual EOF");
    }
    [Fact]
    public void A_git_still_running_at_the_deadline_is_killed_not_left_behind()
    {
        // The clean filter blocks, so git itself stays alive waiting on it: past the deadline the git tree must be gone.
        File.WriteAllText(Path.Combine(Work, ".gitattributes"), "a.txt filter=slow" + Environment.NewLine);
        Git(Work, "config", "filter.slow.clean", "sleep 40; cat");
        File.WriteAllText(Path.Combine(Work, "a.txt"), "b");
        var expired = false;
        Assert.True(UnpushedWork.Pending(Work, null, deadlineExpired: () => expired = true));
        Assert.True(expired, "the running filter must be refused by the deadline, not by its eventual exit");
        try
        {
            using var git = Process.GetProcessById(UnpushedWork.LastPid);
            Assert.True(git.WaitForExit(5000), "git was left running after the deadline");
        }
        catch (ArgumentException) { /* Already reaped. */ }
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task The_git_deadline_does_not_wait_for_a_busy_thread_pool()
    {
        File.WriteAllText(Path.Combine(Work, ".gitattributes"), "a.txt filter=slow" + Environment.NewLine);
        Git(Work, "config", "filter.slow.clean", "sleep 40; cat");
        File.WriteAllText(Path.Combine(Work, "a.txt"), "b");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(AgentBridge.Host.Tests.Program).Assembly.Location);
        start.ArgumentList.Add("unpushed-work-deadline-child");
        start.ArgumentList.Add(Work);
        using var child = Process.Start(start)!;
        try
        {
            var error = child.StandardError.ReadToEndAsync();
            // A parent watchdog bounds regressions that deadlock the child; it is not a git deadline assertion.
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(child.ExitCode == 0, await error);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void A_dirty_submodule_counts_even_when_the_repository_says_to_ignore_submodules()
    {
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        Git(sub, "init", "-b", "main");
        File.WriteAllText(Path.Combine(sub, "s.txt"), "s");
        Git(sub, "add", "s.txt"); Git(sub, "commit", "-m", "s");
        Git(Work, "-c", "protocol.file.allow=always", "submodule", "add", sub, "sub");
        Git(Work, "commit", "-m", "add sub"); Git(Work, "push");
        Assert.False(Pending());
        Git(Work, "config", "diff.ignoreSubmodules", "all");
        Git(Work, "config", "status.submoduleSummary", "false");
        Git(Work, "config", "submodule.sub.ignore", "all");
        File.WriteAllText(Path.Combine(Work, "sub", "s.txt"), "changed inside the submodule");
        Assert.True(Pending());
    }

    [Fact]
    public void An_inherited_git_environment_never_points_the_check_at_another_repository()
    {
        // A clean, pushed repository is the real answer; a GIT_DIR naming a dirty one must not change it.
        var other = Path.Combine(root, "other");
        Directory.CreateDirectory(other);
        Git(other, "init", "-b", "main");
        File.WriteAllText(Path.Combine(other, "x.txt"), "dirty and unpushed");
        // Handed to the check as the environment it would inherit, never set on this process: xunit runs other test classes that start
        // git at the same time, and a process-wide GIT_DIR here broke them (the flake in #4356's run).
        var inherited = new Dictionary<string, string>
        {
            ["GIT_DIR"] = Path.Combine(other, ".git"), ["GIT_WORK_TREE"] = other, ["GIT_INDEX_FILE"] = Path.Combine(other, ".git", "index"),
        };
        var before = inherited.Keys.Select(name => Environment.GetEnvironmentVariable(name)).ToArray();
        Assert.False(Pending(inherited));
        // None of the three reached this process, whatever it had before (a CI runner may set its own).
        Assert.Equal(before, inherited.Keys.Select(name => Environment.GetEnvironmentVariable(name)).ToArray());
    }

    [Fact]
    public void A_folder_git_cannot_read_is_pending_never_clean()
    {
        Assert.True(UnpushedWork.Pending(root));
        Assert.True(UnpushedWork.Pending(Path.Combine(root, "missing")));
    }

}
