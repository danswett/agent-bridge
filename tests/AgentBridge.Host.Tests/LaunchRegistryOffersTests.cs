using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class LaunchRegistryOffersTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task New_launch_options_keep_profiles_and_workspaces_without_discovering_resumable_sessions()
    {
        locator.Installed["agency"] = @"C:\fake\agency.cmd";
        agency.Profiles = "Profiles:\n  worker\n";
        var scans = 0;
        agency.OnSessions = () => Interlocked.Increment(ref scans);
        var launcher = Launcher(Config(c => c with { Workspaces = [new("repo", app, true)] }));
        var offered = await launcher.NewLaunchOptionsAsync();
        Assert.Null(offered.ResumablePending);
        Assert.Empty(offered.Resumable);
        Assert.Equal(0, Volatile.Read(ref scans));
        Assert.Contains("worker", offered.Agents.Single(a => a.Id == "agency").Profiles!);
        Assert.True(Assert.Single(offered.Workspaces).Isolate);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_launch_options_stop_cancelled_discovery_before_any_further_lookup(bool duringLookup)
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        locator.Finding = () => { calls++; cancellation.Cancel(); };
        if (!duringLookup) { cancellation.Cancel(); }
        var launcher = Launcher(Config());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.NewLaunchOptionsAsync(cancellation.Token));
        Assert.Equal(duringLookup ? 1 : 0, calls);
    }

    [Fact]
    public async Task Native_readiness_preserves_the_existing_folder_trust_busy_hold_without_a_relay()
    {
        starter.Registers = false;
        var launcher = Launcher(Config());
        Assert.True(launcher.RegistryLaunchReady);
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "\u276f 1. Yes",
            "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var first = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App", Prompt = "fixture" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Outcome);
        Assert.NotNull((await launcher.OptionsAsync()).Busy);
        Assert.False(launcher.RegistryLaunchReady);
        screens.Rows = CopilotReady;
        starter.Register(Assert.Single(starter.Specs));
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchReady));
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task Discovery_never_stalls_publication_and_pending_or_expired_offers_are_unavailable()
    {
        var time = new FakeTimeProvider();
        var launcher = Launcher(Config(), time: time);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.RegistryMetadataCommitted += () => committed.TrySetResult();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        locator.Finding = () => { Interlocked.Increment(ref calls); entered.TrySetResult(); release.Wait(); };
        JsonElement record = default;
        var publisher = new FleetPublisher(source, "machine", launchOffers: launcher.RegistryLaunchOffers);
        var publish = Task.Run(() => publisher.PublishAsync((value, _) => { record = value; return Task.CompletedTask; }, relaySupportsLaunchOffers: true));
        try
        {
            await entered.Task.WaitAsync(Patience);
            await publish.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(record.GetProperty("launch").GetProperty("launchRequest").GetBoolean());
            time.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(launcher.RegistryLaunchOffers().Agents);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); await publish.WaitAsync(Patience); }
        await committed.Task.WaitAsync(Patience);
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchOffers().Agents.Count > 0));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(launcher.RegistryLaunchOffers().LaunchRequest);
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchOffers().Agents.Count > 0));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Discovery_failures_are_reported_without_private_details_or_immediate_retry()
    {
        var time = new FakeTimeProvider();
        var calls = 0;
        locator.Finding = () => { Interlocked.Increment(ref calls); throw new IOException("private executable path"); };
        var launcher = Launcher(Config(), time: time);
        Assert.False(launcher.RegistryLaunchOffers().LaunchRequest);
        await WaitAsync(() =>
        {
            Assert.False(launcher.RegistryLaunchOffers().LaunchRequest);
            return Task.FromResult(logged.Any(line => line.Contains("fleet launch offers: discovery failed", StringComparison.Ordinal)));
        });
        Assert.Equal(1, calls);
        Assert.DoesNotContain("private", string.Join("|", logged));
        locator.Finding = null;
        time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchOffers().Agents.Count > 0));
    }

    [Fact]
    public async Task Registry_offers_reuse_installed_tuning_and_only_isolated_pathless_labels_without_history_or_profiles()
    {
        var time = new FakeTimeProvider();
        locator.Installed["agency"] = @"C:\fake\agency.cmd";
        var launcher = Launcher(Config(c => c with
        {
            Workspaces = [new("repo", app, true), new("shared", api, false), new(@"C:\private", elsewhere, true),
                new("gone", System.IO.Path.Combine(app, "missing"), true)],
        }), time: time);
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchOffers().Agents.Count > 0));
        var offer = launcher.RegistryLaunchOffers();
        Assert.Equal("copilot", Assert.Single(offer.Agents).Id);
        Assert.Equal("repo", Assert.Single(offer.Workspaces).Label);
        var json = JsonSerializer.SerializeToElement(offer, ProtocolJson.Options);
        Assert.True(FleetLaunchOffers.Valid(json));
        Assert.DoesNotContain(app, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
        probe.Reason = "private legacy conflict";
        time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchOffers() is { Agents.Count: > 0, LaunchRequest: false }));
        var system = Launcher(Config(c => c with { Workspaces = [new("system", app, true)] }), systemDirectory: _ => true);
        await WaitAsync(() => Task.FromResult(system.RegistryLaunchOffers().Agents.Count > 0));
        Assert.Empty(system.RegistryLaunchOffers().Workspaces);
        Assert.Empty(starter.Specs);
    }
}
