using AgentBridge.Protocol;
using Xunit;

// #8408: one status line for an UpdateState, the same in the app, on the phone, in the fleet list and in the log.
public sealed class UpdateStatusTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 19, 18, 0, 0, TimeSpan.Zero);
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;

    static UpdateStatusLine? Of(UpdateState s) => UpdateStatus.From(s, Now, Zone);

    [Fact]
    public void Up_to_date_names_the_running_release() =>
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Current, "Up to date (0.1.5)."), Of(new() { Current = "0.1.5", Installer = true }));

    [Fact]
    public void Downloading_and_preparing_name_the_release_and_progress()
    {
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Downloading, "Downloading 0.1.6 (40%). Still on 0.1.5."),
            Of(new() { Current = "0.1.5", Available = "0.1.6", Phase = UpdatePhase.Downloading, Progress = 40 }));
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Preparing, "Preparing 0.1.6. Still on 0.1.5."),
            Of(new() { Current = "0.1.5", Available = "0.1.6", Phase = UpdatePhase.Installing }));
    }

    [Fact]
    public void Ready_says_when_it_switches()
    {
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Ready, "Ready: switching to 0.1.6 now. Still on 0.1.5."),
            Of(new() { Current = "0.1.5", Available = "0.1.6", Leaving = new("0.1.6", Now, Now.AddMinutes(3)) }));
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Ready, "Ready: switching to 0.1.6 at 18:30. Still on 0.1.5."),
            Of(new() { Current = "0.1.5", Available = "0.1.6", Phase = UpdatePhase.Waiting, UpdateNowAt = Now.AddMinutes(30) }));
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Ready, "Ready: switching to 0.1.6 once a session is busy no longer. Still on 0.1.5."),
            Of(new() { Current = "0.1.5", Available = "0.1.6", Phase = UpdatePhase.Waiting, Waiting = "a session is busy no longer" }));
    }

    [Fact]
    public void Updated_says_how_long_the_host_was_away()
    {
        var s = new UpdateState
        {
            Current = "0.1.6",
            Last = new() { Outcome = UpdateOutcome.Updated, From = "0.1.5", To = "0.1.6", At = Now },
            Leaving = new("0.1.6", Now.AddSeconds(-2.1), Now.AddMinutes(3)),
            Back = new("0.1.5", "0.1.6", null, Now),
        };
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Updated, "Updated to 0.1.6, host was away 2.1 s."), Of(s));
        Assert.Equal("Updated to 0.1.6.", Of(s with { Leaving = null })!.Text);
    }

    // A finished update is history once a newer release is found (Copilot on #8730): the newer one is what to act on.
    [Fact]
    public void A_newer_release_found_after_an_update_is_shown_instead_of_it()
    {
        var s = new UpdateState
        {
            Current = "0.1.200", Available = "0.1.201",
            Last = new() { Outcome = UpdateOutcome.Updated, From = "0.1.199", To = "0.1.200", At = Now.AddHours(-2) },
            Leaving = new("0.1.200", Now.AddHours(-2).AddSeconds(-3), Now.AddHours(-2).AddMinutes(3)),
            Back = new("0.1.199", "0.1.200", null, Now.AddHours(-2)),
        };
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Current, "Running 0.1.200; 0.1.201 is available."), Of(s));
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Ready, "Ready: 0.1.201 is downloaded. Restart to update. Still on 0.1.200."),
            Of(s with { Downloaded = true }));
        Assert.Equal("Updated to 0.1.200, host was away 3.0 s.", Of(s with { Available = "0.1.200" })!.Text);
    }
    // The host failing to start after a switch is not a switch that failed (Copilot on #8730): the release installed is
    // the one running, so it is named with the host's failure, never "could not switch ... which works".
    [Fact]
    public void A_host_that_failed_after_the_switch_is_named_as_such()
    {
        var s = new UpdateState
        {
            Current = "0.1.6", Automatic = true,
            Last = new() { Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.6", Step = "host-start", Reason = "the host exited with code 3", At = Now },
        };
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.CouldNotSwitch,
            "Switched to 0.1.6, but the host failed after the update: the host exited with code 3. It tries again at the next update check."), Of(s));
    }
    // A phase never hides a failed or refused switch (Copilot on #8730): only a later press (another Request) is newer.
    [Theory]
    [InlineData(UpdatePhase.Downloading)]
    [InlineData(UpdatePhase.Installing)]
    [InlineData(UpdatePhase.Waiting)]
    public void A_phase_does_not_hide_a_failed_switch_unless_a_later_press_runs(UpdatePhase phase)
    {
        var s = new UpdateState
        {
            Current = "0.1.5", Available = "0.1.7", Phase = phase, Request = "r1",
            Last = new() { Outcome = UpdateOutcome.Failed, To = "0.1.6", Reason = "installing 0.1.6 failed: exit code 1603", Request = "r1", At = Now },
        };
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.CouldNotSwitch,
            "Could not switch to 0.1.6: the installer for 0.1.6 failed: exit code 1603. Still on 0.1.5, which works. Update again to retry."), Of(s));
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, Of(s with { Request = null })!.Kind);
        Assert.NotEqual(UpdateStatusKind.CouldNotSwitch, Of(s with { Request = "r2" })!.Kind);
        // With no phase as well: a later press hides the earlier failure (Copilot on #8730).
        Assert.NotEqual(UpdateStatusKind.CouldNotSwitch, Of(s with { Phase = UpdatePhase.Idle, Request = "r2" })?.Kind);
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, Of(s with { Phase = UpdatePhase.Idle })!.Kind);
    }

    [Theory]
    [InlineData("files in the installation are held by Code.exe (pid 42, DOM\\dan); the old install is intact; try again after Windows releases these files",
        "Code.exe (pid 42, DOM\\dan) holds files in the installation")]
    [InlineData("bridge profile 'work' host (pid 7) runs from this installation", "bridge profile 'work' host (pid 7) runs from this installation")]
    [InlineData("installing 0.1.6 failed: exit code 1603", "the installer for 0.1.6 failed: exit code 1603")]
    [InlineData("the host's status could not be read: pipe closed", "the host on this machine didn't answer (pipe closed)")]
    [InlineData("Access to the path 'C:\\x\\a.dll' is denied.\nat Foo()", "the updater said: Access to the path 'C:\\x\\a.dll' is denied")]
    [InlineData(null, "the updater gave no reason")]
    public void A_failed_switch_names_the_thing_and_what_happens_next(string? why, string reason)
    {
        var s = new UpdateState
        {
            Current = "0.1.5", Available = "0.1.6", Automatic = true,
            Last = new() { Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.6", Reason = why, At = Now },
        };
        var line = Of(s)!;
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, line.Kind);
        Assert.Equal($"Could not switch to 0.1.6: {reason}. Still on 0.1.5, which works. It tries again at the next update check.", line.Text);
        Assert.DoesNotContain("unexpected", line.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_refused_switch_without_automatic_updates_says_how_to_try_again() =>
        Assert.Equal("Could not switch to 0.1.6: another update is already being installed. Still on 0.1.5, which works. Update again to retry.",
            Of(new()
            {
                Current = "0.1.5", Available = "0.1.6",
                Last = new() { Outcome = UpdateOutcome.Refused, To = "0.1.6", Reason = "0.1.6 is already being installed", At = Now },
            })!.Text);

    [Fact]
    public void A_failed_switch_is_not_hidden_by_a_newer_available_release() =>
        Assert.Equal("Could not switch to 0.1.6: the installer for 0.1.6 failed: exit code 1603. Still on 0.1.5, which works. Update again to retry.",
            Of(new()
            {
                Current = "0.1.5", Available = "0.1.7",
                Last = new() { Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.6", Reason = "installing 0.1.6 failed: exit code 1603", At = Now },
            })!.Text);

    [Fact]
    public void A_copy_no_updater_can_update_has_no_status() => Assert.Null(Of(new() { Unavailable = "no app" }));

    // Q2 on #8730: the app's first start after a failed install reports To = the release still running
    // (AutoUpdater.Announce); that is a failure, never "Up to date", and its target is not guessed.
    [Theory]
    [InlineData(null)]
    [InlineData("0.1.6")]
    public void An_install_that_did_not_take_is_a_failure_even_when_its_target_is_the_running_release(string? available)
    {
        var line = Of(new()
        {
            Current = "0.1.5", Available = available, Automatic = true,
            Last = new() { Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.5", Reason = "the update did not take: still 0.1.5", Step = "restarting", At = Now },
        })!;
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.CouldNotSwitch,
            "The update could not switch: the installer left the old version in place. Still on 0.1.5, which works. It tries again at the next update check."), line);
    }

    // Q2 on #8730: the host's version-skew verdict (UpdateService.Report) keeps To = the app's release.
    [Fact]
    public void An_app_and_host_on_different_releases_say_the_update_has_not_finished() =>
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.CouldNotSwitch,
            "The update has not finished: the app is on 0.1.6 but the host is on 0.1.5. Update again to retry."),
            Of(new()
            {
                Current = "0.1.6",
                Last = new()
                {
                    Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.6", Code = "version-skew", Step = "host-version", At = Now,
                    Reason = "the app is on 0.1.6 but the host is on 0.1.5; the update has not converged",
                },
            }));

    // A departure that has passed its return time, or that a later result answered, no longer says "switching now".
    [Fact]
    public void An_expired_or_answered_departure_does_not_mask_a_later_failure()
    {
        var failed = new UpdateResult { Outcome = UpdateOutcome.Failed, From = "0.1.5", To = "0.1.6", Reason = "installing 0.1.6 failed: exit code 1603", At = Now.AddMinutes(-1) };
        var s = new UpdateState { Current = "0.1.5", Available = "0.1.6", Last = failed };
        const string Failed = "Could not switch to 0.1.6: the installer for 0.1.6 failed: exit code 1603. Still on 0.1.5, which works. Update again to retry.";
        Assert.Equal(Failed, Of(s with { Leaving = new("0.1.6", Now.AddMinutes(-10), Now.AddMinutes(-7)) })!.Text);
        Assert.Equal(Failed, Of(s with { Leaving = new("0.1.6", Now.AddMinutes(-2), Now.AddMinutes(1)) })!.Text);
        Assert.Equal("Running 0.1.5; 0.1.6 is available.", Of(s with { Last = null, Leaving = new("0.1.6", Now.AddMinutes(-10), Now.AddMinutes(-7)) })!.Text);
        Assert.Equal("Ready: switching to 0.1.6 now. Still on 0.1.5.", Of(s with { Leaving = new("0.1.6", Now.AddSeconds(-30), Now.AddMinutes(2)) })!.Text);
    }
}
