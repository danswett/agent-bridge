using System.Net;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Usage;
using Microsoft.Extensions.Time.Testing;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Xunit;

// The host's own updater, as far as it can be tried without an installed package.
public sealed class HostUpdatesTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abhup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task The_host_update_gate_exempts_only_readable_cli_clients()
    {
        NativeHostProcesses.Observed mcp = new(8181, Path.Combine(root, "agent-bridge-host.exe"),
            "\"agent-bridge-host.exe\" mcp", DateTimeOffset.UnixEpoch);
        Assert.Null(await HostUpdateGate.ReadyAsync(() => HostUpdateGate.OtherHosts(root, 1, [mcp]), null, CancellationToken.None));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { Image = null }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { StartedAt = null }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe mcp --profile work" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe inbox read --session-id 0123456789abcdef" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe send --session-id 0123456789abcdef --text-file \"C:\\Agent Data\\m.txt\"" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe fleet launch --role coder" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe \"send\"" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe migrate" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks install --agent codex" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks remove --agent claude" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks cleanup" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe sign-in --relay https://relay.example" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe config set messageDelivery.mailbox off" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe audit archive" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe whoami" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe agents lite kill" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe audit gate --since 2026-12-16T00:00:00Z" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe keeper --profile work" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe serve --profile work" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { Image = Path.Combine(root + "-other", "host.exe") }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1,
            [mcp with { Image = Path.Combine(root + "-other", "host.exe"), CommandLine = "host.exe serve --profile work" }]));
    }

    [Fact]
    public async Task Installing_from_Home_Assistant_checks_other_profiles_without_waiting_for_verified_usage_probes()
    {
        var stops = 0;
        var updates = new VelopackHostUpdates(root, "default", () => stops++, _ => { },
            ready: ct => HostUpdateGate.ReadyAsync(() => null, (_, _) => throw new IOException("the probe never answers"), ct, ownsProbes: true));
        await updates.ReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        var why = await HostUpdateGate.ReadyAsync(() => "another profile's host (pid 4242) runs from this installation", null, CancellationToken.None, ownsProbes: true);
        Assert.StartsWith("another profile's host (pid 4242) runs from this installation, which cannot be stopped from here", why, StringComparison.Ordinal);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task Installing_from_Home_Assistant_is_refused_when_the_host_is_stopping()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HostUpdateGate.ReadyAsync(() => null, null, stopping.Token));
    }

    [Fact]
    public async Task An_unverified_Home_Assistant_install_retains_its_probe_hold_and_rechecks_other_profiles()
    {
        var held = false;
        var why = await HostUpdateGate.ReadyAsync(() => "another profile's host", (_, _) =>
        {
            held = true;
            return Task.FromResult(true);
        }, CancellationToken.None);
        Assert.StartsWith("another profile's host", why, StringComparison.Ordinal);
        Assert.False(held);
        why = await HostUpdateGate.ReadyAsync(() => null, (budget, _) =>
        {
            Assert.Equal(HostUpdateGate.Wait, budget);
            held = true;
            return Task.FromResult(false);
        }, CancellationToken.None);
        Assert.True(held);
        Assert.Contains("still finishing after 11 minutes", why);
        await Assert.ThrowsAsync<IOException>(() => HostUpdateGate.ReadyAsync(() => null,
            (_, _) => throw new IOException("the probe hold is unreadable"), CancellationToken.None));

        var other = false;
        why = await HostUpdateGate.ReadyAsync(() => other ? "another profile's host" : null,
            (_, _) => { other = true; return Task.FromResult(true); }, CancellationToken.None);
        Assert.StartsWith("another profile's host", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("missing", false)]
    [InlineData("stale", false)]
    [InlineData("other-profile", false)]
    public async Task The_Home_Assistant_gate_verifies_its_live_process_owner_before_skipping_the_hold(string owner, bool verified)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var profile = Path.Combine(root, "default");
        if (owner != "missing")
        {
            InstallationProbeOwnership.Register(root, AppContext.BaseDirectory,
                owner == "other-profile" ? Path.Combine(root, "other") : profile, process.Id,
                owner == "stale" ? process.StartTime.AddSeconds(-1) : process.StartTime);
        }
        var held = false;
        Assert.Null(await HostUpdateGate.ReadyAsync(() => null, (_, _) =>
        {
            held = true;
            return Task.FromResult(true);
        }, CancellationToken.None, ownsProbes: HostUpdateGate.OwnsProbes(root, profile, _ => { })));
        Assert.Equal(!verified, held);
    }

    [Fact]
    public void The_update_stop_detaches_probe_waits_before_stopping()
    {
        var abandoned = false;
        var stopped = false;
        var stop = VelopackHostUpdates.StopForUpdate(() => abandoned = true, () => { Assert.True(abandoned); stopped = true; });
        Assert.False(abandoned);
        stop();
        Assert.True(stopped);
    }

    [Fact]
    public void A_read_only_host_is_given_no_updater_and_so_serves_no_update_buttons()
    {
        var made = 0;
        IHostUpdates Make() { made++; return new VelopackHostUpdates(root, "default", () => { }, _ => { }); }
        Assert.Null(VelopackHostUpdates.For(HostSettings.ReadOnlyReason, windows: true, Make));
        Assert.Null(VelopackHostUpdates.For(null, windows: false, Make));
        Assert.Equal(0, made);
        Assert.NotNull(VelopackHostUpdates.For(null, windows: true, Make));
    }

    [Fact]
    public void The_app_is_restarted_for_the_profile_of_the_host_that_installed_the_update()
    {
        Assert.Equal(["--background", "--profile", "work"], VelopackHostUpdates.RestartArguments("work"));
        Assert.Equal(["--background", "--profile", "default"], VelopackHostUpdates.RestartArguments("default"));
    }

    [Fact]
    public void A_copy_velopack_did_not_install_has_no_installed_version_and_the_feed_decides_the_releases_page()
    {
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { });
        Assert.Null(updates.Installed);
        Assert.Equal("https://github.com/danswett/agent-bridge/releases", updates.ReleasesUrl);
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", "feed.txt"), Path.Combine(root, "releases"));
        Assert.Null(updates.ReleasesUrl);
    }

    [Fact]
    public async Task Only_the_release_a_check_here_found_and_downloaded_is_downloaded_or_applied()
    {
        var stopped = false;
        var updates = new VelopackHostUpdates(root, "default", () => stopped = true, _ => { });
        // Same version, but not the one a check here found (another feed's, say): refused.
        var stranger = new UpdateRelease("0.2.0", null, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.DownloadAsync(stranger, _ => { }, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => updates.ApplyAndRestart(stranger));
        Assert.Throws<InvalidOperationException>(() => updates.ApplyAndRestart(stranger with { Handle = new object() }));
        Assert.False(stopped);
    }

    [Fact]
    public async Task A_check_does_none_of_its_work_on_the_callers_thread()
    {
        // The connector starts a check from its pass: nothing of it may run there. A context that
        // only queues what is posted to it shows whether any of the check ran before returning.
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", "feed.txt"), Path.Combine(root, "releases"));
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { });
        var queued = new Queue<(SendOrPostCallback Callback, object? State)>();
        var before = SynchronizationContext.Current;
        Task<UpdateRelease?> check;
        SynchronizationContext.SetSynchronizationContext(new Queueing(queued));
        try { check = updates.CheckAsync(CancellationToken.None); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        Assert.False(check.IsCompleted);
        Assert.NotEmpty(queued);
        while (queued.TryDequeue(out var work)) { work.Callback(work.State); }
        // Not installed here: the check itself fails, but only now, off the caller's thread.
        await Assert.ThrowsAnyAsync<Exception>(() => check);
    }

    sealed class Queueing(Queue<(SendOrPostCallback, object?)> queued) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queued.Enqueue((d, state));
    }

    // A release carrying both architectures, as build/publish-prerelease.ps1 publishes it: x64's
    // packages in the feed copies installed before Arm64 builds read (releases.win.json), Arm64's in
    // their own, named as vpk names them (build/app-channels.ps1). Arm64's is the newer here, so an
    // x64 copy that took it would show.
    [Theory]
    [InlineData("win", "0.1.600", "0.1.601")]
    [InlineData("win", "0.1.601", null)]
    [InlineData("win-arm64", "0.1.600", "0.1.602")]
    [InlineData("win-arm64", "0.1.602", null)]
    public async Task An_installed_copy_is_offered_only_its_own_architectures_release_from_a_feed_carrying_both(string channel, string installed, string? offered)
    {
        var feed = Path.Combine(root, "releases");
        Directory.CreateDirectory(feed);
        static string Feed(string version, string file) =>
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"{{file}}","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";
        File.WriteAllText(Path.Combine(feed, "releases.win.json"), Feed("0.1.601", "AgentBridgeApp-0.1.601-full.nupkg"));
        File.WriteAllText(Path.Combine(feed, "releases.win-arm64.json"), Feed("0.1.602", "AgentBridgeApp-0.1.602-win-arm64-full.nupkg"));
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", "feed.txt"), feed);
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", installed, packages, null, null, null, channel);
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy);

        var found = await updates.CheckAsync(CancellationToken.None);

        Assert.Equal(offered, found?.Version);
    }

    [Fact]
    public async Task Checks_on_GitHub_go_through_the_machines_shared_discovery_so_a_limit_holds_every_check_until_it_resets()
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 20, 0, 0, TimeSpan.Zero));
        var github = new FakeGitHub();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, time, random: () => 0, cdn: false);
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy, discovery);
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) } };

        var limited = await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => updates.CheckAsync(CancellationToken.None));
        Assert.True(limited.Limited);
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => updates.CheckAsync(CancellationToken.None));
        Assert.Equal(1, github.Requests);

        // A release without this channel's feed offers nothing, as Velopack's own source treats it.
        time.Advance(TimeSpan.FromMinutes(2));
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"2026-11-04T19:00:00Z","assets":[]}]"""),
        };
        Assert.Null(await updates.CheckAsync(CancellationToken.None));
        Assert.Null(await updates.CheckAsync(CancellationToken.None));
        Assert.Equal(2, github.Requests);
        Assert.Equal("https://api.github.com/repos/danswett/agent-bridge/releases?per_page=10&page=1", github.Url);
    }

    // C5: once a slot is active or the setting is on, a host-side native install would replace root\current under them,
    // so it is refused before anything is stopped or applied; otherwise the legacy install goes on as before. The
    // bootstrap ledger alone, with no slot active, refuses nothing (#7820): current is what runs then.
    [Theory]
    [InlineData(null, false)]
    [InlineData("active-slot.json", true)]
    [InlineData("stable-entry.json", false)]
    [InlineData("slot-activation.json", true)]
    public async Task A_native_install_is_refused_once_slots_are_in_use_or_the_setting_is_on(string? file, bool refused)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        if (file is not null) { File.WriteAllText(Path.Combine(root, file), """{"On":true,"ChangedAt":"2026-12-13T16:00:00+00:00"}"""); }
        var stopped = false;
        var updates = new VelopackHostUpdates(root, "default", () => stopped = true, _ => { },
            new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, root, null, "win"));
        var release = new UpdateRelease("0.1.601", null, null);

        var sync = Assert.Throws<InvalidOperationException>(() => updates.ApplyAndRestart(release));
        var async = await Assert.ThrowsAsync<InvalidOperationException>(() => updates.ApplyAndRestartAsync(release));
        // Nor is it downloaded for an install that is refused: Velopack's download deletes a slot's cached package.
        var download = await Assert.ThrowsAsync<InvalidOperationException>(() => updates.DownloadAsync(release, _ => { }, CancellationToken.None));

        foreach (var why in new[] { sync.Message, async.Message, download.Message })
        {
            Assert.Equal(refused, why.Contains("install from the app", StringComparison.Ordinal));
        }
        Assert.False(stopped);
    }

    // U7c: the install goes through the root launcher's host-only switch, a person's press, with the downloaded package.
    static readonly string Sha = new('A', 64);
    static VelopackAsset Target(string sha = "", string file = "AgentBridgeApp-0.3.0-full.nupkg") =>
        new() { PackageId = "AgentBridgeApp", Version = SemanticVersion.Parse("0.3.0"), FileName = file, SHA256 = sha is "" ? Sha : sha };

    readonly List<(string Image, string[] Arguments)> switches = [];
    Func<string, string[], Task<int>> Answer(int code) => (image, arguments) => { switches.Add((image, arguments)); return Task.FromResult(code); };

    string Launcher()
    {
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), "");
        return Path.Combine(root, "agent-bridge-hostw.exe");
    }

    [Fact]
    public async Task A_switch_that_publishes_keeps_this_host_and_installs_nothing_in_place()
    {
        var image = Launcher();
        var log = new List<string>();

        Assert.True(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot: true, Answer(0), log.Add));
        var (ran, arguments) = Assert.Single(switches);
        Assert.Equal(image, ran);
        Assert.Equal(["--update-switch-v1", "--profile", "work", "--package", Path.Combine(root, "packages", "AgentBridgeApp-0.3.0-full.nupkg"),
            "--version", "0.3.0", "--sha256", new string('a', 64), "--trigger", "explicit"], arguments);
        Assert.Contains("the update observer restarts this host", Assert.Single(log));
    }

    // A file feed offering 0.3.0 for win; its package's SHA-256.
    string Feed()
    {
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        var bytes = "package"u8.ToArray();
        File.WriteAllBytes(Path.Combine(feed, "AgentBridgeApp-0.3.0-full.nupkg"), bytes);
        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        File.WriteAllText(Path.Combine(feed, "releases.win.json"),
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"0.3.0","Type":"Full","FileName":"AgentBridgeApp-0.3.0-full.nupkg","SHA1":"{{Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes))}}","SHA256":"{{sha256}}","Size":{{bytes.Length}}}]}""");
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", "feed.txt"), feed);
        return sha256;
    }

    // U7d: Home Assistant's Install and the unasked install share this updater; a second download waits for the first
    // rather than failing on Velopack's lock.
    [Fact]
    public async Task Downloads_on_one_host_run_one_at_a_time()
    {
        Feed();
        var updates = new VelopackHostUpdates(root, "work", () => { }, _ => { },
            new TestVelopackLocator("AgentBridgeApp", "0.2.0", Directory.CreateDirectory(Path.Combine(root, "packages")).FullName, null, root, null, "win"));
        var (running, most) = (0, 0);
        var first = new TaskCompletionSource();
        updates.download = async (_, _, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await first.Task;
            Interlocked.Decrement(ref running);
        };
        var release = (await updates.CheckAsync(CancellationToken.None))!;

        var one = updates.DownloadAsync(release, _ => { }, CancellationToken.None);
        var two = updates.DownloadAsync(release, _ => { }, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(two.IsCompleted);
        first.SetResult();
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, most);
    }

    // The whole install from a slot, with the setting on (which refuses a native install, C5): the release a check here
    // found and downloaded into the installation's packages is the one the switch is asked for, and this host stays.
    [Fact]
    public async Task A_host_run_from_a_slot_installs_through_the_switch()
    {
        var image = Launcher();
        var packages = Path.Combine(root, "packages");
        File.WriteAllText(Path.Combine(root, "slot-activation.json"), """{"On":true,"ChangedAt":"2026-12-13T16:00:00+00:00"}""");
        var sha256 = Feed();
        // A slot's package another install cached under Velopack's own extension: its download's sweep would delete it.
        var cached = Path.Combine(packages, "AgentBridgeApp-0.2.0-full.nupkg");
        File.WriteAllText(cached, "slot");
        var stopped = false;
        var updates = new VelopackHostUpdates(root, "work", () => stopped = true, _ => { },
            new TestVelopackLocator("AgentBridgeApp", "0.2.0", packages, null, root, null, "win"), runSwitch: Answer(0),
            image: Path.Combine(root, "slots", "0.2.0-" + new string('b', 64), "agent-bridge-host.exe"));

        var release = (await updates.CheckAsync(CancellationToken.None))!;
        await updates.DownloadAsync(release, _ => { }, CancellationToken.None);
        await updates.ApplyAndRestartAsync(release);

        var (ran, arguments) = Assert.Single(switches);
        Assert.Equal((image, Path.Combine(packages, "AgentBridgeApp-0.3.0-full.nupkg"), sha256.ToLowerInvariant()), (ran, arguments[4], arguments[8]));
        Assert.True(File.Exists(arguments[4]));
        Assert.Equal("slot", File.ReadAllText(cached));
        Assert.False(stopped);
    }

    // A switch past its 3 minutes is reported failed but left to finish (it may be committing): until it ends, no other
    // install starts beside it, since it may yet publish.
    [Fact]
    public async Task A_switch_past_its_budget_blocks_another_install_until_it_ends()
    {
        Launcher();
        var packages = Path.Combine(root, "packages");
        var bytes = "package"u8.ToArray();
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        File.WriteAllBytes(Path.Combine(feed, "AgentBridgeApp-0.3.0-full.nupkg"), bytes);
        File.WriteAllText(Path.Combine(feed, "releases.win.json"),
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"0.3.0","Type":"Full","FileName":"AgentBridgeApp-0.3.0-full.nupkg","SHA1":"{{Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes))}}","SHA256":"{{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}}","Size":{{bytes.Length}}}]}""");
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", "feed.txt"), feed);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var running = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var updates = new VelopackHostUpdates(root, "work", () => { }, _ => { },
            new TestVelopackLocator("AgentBridgeApp", "0.2.0", packages, null, root, null, "win"), runSwitch: (_, _) => { runs++; return running.Task; },
            image: Path.Combine(root, "slots", "0.2.0-" + new string('b', 64), "agent-bridge-host.exe"), time: time);
        var release = (await updates.CheckAsync(CancellationToken.None))!;
        await updates.DownloadAsync(release, _ => { }, CancellationToken.None);

        var first = updates.ApplyAndRestartAsync(release);
        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Contains("did not finish in 3 minutes", (await Assert.ThrowsAsync<InvalidOperationException>(() => first)).Message);
        Assert.Contains("still running", (await Assert.ThrowsAsync<InvalidOperationException>(() => updates.ApplyAndRestartAsync(release))).Message);
        Assert.Equal(1, runs);

        running.SetResult(0);
        await updates.ApplyAndRestartAsync(release);
        Assert.Equal(2, runs);
    }

    // Slot activation off: legacy current goes on to the in-place install (C5 decides it); a slot cannot.
    [Fact]
    public async Task With_slot_activation_off_only_a_host_run_from_legacy_current_installs_in_place()
    {
        Launcher();

        Assert.False(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot: false, Answer(VelopackHostUpdates.SwitchOff), _ => { }));
        Assert.Contains("activation is off", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot: true, Answer(VelopackHostUpdates.SwitchOff), _ => { }))).Message);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task A_switch_that_refuses_is_a_refusal_never_an_install_in_place(int code, bool fromSlot)
    {
        Launcher();

        Assert.Contains($"exit {code}", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot, Answer(code), _ => { }))).Message);
    }

    // U7d: unasked, the window's trigger; never in place (activation off, or no root launcher, installs nothing), never a throw.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unasked_the_switch_is_the_windows_and_never_falls_back_in_place(bool fromSlot)
    {
        Assert.False(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot, Answer(0), _ => { }, unasked: true));
        Assert.Empty(switches);
        Launcher();

        Assert.False(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot, Answer(VelopackHostUpdates.SwitchOff), _ => { }, unasked: true));
        Assert.True(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot, Answer(0), _ => { }, unasked: true));
        Assert.All(switches, s => Assert.Equal(["--trigger", "window"], s.Arguments[^2..]));
    }

    // Unasked, the launcher's not-now (outside the window, or held) is its own refusal: the caller waits for the window
    // rather than backing off as from a failure.
    [Fact]
    public async Task Unasked_a_switch_not_eligible_now_is_told_apart_from_a_failure()
    {
        Launcher();

        await Assert.ThrowsAsync<VelopackHostUpdates.SwitchNotNowException>(() =>
            VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", false, Answer(VelopackHostUpdates.SwitchNotNow), _ => { }, unasked: true));
    }

    // HeadlessInstall's reasons: no root launcher, activation off, and not now are each said as what they are.
    [Theory]
    [InlineData(false, 0, "no-root-launcher")]
    [InlineData(true, VelopackHostUpdates.SwitchOff, "slot-activation-off")]
    [InlineData(true, VelopackHostUpdates.SwitchNotNow, "outside-install-window-or-held")]
    [InlineData(true, 0, null)]
    public async Task Unasked_a_switch_that_installs_nothing_says_why(bool launcher, int code, string? why)
    {
        if (launcher) { Launcher(); }
        var sha256 = Feed();
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var updates = new VelopackHostUpdates(root, "work", () => { }, _ => { },
            new TestVelopackLocator("AgentBridgeApp", "0.2.0", packages, null, root, null, "win"), runSwitch: Answer(code));
        var release = (await updates.CheckAsync(CancellationToken.None))!;
        updates.download = (f, _, _) => { File.WriteAllText(Path.Combine(packages, "AgentBridgeApp-0.3.0-full.nupkg"), "package"); return Task.CompletedTask; };
        await updates.DownloadAsync(release, _ => { }, CancellationToken.None);

        Assert.Equal(why, await updates.SwitchUnaskedAsync(release));
    }

    // An installation from before the root launcher: in place from legacy current; nothing to switch with from a slot.
    [Fact]
    public async Task Without_a_root_launcher_nothing_is_switched()
    {
        Assert.False(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot: false, Answer(0), _ => { }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(), "work", fromSlot: true, Answer(0), _ => { }));
        Assert.Empty(switches);
    }

    // A feed that names no SHA-256: the downloaded file's own (the download checked it); a package name that is a path: refused.
    [Fact]
    public async Task The_package_is_named_by_its_digest_and_must_be_a_file_in_packages()
    {
        Launcher();
        File.WriteAllText(Path.Combine(root, "packages", "AgentBridgeApp-0.3.0-full.nupkg"), "package");

        Assert.True(await VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(sha: "not-a-digest"), "work", false, Answer(0), _ => { }));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("package"u8)).ToLowerInvariant(), Assert.Single(switches).Arguments[8]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VelopackHostUpdates.SwitchedAsync(root, Path.Combine(root, "packages"), Target(file: Path.Combine("..", "x.nupkg")), "work", false, Answer(0), _ => { }));
        Assert.Single(switches);
    }

    [Theory]
    [InlineData(@"C:\AgentBridge\slots\0.1.2-abc\agent-bridge-host.exe", true)]
    [InlineData(@"C:\AgentBridge\current\agent-bridge-host.exe", false)]
    [InlineData(@"C:\slots\current\agent-bridge-host.exe", false)]
    [InlineData(@"C:\AgentBridge\agent-bridge-host.exe", false)]
    [InlineData(null, false)]
    public void Only_a_host_running_from_a_slot_uses_the_slot_locator(string? image, bool slot) =>
        Assert.Equal(slot, VelopackHostUpdates.RunsFromSlot(OperatingSystem.IsWindows() || image is null ? image : image.Replace('\\', '/')));

    // #3441: a press from Home Assistant must not be answered from the shared list a background
    // check would reuse.
    [Fact]
    public async Task A_check_pressed_from_Home_Assistant_asks_past_the_shared_list_and_a_background_check_does_not()
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var github = new FakeGitHub
        {
            Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"2026-11-04T19:00:00Z","assets":[]}]"""),
            },
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, random: () => 0, cdn: false);
        IHostUpdates updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy, discovery);

        Assert.Null(await updates.CheckAsync(CancellationToken.None));
        Assert.Null(await updates.CheckAsync(CancellationToken.None, pressed: false));
        Assert.Equal(1, github.Requests);
        Assert.Null(await updates.CheckAsync(CancellationToken.None, pressed: true));
        Assert.Equal(2, github.Requests);
    }

    // GitHub's own shape, as the API lists releases: the adapter keeps each release's assets, so
    // Velopack finds the channel's feed among them, and leaves pre-releases out when they are off.
    [Theory]
    [InlineData(true, "0.1.602", "Slipgates")]
    [InlineData(false, "0.1.601", "Slipgates")]
    [InlineData(true, "0.1.602", "AgentBridgeApp")]
    [InlineData(false, "0.1.601", "AgentBridgeApp")]
    public async Task A_release_GitHub_lists_is_offered_from_its_channel_feed_and_a_pre_release_only_when_they_are_on(bool prereleases, string offered, string downloadName)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        static string Download(string version, string file) => $"https://github.com/danswett/agent-bridge/releases/download/v{version}/{file}";
        string Release(string version, bool pre, string published) => $$"""
            {"name":"Agent Bridge {{version}}","prerelease":{{(pre ? "true" : "false")}},"published_at":"{{published}}","assets":[
              {"name":"releases.win.json","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/1","browser_download_url":"{{Download(version, "releases.win.json")}}","content_type":"application/json"},
              {"name":"AgentBridgeApp-{{version}}-full.nupkg","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/2","browser_download_url":"{{Download(version, $"AgentBridgeApp-{version}-full.nupkg")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-Setup.exe","browser_download_url":"{{Download(version, $"{downloadName}-win-Setup.exe")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-Portable.zip","browser_download_url":"{{Download(version, $"{downloadName}-win-Portable.zip")}}","content_type":"application/zip"},
              {"name":"{{downloadName}}-win-arm64-Setup.exe","browser_download_url":"{{Download(version, $"{downloadName}-win-arm64-Setup.exe")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-arm64-Portable.zip","browser_download_url":"{{Download(version, $"{downloadName}-win-arm64-Portable.zip")}}","content_type":"application/zip"}]}
            """;
        static string Feed(string version) =>
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"AgentBridgeApp-{{version}}-full.nupkg","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";
        var github = new FakeGitHub();
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"[{Release("0.1.602", true, "2026-11-04T20:00:00Z")},{Release("0.1.601", false, "2026-11-04T19:00:00Z")}]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, random: () => 0, cdn: false);
        var feeds = new FakeDownloads(new()
        {
            [Download("0.1.602", "releases.win.json")] = Feed("0.1.602"),
            [Download("0.1.601", "releases.win.json")] = Feed("0.1.601"),
        });
        var source = new DiscoveredGithubSource(VelopackHostUpdates.Repository, prereleases, discovery, feeds);

        var found = await new UpdateManager(source, null, copy).CheckForUpdatesAsync();

        Assert.Equal(offered, found?.TargetFullRelease.Version.ToString());
        Assert.Equal(1, github.Requests);
    }

    // A list whose releases have a field of the wrong type is GitHub's answer that couldn't be
    // read, backed off and never kept, rather than a JsonException from the cache at every check.
    [Theory]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":{},"assets":[]}]""")]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"soon","assets":[]}]""")]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"assets":{"name":"releases.win.json"}}]""")]
    public async Task A_release_list_with_a_field_the_updater_cannot_read_is_a_failure_backed_off_not_kept(string list)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 20, 0, 0, TimeSpan.Zero));
        var github = new FakeGitHub { Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list) } };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, time, random: () => 0, cdn: false);
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy, discovery);

        var failed = await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => updates.CheckAsync(CancellationToken.None));
        Assert.StartsWith("GitHub's answer to the update check could not be read.", failed.Message);
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => updates.CheckAsync(CancellationToken.None));
        Assert.Equal(1, github.Requests);

        time.Advance(ReleaseDiscovery.FirstBackoff);
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        Assert.Null(await updates.CheckAsync(CancellationToken.None));
        Assert.Equal(2, github.Requests);
    }

    sealed class FakeDownloads(Dictionary<string, string> files) : IFileDownloader
    {
        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes(files[url]));
        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(files[url]);
        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default) =>
            throw new InvalidOperationException("nothing is downloaded here");
    }

    sealed class FakeGitHub : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer = () => new(HttpStatusCode.InternalServerError);
        public int Requests;
        public string? Url;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Url = request.RequestUri?.ToString();
            return Task.FromResult(Answer());
        }
    }

    // #927: the release list from the CDN first while the switch is on, and from GitHub whenever
    // the CDN's can't be trusted. Releases name their feeds under this repository's GitHub releases.
    static string Downloaded(string version, string file) => $"{ReleaseDiscovery.DownloadPrefix}v{version}/{file}";

    static string Listed(string version, string? feed = null, string index = "releases.win.json", bool pre = true) => $$"""
        {"tag_name":"v{{version}}","name":"Agent Bridge {{version}}","draft":false,"prerelease":{{(pre ? "true" : "false")}},"published_at":"2026-11-07T18:00:00Z","assets":[
          {"name":"{{index}}","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/1","browser_download_url":"{{feed ?? Downloaded(version, index)}}","content_type":"application/json"}]}
        """;

    static string ChannelFeed(string version) =>
        $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"AgentBridgeApp-{{version}}-full.nupkg","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";

    static HttpResponseMessage Listing(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    // The CDN's answer, saying how old its copy is, as it must for it to be used.
    static HttpResponseMessage Relayed(string json, TimeSpan age = default)
    {
        var answer = Listing(json);
        answer.Headers.Age = age;
        return answer;
    }

    const string Foreign = "https://example.com/releases.win.json";

    // What an installed copy is offered through the shared source, its feeds served from here:
    // each version's own, and one elsewhere offering 0.1.666, which no trusted list names.
    async Task<string?> OfferedAsync(ReleaseDiscovery discovery, string installed = "0.1.600", bool prereleases = true)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", installed, packages, null, null, null, "win");
        var feeds = new FakeDownloads(new()
        {
            [Downloaded("0.1.599", "releases.win.json")] = ChannelFeed("0.1.599"),
            [Downloaded("0.1.601", "releases.win.json")] = ChannelFeed("0.1.601"),
            [Downloaded("0.1.602", "releases.win.json")] = ChannelFeed("0.1.602"),
            [Downloaded("0.1.603", "releases.win.json")] = ChannelFeed("0.1.603"),
            [Foreign] = ChannelFeed("0.1.666"),
            ["https://github.com/someone/agent-bridge/releases/download/v0.1.666/releases.win.json"] = ChannelFeed("0.1.666"),
            [Downloaded("0.1.665", "releases.win.json")] = ChannelFeed("0.1.666"),
        });
        var source = new DiscoveredGithubSource(VelopackHostUpdates.Repository, prereleases, discovery, feeds, () => installed);
        return (await new UpdateManager(source, null, copy).CheckForUpdatesAsync())?.TargetFullRelease.Version.ToString();
    }

    sealed class FakeWeb : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Cdn = () => new(HttpStatusCode.ServiceUnavailable);
        public Func<HttpResponseMessage> GitHub = () => new(HttpStatusCode.InternalServerError);
        public int CdnRequests;
        public int GitHubRequests;
        public string? CdnUrl;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "releases.slipgates.com")
            {
                Interlocked.Increment(ref CdnRequests);
                CdnUrl = request.RequestUri.AbsoluteUri;
                return Task.FromResult(Cdn());
            }
            Interlocked.Increment(ref GitHubRequests);
            return Task.FromResult(GitHub());
        }
    }

    // The discovery's state file as a machine leaves it when GitHub last answered at that time: the
    // CDN is only read within GithubRevalidateEvery of it, so a test of the CDN says when.
    void GitHubAnsweredAt(DateTimeOffset at)
    {
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), $$"""{"gitHubAnsweredAt":"{{at:O}}"}""");
    }

    static DateTimeOffset AMinuteAgo() => DateTimeOffset.UtcNow.AddMinutes(-1);

    [Fact]
    public async Task With_the_switch_on_the_release_list_is_read_from_the_cdn_first_and_github_is_not_asked()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")},{Listed("0.1.601")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        GitHubAnsweredAt(AMinuteAgo());
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.CdnList, web.CdnUrl);
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
        Assert.Contains(said, line => line.StartsWith("update check: the release list came from the CDN", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_cdn_that_answers_with_anything_but_a_list_falls_back_to_github(HttpStatusCode status)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => new HttpResponseMessage(status), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
        Assert.Contains($"update check: the CDN's release list was not used, as the CDN answered {(int)status}; asking GitHub", said);
    }

    [Fact]
    public async Task A_check_pressed_from_Home_Assistant_re_reads_the_CDN_fresh_and_asks_GitHub_nothing_with_the_CDN_switch_on()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb
        {
            Cdn = () => Relayed($"[{Listed("0.1.601")}]"),
            GitHub = () => Listing("[]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);
        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
        var packages = Path.Combine(root, "packages");
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        web.Cdn = () => Relayed($"[{Listed("0.1.602")}]");
        var feeds = new FakeDownloads(new() { [Downloaded("0.1.602", "releases.win.json")] = ChannelFeed("0.1.602") });
        IHostUpdates updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy, discovery, downloader: feeds);

        Assert.Equal("0.1.602", (await updates.CheckAsync(CancellationToken.None, pressed: true))?.Version);
        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    [Fact]
    public async Task The_switch_is_on_by_default_so_a_discovery_made_without_saying_asks_the_cdn_first()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    // What the relay's Worker answers when it has no copy and GitHub fails: a 502 with a JSON error body.
    [Fact]
    public async Task A_502_from_the_cdn_with_the_relays_error_body_falls_back_to_github()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb
        {
            Cdn = () => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("""{"error":"release list unavailable"}""") },
            GitHub = () => Listing($"[{Listed("0.1.601")}]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
    }

    [Theory]
    [InlineData("<html><body>Bad gateway</body></html>")]
    [InlineData("""{"error":"release list unavailable"}""")]
    public async Task A_200_from_the_cdn_with_a_body_that_is_not_a_release_list_falls_back_to_github(string body)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed(body), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Contains("update check: the CDN's release list was not used, as its list could not be read; asking GitHub", said);
    }

    // The list the relay answered live on 2026-11-07, trimmed to three releases: read by the same
    // checks and the same source the app uses, its asset URLs the canonical GitHub ones.
    [Fact]
    public async Task A_release_list_the_cdn_answered_live_is_used_and_offers_the_newest_release_for_the_win_channel()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var live = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "updates", "cdn-releases-live.json"));
        var web = new FakeWeb { Cdn = () => Relayed(live, TimeSpan.FromSeconds(76)), GitHub = () => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.3000", packages, null, null, null, "win");
        var feeds = new FakeDownloads(new()
        {
            [Downloaded("0.1.3570", "releases.win.json")] = ChannelFeed("0.1.3570"),
            [Downloaded("0.1.3534", "releases.win.json")] = ChannelFeed("0.1.3534"),
            [Downloaded("0.1.3522", "releases.win.json")] = ChannelFeed("0.1.3522"),
        });
        var source = new DiscoveredGithubSource(VelopackHostUpdates.Repository, true, discovery, feeds, () => "0.1.3000");

        var offered = (await new UpdateManager(source, null, copy).CheckForUpdatesAsync())?.TargetFullRelease.Version.ToString();

        Assert.Equal("0.1.3570", offered);
        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    [Theory]
    [InlineData(Foreign)]
    [InlineData("https://github.com/someone/agent-bridge/releases/download/v0.1.666/releases.win.json")]
    [InlineData("https://github.com/danswett/agent-bridge/releases/download/v0.1.665/releases.win.json")]
    public async Task A_cdn_list_naming_a_download_outside_this_projects_github_releases_is_refused_and_github_is_used(string feed)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.666", feed)},{Listed("0.1.601")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_list_older_than_the_version_installed_here_is_refused_and_github_is_used()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.599")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // A failed read, never "nothing newer": an empty list, one cut short, or one with no feed to install from.
    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"tag_name":"v0.1.602","name":"Agent Bridge 0.1.602","draft":false,"prerelease":true,"assets":[]}]""")]
    [InlineData("""[{"tag_name":"v0.1.602","name":"Agent Bridge 0.1.602","draft":false,"prerelease":true,"assets":[""")]
    public async Task An_empty_cut_short_or_uninstallable_list_from_the_cdn_is_a_failed_read_and_github_is_asked(string list)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed(list), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_copy_counts_as_old_as_the_cdn_says_and_does_not_end_githubs_backoff()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(30)) } } };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.True((await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery))).Limited);

        time.Advance(TimeSpan.FromMinutes(5));
        web.Cdn = () => Relayed($"[{Listed("0.1.602")}]", TimeSpan.FromMinutes(3));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal(time.GetUtcNow() - TimeSpan.FromMinutes(3), discovery.FetchedAt);

        // The CDN's copy gone stale and the CDN down: GitHub's refusal still holds, unasked.
        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.True((await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery))).Limited);
        Assert.Equal((3, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task With_the_switch_off_the_cdn_is_never_asked()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: false);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6711939053: a copy of unknown age could be any age, so it is not used.
    [Fact]
    public async Task A_cdn_list_that_does_not_say_how_old_it_is_is_not_used_and_github_is_asked()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Listing($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Contains("update check: the CDN's release list was not used, as the CDN didn't say how old its copy is; asking GitHub", said);
    }

    // Review 6711939053: judged by what this machine's channel would be offered, not by the newest
    // tag anywhere: a forged newer release carrying only another channel's index, beside a genuine
    // older Windows one, is a list that would take this machine back.
    [Fact]
    public async Task A_cdn_list_whose_newest_release_carries_only_another_channels_feed_is_refused_below_githubs_last_list()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => Listing($"[{Listed("0.1.602")},{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.999", index: "releases.linux.json")},{Listed("0.1.601")}]");
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 2), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6711939053: only GitHub's own list sets the floor, so a relay's list naming a release
    // GitHub doesn't have (its feed can't be read, so the check fails) can't make later genuine
    // relay lists look old.
    [Fact]
    public async Task A_forged_newer_release_from_the_cdn_does_not_make_its_later_genuine_lists_look_old()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.999")},{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        await Assert.ThrowsAnyAsync<Exception>(() => OfferedAsync(discovery));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.602")},{Listed("0.1.601")}]");
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6712185589: a list kept from the relay is judged again for each caller. One a
    // pre-release caller took (a pre-release above GitHub's floor, beside an older stable release)
    // would take a stable caller below the stable floor GitHub set.
    [Fact]
    public async Task A_cdn_list_kept_for_a_pre_release_check_is_not_served_to_a_stable_check_below_githubs_floor()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => Listing($"[{Listed("0.1.602", pre: false)},{Listed("0.1.601", pre: false)}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery, prereleases: false));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.603")},{Listed("0.1.601", pre: false)}]");
        Assert.Equal("0.1.603", await OfferedAsync(discovery));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);

        Assert.Equal("0.1.602", await OfferedAsync(discovery, prereleases: false));
        Assert.Equal((2, 2), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6712407884: a kept relay copy is judged by its age when it is served, not only when
    // it was fetched, so one taken just under the hour isn't served past it.
    [Fact]
    public async Task A_kept_cdn_copy_is_served_until_it_is_an_hour_old_and_not_after()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]", TimeSpan.FromMinutes(58)), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // The relay says how old its copy is, so a compromised one could serve an old but valid list with
    // Age 0 for ever: GitHub must answer at least every GithubRevalidateEvery, whatever the relay says.
    [Fact]
    public async Task A_stale_but_valid_cdn_list_served_with_age_zero_is_not_used_past_the_deadline_and_github_is_asked()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.603")},{Listed("0.1.602")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, log: said.Add);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        time.Advance(TimeSpan.FromHours(5));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));

        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal("0.1.603", await OfferedAsync(discovery));

        Assert.Equal((2, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
        Assert.Contains("update check: GitHub is asked first, as it has not answered here in the last 6 hours, and the CDN is the fallback if it refuses; asking GitHub", said);

        // GitHub answering starts the window again: the relay is read once more.
        web.Cdn = () => Relayed($"[{Listed("0.1.603")}]");
        time.Advance(ReleaseDiscovery.Interval);
        Assert.Equal("0.1.603", await OfferedAsync(discovery));
        Assert.Equal((3, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_answer_never_moves_the_time_github_last_answered()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        var seeded = time.GetUtcNow().AddHours(-5);
        GitHubAnsweredAt(seeded);
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        time.Advance(ReleaseDiscovery.Interval);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName)));
        Assert.Equal(seeded, saved.RootElement.GetProperty("gitHubAnsweredAt").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("in the future")]
    [InlineData("unreadable")]
    public async Task A_time_github_last_answered_that_is_missing_unreadable_or_in_the_future_counts_as_expired_and_github_is_asked(string kept)
    {
        switch (kept)
        {
            case "in the future": GitHubAnsweredAt(DateTimeOffset.UtcNow.AddHours(1)); break;
            case "unreadable":
                Directory.CreateDirectory(Path.Combine(root, "app"));
                File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), """{"gitHubAnsweredAt":"soon"}""");
                break;
        }
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task Past_the_deadline_with_github_failing_the_check_fails_as_a_github_failure_does_and_no_cdn_list_is_used()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow() - ReleaseDiscovery.GithubRevalidateEvery + TimeSpan.FromMinutes(2));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        // The relay's list is still fresh here, and the relay still answering, but GitHub is due.
        time.Advance(TimeSpan.FromMinutes(3));
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));

        // GitHub's backoff holds as it does today: not asked again, and still not the relay.
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // Only GitHub's answer to its list for this repository renews the deadline, not one for any other address.
    [Fact]
    public async Task A_github_answer_for_some_other_address_does_not_renew_the_deadline()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);
        await discovery.ReleasesAsync("https://api.github.com/repos/someone/else/releases?per_page=10&page=1", body => body, CancellationToken.None);
        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 2), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_state_file_that_becomes_unreadable_forgets_when_github_last_answered_and_github_is_asked()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), "not json");
        time.Advance(ReleaseDiscovery.Interval);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_feed_txt_wins_over_the_cdn_and_github()
    {
        var feed = Directory.CreateDirectory(Path.Combine(root, "releases")).FullName;
        File.WriteAllText(Path.Combine(feed, "releases.win.json"), ChannelFeed("0.1.605"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "app")).FullName, "feed.txt"), feed);
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { }, copy, discovery);

        Assert.Equal("0.1.605", (await updates.CheckAsync(CancellationToken.None))?.Version);

        Assert.Equal((0, 0), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public void Pre_releases_follow_the_apps_setting_for_the_profile_read_as_the_app_reads_it()
    {
        var updates = new VelopackHostUpdates(root, "work", () => { }, _ => { });
        Assert.True(updates.Prereleases());
        var file = Path.Combine(root, "app", "work-settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"prereleases": false}""");
        Assert.False(updates.Prereleases());
        File.WriteAllText(file, """{"Prereleases": false}""");
        Assert.False(updates.Prereleases());
        File.WriteAllText(file, """{"prereleases": true}""");
        Assert.True(updates.Prereleases());
        File.WriteAllText(file, "not json");
        Assert.True(updates.Prereleases());
        // Another profile's choice is its own.
        File.WriteAllText(Path.Combine(root, "app", "default-settings.json"), """{"prereleases": false}""");
        File.WriteAllText(file, "{}");
        Assert.True(updates.Prereleases());
    }

    [Fact]
    public async Task A_feed_that_is_configured_but_cannot_be_read_fails_the_check_rather_than_falling_back_to_github()
    {
        // A file another process holds without sharing: Windows refuses the read; elsewhere such
        // locks are only advisory.
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(Path.Combine(root, "app"));
        var feed = Path.Combine(root, "app", "feed.txt");
        File.WriteAllText(feed, Path.Combine(root, "releases"));
        var updates = new VelopackHostUpdates(root, "default", () => { }, _ => { });
        using (new FileStream(feed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => updates.CheckAsync(CancellationToken.None));
            Assert.Null(updates.ReleasesUrl);
        }
    }
}
