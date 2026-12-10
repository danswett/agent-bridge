using System.ComponentModel;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed class LaunchStartupTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-startup-").FullName;
    readonly Guid request = Guid.NewGuid();
    static readonly Started identity = new(101, DateTimeOffset.FromFileTime(123456789012345678)) { Tree = "AgentBridge.Startup.0123456789abcdef0123456789abcdef" };
    string PathName => Path.Combine(folder, "startup.json");
    LaunchStartup Store(Func<Started, IStartupTree?>? open = null) => new(PathName, open ?? (_ => new Tree()), _ => { });
    static (bool?, bool?) Quiet() => (false, false);
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public async Task Starter_capture_is_durable_before_release_without_discovery_or_registration()
    {
        var store = Store();
        var pending = new TaskCompletionSource<Started>();
        var starter = new Starter(() => Assert.Equal(identity, Store().Read(request)?.Identity), completion: pending.Task);
        var starting = store.StartAsync(request, starter, new("fake", [], folder), _ => Assert.Fail("discovery never registered"));
        Assert.False(starting.IsCompleted);
        Assert.Equal(identity, Store().Read(request)?.Identity);
        Assert.Throws<InvalidOperationException>(() => store.Begin(request));
        Assert.Equal(StartupProof.Aborted, await store.CheckAsync(request, true, Quiet));
        pending.SetException(new IOException("bootstrap aborted before registration"));
        await Assert.ThrowsAsync<IOException>(() => starting);
    }

    [Fact]
    public async Task Abort_terminates_only_the_owned_tree_and_verifies_descendants_not_just_the_root()
    {
        var tree = new Tree { Remaining = 2 };
        var store = Store(got => { Assert.Equal(identity, got); return tree; });
        store.Begin(request)(identity);
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, false, Quiet));
        Assert.Equal(0, tree.Terminations);
        Assert.Throws<InvalidOperationException>(() => store.ReleaseVerified(request));
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
        Assert.Equal(1, tree.Terminations);
        Assert.Equal(StartupProof.Unverified, Store().Read(request)?.Proof);
        tree.Remaining = 0;
        Assert.Equal(StartupProof.Aborted, await store.CheckAsync(request, true, Quiet));
        Assert.Equal(StartupProof.Aborted, Store().Read(request)?.Proof);
        Assert.Equal(StartupProof.Aborted, await Store(_ => throw new Win32Exception(2)).CheckAsync(request, false, Quiet));
        store.ReleaseVerified(request);
        Assert.Null(Store().Read(request));
    }

    [Fact]
    public async Task Positive_no_process_natural_exit_and_abort_have_distinct_proofs()
    {
        var store = Store();
        store.Begin(request)(null);
        Assert.Equal(StartupProof.NoProcess, await store.CheckAsync(request, true, Quiet));
        Assert.Equal(StartupProof.NoProcess, Store().Read(request)?.Proof);
        var other = Guid.NewGuid();
        var exited = Store(_ => new Tree { Active = 0 });
        exited.Begin(other)(identity);
        Assert.Equal(StartupProof.NaturalExit, await exited.CheckAsync(other, false, Quiet));
        Assert.Equal(StartupProof.NaturalExit, Store().Read(other)?.Proof);
        Assert.Equal(StartupProof.NaturalExit, await Store(_ => throw new Win32Exception(2)).CheckAsync(other, false, Quiet));
    }

    [Theory]
    [InlineData(true, false), InlineData(false, true), InlineData(null, false), InlineData(false, null)]
    public async Task Questions_prior_turns_and_unknown_activity_refuse_without_touching_the_tree(bool? question, bool? turn)
    {
        var tree = new Tree();
        var store = Store(_ => tree);
        store.Begin(request)(identity);
        Assert.Equal(StartupProof.Refused, await store.CheckAsync(request, true, () => (question, turn)));
        Assert.Equal(0, tree.Terminations);
        Assert.Equal(StartupProof.Unverified, Store().Read(request)?.Proof);
    }

    [Fact]
    public async Task A_new_question_at_dispatch_refuses_after_the_durable_abort_intent()
    {
        var tree = new Tree();
        var store = Store(_ => tree);
        store.Begin(request)(identity);
        var reads = 0;
        Assert.Equal(StartupProof.Refused, await store.CheckAsync(request, true, () => (++reads == 2, false)));
        Assert.Equal(0, tree.Terminations);
        Assert.False(Store().Read(request)!.AbortAsked);
    }

    [Fact]
    public async Task A_starter_return_without_capture_is_not_no_process_proof()
    {
        var store = Store();
        await Assert.ThrowsAsync<IOException>(() => store.StartAsync(request, new Starter(() => { }, capture: false),
            new("fake", [], folder), _ => { }));
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
    }

    [Theory]
    [InlineData(true, false, false, true), InlineData(false, true, true, true)]
    [InlineData(false, true, false, false), InlineData(false, false, true, false), InlineData(false, false, false, false)]
    public async Task An_absent_root_allows_owned_descendant_abort_but_reuse_or_unavailable_identity_does_not(bool absent, bool member, bool same, bool allowed)
    {
        var tree = new Tree();
        var store = Store(_ => { LaunchStartup.VerifyRoot(identity, absent, same ? identity.StartedAt : null, member); return tree; });
        store.Begin(request)(identity);
        Assert.Equal(allowed ? StartupProof.Aborted : StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
        Assert.Equal(allowed ? 1 : 0, tree.Terminations);
    }

    [Fact]
    public async Task Missing_identity_reused_PID_and_unavailable_tree_never_prove_exit()
    {
        var store = Store(_ => throw new Win32Exception(5));
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
        var capture = store.Begin(request);
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
        capture(identity);
        Assert.Equal(StartupProof.Unverified, await store.CheckAsync(request, true, Quiet));
        // A control that cannot bind the exact PID/start time returns no tree, never "gone".
        Assert.Equal(StartupProof.Unverified, await Store(_ => null).CheckAsync(request, true, Quiet));
        var reused = new Tree { Identity = identity with { StartedAt = identity.StartedAt.AddTicks(1) } };
        Assert.Equal(StartupProof.Unverified, await Store(_ => reused).CheckAsync(request, true, Quiet));
        Assert.Equal(0, reused.Terminations);
    }

    [Fact]
    public void Capture_write_failure_does_not_publish_identity_or_allow_the_starter_to_resume()
    {
        var store = Store();
        var capture = store.Begin(request);
        File.Delete(PathName);
        Directory.CreateDirectory(PathName);
        var resumed = false;
        var failure = Record.Exception(() => ConsoleStartup.ResumeOwned(capture, () => identity, () => resumed = true));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.False(resumed);
        Assert.Null(store.Read(request)?.Identity);
    }

    [Fact]
    public void Damaged_store_is_preserved_and_refuses_new_starts()
    {
        File.WriteAllText(PathName, "{\"Version\":999,\"Rows\":{}}");
        var store = Store();
        Assert.Throws<InvalidOperationException>(() => store.Begin(request));
        Assert.Equal("{\"Version\":999,\"Rows\":{}}", File.ReadAllText(PathName));
    }

    sealed class Starter(Action released, bool capture = true, Task<Started>? completion = null) : IAgentStarter
    {
        public string? Unavailable() => null;
        public string? CommandLine(StartSpec spec, out string? problem) { problem = null; return "fake"; }
        public Started Start(StartSpec spec) => throw new NotSupportedException();
        public bool Running(Started started) => true;
        public Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
        {
            if (capture) { ConsoleStartup.ResumeOwned(spec.CaptureStartup!, () => identity, released); }
            return completion ?? Task.FromResult(identity);
        }
    }

    sealed class Tree : IStartupTree
    {
        public Started Identity { get; init; } = identity;
        public uint Active = 1, Remaining;
        public int Terminations;
        public uint ActiveProcesses() => Active;
        public void Terminate() { Terminations++; Active = Remaining; }
        public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(Active == 0);
        public void Dispose() { }
    }
}
