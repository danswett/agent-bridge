using System.Security.Authentication;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    static Exception PackageTls(bool native = false) => native
        ? new HttpRequestException(HttpRequestError.SecureConnectionError, "private certificate details")
        : new HttpRequestException("package request failed",
        new AuthenticationException("private certificate details"));

    void RestartPackageRecovery()
    {
        var file = Path.Combine(app, "preferences.json");
        prefs.Save(file);
        prefs = AppPreferences.Load(file);
        shared = new ObservedUpdater(updater, time);
        auto = new(shared, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Package_TLS_hold_and_inner_provenance_survive_an_app_restart_then_recover(bool native)
    {
        shared = new(updater, time);
        updater.DownloadFails = PackageTls(native);
        await StartAsync();
        await auto.TickAsync();
        var retry = shared.RetryAt;
        Assert.NotNull(retry);

        prefs = prefs with { UpdateInstallPress = new("pre-restart-install") };
        RestartPackageRecovery();
        updater.DownloadFails = null;
        await auto.TickAsync();

        Assert.Equal(1, updater.Downloads);
        Assert.Equal(retry, shared!.RetryAt);
        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Contains(log, s => s.Contains("TLS failed while downloading", StringComparison.Ordinal)
            && s.Contains(native ? nameof(HttpRequestException) : nameof(AuthenticationException), StringComparison.Ordinal));
        Assert.DoesNotContain(log, s => s.Contains("private certificate details", StringComparison.Ordinal));
        var journal = File.ReadAllText(Path.Combine(app, "preferences.json"));
        Assert.Contains(native ? nameof(HttpRequestException) : nameof(AuthenticationException), journal);
        Assert.DoesNotContain("private certificate details", journal);
        time.Advance(ObservedUpdater.DownloadAgainAfter);
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Package_TLS_recovery_records_the_accepted_target_before_starting_the_download()
    {
        updater.PendingDigest = new(PackageDigest.Sha256, new string('A', 64));
        updater.Source = "https://updates.invalid/private-feed";
        await StartAsync();
        updater.OnDownload = () =>
        {
            var file = Path.Combine(app, "accepted.json");
            prefs.Save(file);
            using var saved = JsonDocument.Parse(File.ReadAllText(file));
            var target = saved.RootElement.GetProperty("updateDownloadTarget");
            Assert.Equal("0.2.0", target.GetProperty("release").GetString());
            Assert.NotEqual(updater.Source, target.GetProperty("source").GetString());
            Assert.DoesNotContain("private-feed", File.ReadAllText(file));
            Assert.Equal(updater.PendingDigest.Hex, target.GetProperty("digest").GetProperty("hex").GetString());
        };

        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Package_TLS_persistent_trust_failure_keeps_the_old_version_and_doubles_the_durable_hold()
    {
        updater.DownloadFails = PackageTls();
        await StartAsync();
        await auto.TickAsync();
        RestartPackageRecovery();
        time.Advance(ObservedUpdater.DownloadAgainAfter);
        await auto.TickAsync();
        var retry = shared!.RetryAt;
        RestartPackageRecovery();
        await auto.TickAsync();

        Assert.Equal(2, updater.Downloads);
        Assert.Equal(time.GetUtcNow() + ObservedUpdater.DownloadAgainAfter * 2, retry);
        Assert.Equal(retry, shared!.RetryAt);
        Assert.Null(auto.Ready);
        Assert.Equal("0.1.0", updater.InstalledVersion);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task Package_TLS_restart_refuses_changed_checksums_but_accepts_a_normally_discovered_new_release(bool checksum, bool cached)
    {
        updater.PendingDigest = new(PackageDigest.Sha256, new string('A', 64));
        updater.DownloadFails = PackageTls();
        await StartAsync();
        await auto.TickAsync();
        updater.DownloadFails = null;
        if (checksum) { updater.PendingDigest = new(PackageDigest.Sha256, new string('B', 64)); }
        else { updater.Found = "0.3.0"; }
        if (cached) { updater.Ready = "0.2.0"; }
        RestartPackageRecovery();
        Assert.Null(auto.Ready);
        time.Advance(ObservedUpdater.DownloadAgainAfter);

        await auto.TickAsync();

        Assert.Equal(checksum ? 1 : 2, updater.Downloads);
        Assert.Equal(checksum ? null : "0.3.0", auto.Ready);
        Assert.False(updater.Applied);
        if (checksum) { Assert.Contains(log, s => s.Contains("accepted update", StringComparison.OrdinalIgnoreCase)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Package_TLS_recovery_never_leaks_the_old_target_or_hold_into_a_new_source(bool beforeRestart)
    {
        updater.PendingDigest = new(PackageDigest.Sha256, new string('A', 64));
        updater.DownloadFails = PackageTls();
        await StartAsync();
        await auto.TickAsync();
        if (beforeRestart) { updater.Source = "other-feed"; }
        RestartPackageRecovery();
        updater.Source = "other-feed";
        updater.PendingDigest = new(PackageDigest.Sha256, new string('B', 64));
        updater.DownloadFails = null;

        await auto.TickAsync();

        Assert.Equal(2, updater.Downloads);
        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(shared!.RetryAt);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Package_TLS_failed_target_never_hides_a_different_verified_cached_release_at_restart()
    {
        updater.DownloadFails = PackageTls();
        await StartAsync();
        await auto.TickAsync();
        updater.Ready = "0.1.9";
        var checks = updater.Checks;

        RestartPackageRecovery();

        Assert.Equal(checks, updater.Checks);
        Assert.Equal("0.1.9", auto.Ready);
        Assert.Null(shared!.RetryAt);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Package_TLS_completion_save_failure_keeps_the_verified_package_ready_and_logs_the_store_failure()
    {
        await StartAsync();
        auto = new(updater, connection, manager, () => prefs, p =>
        {
            if (p.UpdateDownloadTarget?.Complete == true) { throw new IOException("fake completion write refused"); }
            prefs = p;
        }, log.Add, _ => null, time);

        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.Ready);
        Assert.Contains(log, s => s.Contains("completion not saved (IOException)", StringComparison.Ordinal));
        Assert.DoesNotContain(log, s => s.Contains("download failed", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Package_TLS_completed_journal_with_a_missing_cache_has_no_failed_hold_but_still_binds_the_checksum(bool changed)
    {
        updater.PendingDigest = new(PackageDigest.Sha256, new string('A', 64));
        await StartAsync();
        await auto.TickAsync();
        updater.Ready = null;
        if (changed) { updater.PendingDigest = new(PackageDigest.Sha256, new string('B', 64)); }
        RestartPackageRecovery();

        await auto.TickAsync();

        Assert.Equal(changed ? 1 : 2, updater.Downloads);
        Assert.Equal(changed ? null : "0.2.0", auto.Ready);
        Assert.Null(shared!.RetryAt);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Package_TLS_recovery_never_downloads_without_first_saving_the_accepted_target()
    {
        await StartAsync();
        var refused = 0;
        auto = new(updater, connection, manager, () => prefs, p =>
        {
            if (p.UpdateDownloadTarget != prefs.UpdateDownloadTarget)
            {
                refused++;
                throw new IOException("fake durable store refuses write");
            }
            prefs = p;
        }, log.Add, _ => null, time);

        await auto.TickAsync();

        Assert.Equal(1, refused);
        Assert.Equal(0, updater.Downloads);
        Assert.Null(auto.Ready);
        Assert.Contains(log, s => s.Contains("fake durable store refuses write", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Package_TLS_apply_keeps_the_original_cause_and_never_retries_the_handoff(bool native)
    {
        var tls = PackageTls(native);
        updater.Ready = "0.2.0";
        updater.ApplyFails = tls;
        var calls = 0;
        updater.OnApply = () => calls++;
        var observed = new ObservedUpdater(updater, time);

        var failure = Assert.ThrowsAny<IOException>(() => observed.ApplyAndRestart("0.2.0"));

        Assert.Same(tls, failure.InnerException);
        Assert.Contains("TLS failed while applying", failure.Message);
        Assert.DoesNotContain("private certificate details", failure.Message);
        Assert.Equal(1, calls);
        Assert.False(updater.Applied);
    }
}
