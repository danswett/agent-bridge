using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class StartupChoresTests
{
    [Fact]
    public async Task The_host_starts_after_setup_and_after_a_setup_that_failed()
    {
        var steps = new List<string>();
        var logged = new List<string>();
        await StartupChores.RunAsync(() => steps.Add("setup"), () => { steps.Add("start"); return Task.CompletedTask; }, logged.Add);
        Assert.Equal(["setup", "start"], steps);

        await StartupChores.RunAsync(() => throw new System.Runtime.InteropServices.COMException("denied"), () => { steps.Add("start"); return Task.CompletedTask; }, logged.Add);
        Assert.Equal(["setup", "start", "start"], steps);
        Assert.Equal(["start-up setup not finished: denied"], logged);
    }

    [Fact]
    public async Task Setup_does_not_run_on_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        int? ran = null;
        var gate = new ManualResetEventSlim();
        var chores = StartupChores.RunAsync(() => { gate.Wait(TimeSpan.FromSeconds(10)); ran = Environment.CurrentManagedThreadId; }, null, _ => { });
        Assert.False(chores.IsCompleted);
        gate.Set();
        await chores;
        Assert.NotEqual(caller, ran);
    }
}
