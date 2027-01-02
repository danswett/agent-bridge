using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8418: a switch that didn't take tells the person's other devices once.
public sealed class UpdateSwitchNoticeTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 11, 17, 22, 0, 0, TimeSpan.Zero);
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-switch-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(T0);
    readonly Notices notices = new();

    public UpdateSwitchNoticeTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    UpdateSwitchNotice Notice() => new(folder, notices, "Desk", time: time);

    UpdateService Updates(UpdateSwitchNotice notice) => new("0.2.0", time: time) { SwitchNotice = notice };

    [Fact]
    public void A_restart_that_did_not_take_is_said_once_when_no_retry_succeeds()
    {
        using var notice = Notice();
        var updates = Updates(notice);
        using var app = new AppChannel();

        updates.Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        Assert.Empty(notices.Sent);
        time.Advance(TimeSpan.FromMinutes(10));
        // The app's own retry fails the same way: the same release, still one notice to come.
        updates.Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        time.Advance(UpdateSwitchNotice.RetryGrace);

        var sent = Assert.Single(notices.Sent);
        Assert.Equal("", sent.Except);
        Assert.Equal("Desk", sent.Title);
        Assert.Equal("Desk could not switch to 0.3.0. The update failed: the update did not take: still 0.2.0.", sent.Body);
        time.Advance(TimeSpan.FromHours(3));
        updates.Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        time.Advance(UpdateSwitchNotice.RetryGrace);
        Assert.Single(notices.Sent);
    }

    [Fact]
    public void A_retry_that_succeeds_says_nothing()
    {
        using var notice = Notice();
        var updates = Updates(notice);
        using var app = new AppChannel();

        updates.Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        time.Advance(TimeSpan.FromMinutes(10));
        updates.Report(app, new UpdateReport(new UpdateState
        {
            Current = "0.3.0", Installer = false,
            Last = new UpdateResult { Outcome = UpdateOutcome.Updated, From = "0.2.0", To = "0.3.0", At = time.GetUtcNow() },
        }, null));
        time.Advance(TimeSpan.FromHours(3));

        Assert.Empty(notices.Sent);
        Assert.False(File.Exists(Path.Combine(folder, UpdateSwitchNotice.FileName)));
    }

    [Fact]
    public void A_release_the_host_failed_on_is_said_at_once_and_never_again_across_restarts()
    {
        using (var notice = Notice())
        {
            var updates = Updates(notice);
            using var app = new AppChannel();
            updates.Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
            Assert.Equal("Desk could not switch to 0.3.0. The update failed: the host exited at start.", Assert.Single(notices.Sent).Body);
        }

        using var again = Notice();
        var restarted = Updates(again);
        using var app2 = new AppChannel();
        restarted.Report(app2, Failed("host-start", "the host exited at start", to: "0.3.0"));
        time.Advance(TimeSpan.FromHours(3));
        Assert.Single(notices.Sent);
    }

    [Fact]
    public void A_held_notice_survives_the_restarts_an_update_causes()
    {
        using (var notice = Notice())
        {
            using var app = new AppChannel();
            Updates(notice).Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        }
        time.Advance(TimeSpan.FromMinutes(30));

        using var again = Notice();
        time.Advance(UpdateSwitchNotice.RetryGrace - TimeSpan.FromMinutes(31));
        Assert.Empty(notices.Sent);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Contains("0.3.0", Assert.Single(notices.Sent).Body);
    }

    [Fact]
    public void A_release_already_told_is_not_told_again_after_another_one_fails()
    {
        using (var notice = Notice())
        {
            var updates = Updates(notice);
            using var app = new AppChannel();
            updates.Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
            updates.Report(app, Failed("host-start", "the host exited at start", to: "0.4.0"));
            updates.Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
        }
        using var again = Notice();
        using var app2 = new AppChannel();
        Updates(again).Report(app2, Failed("host-start", "the host exited at start", to: "0.3.0"));
        time.Advance(TimeSpan.FromHours(3));

        Assert.Equal(["0.3.0", "0.4.0"], notices.Sent.Select(s => s.Body.Split(' ')[5].TrimEnd('.')));
    }

    [Fact]
    public void A_notice_whose_sending_cannot_be_recorded_is_not_sent_until_it_can_be()
    {
        var record = Path.Combine(folder, UpdateSwitchNotice.FileName);
        Directory.CreateDirectory(record);
        using (var notice = Notice())
        {
            using var app = new AppChannel();
            Updates(notice).Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
            time.Advance(TimeSpan.FromHours(3));
            Assert.Empty(notices.Sent);
        }
        Directory.Delete(record);

        for (var start = 0; start < 2; start++)
        {
            using var again = Notice();
            using var app = new AppChannel();
            Updates(again).Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
        }
        Assert.Contains("0.3.0", Assert.Single(notices.Sent).Body);
    }

    [Fact]
    public void A_failure_from_long_ago_that_the_app_reports_again_says_nothing()
    {
        time.Advance(TimeSpan.FromDays(2));
        using var notice = Notice();
        using var app = new AppChannel();

        Updates(notice).Report(app, Failed("host-start", "the host exited at start", to: "0.3.0"));
        time.Advance(TimeSpan.FromHours(3));

        Assert.Empty(notices.Sent);
    }

    // #8806: the host of the release the app already runs failing at start names that release, and a later one is still said.
    [Fact]
    public void A_host_start_failure_on_the_current_release_names_it_and_a_later_release_is_still_said()
    {
        using var notice = Notice();
        var updates = Updates(notice);
        using var app = new AppChannel();

        updates.Report(app, OnCurrent("0.3.0"));
        updates.Report(app, OnCurrent("0.3.0"));
        updates.Report(app, OnCurrent("0.4.0"));

        Assert.Equal(["0.3.0", "0.4.0"], notices.Sent.Select(s => s.Body.Split(' ')[5].TrimEnd('.')));
    }

    // #8806: a held notice already due at start waits for the app's fresh report, and one held for over a day is dropped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_overdue_held_notice_waits_for_the_fresh_report_at_start(bool old)
    {
        using (var notice = Notice())
        {
            using var app = new AppChannel();
            Updates(notice).Report(app, Failed("restarting", "the update did not take: still 0.2.0"));
        }
        time.Advance(old ? TimeSpan.FromDays(2) : UpdateSwitchNotice.RetryGrace + TimeSpan.FromMinutes(5));

        using var again = Notice();
        Assert.Empty(notices.Sent);
        using var app2 = new AppChannel();
        Updates(again).Report(app2, old ? new UpdateReport(new UpdateState { Current = "0.2.0", Installer = false }, null)
            : new UpdateReport(new UpdateState
            {
                Current = "0.3.0", Installer = false,
                Last = new UpdateResult { Outcome = UpdateOutcome.Updated, From = "0.2.0", To = "0.3.0", At = time.GetUtcNow() },
            }, null));
        time.Advance(TimeSpan.FromHours(3));

        Assert.Empty(notices.Sent);
        Assert.False(File.Exists(Path.Combine(folder, UpdateSwitchNotice.FileName)));
    }

    UpdateReport OnCurrent(string release) => new(new UpdateState
    {
        Current = release,
        Installer = false,
        Last = new UpdateResult
        {
            Outcome = UpdateOutcome.Failed, From = "0.2.0", To = release, Reason = "the host exited at start", Step = "host-start", At = time.GetUtcNow(),
        },
    }, null);

    [Theory]
    [InlineData("downloading")]
    [InlineData("installing")]
    [InlineData("host-version")]
    [InlineData(null)]
    public void Failures_that_are_not_a_switch_say_nothing(string? step)
    {
        using var notice = Notice();
        using var app = new AppChannel();

        Updates(notice).Report(app, Failed(step, "the download failed"));
        time.Advance(TimeSpan.FromHours(3));

        Assert.Empty(notices.Sent);
    }

    static UpdateReport Failed(string? step, string reason, string to = "0.2.0") => new(new UpdateState
    {
        Current = "0.2.0",
        Installer = false,
        Available = "0.3.0",
        Last = new UpdateResult
        {
            Outcome = UpdateOutcome.Failed, From = "0.2.0", To = to, Reason = reason, Step = step, At = T0,
        },
    }, null);

    sealed class Notices : IManageNotices
    {
        public readonly List<(string Except, string Title, string Body)> Sent = [];
        public Task Notify(string exceptDevice, string machineName, string body)
        {
            lock (Sent) { Sent.Add((exceptDevice, machineName, body)); }
            return Task.CompletedTask;
        }
    }

    sealed class AppChannel : IProtocolChannel, IDisposable
    {
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "local-app";
        public string PeerName => "app";
        public string PeerKind => "local";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        public void Dispose() => closed.TrySetResult();
    }
}
