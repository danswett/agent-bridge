using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ProbeInstallationCustodyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dead_hosts_pipe_does_not_orphan_a_refresh_or_release_its_leases(bool stdio)
    {
        var root = Directory.CreateTempSubdirectory("ab-probe-owner-").FullName;
        try
        {
            var lease = Path.Combine(root, "agent.lock");
            var clock = new FakeTimeProvider();
            using var runtime = new MemoryStream();
            using var output = new GonePipe();
            var probe = new Probe();
            string[] mode = stdio ? [] : ["--collect"];
            var run = ProbeCustodian.RunAsync([lease, "1000", .. mode, "fake-agent"], command =>
            {
                Assert.Equal(stdio, command.Stdio);
                return probe;
            }, Stream.Null, output, clock, () => runtime);

            Assert.False(run.IsCompleted);
            Assert.False(probe.Closed.Task.IsCompleted);
            Assert.True(runtime.CanRead);
            Assert.True(Held(lease));
            if (stdio)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await probe.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(Held(lease));
                Assert.True(runtime.CanRead);
            }
            probe.Finish.SetResult(0);
            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(Held(lease));
            Assert.False(runtime.CanRead);
            Assert.True(probe.Disposed);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static bool Held(string path)
    {
        using var taken = new FileKeepAwakeLock(path).TryTake();
        return taken is null;
    }

    sealed class GonePipe : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("the host pipe is gone"));
    }

    sealed class Probe : IProbeProcess
    {
        public readonly TaskCompletionSource<int> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed;
        public int Id => 1;
        public Task<int> Exited => Finish.Task;
        public Task<string> Output => Task.FromResult("last answer");
        public Stream? Input { get; } = new MemoryStream();
        public Stream? Reader { get; } = new MemoryStream();
        public void CloseInput() => Closed.TrySetResult();
        public void Dispose()
        {
            Disposed = true;
            Input?.Dispose();
            Reader?.Dispose();
        }
    }
}
