using System.Diagnostics;

namespace AgentBridge.Host;

// Whether ending a session in this folder could lose work (#2741): uncommitted or untracked files, a stash, a commit
// on any local branch that no remote has, or a local branch with no upstream. Fails closed: a folder git cannot
// read, or a git that does not answer in time, counts as pending. The one exception (Chief ruling, Dec 15): a folder
// git itself says is not in any repository has no git work to lose, so it is not pending (a reviewer's plain workspace). An open pull request is GitHub's to say and the
// host knows nothing of it, so that part stays with the caller's policy.
internal static class UnpushedWork
{
    // One deadline over the whole check, every git call and every pipe read: the fleet.end lock is held while it runs.
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    public static bool Pending(string folder) => Pending(folder, null);

    // What is pending, as one fixed word for the host log (never a path or a branch name); null when nothing is.
    public static string? Why(string folder) => Why(folder, null);

    // inherited: variables added to the environment the git child would inherit, so a test can prove the GIT_* scrub without setting
    // anything on its own process (a process-wide GIT_DIR broke other test classes running git in parallel).
    internal static bool Pending(string folder, IReadOnlyDictionary<string, string>? inherited, TimeSpan? budget = null, Action? deadlineExpired = null,
        Func<ProcessStartInfo, IGitProcess>? startGit = null, Func<TimeSpan>? elapsed = null) =>
        Why(folder, inherited, budget, deadlineExpired, startGit, elapsed) is not null;

    internal static string? Why(string folder, IReadOnlyDictionary<string, string>? inherited, TimeSpan? budget = null, Action? deadlineExpired = null,
        Func<ProcessStartInfo, IGitProcess>? startGit = null, Func<TimeSpan>? elapsed = null)
    {
        const string Unreadable = "git-unreadable";
        var deadline = Stopwatch.StartNew();
        var bound = budget ?? Bound;
        elapsed ??= () => deadline.Elapsed;
        startGit ??= info => new SystemGitProcess(info);
        try
        {
            // The repository's own config must not hide work: untracked files and submodule changes always count.
            var notRepository = false;
            var status = Run(folder, elapsed, startGit, bound, inherited, deadlineExpired, (exit, error) => notRepository = NotRepository(exit, error),
                "-c", "status.showUntrackedFiles=all", "status", "--porcelain", "-z", "--untracked-files=all", "--ignore-submodules=none");
            if (notRepository && NoGitEntryAbove(folder, bound, elapsed, deadlineExpired)) { return null; }
            if (status is null) { return Unreadable; }
            if (status.Length != 0) { return "uncommitted"; }
            if (Run(folder, elapsed, startGit, bound, inherited, deadlineExpired, "stash", "list") is not { } stash) { return Unreadable; }
            if (stash.Length != 0) { return "stash"; }
            if (Run(folder, elapsed, startGit, bound, inherited, deadlineExpired, "for-each-ref", "--format=%(upstream)%00%(upstream:track)%00", "refs/heads") is not { } branches) { return Unreadable; }
            // NUL-separated (upstream, track) pairs, one pair per branch; git ends each record with a newline.
            var fields = branches.Split('\0');
            for (var i = 0; i + 1 < fields.Length; i += 2)
            {
                var upstream = fields[i].Trim('\n');
                if (upstream.Length == 0) { return "no-upstream"; }
                if (fields[i + 1].Contains("ahead")) { return "unpushed"; }
                if (fields[i + 1].Contains("gone")) { return "upstream-gone"; }
            }
            // A detached HEAD has no branch row above: its commits still need an upstream to be safe.
            return Run(folder, elapsed, startGit, bound, inherited, deadlineExpired, "rev-list", "--count", "@{upstream}..HEAD") switch
            {
                "0" => null,
                null => "head-unproven",
                _ => "unpushed",
            };
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return Unreadable; }
    }

    // git's own answer for a folder in no repository: its discovery found none up the tree (exit 128, its message in the C locale). A broken
    // pointer ("not a git repository: <gitdir>", a worktree whose gitdir is gone) is not this, and neither is any other failure.
    internal static bool NotRepository(int exit, string error) =>
        exit == 128 && error.Contains("not a git repository (or any of the parent directories)", StringComparison.Ordinal);

    // True only when no .git file or folder is in the folder or above it, each confirmed absent; then git's "no repository" is believed. A path
    // that cannot be inspected counts as a .git (fail closed), and the walk is held to what is left of the check's one deadline on its own
    // thread (a stalled share never holds the caller): past it the answer is pending.
    // A walk stalled on a share cannot be interrupted; at most this many are left blocked, and past that the answer is pending at once.
    internal const int MaxWalks = 4;
    static readonly WalkCount Walks = new();

    // The walks in flight (one per host; a test brings its own).
    internal sealed class WalkCount { internal int Value; }

    static bool NoGitEntryAbove(string folder, TimeSpan bound, Func<TimeSpan> elapsed, Action? deadlineExpired) =>
        NoGitEntryAbove(folder, bound, elapsed, deadlineExpired, Walks, NoGitEntry);

    internal static bool NoGitEntryAbove(string folder, TimeSpan bound, Func<TimeSpan> elapsed, Action? deadlineExpired, WalkCount walks, Func<string, bool> noGitEntry)
    {
        if (Interlocked.Increment(ref walks.Value) > MaxWalks) { Interlocked.Decrement(ref walks.Value); return false; }
        var walk = Task.Factory.StartNew(() =>
        {
            try { return noGitEntry(folder); }
            finally { Interlocked.Decrement(ref walks.Value); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (WaitForGit(walk, bound, elapsed())) { return walk.Result; }
        deadlineExpired?.Invoke();
        return false;
    }

    static bool NoGitEntry(string folder)
    {
        try
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(folder)); dir is not null; dir = dir.Parent)
            {
                try { File.GetAttributes(Path.Combine(dir.FullName, ".git")); return false; }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    // null for any failure or for the deadline, so a failed or slow read is never taken for "nothing pending".
    static string? Run(string folder, Func<TimeSpan> elapsed, Func<ProcessStartInfo, IGitProcess> startGit, TimeSpan bound,
        IReadOnlyDictionary<string, string>? inherited, Action? deadlineExpired, params string[] args) =>
        Run(folder, elapsed, startGit, bound, inherited, deadlineExpired, null, args);

    // failed: told git's exit code and error text when git finished in time but failed (never on a deadline or a broken pipe).
    static string? Run(string folder, Func<TimeSpan> elapsed, Func<ProcessStartInfo, IGitProcess> startGit, TimeSpan bound,
        IReadOnlyDictionary<string, string>? inherited, Action? deadlineExpired, Action<int, string>? failed, params string[] args)
    {
        if (bound != Timeout.InfiniteTimeSpan && elapsed() >= bound) { deadlineExpired?.Invoke(); return null; }
        var info = StartInfo(folder, inherited, args);
        using var git = startGit(info);
        // git's exit and both pipes under the one deadline: a descendant that outlives git holding a pipe (a clean filter that
        // backgrounds a process) must not hold the caller past it. Past it the git tree is killed and the answer is none.
        var output = git.Output;
        var all = Task.WhenAll(output, git.Error, git.Exited);
        // A cancellation timer needs a pool worker; the synchronous deadline must still fire when
        // process/pipe work has occupied that pool.
        try
        {
            if (WaitForGit(all, bound, elapsed()))
            {
                if (git.ExitCode == 0) { return output.Result.Trim(); }
                failed?.Invoke(git.ExitCode, git.Error.Result);
                return null;
            }
            deadlineExpired?.Invoke();
        }
        catch (AggregateException) { /* A failed pipe or exit wait is pending work, never clean. */ }
        try { git.Kill(); } catch (InvalidOperationException) { /* already gone */ }
        return null;
    }

    internal interface IGitProcess : IDisposable
    {
        Task<string> Output { get; }
        Task<string> Error { get; }
        Task Exited { get; }
        int ExitCode { get; }
        void Kill();
    }

    sealed class SystemGitProcess : IGitProcess
    {
        readonly Process process;
        public SystemGitProcess(ProcessStartInfo info)
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("git did not start");
            Output = process.StandardOutput.ReadToEndAsync();
            Error = process.StandardError.ReadToEndAsync();
            Exited = process.WaitForExitAsync();
        }
        public Task<string> Output { get; }
        public Task<string> Error { get; }
        public Task Exited { get; }
        public int ExitCode => process.ExitCode;
        public void Kill() => process.Kill(entireProcessTree: true);
        public void Dispose() => process.Dispose();
    }

    internal static bool WaitForGit(Task completion, TimeSpan bound, TimeSpan elapsed)
    {
        var unbounded = bound == Timeout.InfiniteTimeSpan;
        var remaining = unbounded ? Timeout.InfiniteTimeSpan : bound - elapsed;
        return (unbounded || remaining > TimeSpan.Zero) && completion.Wait(remaining);
    }

    internal static ProcessStartInfo StartInfo(string folder, IReadOnlyDictionary<string, string>? inherited, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var (added, value) in inherited ?? new Dictionary<string, string>()) { info.Environment[added] = value; }
        // The folder is the agent's own, and so is its environment: nothing GIT_* is inherited (a GIT_DIR, GIT_WORK_TREE or GIT_INDEX_FILE
        // would point git at another repository), the folder is named with -C, and no config-run programs, index lock or prompt.
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) { info.Environment.Remove(name); }
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        // git's messages in English, so "not a git repository" is recognised whatever the user's language.
        info.Environment["LC_ALL"] = "C";
        info.Environment["LANGUAGE"] = "C";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in new[] { "-C", folder, "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL" }) { info.ArgumentList.Add(a); }
        foreach (var a in args) { info.ArgumentList.Add(a); }
        return info;
    }
}
