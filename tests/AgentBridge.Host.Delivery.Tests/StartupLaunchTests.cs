using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed class StartupLaunchTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("startup-launch-").FullName;
    readonly Guid request = Guid.NewGuid();
    readonly Started identity = new(1234, DateTimeOffset.UtcNow) { Tree = "Local\\AgentBridge.Startup." + Guid.NewGuid().ToString("N") };
    readonly Tree tree = new();
    StartupLaunches Store() => new(folder, _ => tree);

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Kernel_identity_requires_the_exact_creation_tick_pid_and_job_membership()
    {
        Assert.True(WindowsStartupTree.SameProcess(identity, 1234, identity.StartedAt, true));
        Assert.False(WindowsStartupTree.SameProcess(identity, 1234, identity.StartedAt.AddTicks(1), true));
        Assert.False(WindowsStartupTree.SameProcess(identity, 1235, identity.StartedAt, true));
        Assert.False(WindowsStartupTree.SameProcess(identity, 1234, identity.StartedAt, false));
    }

    [Fact]
    public void Damaged_durable_identity_is_kept_as_found_and_never_used_for_effects()
    {
        using var store = Store();
        store.Capture(request, identity);
        var path = Path.Combine(folder, request.ToString("N") + ".json");
        File.WriteAllText(path, "{broken");
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
        Assert.Equal("{broken", File.ReadAllText(path));
        Assert.Equal(0, tree.Stops);
    }

    [Fact]
    public void Discovery_is_not_needed_to_capture_reopen_and_abort_only_the_owned_tree()
    {
        using (var store = Store()) { store.Capture(request, identity); }
        using var reopened = Store();
        Assert.Equal(identity, reopened.Identity(request));
        Assert.Equal(StartupExit.Aborted, reopened.Abort(request, () => new(false, false)));
        Assert.Equal(1, tree.Stops);
        using var again = Store();
        Assert.Equal(StartupExit.Aborted, again.Observe(request));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(null, false)]
    [InlineData(false, null)]
    public void Questions_prior_turns_and_unknown_safety_keep_the_tree(bool? question, bool? turn)
    {
        using var store = Store();
        store.Capture(request, identity);
        Assert.Equal(StartupExit.Kept, store.Abort(request, () => new(question, turn)));
        Assert.Equal(0, tree.Stops);
    }

    [Fact]
    public void A_reused_pid_or_unknown_descendants_never_authorize_an_abort_or_exit_proof()
    {
        using var store = Store();
        store.Capture(request, identity);
        tree.MatchesIdentity = false;
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
        tree.MatchesIdentity = true;
        tree.Active = null;
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
        Assert.Equal(0, tree.Stops);
        tree.Active = 2;
        tree.ExitOnStop = false;
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
    }

    [Fact]
    public void Missing_capture_is_not_no_process_and_natural_whole_tree_exit_is_distinct()
    {
        using var store = Store();
        Assert.Equal(StartupExit.AbortUnverified, store.Observe(request));
        store.NoProcess(request);
        Assert.Equal(StartupExit.NoProcess, store.Observe(request));
        var other = Guid.NewGuid();
        store.Capture(other, identity);
        tree.Active = 0;
        Assert.Equal(StartupExit.Exited, store.Observe(other));
        Assert.Equal(0, tree.Stops);
        Assert.Throws<IOException>(() => store.Capture(request, identity));
    }

    [Fact]
    public void Capture_failure_and_a_new_question_at_the_last_recheck_preserve_uncertainty()
    {
        using var store = Store();
        tree.MatchesIdentity = false;
        Assert.Throws<IOException>(() => store.Capture(request, identity));
        Assert.Equal(StartupExit.AbortUnverified, store.Observe(request));
        tree.MatchesIdentity = true;
        store.Capture(request, identity);
        var reads = 0;
        Assert.Equal(StartupExit.Kept, store.Abort(request, () =>
        {
            if (++reads != 2) { return new(false, false); }
            Assert.Contains("\"stopRequested\":true", File.ReadAllText(Path.Combine(folder, request.ToString("N") + ".json")));
            return new(true, false);
        }));
        Assert.Equal(0, tree.Stops);
        tree.Active = 0;
        Assert.Equal(StartupExit.Exited, store.Observe(request));
    }

    [Fact]
    public void A_failed_intent_rollback_never_stops_the_tree()
    {
        using var store = Store();
        store.Capture(request, identity);
        var reads = 0;
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () =>
        {
            if (++reads != 2) { return new(false, false); }
            var path = Path.Combine(folder, request.ToString("N") + ".json");
            File.Delete(path);
            Directory.CreateDirectory(path);
            return new(true, false);
        }));
        Assert.Equal(0, tree.Stops);
    }

    [WindowsFact]
    public void Intact_stop_intent_after_failed_rollback_is_not_confirmed_termination()
    {
        using var store = Store();
        store.Capture(request, identity);
        FileStream? blocked = null;
        var reads = 0;
        try
        {
            Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () =>
            {
                if (++reads != 2) { return new(false, false); }
                blocked = File.Open(Path.Combine(folder, request.ToString("N") + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                return new(true, false);
            }));
        }
        finally { blocked?.Dispose(); }
        Assert.Equal(0, tree.Stops);
        tree.Active = 0;
        Assert.NotEqual(StartupExit.Aborted, store.Observe(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_confirmed_termination_can_classify_a_later_whole_tree_exit_as_aborted(bool confirmed)
    {
        using var store = Store();
        store.Capture(request, identity);
        tree.ExitOnStop = false;
        tree.StopSucceeded = confirmed;
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
        tree.Active = 0;
        Assert.Equal(confirmed, store.Observe(request) == StartupExit.Aborted);
    }

    public void Dispose() => Directory.Delete(folder, true);

    sealed class Tree : IStartupProcessTree
    {
        public bool MatchesIdentity = true, ExitOnStop = true, StopSucceeded = true;
        public uint? Active = 2;
        public int Stops;
        public bool Matches(Started started) => MatchesIdentity;
        public uint? ActiveProcesses() => Active;
        public bool Terminate() { Stops++; if (ExitOnStop) { Active = 0; } return StopSucceeded; }
        public void Dispose() { }
    }
}
