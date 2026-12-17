using System.Runtime.Versioning;
using AgentBridge.Inbox.Launch;
using Xunit;

// L1b (inbox-contract f-u): a keeper's runtime never outlives the keeper. The keeper enters a kill-on-close job of its own before it starts
// anything, so whatever it starts is in that job, and when the keeper ends, however it ends, the job's last handle closes and everything in
// it ends: no orphaned runtime is left holding the session with no keeper.
[SupportedOSPlatform("windows")]
public sealed class KeeperRuntimeJobTests
{
    static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public async Task What_a_member_starts_later_is_in_the_job_and_closing_the_job_ends_it_all()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // The member starts its own child only after it is in the job, as the keeper starts its runtime.
        using var member = KeeperProcesses.Start(Cmd, ["/d", "/c", "ping -n 3 127.0.0.1 >nul & ping -n 120 127.0.0.1 >nul"],
            new Dictionary<string, string?>(), Environment.SystemDirectory);
        var job = KeeperRuntimeJob.Create();
        try
        {
            Assert.True(job.Assign(member.Process));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (job.ActiveProcesses < 2 && DateTime.UtcNow < deadline) { await Task.Delay(100); }
            Assert.True(job.ActiveProcesses >= 2, "the member's later child should be in the job");
        }
        finally { job.Dispose(); }

        await member.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_process_that_is_not_the_one_named_is_not_assigned()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var job = KeeperRuntimeJob.Create();
        using var member = KeeperProcesses.Start(Cmd, ["/d", "/c", "ping -n 30 127.0.0.1 >nul"], new Dictionary<string, string?>(),
            Environment.SystemDirectory);
        try
        {
            Assert.False(job.Assign(member.Process with { StartedAt = member.Process.StartedAt.AddMinutes(-5) }));
            Assert.Equal(0, job.ActiveProcesses);
        }
        finally { member.Terminate(); }
    }

    [Fact]
    public void The_job_handle_is_not_inheritable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // An inherited handle would keep the job open after the keeper ends, and its runtime with it.
        using var job = KeeperRuntimeJob.Create();
        Assert.False(job.Inheritable);
    }
}
