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

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_vanished_kill_on_close_job_proves_exit_only_once_its_root_is_gone()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var missing = "Local\\AgentBridge.Startup." + Guid.NewGuid().ToString("N");
        Assert.Null(WindowsStartupTree.Open(new(self.Id, self.StartTime) { Tree = missing }));
        Assert.Null(WindowsStartupTree.Open(new(self.Id, self.StartTime.AddTicks(1)) { Tree = missing, Session = self.SessionId + 1 }));
        using var gone = WindowsStartupTree.Open(new(self.Id, self.StartTime.AddTicks(1)) { Tree = missing, Session = self.SessionId });
        Assert.Equal(0u, gone?.ActiveProcesses());
    }

    [Fact]
    public void Damaged_durable_identity_is_kept_as_found_and_never_used_for_effects()
    {
        var store = Store();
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
        Store().Capture(request, identity);
        Assert.Equal(1, tree.Disposals);
        var reopened = Store();
        Assert.Equal(identity, reopened.Identity(request));
        Assert.Equal(StartupExit.Aborted, reopened.Abort(request, () => new(false, false)));
        Assert.Equal((1, 2), (tree.Stops, tree.Disposals));
        var again = Store();
        Assert.Equal(StartupExit.Aborted, again.Observe(request));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(null, false)]
    [InlineData(false, null)]
    public void Questions_prior_turns_and_unknown_safety_keep_the_tree(bool? question, bool? turn)
    {
        var store = Store();
        store.Capture(request, identity);
        Assert.Equal(StartupExit.Kept, store.Abort(request, () => new(question, turn)));
        Assert.Equal(0, tree.Stops);
    }

    [Fact]
    public void A_reused_pid_or_unknown_descendants_never_authorize_an_abort_or_exit_proof()
    {
        var store = Store();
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
        var store = Store();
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
        var store = Store();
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
        tree.Fail = true; // A failed stop leaves the persisted intent but is never reported as an abort.
        Assert.Equal(StartupExit.AbortUnverified, store.Abort(request, () => new(false, false)));
        tree.Active = 0;
        Assert.Equal(StartupExit.Exited, store.Observe(request));
    }

    [Fact]
    public void A_failed_intent_rollback_never_stops_the_tree()
    {
        var store = Store();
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

    public void Dispose() => Directory.Delete(folder, true);

    internal sealed class Tree : IStartupProcessTree
    {
        public bool MatchesIdentity = true, ExitOnStop = true, Fail;
        public uint? Active = 2;
        public int Stops, Disposals;
        public bool Matches(Started started) => MatchesIdentity;
        public uint? ActiveProcesses() => Active;
        public bool Terminate() { if (Fail) { throw new System.ComponentModel.Win32Exception(5); } Stops++; if (ExitOnStop) { Active = 0; } return true; }
        public void Dispose() => Disposals++;
    }
}
