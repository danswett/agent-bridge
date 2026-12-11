using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class TpmStartupTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Not_ready_exposes_only_the_protocol_error_then_closes_the_listener_on_recovery_or_cancel(bool cancel, bool pathWarning)
    {
        const string problem = "TPM not ready (0x80090030)";
        var path = pathWarning ? "PATH overflow: process length 33000" : null;
        var detail = path is null ? problem : problem + "; " + path;
        var root = Path.Combine(Path.GetTempPath(), $"tpm-startup-{Guid.NewGuid():N}");
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<Identity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new Listener();
        var logs = new List<string>();
        Func<Task<object?>>? request = null;
        var listens = 0;
        var loading = TpmStartup.WaitAsync((report, ct) =>
        {
            report(problem);
            report(problem);
            return ready.Task.WaitAsync(ct);
        }, handler => { listens++; request = handler; return lease; }, logs.Add, stop.Token, path);
        try
        {
            Assert.False(loading.IsCompleted);
            Assert.False(lease.Disposed);
            Assert.Equal(1, listens);
            Assert.Equal(new[] { detail, detail }, logs);
            Assert.Equal(detail, (await Assert.ThrowsAsync<InvalidOperationException>(() => request!())).Message);
            if (cancel)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
            }
            else
            {
                var identity = Identity.Load("p", KeyStorage.File, root);
                ready.SetResult(identity);
                Assert.Same(identity, await loading);
                identity.Key.Dispose();
            }
            Assert.True(lease.Disposed);
        }
        finally
        {
            stop.Cancel();
            if (Directory.Exists(root)) { Directory.Delete(root, true); }
        }
    }

    [Fact]
    public async Task An_unavailable_local_endpoint_is_logged_without_aborting_the_TPM_wait()
    {
        var logs = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TpmStartup.WaitAsync((report, _) =>
        {
            report("TPM not ready (0x80090030)");
            return Task.FromCanceled<Identity>(new CancellationToken(true));
        }, _ => throw new IOException("endpoint unavailable"), logs.Add, CancellationToken.None));
        Assert.Contains(logs, line => line.Contains("local API unavailable", StringComparison.Ordinal));
    }

    sealed class Listener : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
