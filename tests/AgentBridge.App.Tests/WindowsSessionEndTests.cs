using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

// #7530: a run Windows ends (shutdown, restart, sign-out) is completed when the session's end is decided, so the next start does not
// report it as an unclean exit; a query, or a shutdown another program cancelled, leaves the run going.
public sealed class WindowsSessionEndTests
{
    [Fact]
    public void Only_a_decided_session_end_completes_the_run_and_only_once()
    {
        var completed = 0;
        var log = new List<string>();
        var end = new WindowsSessionEnd(() => completed++, log.Add);

        Assert.False(end.Handle(WindowsSessionEnd.QueryEndSession, 1));
        Assert.False(end.Handle(WindowsSessionEnd.EndSession, 0));
        Assert.False(end.Handle(0x0010, 1));
        Assert.Equal(0, completed);

        Assert.True(end.Handle(WindowsSessionEnd.EndSession, 1));
        Assert.False(end.Handle(WindowsSessionEnd.EndSession, 1));
        Assert.Equal(1, completed);
        Assert.Contains("Windows is ending the session", Assert.Single(log));
    }

    // The run Windows ended is not offered or reported on the next start: completing it is the app's own clean end.
    [Fact]
    public void A_run_completed_for_the_session_end_is_clean_on_the_next_start()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ab-session-end-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = RunMarker.Start(dir, "0.1.100");
            new WindowsSessionEnd(first.Complete, _ => { }).Handle(WindowsSessionEnd.EndSession, 1);
            first.Dispose();

            using var next = RunMarker.Start(dir, "0.1.100");
            Assert.False(next.Previous.Unclean);
        }
        finally { if (Directory.Exists(dir)) { Directory.Delete(dir, true); } }
    }
}
