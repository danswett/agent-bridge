using AgentBridge.Host;
using AgentBridge.Host.Core.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U7d: with the app closed, the host carries out Install between turns through the host-only switch, and only then.
public sealed class HeadlessInstallTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("headless-install-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> acts = [], log = [];
    string? notNow;
    UpdateRelease? newer = new("0.3.0", null, null);
    Func<UpdateRelease, Task<string?>> switchTo = _ => Task.FromResult<string?>(null);
    Func<CancellationToken, Task<HaltPolicySnapshot>> halt = _ => Task.FromResult(new HaltPolicySnapshot(new(1, "", []), DateTimeOffset.UtcNow, true));

    public void Dispose() => Directory.Delete(folder, recursive: true);

    HeadlessInstall Install() => new(
        _ => { acts.Add("check"); return Task.FromResult(newer); },
        (r, _) => { acts.Add($"download {r.Version}"); return Task.CompletedTask; },
        r => { acts.Add($"switch {r.Version}"); return switchTo(r); },
        ct => { acts.Add("renew"); return halt(ct); }, () => notNow, log.Add, time);

    [Fact]
    public async Task A_newer_release_is_downloaded_and_switched_to()
    {
        Assert.Equal("published", await Install().LookAsync(CancellationToken.None));
        Assert.Equal(["check", "download 0.3.0", "renew", "switch 0.3.0"], acts);
        Assert.Contains(log, l => l.Contains("0.3.0 installed by the host through the host-only switch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_is_checked_while_it_may_not_install()
    {
        notNow = "app-running";

        Assert.Equal("app-running", await Install().LookAsync(CancellationToken.None));
        Assert.Empty(acts);
    }

    // Whatever arrived during the download (the app opened, the choice changed) still holds the switch.
    [Fact]
    public async Task What_arrives_during_the_download_holds_the_switch()
    {
        var install = new HeadlessInstall(_ => Task.FromResult(newer), (_, _) => { notNow = "app-running"; return Task.CompletedTask; },
            r => { acts.Add("switch"); return Task.FromResult<string?>(null); }, halt, () => notNow, log.Add, time);

        Assert.Equal("app-running", await install.LookAsync(CancellationToken.None));
        Assert.Empty(acts);
    }

    // The renewal may wait on the shared lock and the network: what changed meanwhile still holds the switch.
    [Fact]
    public async Task What_changes_during_the_renewal_holds_the_switch()
    {
        halt = _ => { notNow = "download-off"; return Task.FromResult(new HaltPolicySnapshot(new(1, "", []), DateTimeOffset.UtcNow, true)); };

        Assert.Equal("download-off", await Install().LookAsync(CancellationToken.None));
        Assert.DoesNotContain(acts, a => a.StartsWith("switch", StringComparison.Ordinal));
    }

    // A renewal that failed while the last verified policy is still fresh goes on, as admission itself takes that policy.
    [Fact]
    public async Task A_failed_renewal_with_a_policy_still_fresh_goes_on()
    {
        halt = _ => Task.FromResult(new HaltPolicySnapshot(new(1, "", []), DateTimeOffset.UtcNow.AddHours(-5), true) { Phase = HaltPolicyPhase.RetryPending });

        Assert.Equal("published", await Install().LookAsync(CancellationToken.None));
    }

    [Fact]
    public async Task With_slot_activation_off_nothing_is_installed()
    {
        switchTo = _ => Task.FromResult<string?>("slot-activation-off");

        Assert.Equal("slot-activation-off", await Install().LookAsync(CancellationToken.None));
    }

    // Outside the install window or under the person's hold is no failure: it never backs off, so the next look (every 30
    // minutes) can catch the window when it opens.
    [Fact]
    public async Task A_switch_not_eligible_now_never_backs_off()
    {
        switchTo = _ => Task.FromResult<string?>("outside-install-window-or-held");
        var install = Install();

        Assert.Equal("outside-install-window-or-held", await install.LookAsync(CancellationToken.None));
        time.Advance(HeadlessInstall.CheckEvery);
        Assert.Equal("outside-install-window-or-held", await install.LookAsync(CancellationToken.None));
        Assert.Equal(2, acts.Count(a => a.StartsWith("switch", StringComparison.Ordinal)));
    }

    // A refused switch (outside the window, held, halted, locked out) is tried again after an hour, then two, and so on.
    [Fact]
    public async Task A_refused_switch_backs_off_doubling()
    {
        switchTo = _ => throw new InvalidOperationException("the host-only switch to 0.3.0 did not publish it (exit 1)");
        var install = Install();

        Assert.StartsWith("switch-refused", await install.LookAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal("backing-off", await install.LookAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.StartsWith("switch-refused", await install.LookAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(119));
        Assert.Equal("backing-off", await install.LookAsync(CancellationToken.None));
        Assert.Equal(2, acts.Count(a => a.StartsWith("switch", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_reason_is_said_once_while_it_lasts()
    {
        notNow = "app-running";
        var install = Install();

        await install.LookAsync(CancellationToken.None);
        await install.LookAsync(CancellationToken.None);
        Assert.Equal(["update: nothing installed unasked: app-running"], log);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("{}", null)]
    [InlineData("""{"whenUpdateReady":null}""", null)]
    [InlineData("""{"whenUpdateReady":"somethingNewer"}""", "restart-to-update")]
    [InlineData("""{"whenUpdateReady":0}""", "restart-to-update")]
    [InlineData("""{"whenUpdateReady":"installBetweenTurns"}""", null)]
    [InlineData("""{"WhenUpdateReady":"installBetweenTurns"}""", null)]
    [InlineData("""{"whenUpdateReady":"InstallBetweenTurns"}""", "restart-to-update")]
    [InlineData("""{"whenUpdateReady":1}""", "restart-to-update")]
    [InlineData("""{"whenUpdateReady":"restartToUpdate"}""", "restart-to-update")]
    [InlineData("""{"whenUpdateReady":"installBetweenTurns","autoUpdate":false}""", "download-off")]
    [InlineData("{damaged", "settings-unreadable")]
    [InlineData("[]", "settings-unreadable")]
    public void Install_between_turns_with_downloads_on_is_chosen_unless_a_person_chose_otherwise(string? settings, string? why)
    {
        var file = Path.Combine(folder, "work-settings.json");
        if (settings is not null) { File.WriteAllText(file, settings); }

        Assert.Equal(why, HeadlessInstall.Chosen(file));
    }

    // A running app holds its run marker's lock alone; one that ended let it go.
    [Fact]
    public void A_running_app_is_told_by_its_held_run_marker()
    {
        var runs = Directory.CreateDirectory(Path.Combine(folder, "runs", "work")).FullName;
        Assert.False(HeadlessInstall.AppRuns(Path.Combine(folder, "runs", "other")));
        Assert.False(HeadlessInstall.AppRuns(runs));
        var marker = Path.Combine(runs, $"run-marker.{Guid.NewGuid():N}.json.lock");
        File.WriteAllText(marker, "");
        Assert.False(HeadlessInstall.AppRuns(runs));

        using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { Assert.True(HeadlessInstall.AppRuns(runs)); }
        Assert.False(HeadlessInstall.AppRuns(runs));
    }

    // The verified halt policy is renewed before every switch (admission reads only the shared cached one): stale,
    // unreachable or halting this release, nothing is asked, and the next look renews again.
    [Theory]
    [InlineData("stale", "halt-policy-unavailable")]
    [InlineData("none", "halt-policy-unavailable")]
    [InlineData("throws", "halt-policy-unavailable: HttpRequestException")]
    [InlineData("halted", "release-halted")]
    public async Task Without_a_fresh_verified_policy_allowing_the_release_nothing_is_switched(string policy, string why)
    {
        halt = _ => policy switch
        {
            "stale" => Task.FromResult(new HaltPolicySnapshot(new(1, "", []), DateTimeOffset.UtcNow.AddHours(-7), false)),
            "none" => Task.FromResult(new HaltPolicySnapshot(null, null, false)),
            "throws" => throw new HttpRequestException("offline"),
            _ => Task.FromResult(new HaltPolicySnapshot(new(1, "", ["0.3.0"]), DateTimeOffset.UtcNow, true)),
        };
        var install = Install();

        Assert.Equal(why, await install.LookAsync(CancellationToken.None));
        Assert.DoesNotContain(acts, a => a.StartsWith("switch", StringComparison.Ordinal));
        halt = _ => Task.FromResult(new HaltPolicySnapshot(new(1, "", []), DateTimeOffset.UtcNow, true));
        Assert.Equal("published", await install.LookAsync(CancellationToken.None));
    }
}
