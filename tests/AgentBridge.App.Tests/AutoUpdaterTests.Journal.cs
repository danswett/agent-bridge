using AgentBridge.App.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #737 S5: each update step is journalled by its closed code, how it ended, how long it took and the release it is for,
// with a failure's exception type only: never the feed, a path or the exception's message.
public sealed partial class AutoUpdaterTests
{
    IReadOnlyList<(int? Step, JournalOutcome Outcome, string? Version, string? Exception)> Steps() =>
        !auto.JournalWrites.Wait(FakeHost.Patience) ? throw new TimeoutException("the journal writes") : journal!.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries
            .Where(e => e.Kind == JournalKind.UpdateStep).Reverse()
            .Select(e => (e.Code, e.Outcome, e.Version, e.Exception?.Type)).ToList();

    [Fact]
    [Trait("Category", "Network")]
    public async Task Update_steps_are_journalled_by_code_and_outcome_and_a_failure_by_its_type_only()
    {
        journal = new DiagnosticsJournal(time);
        // An HttpClient timeout: a failure, not a cancellation.
        updater.CheckFails = new TaskCanceledException("https://private.example/feed C:\\Users\\dana", new TimeoutException());
        await StartAsync();
        await auto.TickAsync();
        updater.CheckFails = null;
        updater.DownloadFails = new IOException("C:\\Users\\dana\\packages");
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();

        Assert.Equal([(1, JournalOutcome.Failed, null, "System.Threading.Tasks.TaskCanceledException"), (1, JournalOutcome.Ok, "0.2.0", null),
            (2, JournalOutcome.Failed, "0.2.0", "System.IO.IOException")], Steps());
        var text = System.Text.Json.JsonSerializer.Serialize(journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries);
        Assert.DoesNotContain("dana", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
    }

    // #6731: only the feed's rate limit refused a check; discovery that could not reach or read GitHub failed it, though both hold checks.
    [Theory]
    [InlineData(true, JournalOutcome.Refused)]
    [InlineData(false, JournalOutcome.Failed)]
    [Trait("Category", "Network")]
    public async Task A_held_check_is_journalled_refused_only_for_the_feeds_rate_limit(bool limited, JournalOutcome outcome)
    {
        journal = new DiagnosticsJournal(time);
        updater.CheckFails = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException("held", time.GetUtcNow() + TimeSpan.FromMinutes(5), limited);
        await StartAsync();
        await auto.TickAsync();

        Assert.Equal([(1, outcome, null, "AgentBridge.Host.Core.Updates.ReleaseDiscoveryException")], Steps());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_download_and_install_are_journalled_and_a_refused_install_as_refused()
    {
        journal = new DiagnosticsJournal(time);
        await StartAsync();
        await auto.TickAsync();
        // The package ready changed while the host stopped: refused, and what is ready now is installed next.
        processes.OnStart = () => host.Start();
        host.StopsWhenAsked(_ => updater.Ready = "0.1.5");
        Assert.NotNull(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));
        Assert.Null(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));

        Assert.Equal("0.1.5", updater.AppliedVersion);
        Assert.Equal([(1, JournalOutcome.Ok, "0.2.0", null), (2, JournalOutcome.Ok, "0.2.0", null),
            (3, JournalOutcome.Refused, "0.2.0", null), (3, JournalOutcome.Ok, "0.1.5", null)], Steps());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_devices_install_refused_is_journalled_as_refused()
    {
        journal = new DiagnosticsJournal(time);
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        var scans = 0;
        // The machine became read-only while the install waited for its files.
        preflight = () =>
        {
            if (++scans == 1) { return "a fixture holding runtime.dll"; }
            host.Status = host.Status with { ReadOnly = "became read-only during the file wait" };
            return null;
        };
        var press = auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow());
        await time.FinishAsync(press, () => !updater.Applied);

        Assert.False(updater.Applied);
        Assert.Contains(((int?)3, JournalOutcome.Refused, (string?)"0.2.0", (string?)null), Steps());
    }

    // Ok is the handoff to the installer (a real one ends the app); one that then fails is journalled as failed too.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_failed_handoff_is_journalled_as_a_failed_install_by_its_type_only()
    {
        journal = new DiagnosticsJournal(time);
        processes.OnStart = () => host.Start();
        updater.ApplyFails = new IOException("C:\\Users\\dana\\installer");
        await StartAsync();
        await auto.TickAsync();
        Assert.NotNull(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));

        Assert.Equal([(1, JournalOutcome.Ok, "0.2.0", null), (2, JournalOutcome.Ok, "0.2.0", null),
            (3, JournalOutcome.Ok, "0.2.0", null), (3, JournalOutcome.Failed, "0.2.0", "System.IO.IOException")], Steps());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_interrupted_after_its_handoff_is_journalled_cancelled_after_its_ok()
    {
        journal = new DiagnosticsJournal(time);
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = true;
        updater.ApplyFails = new OperationCanceledException("interrupted inside the updater");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(new UpdateDepartResult(UpdateDepartOutcome.Cleared));

        await NowAsync(accept: OneTurn);

        Assert.Equal([(3, JournalOutcome.Ok, "0.2.0", null), (3, JournalOutcome.Cancelled, "0.2.0", null)], Steps().Where(s => s.Step == 3));
    }

    sealed class StalledJournal : IDiagnosticsJournal
    {
        public readonly ManualResetEventSlim Gate = new();
        public int Records;
        public bool Record(JournalEntry draft) { Gate.Wait(); Interlocked.Increment(ref Records); return true; }
        public JournalSnapshot Read(int maxEntries, int maxBytes) => throw new NotSupportedException();
    }

    // A journal stuck on its file holds up neither the update nor the UI: the handoff waits for it only so long.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stalled_journal_holds_up_no_update_step_and_the_handoff_only_briefly()
    {
        var stalled = new StalledJournal();
        stalledJournal = stalled;
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal((1, 1, 0), (updater.Checks, updater.Downloads, stalled.Records));

        Assert.Null(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(AutoUpdater.JournalFlushAtMost * 5));
        Assert.True(updater.Applied);
        stalled.Gate.Set();
        await auto.JournalWrites.WaitAsync(FakeHost.Patience);
        Assert.Equal(3, stalled.Records);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_restart_onto_the_apps_files_is_journalled_with_the_apps_release()
    {
        journal = new DiagnosticsJournal(time);
        await StartOldHostAsync();
        await QuietTicksAsync();

        Assert.Single(host.Sent(HostOps.Restart));
        // The check found nothing newer: no release named.
        Assert.Equal([(1, JournalOutcome.Ok, null, null), (4, JournalOutcome.Ok, AppRelease, null)], Steps());
    }
}