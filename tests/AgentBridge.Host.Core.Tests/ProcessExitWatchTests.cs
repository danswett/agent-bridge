using System.Diagnostics;
using AgentBridge.Host.Core.Processes;
using Xunit;

public class ProcessExitWatchTests
{
    [Fact]
    public async Task Hears_a_watched_process_exit_and_refuses_one_it_cannot_tell_apart()
    {
        if (ProcessExitWatch.Default is not { } watch)
        {
            Assert.False(OperatingSystem.IsWindows());
            return;
        }
        using var self = Process.GetCurrentProcess();
        var started = new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
        Assert.Null(watch(self.Id, null, () => { }));
        Assert.Null(watch(self.Id, started.AddMinutes(-5), () => { }));

        using var child = Process.Start(new ProcessStartInfo("cmd.exe") { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true })!;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handle = watch(child.Id, new DateTimeOffset(child.StartTime.ToUniversalTime(), TimeSpan.Zero), () => exited.TrySetResult());
        Assert.NotNull(handle);
        Assert.False(exited.Task.IsCompleted);
        child.StandardInput.Close();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
