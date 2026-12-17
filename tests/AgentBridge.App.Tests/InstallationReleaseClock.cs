using System.Threading.Channels;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Only retry/release-loop delays acknowledge a completed scan. Advancing a CancellationTokenSource
// watchdog while Task.Run is still queued fabricates a Restart Manager timeout.
internal sealed class InstallationReleaseClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    readonly Channel<DateTimeOffset> delays = Channel.CreateUnbounded<DateTimeOffset>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (dueTime > TimeSpan.Zero && dueTime < InstallationFiles.ReleaseWait && state is not CancellationTokenSource)
            Assert.True(delays.Writer.TryWrite(GetUtcNow() + dueTime));
        return timer;
    }

    public async Task FinishAsync(Task work, Func<bool>? advance = null)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (!work.IsCompleted && (advance?.Invoke() ?? true))
            {
                var next = delays.Reader.ReadAsync(patience.Token).AsTask();
                if (await Task.WhenAny(work, next) == work) { break; }
                var due = await next;
                var left = due - GetUtcNow();
                if (left > TimeSpan.Zero && (advance?.Invoke() ?? true)) { Advance(left); }
            }
            await work.WaitAsync(patience.Token);
        }
        finally { await patience.CancelAsync(); }
    }
}
