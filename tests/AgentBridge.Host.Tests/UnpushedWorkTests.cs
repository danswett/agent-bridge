using System.Diagnostics;
using System.IO.Pipes;
using AgentBridge.Host;
using Xunit;

// Real git for repository state: the check decides whether an agent's End could lose work (#2741), so each way of losing work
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
    public void Each_kind_of_pending_work_is_named()
    {
        string? Why() => UnpushedWork.Why(Work, null, Timeout.InfiniteTimeSpan);
        Assert.Null(Why());
        File.WriteAllText(Path.Combine(Work, "a.txt"), "changed");
        Assert.Equal("uncommitted", Why());
        Git(Work, "stash");
        Assert.Equal("stash", Why());
        Git(Work, "stash", "drop");
        Git(Work, "commit", "--allow-empty", "-m", "b");
        Assert.Equal("unpushed", Why());
        Git(Work, "push");
        Git(Work, "branch", "side");
        Assert.Equal("no-upstream", Why());
        File.WriteAllText(Path.Combine(Work, ".git", "index"), "not an index");
        Assert.Equal("git-unreadable", Why());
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

    // Reaper (Chief ruling, Dec 15): a folder that is not in any git work tree has no git work to lose, so it is not pending (reviewers run in
    // a plain workspace folder). A folder git cannot read for any other reason (missing, an error, a timeout) is still pending, never clean.
    [Fact]
    public void A_folder_outside_any_git_work_tree_has_nothing_pending_but_one_git_cannot_read_is_pending()
    {
        var plain = Path.Combine(root, "plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "notes.txt"), "not in git");
        Assert.False(UnpushedWork.Pending(plain, null, Timeout.InfiniteTimeSpan));
        Assert.True(UnpushedWork.Pending(Path.Combine(root, "missing")));
    }

    // Self-review: a worktree whose .git file points at a gitdir that is gone also fails with exit 128 "not a git repository", but its files
    // are real work: any .git entry in the folder or above it keeps the check fail-closed.
    [Fact]
    public void A_worktree_whose_gitdir_is_gone_is_still_pending()
    {
        var orphan = Path.Combine(root, "orphan");
        Directory.CreateDirectory(Path.Combine(orphan, "inner"));
        File.WriteAllText(Path.Combine(orphan, ".git"), "gitdir: " + Path.Combine(root, "gone", ".git", "worktrees", "x"));
        File.WriteAllText(Path.Combine(orphan, "work.txt"), "unsaved work");
        Assert.True(UnpushedWork.Pending(orphan, null, Timeout.InfiniteTimeSpan));
        Assert.True(UnpushedWork.Pending(Path.Combine(orphan, "inner"), null, Timeout.InfiniteTimeSpan));
    }

}
