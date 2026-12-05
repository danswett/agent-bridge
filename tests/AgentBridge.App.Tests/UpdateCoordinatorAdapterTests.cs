using System.ComponentModel;
using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UpdateCoordinatorAdapterTests : IAsyncLifetime
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    readonly string home = Directory.CreateTempSubdirectory("ab-adapter-").FullName;
    readonly Clock time = new();
    Child original = new(41, 123);
    readonly Child updater = new(71, 456);
    UpdateCoordinatorRequest request;
    UpdateCoordinatorAdapter? adapter;
    Task<UpdateApplyResult>? run;
    UpdateApplyResult? result;
    int applies, respawns, pins;
    bool pinReleased;
    Action? respawning;
    string Lock => Path.Combine(request.Packages, ".velopack_lock");
    public UpdateCoordinatorAdapterTests()
    {
        var root = Path.Combine(home, "install");
        var packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(Path.Combine(root, "current"));
        var package = Path.Combine(packages, "target.nupkg");
        File.WriteAllText(package, "verified target");
        request = new(root, packages, package, HostwBundleTests.Digest(File.ReadAllBytes(package)),
            "AgentBridgeApp", "0.2.0", ["--profile", "two words"], 41, 123);
        Manifest(version: "0.1.0");
        updater.BeforeExit = () => Manifest();
    }
    Task<UpdateApplyResult> Begin(Func<int, IUpdateCoordinatorProcess?>? open = null,
        CancellationToken cancel = default, bool rejectUpdater = false)
    {
        adapter = new(request, open ?? (_ => null), info =>
        {
            if (info.FileName == Path.Combine(request.Root, "Update.exe")) { applies++; return updater; }
            Assert.Throws<IOException>(() => File.Open(Lock, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            respawns++;
            respawning?.Invoke();
            return new Child(91, 1, complete: true);
        }, time, _ =>
        {
            pins++;
            if (rejectUpdater) throw new InvalidDataException("private diagnostic");
            return new Lease(() => pinReleased = true);
        });
        return run = adapter.RunAsync(cancel);
    }
    void Manifest(string id = "AgentBridgeApp", string exe = "AgentBridge.exe", string version = " V0.2.0+build ") =>
        File.WriteAllText(Path.Combine(request.Root, "current", "sq.version"),
            $"<package xmlns=\"urn:nuget\"><metadata><id>{id}</id><mainExe>{exe}</mainExe><version>{version}</version></metadata></package>");
    async Task<UpdateApplyResult> Result() => result = await run!.WaitAsync(Bound);
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_pinned_original_identity_and_fresh_manifest_gate_respawn(bool identityMatches)
    {
        if (!identityMatches) original = new Child(41, 999);
        _ = Begin(_ => original);
        if (identityMatches)
        {
            await original.Waiting.Task.WaitAsync(Bound);
            Assert.Equal(0, applies);
            original.Complete(0);
        }
        await updater.Waiting.Task.WaitAsync(Bound);
        Assert.Equal(identityMatches, original.Waiting.Task.IsCompleted);
        Assert.True(original.Disposed);
        Assert.False(updater.WaitToken.CanBeCanceled);
        updater.Complete(0);
        var completed = await Result();
        Assert.Equal(UpdateApplyEnd.Completed, completed.End);
        Assert.Equal("V0.2.0+build", completed.ActiveVersion);
        Assert.Equal(1, applies);
        Assert.Equal(1, respawns);
        Assert.True(pinReleased);
    }

    [Fact]
    public async Task A_nonzero_native_parent_exit_stays_unknown_and_never_authorizes_respawn()
    {
        _ = Begin();
        await updater.Waiting.Task.WaitAsync(Bound);
        updater.Complete(9);
        await time.Polling.Task.WaitAsync(Bound);
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(UpdateApplyEnd.Unknown, (await Result()).End);
        Assert.Equal("timeout", result!.Code);
        Assert.Equal(9, result.ApplyExitCode);
        Assert.Equal(1, applies);
        Assert.Equal(0, respawns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_retains_in_flight_handles_and_blocks_reentry_until_ownership_drains(bool waitingForOriginal)
    {
        original.IgnoreCancellation = true;
        using var cancel = new CancellationTokenSource();
        _ = Begin(waitingForOriginal ? _ => original : null, cancel.Token);
        var pending = waitingForOriginal ? original : updater;
        await pending.Waiting.Task.WaitAsync(Bound);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run!);
        if (waitingForOriginal) await Assert.ThrowsAsync<TimeoutException>(() => adapter!.Ownership.WaitAsync(Bound));
        Assert.False(adapter!.Ownership.IsCompleted);
        Assert.False(pending.Disposed);
        Assert.Throws<InvalidOperationException>(() => { _ = adapter!.RunAsync(); });
        if (!waitingForOriginal)
        {
            Assert.False(pinReleased);
            Assert.Throws<IOException>(() => File.OpenWrite(request.Package).Dispose());
        }
        pending.Complete(0);
        await Drain();
        Assert.True(pending.Disposed);
        Assert.Equal(0, respawns);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter!.RunAsync(cancel.Token));
    }

    [Fact]
    public async Task A_late_respawn_start_remains_owned_after_the_observation_deadline()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        respawning = () => { entered.SetResult(); Assert.True(release.Wait(Bound)); };
        _ = Begin();
        await updater.Waiting.Task.WaitAsync(Bound);
        updater.Complete(0);
        await entered.Task.WaitAsync(Bound);
        try
        {
            time.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(UpdateApplyEnd.Unknown, (await Result()).End);
            Assert.False(adapter!.Ownership.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => { _ = adapter!.RunAsync(); });
        }
        finally { release.Set(); await Drain(); }
    }

    [Theory]
    [InlineData("id")]
    [InlineData("exe")]
    [InlineData("version")]
    [InlineData("dtd")]
    public async Task A_fresh_invalid_or_mismatched_manifest_never_authorizes_respawn(string damage)
    {
        updater.BeforeExit = () =>
        {
            if (damage == "dtd") File.WriteAllText(Path.Combine(request.Root, "current", "sq.version"), "<!DOCTYPE package><package/>");
            else Manifest(id: damage == "id" ? "other" : "AgentBridgeApp",
                exe: damage == "exe" ? "wrong.exe" : "AgentBridge.exe", version: damage == "version" ? "0.1.0" : "0.2.0");
        };
        _ = Begin();
        await updater.Waiting.Task.WaitAsync(Bound);
        updater.Complete(0);
        Assert.Equal(UpdateApplyEnd.Unknown, (await Result()).End);
        Assert.Equal(0, respawns);
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("updater")]
    [InlineData("lookup")]
    [InlineData("identity")]
    public async Task Authority_errors_fail_before_native_start_without_private_messages(string damage)
    {
        if (damage == "checksum") File.AppendAllText(request.Package, "changed");
        if (damage == "identity") request = request with { OriginalStartedUtcTicks = 0 };
        _ = Begin(damage == "lookup" ? _ => throw new Win32Exception(5, "private diagnostic") : null,
            rejectUpdater: damage == "updater");
        var failed = await Result();
        Assert.Equal(UpdateApplyEnd.Unknown, failed.End);
        Assert.Equal(damage switch { "updater" => "apply-start", "checksum" => "package-custody", _ => "app-exit" }, failed.Step);
        Assert.Equal(0, applies);
        Assert.Equal(damage == "updater" ? 1 : 0, pins);
        if (damage == "lookup") Assert.Equal(5, failed.ErrorCode);
        if (damage == "identity") Assert.Equal(nameof(ArgumentOutOfRangeException), failed.ErrorType);
        Assert.DoesNotContain("private diagnostic", failed.ToString());
    }

    public Task InitializeAsync() => Task.CompletedTask;
    static Task Settled(Task task) => task.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(Bound);
    async Task Drain()
    {
        var owned = adapter?.Ownership ?? Task.CompletedTask;
        await Settled(owned);
        if (owned.Exception is { } errors)
            Assert.All(errors.InnerExceptions, error => Assert.Equal(result?.ErrorType, error.GetType().Name));
    }
    public async Task DisposeAsync()
    {
        original.Complete(0);
        updater.Complete(0);
        if (run is not null) await Settled(run);
        if (run?.IsCompletedSuccessfully == true) result = run.Result;
        else if (run?.IsFaulted == true) run.GetAwaiter().GetResult();
        await Drain();
        Directory.Delete(home, recursive: true);
    }
    sealed class Clock : FakeTimeProvider
    {
        public TaskCompletionSource Polling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMilliseconds(250)) Polling.TrySetResult();
            return timer;
        }
    }
    sealed class Lease(Action release) : IDisposable { public void Dispose() => release(); }
    sealed class Child(int id, long started, bool complete = false) : IUpdateCoordinatorProcess
    {
        readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int exit;
        public int Id => id;
        public long StartedUtcTicks => started;
        public int ExitCode => complete || exited.Task.IsCompleted ? exit : throw new InvalidOperationException("not exited");
        public bool Disposed { get; private set; }
        public bool IgnoreCancellation { get; set; }
        public CancellationToken WaitToken { get; private set; }
        public Action? BeforeExit { get; set; }
        public Task WaitForExitAsync(CancellationToken cancel)
        {
            WaitToken = cancel;
            Waiting.TrySetResult();
            return IgnoreCancellation ? exited.Task : exited.Task.WaitAsync(cancel);
        }
        public void Complete(int code) { if (exited.Task.IsCompleted) return; exit = code; BeforeExit?.Invoke(); exited.TrySetResult(); }
        public void Dispose() => Disposed = true;
    }
}
