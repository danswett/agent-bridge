using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The Settings page over a host on a real pipe: signing in, the host's settings, the switches
// that install things, restarting and updating. Task Scheduler, processes, the Run entry and
// Velopack are fakes.
[Trait("Category", "Network")]
public sealed partial class SettingsTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly Updater updater = new();
    readonly AtSignIn atSignIn = new();
    readonly HoldingDispatcher ui = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "abs-" + Guid.NewGuid().ToString("N")[..8]);
    AppPreferences prefs = new();
    HostConnection connection = null!;
    SettingsViewModel settings = null!;
    HostManager manager = null!;

    sealed class Updater : IUpdater
    {
        public Action? OnApply;
        public Exception? CheckFails;
        public Exception? ApplyFails;
        public Exception? DownloadFails;
        public bool Applied;
        public string? Found = "0.2.0";
        public string? Ready { get; set; }
        public string? InstalledVersion => "0.1.0";
        public string? SkippedPrerelease { get; set; }
        public string Source { get; set; } = "";
        public Task<string?> CheckAsync() => CheckFails is { } e ? Task.FromException<string?>(e) : Task.FromResult(Found);
        // The percentages a download reports, as Velopack's do; by default only its end.
        public int[] Steps = [100];
        public Task DownloadAsync(Action<int> progress)
        {
            if (DownloadFails is { } e) { return Task.FromException(e); }
            foreach (var p in Steps) { progress(p); }
            Ready = "0.2.0";
            return Task.CompletedTask;
        }
        public void ApplyAndRestart(string version, Action? handedOver = null)
        {
            OnApply?.Invoke();
            if (ApplyFails is { } e) { throw e; }
            if (Ready != version) { throw new InvalidOperationException($"{version} is no longer the update downloaded"); }
            Applied = true;
            handedOver?.Invoke();
        }
    }

    sealed class AtSignIn : IAppAtSignIn
    {
        public List<bool> Sets { get; } = [];
        public bool Enabled { get; set; }
        public void Set(bool on) { Sets.Add(on); Enabled = on; }
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        // A host asked to stop goes, as the real one does.
        host.StopsWhenAsked();
        host.Capabilities.Add(HostOps.AgentSetupCapability);
        host.Capabilities.Add(HostOps.AgentInstallCapability);
        host.Capabilities.Add(HostOps.AgentVerificationCapability);
        host.Capabilities.Add(LaunchProtocol.Capability);
        host.Capabilities.Add(HostOps.AgentSignInCapability);
        host.Capabilities.Add(HostOps.WorkspacesCapability);
        host.Start();
        connection = host.Connect(ui);
        // Start and stop timeouts on a clock that never moves, as in AutoUpdaterTests: they wait
        // for the fake host however slow the runner (#425, #909). No test here needs one to run out.
        manager = new HostManager(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(2),
            Poll = TimeSpan.FromMilliseconds(50),
            // No machine's real processes: the package is what a test says it is.
            PackageHosts = () => [],
            Elevated = () => false,
            Time = new FakeTimeProvider(Make.T0),
        };
        settings = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }

    Task Connected() => Wait.UntilAsync(() => settings.HostRunning && connection.Status is not null, "the connection");

    // #759 W7: the order-sync switch is the connected account's choice; none connected sets nothing, and the old global one is no one's.
    [Fact]
    public void The_order_sync_switch_is_the_connected_accounts_choice()
    {
        var roaming = new OrderRoaming(new SessionOrder(null), new FakeTimeProvider(Make.T0), () => true, () => { });
        settings.FollowRoaming(roaming);
        settings.PreferencesChanged += () => roaming.SetOptedIn(settings.SyncOrderAccounts);
        settings.SyncOrder = true;
        Assert.Equal((false, false, true), (settings.SyncOrder, settings.CanSyncOrder, prefs.SyncOrderAccounts is null));
        var relay = new RelayAccountRecords(() => null);
        roaming.Connected(relay, null, "A");
        settings.SyncOrder = true;
        Assert.Equal((true, true, true), (settings.SyncOrder, roaming.Enabled, prefs.SyncOrderAccounts!.SequenceEqual(["A"])));
        roaming.Connected(relay, null, "B");
        Assert.Equal((false, false, true), (settings.SyncOrder, roaming.Enabled, settings.CanSyncOrder));
        roaming.Connected(relay, null, "A");
        Assert.Equal((true, true), (settings.SyncOrder, roaming.Enabled));
        var old = Path.Combine(app, "old-prefs.json");
        File.WriteAllText(old, """{"syncOrder":true,"toasts":false}""");
        Assert.Equal((true, false), (AppPreferences.Load(old).SyncOrderAccounts is null, AppPreferences.Load(old).Toasts));
    }

    [Theory]
    [InlineData("", "Agent title", "Agent title")]
    [InlineData(" \t", "Agent title", "Agent title")]
    [InlineData(null, "", "Untitled session")]
    [InlineData(" ", " \t", "Untitled session")]
    [InlineData("Display title", "Agent title", "Display title")]
    public async Task Send_history_uses_the_same_whitespace_aware_titles_as_session_cards(string? display, string title, string expected)
    {
        await Connected();
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await host.SendAsync(Events.SessionUpsert, Make.Session("history-title") with { DisplayTitle = display, Title = title });
        await Wait.UntilAsync(() => main.Sessions.Any(c => c.Id == "history-title"), "the history session");
        Assert.Equal(expected, main.Sessions.Single(c => c.Id == "history-title").Title);
        Assert.Equal($"{expected} on Test PC", settings.SendHistory.NameFor("host-id/history-title"));
    }

    [Fact]
    public async Task Send_history_keeps_local_session_and_script_names_when_the_host_disconnects()
    {
        await Connected();
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await host.SendAsync(Events.SessionUpsert, Make.Session("history-local") with { Title = "Local builder" });
        await Wait.UntilAsync(() => main.Sessions.Any(c => c.Id == "history-local"), "the local history session");
        Assert.Equal("Local builder on Test PC", settings.SendHistory.NameFor("host-id/history-local"));
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "the disconnected host");
        Assert.Null(connection.Hello);
        Assert.Equal("host-id", main.LocalMachineId);
        Assert.Contains("Local builder on ", settings.SendHistory.NameFor("agent:host-id/history-local"));
        Assert.DoesNotContain("unknown machine", settings.SendHistory.NameFor("script:host-id/dispatcher"));
    }

    [Fact]
    public async Task Send_history_names_machines_retained_only_in_the_offline_roster()
    {
        await Connected();
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        main.OfflineMachines.Add(new(new("offline-id", "Offline build PC", "host", Make.T0), (_, _) => Task.FromResult<string?>(null), TimeProvider.System));
        main.OfflineMachines.Add(new(new("host-id", "Stale name", "host", Make.T0), (_, _) => Task.FromResult<string?>(null), TimeProvider.System));
        Assert.DoesNotContain(main.AllMachines, m => m.Key == "offline-id");
        Assert.Equal("Session no longer in roster on Offline build PC", settings.SendHistory.NameFor("offline-id/ended-session"));
        Assert.Equal("Script dispatcher on Offline build PC", settings.SendHistory.NameFor("script:offline-id/dispatcher"));
        Assert.Equal("Script dispatcher on Test PC", settings.SendHistory.NameFor("script:host-id/dispatcher"));
        main.OfflineMachines.Clear();
        Assert.Equal("Script dispatcher on an unknown machine", settings.SendHistory.NameFor("script:offline-id/dispatcher"));
    }

    [Fact]
    public async Task The_reply_Return_choice_is_local_persisted_and_updates_existing_cards_at_once()
    {
        await Connected();
        var card = new SessionCardViewModel(Make.Session(), new CardContext
        {
            Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null),
            Capabilities = () => connection.Capabilities, ReturnSends = () => prefs.ReturnSends,
        });
        var changed = new List<string?>();
        card.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        settings.PreferencesChanged += card.CapabilitiesChanged;
        try
        {
            Assert.Equal(0, settings.ReplyReturnIndex);
            Assert.Equal("Send (Ctrl+Enter)", card.ReplySendTooltip);
            settings.ReplyReturnIndex = 1;
            Assert.True(card.ReplyReturnSends(false, false, false));
            Assert.Equal("Send (Enter)", card.ReplySendTooltip);
            Assert.Contains("", changed);
            var file = Path.Combine(app, "reply-preferences.json");
            prefs.Save(file);
            prefs = AppPreferences.Load(file);
            Assert.Equal(1, settings.ReplyReturnIndex);
            settings.ReplyReturnIndex = 0;
            Assert.False(prefs.ReturnSends);
            Assert.Equal("Send (Ctrl+Enter)", card.ReplySendTooltip);
            Assert.DoesNotContain(host.Received, r => r.Op == HostOps.Settings);
        }
        finally { settings.PreferencesChanged -= card.CapabilitiesChanged; card.Detach(); }
    }

    static LaunchOptions VerificationOptions() => new()
    {
        Agents = [new LaunchAgent { Id = "agency", Label = "Agency", Kind = AgentKind.Copilot, Profiles = ["work"] }],
        Workspaces = [new LaunchWorkspace { Label = "approved", Path = @"C:\src\approved", Isolate = true }],
        Defaults = new LaunchDefaults { Agent = "agency", Workspace = "approved", Permissions = LaunchProtocol.AllowAll },
    };

    static AgentVerificationReport VerificationReport(string request, VerificationState state)
    {
        var now = DateTimeOffset.UtcNow;
        var check = new ReadinessCheck(ReadinessState.Unknown, "Still observing this exact test session.");
        return new(request, "agency", "approved", "work", state, "Current host run only.", now, now,
            check, check, check, check, Session: "test-session");
    }

    async Task<VerificationSelection> PickVerificationAsync()
    {
        await Connected();
        await settings.LoadVerificationChoicesAsync();
        settings.VerificationAgent = Assert.Single(settings.VerificationAgents);
        settings.VerificationWorkspace = Assert.Single(settings.VerificationWorkspaces);
        settings.VerificationProfile = settings.VerificationProfiles.Single(p => p.Value == "work");
        return settings.CaptureVerificationSelection();
    }

    // B2 (#7697): Load choices shares the host's launch.options cache with the Launch page: asked again only once a notice names a change.
    [Fact]
    public async Task Verification_choices_come_from_the_hosts_kept_answer_while_it_announces_its_changes()
    {
        host.Capabilities.Add(LaunchProtocol.Notice);
        host.On(LaunchProtocol.Options, _ => VerificationOptions());
        await Connected();
        await host.SendAsync(Events.HelloChanged, new { });
        await Wait.UntilAsync(() => connection.Can(LaunchProtocol.Notice), "the notices");
        // A connect-time gap or reconnect can overtake the first answer, which then rightly asks again; count from a fresh one.
        for (var tries = 0; tries < 50; tries++)
        {
            await settings.LoadVerificationChoicesAsync();
            if (connection.LaunchOptionsCache.Fresh(true)) break;
            await Task.Delay(100);
        }
        Assert.True(connection.LaunchOptionsCache.Fresh(true), "a fresh launch.options answer");
        var asked = OptionsAsked();
        await settings.LoadVerificationChoicesAsync();
        Assert.Equal(asked, OptionsAsked());
        Assert.Single(settings.VerificationAgents);

        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 2 });
        await Wait.UntilAsync(() => !connection.LaunchOptionsCache.Fresh(true), "the notice");
        await settings.LoadVerificationChoicesAsync();
        Assert.True(OptionsAsked() > asked, "the notice should make Load choices ask again");

        int OptionsAsked() => host.Received.Count(r => r.Op == LaunchProtocol.Options);
    }

    [Fact]
    public async Task A_new_test_requires_explicit_picks_and_a_confirmation_of_the_exact_folder_and_profile()
    {
        host.On(LaunchProtocol.Options, _ => VerificationOptions());
        host.On(HostOps.AgentsVerify, data =>
        {
            var request = data.Deserialize<AgentVerificationRequest>(ProtocolJson.Options)!;
            var report = VerificationReport(request.Request, VerificationState.Running);
            host.Status = host.Status with { AgentVerifications = [report] };
            return report;
        });
        await Connected();
        await settings.LoadVerificationChoicesAsync();
        Assert.False(settings.CanRunVerification);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify);
        settings.VerificationAgent = Assert.Single(settings.VerificationAgents);
        Assert.False(settings.CanRunVerification);
        settings.VerificationWorkspace = Assert.Single(settings.VerificationWorkspaces);
        settings.VerificationProfile = settings.VerificationProfiles.Single(p => p.Value == "work");
        var consent = settings.CaptureVerificationSelection();
        Assert.Contains(@"C:\src\approved", consent.Consent, StringComparison.Ordinal);
        Assert.Contains("paid usage", consent.Consent, StringComparison.Ordinal);
        Assert.Contains("Standard permission prompts", consent.Consent, StringComparison.Ordinal);
        Assert.Contains("work", consent.Consent, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify);

        await settings.RunVerificationAsync(consent);
        Assert.Null(settings.Error);
        var sent = Assert.Single(host.Received, r => r.Op == HostOps.AgentsVerify).Data
            .Deserialize<AgentVerificationRequest>(ProtocolJson.Options)!;
        Assert.True(sent.Confirmed);
        Assert.True(Guid.TryParseExact(sent.Request, "D", out _));
        Assert.Equal(("agency", "approved", "work"), (sent.Agent, sent.Workspace, sent.Profile));
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "current verification report");
        Assert.Equal("1 Running", settings.VerificationSummary);
        Assert.True(Assert.Single(settings.Verifications).CanStopObserving);
        Assert.False(settings.CanRunVerification);
        Assert.DoesNotContain(host.Received, r => r.Op == LaunchProtocol.Launch);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("isolate")]
    [InlineData("profile")]
    [InlineData("host")]
    public async Task Choices_changed_after_consent_never_open_a_test_in_a_different_context(string changed)
    {
        var options = VerificationOptions();
        host.On(LaunchProtocol.Options, _ => options);
        var consent = await PickVerificationAsync();
        options = changed switch
        {
            "path" => options with { Workspaces = [options.Workspaces[0] with { Path = @"C:\different" }] },
            "isolate" => options with { Workspaces = [options.Workspaces[0] with { Isolate = false }] },
            "profile" => options with { Agents = [options.Agents[0] with { Profiles = ["other"] }] },
            _ => options,
        };
        if (changed == "host") { consent = consent with { Host = "a-replaced-host" }; }
        await settings.RunVerificationAsync(consent);
        Assert.NotNull(settings.Error);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify);
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("restart")]
    public async Task Becoming_unavailable_while_the_consent_dialog_is_open_blocks_the_test(string reason)
    {
        host.On(LaunchProtocol.Options, _ => VerificationOptions());
        var consent = await PickVerificationAsync();
        host.Status = reason == "read-only" ? host.Status with { ReadOnly = "legacy owner is active" }
            : host.Status with { RestartRequired = true };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => !settings.CanRunVerification, "verification blocked");
        await settings.RunVerificationAsync(consent);
        Assert.NotNull(settings.Error);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify);
    }

    [Fact]
    public async Task Reconnect_recovers_host_reports_but_a_new_host_never_inherits_a_success_or_approval()
    {
        host.On(LaunchProtocol.Options, _ => VerificationOptions());
        var consent = await PickVerificationAsync();
        var report = VerificationReport(Guid.NewGuid().ToString("D"), VerificationState.Verified);
        host.Status = host.Status with { AgentVerifications = [report] };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "host verification");
        Assert.Contains("Verified", Assert.Single(settings.Verifications).State, StringComparison.Ordinal);
        Assert.Equal("1 Verified", settings.VerificationSummary);
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "disconnected");
        Assert.Empty(settings.Verifications);
        Assert.Equal("No current-host results", settings.VerificationSummary);
        host.Start();
        connection.RetryNow();
        await Connected();
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "recovered verification");
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "disconnected again");
        host.Status = host.Status with { StartedAt = host.Status.StartedAt.AddSeconds(1), AgentVerifications = null };
        host.Start();
        connection.RetryNow();
        await Connected();
        Assert.Empty(settings.Verifications);
        Assert.False(settings.CanRunVerification);
        await settings.RunVerificationAsync(consent);
        Assert.NotNull(settings.Error);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify);
    }

    [Fact]
    public async Task Stopping_a_recovered_test_only_stops_observing_the_same_host_request()
    {
        await Connected();
        var request = Guid.NewGuid().ToString("D");
        host.Status = host.Status with { AgentVerifications = [VerificationReport(request, VerificationState.Running)] };
        host.On(HostOps.AgentsVerifyCancel, data =>
        {
            Assert.Equal(request, data.Deserialize<AgentVerificationCancel>(ProtocolJson.Options)!.Request);
            var report = VerificationReport(request, VerificationState.Cancelled);
            host.Status = host.Status with { AgentVerifications = [report] };
            return report;
        });
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "recovered running test");
        await settings.CancelVerificationAsync(Assert.Single(settings.Verifications).Request);
        Assert.Null(settings.Error);
        await Wait.UntilAsync(() => !Assert.Single(settings.Verifications).CanStopObserving, "observation stopped");
        Assert.Contains("was not closed", settings.VerificationActionStatus, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Received, r => r.Op == HostOps.AgentsVerify || r.Op == LaunchProtocol.Launch || r.Op == Ops.SessionStop);
    }

    [Theory]
    [InlineData(VerificationState.Verified)]
    [InlineData(VerificationState.Unknown)]
    [InlineData(VerificationState.Running)]
    public async Task A_racing_or_unrecognized_cancel_result_never_claims_observation_was_cancelled(VerificationState state)
    {
        await Connected();
        var request = Guid.NewGuid().ToString("D");
        host.Status = host.Status with { AgentVerifications = [VerificationReport(request, VerificationState.Running)] };
        host.On(HostOps.AgentsVerifyCancel, _ =>
        {
            var report = VerificationReport(request, state);
            host.Status = host.Status with { AgentVerifications = [report] };
            return report;
        });
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "running verification");
        await settings.CancelVerificationAsync(request);
        Assert.DoesNotContain("Observation stopped.", settings.VerificationActionStatus, StringComparison.Ordinal);
        if (state == VerificationState.Verified)
        {
            Assert.Null(settings.Error);
            Assert.Contains("already ended", settings.VerificationActionStatus, StringComparison.Ordinal);
        }
        else { Assert.Contains("did not confirm", settings.Error, StringComparison.Ordinal); }
    }

    // The host's status as the test sets it, seen by the app. The app may have read the status before
    // the test set it (on Linux its socket connects at once), so it is sent as the host would.
    async Task ConnectedWith(HostStatus status)
    {
        host.Status = status;
        await Connected();
        var before = TestUi.Read(() => connection.Status);
        await host.SendAsync(HostOps.StatusEvent, status);
        // Matching subscribe values do not prove this event has reached the UI.
        await Wait.UntilAsync(() => !ReferenceEquals(connection.Status, before)
            && Equals(connection.Status?.Settings, status.Settings), "the host's status event");
    }

    [Fact]
    public async Task Status_setup_waits_for_its_event_to_be_applied_even_when_the_settings_already_match()
    {
        await Connected();
        var status = connection.Status!;
        ui.Hold();
        Task? setup = null;
        try
        {
            setup = ConnectedWith(status);
            await Wait.UntilAsync(() => host.EventsSent.Any(e => e.Name == HostOps.StatusEvent), "the status event sent");
            await connection.HostHasAllAsync();
            await Wait.UntilAsync(() => ui.QueuedCount > 0, "the queued status event");

            Assert.False(setup.IsCompleted);
        }
        finally
        {
            ui.Release();
            if (setup is not null) { await setup; }
        }
    }

    // As the host does: answers host.settings with what it saved, which its status says from then
    // on when read; its status event is sent only when a test sends it.
    void Saves(Func<System.Text.Json.JsonElement, HostSettingsView> save) => host.On(HostOps.Settings, d =>
    {
        var saved = save(d);
        host.Status = host.Status with { Settings = saved };
        return new SettingsResult(saved, false);
    });

    static AgentReadinessReport Readiness(string version) => new(Make.T0,
    [
        new("claude", "Claude", "fixture-home", "claude.exe", version,
            new(ReadinessState.Working, "Executable found."),
            new(ReadinessState.Working, $"Version {version}"),
            new(ReadinessState.NeedsAction, "Explicit hook setup is required."),
            new(ReadinessState.Unknown, "Sign-in has not been verified."),
            new(ReadinessState.Unknown, "Trust and a new session have not been verified."),
            HookSetup: HookSetupState.NotSetUp),
    ]);

    [Fact]
    public async Task CLI_installation_sends_explicit_consent_and_preserves_the_result_if_the_readiness_recheck_fails()
    {
        await Connected();
        host.On(HostOps.AgentsInstall, d =>
        {
            var request = d.Deserialize<AgentInstallRequest>(ProtocolJson.Options)!;
            Assert.Equal("claude", request.Agent);
            Assert.True(request.AcceptAgreements);
            return new AgentInstallResult(true, "Fixture executable installed; sign-in is still unverified.", "fixture.exe");
        });
        host.On(HostOps.AgentsRefresh, _ => throw new InvalidOperationException("fixture readiness failure"));
        await settings.InstallAgentAsync("claude");
        Assert.Contains("Fixture executable installed", settings.AgentInstallStatus);
        Assert.Contains("fixture readiness failure", settings.Error);
        Assert.False(settings.AgentInstallInProgress);
        Assert.False(settings.Busy);
        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.Empty(host.Sent(HostOps.AgentsSetup));
        Assert.Empty(host.Sent(HostOps.SignIn));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CLI_sign_in_sends_person_confirmation_but_does_not_mark_authentication_or_trust_verified(bool opened)
    {
        await Connected();
        host.Status = host.Status with { Agents = Readiness("1.2.3") };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        Assert.True(Assert.Single(settings.Agents).CanSignIn);
        host.On(HostOps.AgentsSignIn, d =>
        {
            var request = d.Deserialize<AgentSignInRequest>(ProtocolJson.Options)!;
            Assert.Equal("claude", request.Agent);
            Assert.True(request.Confirmed);
            return new AgentSignInResult(opened, "Fixture sign-in window outcome; account access remains unverified.");
        });
        await settings.SignInAgentAsync("claude");
        Assert.Contains("account access remains unverified", settings.AgentSignInStatus);
        Assert.Equal(!opened, settings.HasError);
        Assert.Contains("Sign-in has not been verified", Assert.Single(settings.Agents).Checks);
        Assert.Empty(host.Sent(HostOps.SignIn));
        Assert.Empty(host.Sent(HostOps.AgentsSetup));
        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.False(settings.Busy);
    }

    [Fact]
    public async Task Cancelling_installation_does_not_clear_busy_before_the_installer_returns()
    {
        await Connected();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            entered.SetResult();
            await stopped.Task;
            return new AgentInstallResult(false, "Fixture cancellation completed.");
        });
        host.On(HostOps.AgentsInstallCancel, _ => new { cancellationRequested = true });
        host.On(HostOps.AgentsRefresh, _ => Readiness("1.2.3"));
        var pending = settings.InstallAgentAsync("claude");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(settings.AgentInstallInProgress);
            await settings.CancelAgentInstallAsync();
            Assert.Single(host.Sent(HostOps.AgentsInstallCancel));
            Assert.True(settings.Busy);
            Assert.False(settings.CanInstallAgents);
            Assert.False(pending.IsCompleted);
        }
        finally { stopped.TrySetResult(); }
        await pending;
        Assert.Contains("cancellation completed", settings.AgentInstallStatus);
        Assert.True(settings.HasError);
        Assert.False(settings.Busy);
    }

    [Fact]
    public async Task A_CLI_installation_says_installing_on_its_row_then_why_it_failed_and_offers_install_cli_again()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(Make.T0, [Agent("claude", "Claude Code", ReadinessState.NeedsAction, installation: ReadinessState.Missing, hooksDetail: NoRecordIntakeOff)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        Assert.Equal(("Not installed", true), (settings.Agents.Single().Installation, settings.Agents.Single().CanInstall));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string failed = "Windows Package Manager exited with code 0x8A15000F. Check network access, package policy and required runtime approvals, then check agents again. Partial installations were not removed.";
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            entered.SetResult();
            await finish.Task;
            host.Status = host.Status with { AgentInstallation = new AgentInstallProgress("claude", false, failed) };
            return new AgentInstallResult(false, failed);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        var pending = settings.InstallAgentAsync("claude");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var installing = settings.Agents.Single();
            Assert.Equal("Installing…", installing.Installation);
            Assert.True(installing.Installing);
            // Install CLI stays pressed and focusable, with Cancel beside it (ui.md §9.1 A4).
            Assert.True(installing.InstallEnabled);
            Assert.False(installing.CanInstall);
            Assert.Equal("Cancel CLI installation", installing.CancelInstallName);
            // Named for the product, and busy by its item status, never a toggle's pressed state.
            Assert.Equal(("Install CLI for Claude Code", "Installing…"), (installing.InstallName, installing.InstallItemStatus));
        }
        finally { finish.TrySetResult(); }
        await pending;
        Assert.True(settings.HasError);

        await Wait.UntilAsync(() => settings.Agents.Single().Installation.StartsWith("Install failed", StringComparison.Ordinal), "the failure on the row",
            why: () => settings.Agents.Single().Installation);
        var row = settings.Agents.Single();
        Assert.Equal("Install failed · Windows Package Manager couldn't install it", row.Installation);
        Assert.False(row.Installing);
        Assert.True(row.ShowInstall);
        Assert.True(row.CanInstall);
        Assert.Equal("", row.InstallItemStatus);
    }

    [Theory]
    [InlineData("Installer cleanup could not be confirmed. Further CLI installations are blocked in this host. Check Windows installation activity before restarting the host and checking agents; nothing was uninstalled.", "the installer's processes may still be running")]
    [InlineData("Installation cancelled. Windows may already have installed a runtime or CLI; check agents again. Nothing was uninstalled.", "cancelled")]
    [InlineData("The CLI executable is now available. Its version, account, hooks and trust still need separate checks.", null)]
    public void An_installation_says_why_it_failed_from_a_known_set_and_nothing_when_it_did_not(string detail, string? why)
    {
        Assert.Equal(why, AgentWords.InstallFailure(detail));
    }

    [Fact]
    public async Task Another_Settings_action_or_duplicate_install_cannot_hide_cancellation_for_the_active_installer()
    {
        await Connected();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            entered.SetResult();
            await stopped.Task;
            return new AgentInstallResult(false, "Fixture installation stopped.");
        });
        host.On(HostOps.Settings, _ => new SettingsResult(FakeHost.StatusOf().Settings, false));
        host.On(HostOps.AgentsRefresh, _ => Readiness("1.2.3"));
        var pending = settings.InstallAgentAsync("claude");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await settings.SaveNameAsync();
            Assert.True(settings.Busy);
            Assert.False(settings.CanInstallAgents);
            await settings.InstallAgentAsync("codex");
            Assert.Single(host.Sent(HostOps.AgentsInstall));
            Assert.True(settings.AgentInstallInProgress);
            Assert.True(settings.Busy);
            Assert.Contains("still running", settings.Error);
        }
        finally { stopped.TrySetResult(); }
        await pending;
        Assert.False(settings.AgentInstallInProgress);
        Assert.False(settings.Busy);
    }

    [Fact]
    public async Task An_unsaved_name_or_role_catalog_edit_keeps_an_update_from_quitting_the_app()
    {
        await Connected();
        host.On(HostOps.Settings, _ => new SettingsResult(FakeHost.StatusOf().Settings, false));
        Assert.False(settings.HasDraft);

        settings.MachineName = "Renamed";
        Assert.True(settings.HasDraft);
        await settings.SaveNameAsync();
        Assert.False(settings.HasDraft);

        Assert.True(settings.RoleCatalog.Add("lead"));
        Assert.True(settings.HasDraft);

        var relay = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        Assert.False(relay.HasDraft);
        relay.RelayUrl = "https://relay.example";
        Assert.True(relay.HasDraft);
    }
    [Fact]
    public async Task A_lost_install_reply_keeps_cancellation_visible_and_recovers_host_progress_on_reconnect()
    {
        await Connected();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            host.Status = host.Status with { AgentInstallation = new("claude", true, "Fixture installation is still running.") };
            entered.SetResult();
            await stopped.Task;
            return new AgentInstallResult(false, "Fixture installation stopped.");
        });
        host.OnAsync(HostOps.AgentsInstallCancel, async _ =>
        {
            host.Status = host.Status with { AgentInstallation = new("claude", false, "Fixture cancellation completed.") };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            return new { cancellationRequested = true };
        });
        var pending = settings.InstallAgentAsync("claude");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(settings.AgentInstallInProgress);
            Assert.Contains("result is unavailable", settings.AgentInstallStatus);
            Assert.False(settings.CanInstallAgents);
            settings.Refresh();
            Assert.True(settings.AgentInstallInProgress);

            host.Start();
            await Wait.UntilAsync(() => settings.HostRunning && settings.AgentInstallStatus.Contains("still running"), "reconciled installation");
            Assert.True(settings.AgentInstallInProgress);
            Assert.False(settings.CanInstallAgents);
            Assert.False(settings.CanManageAgents);
            await settings.CancelAgentInstallAsync();
            Assert.Single(host.Sent(HostOps.AgentsInstallCancel));
            await Wait.UntilAsync(() => !settings.AgentInstallInProgress, "confirmed cancellation");
            Assert.Contains("cancellation completed", settings.AgentInstallStatus);
        }
        finally { stopped.TrySetResult(); await pending; }
    }

    [Fact]
    public async Task A_terminal_host_status_received_before_an_error_reply_is_reconciled_without_another_event()
    {
        await Connected();
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            host.Status = host.Status with { AgentInstallation = new("claude", false, "Fixture installation stopped before the error reply.") };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            await Wait.UntilAsync(() => connection.Status?.AgentInstallation?.Detail.Contains("before the error reply") == true, "terminal installation status");
            throw new InvalidOperationException("fixture installation error");
        });

        await settings.InstallAgentAsync("claude");

        Assert.False(settings.AgentInstallInProgress);
        Assert.Contains("stopped before the error reply", settings.AgentInstallStatus);
        Assert.Contains("fixture installation error", settings.Error);
        Assert.True(settings.CanInstallAgents);
        Assert.True(settings.CanManageAgents);
    }

    [Fact]
    public async Task A_new_Settings_page_recovers_installation_progress_and_a_cleanup_block_from_the_host()
    {
        await Connected();
        host.Status = host.Status with { AgentInstallation = new("codex", true, "Fixture installation started in another window.") };
        await connection.RefreshStatusAsync();
        await Wait.UntilAsync(() => settings.AgentInstallInProgress, "host installation progress");
        var reopened = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        Assert.True(reopened.AgentInstallInProgress);
        Assert.Contains("another window", reopened.AgentInstallStatus);
        Assert.False(reopened.CanInstallAgents);
        Assert.False(reopened.CanSignInAgents);
        host.On(HostOps.AgentsInstallCancel, _ => new { cancellationRequested = true });
        await reopened.CancelAgentInstallAsync();
        Assert.Single(host.Sent(HostOps.AgentsInstallCancel));

        host.Status = host.Status with { AgentInstallation = new("codex", false, "Fixture cleanup is unconfirmed; installations are blocked.", Blocked: true) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => !reopened.AgentInstallInProgress, "cleanup block");
        Assert.Contains("cleanup is unconfirmed", reopened.AgentInstallStatus);
        Assert.False(reopened.CanInstallAgents);
    }

    [Fact]
    public async Task Settings_shows_host_readiness_without_claiming_an_installed_CLI_is_signed_in_or_ready()
    {
        await Connected();
        Assert.Contains("Checking", settings.AgentsState);
        host.Status = host.Status with { Agents = Readiness("1.2.3") };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");

        var row = Assert.Single(settings.Agents);
        Assert.Equal("Installed, version 1.2.3", row.Installation);
        Assert.Contains("Explicit hook setup", row.Checks);
        Assert.Contains("Sign-in has not been verified", row.Checks);
        Assert.Equal("No hook seen since the bridge started.", row.HookActivity);

        host.On(HostOps.AgentsRefresh, _ =>
        {
            host.Status = host.Status with { Agents = Readiness("2.3.4") };
            return host.Status.Agents;
        });
        await settings.CheckAgentsAsync();
        await Wait.UntilAsync(() => settings.Agents.Single().Installation.Contains("2.3.4"), "the refreshed version");
        Assert.Single(host.Sent(HostOps.AgentsRefresh));
        Assert.False(settings.HasError);

        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "the host disconnected");
        Assert.Empty(settings.Agents);
        Assert.False(settings.CanCheckAgents);
    }

    [Fact]
    public async Task The_agent_check_button_is_notified_as_soon_as_a_Settings_action_becomes_busy()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3") });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsRefresh, async _ => { await release.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); return host.Status.Agents; });
        var enabled = new List<bool>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(settings.CanCheckAgents)) { enabled.Add(settings.CanCheckAgents); }
        };

        var pending = settings.CheckAgentsAsync();
        try
        {
            Assert.False(settings.CanCheckAgents);
            Assert.Contains(false, enabled);
        }
        finally { release.TrySetResult(); await pending; }

        Assert.False(settings.HasError);
        Assert.True(settings.CanCheckAgents);
        Assert.Contains(true, enabled);
    }

    [Fact]
    public async Task A_page_that_cannot_reach_this_machines_bridge_says_to_connect_to_it()
    {
        await using var connecting = new HostConnection(_ => new TaskCompletionSource<AgentBridge.Transport.IClientChannel>().Task, ui);
        var page = new SettingsViewModel(connecting, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");

        Assert.Equal("Connect to this machine's bridge to check its agents.", page.AgentsState);
    }

    [Fact]
    public async Task An_older_host_is_explained_and_never_sent_a_readiness_request()
    {
        await using var older = new FakeHost();
        older.Capabilities.Remove(HostOps.AgentReadinessCapability);
        older.Start();
        await using var olderConnection = older.Connect(ui);
        var page = new SettingsViewModel(olderConnection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await Wait.UntilAsync(() => page.HostRunning, "the older host");

        Assert.Contains("does not report agent readiness", page.AgentsState);
        Assert.False(page.CanCheckAgents);
        await page.CheckAgentsAsync();
        Assert.True(page.HasError);
        Assert.Empty(older.Sent(HostOps.AgentsRefresh));
    }

    [Fact]
    public async Task Settings_setup_is_explicit_reports_restart_and_never_claims_fresh_session_readiness()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3") });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        // The card holds the agent's Set up while it shows (ui.md §6.9), and asks for the same setup.
        Assert.True(settings.AgentOffers.Single().CanSetUp);
        host.On(HostOps.AgentsSetup, data =>
        {
            Assert.Equal("claude", data.GetProperty("agent").GetString());
            Assert.Equal("install", data.GetProperty("action").GetString());
            host.Status = host.Status with { RestartRequired = true };
            return new AgentSetupResult(true, "Registered. Start new agent sessions to verify hooks.", true);
        });
        // The scan's status is said as an event too, as soon as its answer has gone. The app takes
        // the status read after the scan through a post, which it drops if a status event came
        // meanwhile; ConnectedWith's, still carrying 1.2.3, could be that event (#925). Then the
        // last status event to arrive is this one, with 2.3.4 in it.
        host.On(HostOps.AgentsRefresh, _ =>
        {
            host.Status = host.Status with { Agents = Readiness("2.3.4") };
            return new AgentBridge.Transport.ChannelReply(host.Status.Agents!, ch => host.SendAsync(HostOps.StatusEvent, host.Status));
        });

        await settings.SetUpAgentAsync("claude");

        Assert.Single(host.Sent(HostOps.AgentsSetup));
        Assert.Single(host.Sent(HostOps.AgentsRefresh));
        // The refreshed status is posted to the UI thread, so it lands after SetUpAgentAsync returns.
        await Wait.UntilAsync(() => settings.Agents.SingleOrDefault()?.Installation.Contains("2.3.4") == true && settings.RestartRequired, "the readiness and restart the setup left",
            why: () => $"installation {settings.Agents.SingleOrDefault()?.Installation ?? "none"}, restart required {settings.RestartRequired}");
        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.Equal("Set up · restart the bridge, then start a new session to check it", settings.Agents.Single().Status);
        Assert.Contains("Trust and a new session have not been verified", settings.Agents.Single().Checks);
        Assert.False(settings.HasError);
    }

    [Fact]
    public async Task A_failed_post_setup_scan_preserves_the_mutation_outcome_and_shows_the_scan_error()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3") });
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(true, "Registered. Restart explicitly.", true));
        host.On(HostOps.AgentsRefresh, _ => throw new InvalidOperationException("fixture post-setup scan failed"));

        await settings.SetUpAgentAsync("claude");

        Assert.Equal("Set up · restart the bridge, then start a new session to check it", settings.Agents.Single().Status);
        Assert.Equal("fixture post-setup scan failed", settings.Error);
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Theory]
    [InlineData("claude", true, true)]
    [InlineData("claude", true, false)]
    [InlineData("codex", true, false)]
    [InlineData("claude", false, false)]
    [InlineData("codex", false, false)]
    public async Task MCP_setup_requires_host_support_and_displays_its_structured_notice(string agent, bool supported, bool restart)
    {
        await Connected();
        await OfferMcpAsync(multiAgent: supported);
        await WithAgents([Agent(agent, agent, ReadinessState.Unknown, setup: HookSetupState.Completed)]);
        Assert.Equal(supported, settings.Agents.Single().CanSetUpMcp);
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(true, "Registered", restart, new("fixture-config", "fixture-backup", true)));
        await settings.SetUpAgentAsync(agent, mcpConsent: true);
        if (supported)
        {
            Assert.True(Assert.Single(host.Sent(HostOps.AgentsSetup)).GetProperty("registerMcp").GetBoolean());
            Assert.Contains("fixture-backup", settings.Agents.Single().Status);
            Assert.Contains("agent-bridge to slipgates", settings.Agents.Single().Status);
        }
        else
        {
            Assert.Empty(host.Sent(HostOps.AgentsSetup));
            Assert.Contains("MCP", settings.Error);
        }
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("agency", false)]
    [InlineData("claude", false)]
    [InlineData("codex", true)]
    public void Migrated_rows_offer_MCP_setup_only_where_the_backend_supports_it(string agent, bool supported)
    {
        var row = new AgentReadinessRow(Agent(agent, agent, ReadinessState.Unknown, setup: HookSetupState.Completed)
            with { HookMigrated = true }, canManage: true, mcpSetup: true);
        Assert.Equal(supported, row.ShowSetUpMcp);
        Assert.Equal(supported, row.CanSetUpMcp);
        Assert.Equal("Not tested yet", row.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completed_hooks_still_offer_explicit_MCP_setup_without_claiming_hook_failure(bool seen)
    {
        await Connected();
        await OfferMcpAsync(multiAgent: true);
        await WithAgents([Agent("claude", "Claude", ReadinessState.Unknown, setup: HookSetupState.Completed)
            with { LastHookHandledAt = seen ? Make.T0 : null }]);
        var row = Assert.Single(settings.Agents);
        Assert.Null(row.SetUpVerb);
        Assert.False(row.CanSetUp);
        Assert.True(row.CanSetUpMcp);
        Assert.Equal(seen ? "Ready" : "Not tested yet", row.Status);
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(true, "MCP already matches", false));
        await settings.SetUpAgentAsync("claude", mcpConsent: true);
        Assert.Equal(Tone.Ok, settings.Agents.Single().StatusTone);
    }

    [Fact]
    public async Task Settings_setup_failures_keep_partial_work_visible_and_do_not_restart()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3") });
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(false, "Hook setup incomplete: fixture partial work", true));

        await settings.SetUpAgentAsync("claude");

        Assert.Equal("Hook setup incomplete: fixture partial work", settings.Error);
        // The row says why from a known set; the command's own text stays in the page's error and the log.
        Assert.Equal("Setup failed · the machine couldn't finish it", settings.Agents.Single().Status);
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.False(settings.Busy);
    }

    // Holds what is posted to it until released, then runs it on the test's UI thread.
    sealed class HeldContext : SynchronizationContext
    {
        readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Run, object? State)> queue = new();
        public bool Waiting => !queue.IsEmpty;
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue((d, state));
        public void Release() { while (queue.TryDequeue(out var item)) { TestUi.ForTest.Invoke(() => item.Run(item.State)); } }
    }

    // An agent as a current host reports it: `hookSetup` paired with its hooks as AgentReadinessService.Hooks
    // pairs them, unless a test says otherwise (HookSetupState.Unknown with any but blocked or failed
    // hooks is a host from before the field).
    static AgentReadiness Agent(string id, string label, ReadinessState hooks, ReadinessState installation = ReadinessState.Working, string hooksDetail = "Fixture hooks.", HookSetupState? setup = null) =>
        new(id, label, "fixture-home", $"{id}.exe", "1.2.3",
            new(installation, "Executable found."), new(ReadinessState.Working, "Version 1.2.3"), new(hooks, hooksDetail),
            new(ReadinessState.Unknown, "Sign-in has not been verified."), new(ReadinessState.Unknown, "Trust has not been verified."),
            HookSetup: setup ?? (hooks, hooksDetail) switch
            {
                (ReadinessState.Blocked, _) => HookSetupState.Unknown,
                (_, var d) when d.Contains("did not complete", StringComparison.Ordinal) => HookSetupState.Incomplete,
                (ReadinessState.Failed, _) => HookSetupState.Unknown,
                (_, var d) when d.Contains("owned setup record", StringComparison.Ordinal) => HookSetupState.Completed,
                _ => HookSetupState.NotSetUp,
            });

    [Theory]
    [InlineData("Hook setup incomplete: C:\\Users\\dana\\.codex\\agent-ha-bridge-owner.json is a legacy registration; use Migrate", "Setup failed · an older bridge's hooks are there; migrate them first")]
    [InlineData("agent-ha-bridge is active or cannot be checked (running); use Migrate instead", "Setup failed · this machine's bridge is older")]
    [InlineData("Hook setup incomplete: C:\\Users\\dana\\.codex\\agent-bridge-owner.json belongs to another installation; it was left alone", "Setup failed · another bridge profile owns its hooks")]
    [InlineData("Hook setup incomplete: Access to the path 'C:\\Users\\dana\\.codex\\config.toml' is denied.", "Setup failed · access denied")]
    [InlineData("Hook setup incomplete: this profile belongs to a migration; use migration status or rollback", "Setup failed · this profile is being migrated")]
    public void A_failed_setup_says_why_from_a_known_set_never_its_path(string raw, string words)
    {
        Assert.Equal(words, AgentWords.SetupFailed(remove: false, "Set up", raw));
    }

    // #3644: a leftover agent-ha-bridge folder is named by path with the one step for it, not "older bridge".
    [Fact]
    public void A_full_legacy_installation_names_its_folder_and_the_two_Migrate_commands()
    {
        const string raw = @"Hook setup incomplete: agent-ha-bridge folder at C:\Users\dana\.agent-ha-bridge: full installation (installation.json); use Migrate";
        Assert.Equal(@"Setup failed · an older bridge is installed at C:\Users\dana\.agent-ha-bridge. Setup won't touch it. In a terminal of your own run agent-bridge-host migrate --dry-run, then agent-bridge-host migrate",
            AgentWords.SetupFailed(remove: false, "Set up", raw));
    }

    [Fact]
    public void A_legacy_folder_that_may_be_in_use_names_its_folder_why_and_what_to_press()
    {
        const string raw = @"Hook setup incomplete: agent-ha-bridge folder at C:\Users\dana\.agent-ha-bridge: may still be in use (a running process uses it: PID 42 pwsh)";
        Assert.Equal(@"Setup failed · C:\Users\dana\.agent-ha-bridge may still be in use (a running process uses it: PID 42 pwsh). Nothing was changed. Close what uses it, then press Set up again",
            AgentWords.SetupFailed(remove: false, "Set up", raw));
    }

    [Fact]
    public void A_setup_that_renamed_an_unused_legacy_folder_says_so_and_how_to_undo_it()
    {
        const string detail = @"Retired the unused older bridge folder: renamed 'C:\Users\dana\.agent-ha-bridge' to 'C:\Users\dana\.agent-ha-bridge.legacy-20261124-181500'. Undo: Rename-Item";
        Assert.Equal("Set up · restart the bridge, then start a new session to check it · the unused older bridge folder was renamed to .agent-ha-bridge.legacy-20261124-181500 (rename it back to undo)",
            AgentWords.SetupResult(remove: false, "Set up", new AgentSetupResult(true, detail, true)));
    }

    [Fact]
    public void A_settings_row_names_the_product_where_the_host_names_the_agent()
    {
        // The host's labels are the agents' ("Claude", "Copilot"): Launchers.All.
        var claude = new AgentReadinessRow(Agent("claude", "Claude", ReadinessState.NeedsAction), canManage: true);
        var copilot = new AgentReadinessRow(Agent("copilot", "Copilot", ReadinessState.NeedsAction), canManage: true);

        Assert.Equal(("Claude Code", "Set up Claude Code", "Install CLI for Claude Code"), (claude.Label, claude.SetUpName, claude.InstallName));
        Assert.Equal(("Copilot CLI", "Remove Copilot CLI's connection"), (copilot.Label, copilot.RemoveName));
    }

    [Fact]
    public void Each_agent_rows_buttons_are_named_for_its_agent_and_have_ids_of_their_own()
    {
        var copilot = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction), canManage: true);
        var claude = new AgentReadinessRow(Agent("claude", "Claude Code", ReadinessState.Failed, hooksDetail: DidNotComplete), canManage: true);

        Assert.Equal("Set up Copilot CLI", copilot.SetUpName);
        Assert.Equal("Repair Claude Code", claude.SetUpName);
        Assert.Equal("Remove Copilot CLI's connection", copilot.RemoveName);
        Assert.Equal("Remove Claude Code's connection?", claude.RemoveQuestion);
        Assert.Equal("Set up Copilot CLI?", copilot.SetUpQuestion);
        string[] ids = [copilot.SetUpId, copilot.RemoveId, copilot.StatusId, claude.SetUpId, claude.RemoveId, claude.StatusId];
        Assert.Equal(["SetUpAgent_copilot", "RemoveAgent_copilot", "AgentStatus_copilot", "SetUpAgent_claude", "RemoveAgent_claude", "AgentStatus_claude"], ids);
    }

    // The host's own words for its hooks states (AgentReadinessService.Hooks).
    const string NoRecordIntakeOff = "Hook intake is off for this profile. Explicit setup or migration is required.";
    const string RecordIntakeOff = "An owned setup record exists, but this profile's hook intake is off.";
    const string NoRecordIntakeOn = "Intake is enabled; this agent's registration and ownership have not been verified.";
    const string RecordIntakeOn = "An owned setup record exists; registration and activation still need verification.";
    const string UnknownRecord = "The hook ownership record is not recognized. Inspect it before repairing setup.";
    const string DidNotComplete = "Hook setup for this profile did not complete; its registrations may be partial. Repair setup.";
    const string Unreadable = "Hook ownership could not be checked: Access to the path is denied.";
    const string InUse = "Hook ownership could not be checked: The process cannot access the file because it is being used by another process.";
    // `hookSetup` unknown beside hooks a current host would have said it of (#784's words).
    const string OlderHost = "Can't check · this machine's bridge is older";

    [Theory]
    [InlineData(ReadinessState.Missing, "Fixture hooks.", "Set up")]
    [InlineData(ReadinessState.NeedsAction, NoRecordIntakeOff, "Set up")]
    [InlineData(ReadinessState.NeedsAction, RecordIntakeOff, "Set up")]
    [InlineData(ReadinessState.Unknown, NoRecordIntakeOn, "Set up")]
    [InlineData(ReadinessState.Failed, UnknownRecord, null)]
    [InlineData(ReadinessState.Failed, DidNotComplete, "Repair")]
    [InlineData(ReadinessState.Working, "Fixture hooks.", null)]
    [InlineData(ReadinessState.Blocked, "Another bridge profile owns this agent's hook setup. Do not overwrite its registrations.", null)]
    public void An_agent_row_offers_one_verb_for_its_hooks_state_and_none_once_they_work(ReadinessState hooks, string detail, string? verb)
    {
        var row = new AgentReadinessRow(Agent("copilot", "Copilot CLI", hooks, hooksDetail: detail), canManage: true);

        Assert.Equal(verb, row.SetUpVerb);
        Assert.Equal(verb is not null, row.ShowSetUp);
        Assert.Equal(verb is not null, row.CanSetUp);
    }

    [Fact]
    public void Only_a_missing_CLI_offers_install_named_for_its_agent()
    {
        var missing = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, installation: ReadinessState.Missing), canInstall: true);
        var installed = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction), canInstall: true);

        Assert.True(missing.ShowInstall);
        Assert.True(missing.CanInstall);
        Assert.Equal("Install CLI for Codex", missing.InstallName);
        Assert.Equal("InstallAgent_codex", missing.InstallId);
        Assert.False(installed.ShowInstall);
        Assert.False(installed.CanInstall);
    }

    [Fact]
    public void Get_started_names_the_one_next_step_and_never_marks_CLI_sign_in_done()
    {
        AgentReadinessRow Row(AgentReadiness a) => new(a, canManage: true, canInstall: true, installOffered: true);
        string Mark(IReadOnlyList<SetupStep> s, string id) => s.Single(x => x.Id == id).Mark;

        var down = SetupGuide.Steps(false, [], false);
        Assert.Equal(("Next", "Later"), (Mark(down, "bridge"), Mark(down, "install")));

        var fresh = SetupGuide.Steps(true, [Row(Agent("claude", "Claude Code", ReadinessState.NeedsAction, installation: ReadinessState.Missing))], false);
        Assert.Equal(("Done", "Next", "Later"), (Mark(fresh, "bridge"), Mark(fresh, "install"), Mark(fresh, "hooks")));
        Assert.Contains("Install CLI on one of the agents below", fresh.Single(x => x.Id == "install").Detail);
        Assert.Equal("Next, step 2 of 6, Install an agent's CLI. Choose Install CLI on one of the agents below.", fresh.Single(x => x.Id == "install").AccessibleName);

        var installed = SetupGuide.Steps(true, [Row(Agent("claude", "Claude Code", ReadinessState.NeedsAction))], false);
        Assert.Equal(("Done", "Next"), (Mark(installed, "install"), Mark(installed, "hooks")));

        var setUp = SetupGuide.Steps(true, [Row(Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "An owned setup record exists and setup completed."))], true);
        Assert.Equal(("Done", "Next", "Yours to check", "Done"), (Mark(setUp, "hooks"), Mark(setUp, "session"), Mark(setUp, "cli-signin"), Mark(setUp, "account")));

        var working = SetupGuide.Steps(true, [Row(Agent("claude", "Claude Code", ReadinessState.Working, hooksDetail: "owned setup record"))], false);
        Assert.Equal("Next", Mark(working, "session"));

        var heard = SetupGuide.Steps(true, [Row(Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "owned setup record") with { LastHookHandledAt = DateTimeOffset.UtcNow })], false);
        Assert.Equal("Next", Mark(heard, "session"));
        Assert.Contains(heard, s => !s.Settled);
        Assert.Contains(installed, s => !s.Settled);

        var one = SetupGuide.Steps(true, [
            Row(Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "owned setup record")),
            Row(Agent("codex", "Codex", ReadinessState.NeedsAction))], false);
        Assert.Equal(("Next", "Later"), (Mark(one, "hooks"), Mark(one, "session")));
    }

    [Fact]
    public void Get_started_points_CLI_sign_in_at_the_Copilot_row_first_and_stays_yours_to_check()
    {
        AgentReadinessRow Row(string id, string label) => new(Agent(id, label, ReadinessState.NeedsAction), canManage: true, canInstall: true);
        SetupStep SignIn(params AgentReadinessRow[] rows) => SetupGuide.Steps(true, rows, false).Single(x => x.Id == "cli-signin");

        var both = SignIn(Row("claude", "Claude Code"), Row("copilot", "Copilot CLI"));
        Assert.Equal("Yours to check", both.Mark);
        Assert.Contains("Choose Sign in on the Copilot CLI row below", both.Detail);
        Assert.Contains("Choose Sign in on the Claude Code row below", SignIn(Row("claude", "Claude Code")).Detail);
        Assert.Contains("Open the CLI once in a terminal", SignIn().Detail);
    }

    [Fact]
    public void Get_started_marks_the_new_session_step_done_only_on_a_passed_test_of_an_installed_agent()
    {
        var rows = new[] { new AgentReadinessRow(Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "owned setup record")) };
        string Session(params AgentVerificationReport[] v) => SetupGuide.Steps(true, rows, false, v).Single(x => x.Id == "session").Mark;

        var good = new ReadinessCheck(ReadinessState.Working, "Correlated test proof.");
        var claude = VerificationReport("r1", VerificationState.Verified) with { Agent = "claude",
            Launch = good, Discovery = good, Provider = good, Hooks = good };
        claude = claude with { DiscoveredAt = claude.StartedAt, ProviderObservedAt = claude.StartedAt, HookReceivedAt = claude.StartedAt };
        Assert.Equal("Next", Session());
        Assert.Equal("Next", Session(claude with { State = VerificationState.Running }));
        Assert.Equal("Next", Session(claude with { Agent = "codex" }));
        Assert.Equal("Done", Session(claude));
    }

    [Fact]
    public async Task Settings_reduces_the_selected_configuration_and_keeps_remote_paths_incomplete()
    {
        await WithAgents([Agent("claude", "Claude", ReadinessState.Working, setup: HookSetupState.Completed),
            Agent("codex", "Codex", ReadinessState.Working, setup: HookSetupState.Completed)]);
        var good = new ReadinessCheck(ReadinessState.Working, "Correlated test proof.");
        var report = VerificationReport("r1", VerificationState.Verified) with { Agent = "claude",
            Launch = good, Discovery = good, Provider = good, Hooks = good };
        report = report with { DiscoveredAt = report.StartedAt, ProviderObservedAt = report.StartedAt, HookReceivedAt = report.StartedAt };
        host.Status = host.Status with { AgentVerifications = [report] };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Verifications.Count == 1, "verification report");
        Assert.False(settings.CanFinishSetup);
        Assert.True(settings.ShowSetupSteps);
        settings.SetupChoices = new(["claude"]);
        Assert.True(settings.CanFinishSetup);
        Assert.False(settings.ShowSetupSteps);
        settings.SetupChoices = new(["claude"], Phone: true);
        Assert.False(settings.CanFinishSetup);
        Assert.True(settings.ShowSetupSteps);
        Assert.Contains("Phone round trip not verified", settings.SetupSteps.Single(s => s.Id == "account").Detail);
        Assert.Equal(SetupStepState.Next, settings.SetupSteps.Single(s => s.Id == "account").State);
    }

    async Task<AgentVerificationReport> VerifiedSetup()
    {
        await WithAgents([Agent("claude", "Claude", ReadinessState.Working, setup: HookSetupState.Completed)]);
        var good = new ReadinessCheck(ReadinessState.Working, "Correlated test proof.");
        var report = VerificationReport("r1", VerificationState.Verified) with { Agent = "claude",
            Launch = good, Discovery = good, Provider = good, Hooks = good };
        report = report with { DiscoveredAt = report.StartedAt, ProviderObservedAt = report.StartedAt, HookReceivedAt = report.StartedAt };
        host.Status = host.Status with { AgentVerifications = [report] };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.CanFinishSetup && connection.Sessions.Complete, "verified setup");
        return report;
    }

    [Theory]
    [InlineData("The verified session exited.")]
    [InlineData("Discovery is held.")]
    public async Task Setup_reopens_when_polling_invalidates_verification(string reason)
    {
        var report = await VerifiedSetup();
        host.Status = host.Status with { AgentVerifications = [report with { State = VerificationState.NeedsAction, Detail = reason }] };
        ui.Hold();
        try
        {
            await host.SendAsync(Events.HelloChanged, new { });
            await Wait.UntilAsync(() => ui.QueuedCount > 0, "polled status queued");
        }
        finally { ui.Release(); }
        Assert.False(settings.CanFinishSetup);
        Assert.True(settings.ShowSetupSteps);
        Assert.Equal(reason, Assert.Single(settings.Verifications).Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setup_ignores_a_polled_verification_overtaken_by_an_event_or_disconnect(bool disconnect)
    {
        var report = await VerifiedSetup();
        var shown = new List<bool>();
        settings.PropertyChanged += (_, _) => shown.Add(settings.SetupReadiness.Checks.Any(c => c.State == SetupCheckState.Failed));
        host.Status = host.Status with { AgentVerifications = [report with { State = VerificationState.Failed }] };
        ui.Hold();
        try
        {
            await host.SendAsync(Events.HelloChanged, new { });
            await Wait.UntilAsync(() => ui.QueuedCount == 1, "polled status queued");
            if (disconnect) { await host.StopAsync(); await Wait.UntilAsync(() => connection.HostInstance is null, "connection closed"); }
            else
            {
                await host.SendAsync(HostOps.StatusEvent, host.Status with { AgentVerifications = [report] });
                await Wait.UntilAsync(() => ui.QueuedCount == 2, "newer status queued");
            }
        }
        finally { ui.Release(); }
        Assert.DoesNotContain(true, shown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setup_expiry_notifies_bindings_on_the_UI_unless_detached(bool detach)
    {
        await VerifiedSetup();
        settings.Detach();
        var time = new FakeTimeProvider(connection.Status!.AgentVerifications!.Single().CheckedAt);
        settings = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p,
            "0.1.0", "https://relay.default", time: time);
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        time.Advance(TimeSpan.FromMinutes(5));
        host.Status = host.Status with { AgentVerifications = [host.Status.AgentVerifications!.Single() with { CheckedAt = time.GetUtcNow() }] };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => connection.Status!.AgentVerifications!.Single().CheckedAt == time.GetUtcNow(), "renewed verification");
        changed.Clear();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(settings.CanFinishSetup);
        Assert.Empty(changed);
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        Assert.True(settings.CanFinishSetup);
        Assert.Empty(changed);
        ui.Hold();
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Empty(changed);
        if (detach) { settings.Detach(); }
        ui.Release();
        if (detach) { Assert.Empty(changed); return; }
        foreach (var name in new[] { nameof(settings.SetupReadiness), nameof(settings.CanFinishSetup), nameof(settings.SetupSteps), nameof(settings.ShowSetupSteps) })
        { Assert.Contains(name, changed); }
        Assert.False(settings.CanFinishSetup);
        Assert.True(settings.ShowSetupSteps);
        Assert.Equal(SetupCheckState.Stale, settings.SetupReadiness.Checks.Single(c => c.Id == "agent:claude").State);
        settings.Detach();
    }

    [Fact]
    public void A_set_up_agent_the_host_cannot_test_yet_offers_no_verb_and_says_it_is_not_tested_yet()
    {
        var row = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn), canManage: true);

        Assert.Null(row.SetUpVerb);
        Assert.False(row.ShowSetUp);
        Assert.False(row.CanSetUp);
        Assert.Equal("Not tested yet", row.Status);
        Assert.Equal(Tone.None, row.StatusTone);
    }

    // #1221: QA saw Agency and Copilot CLI read "Not tested yet" after the host had handled their hooks.
    // Agency has no hooks of its own; the host reports the shared Copilot CLI hook on its row.
    [Theory]
    [InlineData("claude", "Claude Code")]
    [InlineData("codex", "Codex")]
    [InlineData("copilot", "Copilot CLI")]
    [InlineData("agency", "Agency")]
    public void A_handled_hook_flips_a_set_up_agent_from_not_tested_yet_to_ready_and_no_hook_leaves_it_untested(string id, string label)
    {
        var none = Agent(id, label, ReadinessState.Unknown, hooksDetail: RecordIntakeOn);
        var seen = none with { LastHookHandledAt = DateTimeOffset.UtcNow.AddHours(-30) };

        var untested = new AgentReadinessRow(none, canManage: true);
        var ready = new AgentReadinessRow(seen, canManage: true);

        Assert.True(untested.NotTested);
        Assert.Equal("Not tested yet", untested.Status);
        Assert.False(ready.NotTested);
        Assert.True(ready.HooksWorking);
        Assert.Equal("Ready", ready.Status);
        Assert.Null(ready.SetUpVerb);
    }

    [Fact]
    public void A_handled_hook_does_not_say_Ready_on_a_row_that_is_not_installed_or_needs_repair()
    {
        var heard = DateTimeOffset.UtcNow;
        Assert.NotEqual("Ready", new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Unknown, installation: ReadinessState.Missing, hooksDetail: RecordIntakeOn) with { LastHookHandledAt = heard }).Status);
        Assert.NotEqual("Ready", new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Failed, hooksDetail: DidNotComplete) with { LastHookHandledAt = heard }, canManage: true).Status);
        Assert.Equal("Hook ownership couldn't be checked · couldn't read", new AgentReadinessRow(FromWire("failed", UnknownRecord, "unknown") with { LastHookHandledAt = heard }, canManage: true).Status);
        Assert.Equal(OlderHost, new AgentReadinessRow(FromWire("unknown", RecordIntakeOn, "unknown") with { LastHookHandledAt = heard }, canManage: true).Status);
    }
    // The host's `hookSetup` (#705 review r4474869190), on the wire beside the hooks state its host
    // sends with it. Until this build's AgentReadiness carries the field, the adapter reads it as
    // missing, and the fixture's value is handed to the row as the adapter will hand it then.
    [Theory]
    [InlineData("unknown", NoRecordIntakeOn, "notSetUp", "Set up", "")]
    [InlineData("failed", "Hook setup did not finish. Repair it before relying on these hooks.", "incomplete", "Repair", "")]
    [InlineData("needsAction", RecordIntakeOff, "incomplete", "Repair", "")]
    [InlineData("unknown", RecordIntakeOn, "completed", null, "Not tested yet")]
    [InlineData("unknown", RecordIntakeOn, "unknown", null, OlderHost)]
    [InlineData("unknown", NoRecordIntakeOn, null, null, OlderHost)]
    [InlineData("needsAction", NoRecordIntakeOff, null, null, OlderHost)]
    [InlineData("blocked", "Another bridge profile owns this agent's hook setup. Do not overwrite its registrations.", "incomplete", null, "Read-only · another bridge profile owns its hooks")]
    [InlineData("failed", UnknownRecord, "unknown", null, "Hook ownership couldn't be checked · couldn't read")]
    [InlineData("failed", Unreadable, "unknown", null, "Hook ownership couldn't be checked · access denied")]
    [InlineData("failed", InUse, "unknown", null, "Hook ownership couldn't be checked · file in use")]
    [InlineData("failed", DidNotComplete, "incomplete", "Repair", "")]
    [InlineData("failed", DidNotComplete, null, null, "Can't check")]
    public void An_agent_row_takes_its_verb_from_the_hosts_hook_setup_and_reads_a_missing_one_as_unknown(string hooks, string detail, string? hookSetup, string? verb, string status)
    {
        var agent = FromWire(hooks, detail, hookSetup);
        var built = typeof(AgentReadiness).GetProperty("HookSetup") is not null;
        var sent = HookSetups.Parse(hookSetup);
        Assert.Equal(built ? sent : HookSetup.Unknown, HookSetups.Of(agent));

        var row = new AgentReadinessRow(agent, canManage: true, setup: built ? null : sent);

        Assert.Equal(sent, row.Setup);
        Assert.Equal(verb, row.SetUpVerb);
        Assert.Equal(status, row.Status);
    }

    // A readiness row as a host sends it, with `hookSetup` or, for an older host, without.
    static AgentReadiness FromWire(string hooks, string detail, string? hookSetup) => JsonSerializer.Deserialize<AgentReadiness>($$"""
        {"id":"codex","label":"Codex","home":"fixture-home","executable":"codex.exe","version":"0.48.0",
         "installation":{"state":"working","detail":"Executable found."},
         "versionCheck":{"state":"working","detail":"Version 0.48.0"},
         "hooks":{"state":"{{hooks}}","detail":{{JsonSerializer.Serialize(detail)}}},
         "authentication":{"state":"unknown","detail":"Sign-in has not been verified."},
         "activation":{"state":"unknown","detail":"Trust has not been verified."}
         {{(hookSetup is null ? "" : $",\"hookSetup\":\"{hookSetup}\"")}}}
        """, ProtocolJson.Options)!;

    [Fact]
    public void Failed_hooks_the_host_cannot_repair_offer_no_button_and_say_the_hosts_words_in_the_neutral_tone()
    {
        var row = new AgentReadinessRow(FromWire("failed", UnknownRecord, "unknown"), canManage: true);

        Assert.False(row.ShowSetUp);
        Assert.False(row.CanSetUp);
        Assert.False(row.ShowRemove);
        Assert.Equal("Hook ownership couldn't be checked · couldn't read", row.Status);
        Assert.Equal(Tone.None, row.StatusTone);
        Assert.Equal("Codex: Hook ownership couldn't be checked · couldn't read", row.StatusName);
    }

    [Fact]
    public void An_ownership_check_the_host_was_denied_says_why_never_the_path_or_the_exception()
    {
        const string denied = "Hook ownership could not be checked: Access to the path 'C:\\Users\\dana\\.codex\\agent-bridge-owner.json' is denied.";
        var row = new AgentReadinessRow(FromWire("failed", denied, "unknown"), canManage: true);

        Assert.Equal("Hook ownership couldn't be checked · access denied", row.Status);
        // The reason is said once, on the status line; the Hooks line says only the fact.
        Assert.Contains("Hooks: Not checked", row.Checks);
        Assert.DoesNotContain("access denied", row.Checks);
        Assert.DoesNotContain("Access to the path", row.Status + row.Checks + row.Installation);
        Assert.DoesNotContain("agent-bridge-owner.json", row.Status + row.Checks + row.Installation);
        // The host's own words go to the app's log.
        Assert.Contains(denied, row.Raw());
    }

    [Theory]
    [InlineData("Hook setup is unavailable while this host is read-only: agent-ha-bridge is running for this user; answer at the machine", "Read-only · this machine's bridge is older")]
    [InlineData("Another bridge profile owns this agent's hook setup. Do not overwrite its registrations.", "Read-only · another bridge profile owns its hooks")]
    [InlineData("Hook setup is unavailable while this host is read-only: this is a read-only comparison host (delivery.readOnly in its config); answer at the machine", "Read-only · set in this bridge's settings")]
    [InlineData("Hook setup is unavailable while this host is read-only: this host's config.json has a problem, so it takes nothing from other devices; answer at the machine", "Read-only · set in this bridge's settings")]
    public void Hooks_held_back_from_this_app_say_read_only_and_why_with_no_install_or_verb(string detail, string words)
    {
        var row = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Blocked, installation: ReadinessState.Missing, hooksDetail: detail), canManage: true, canInstall: true);

        Assert.Equal(words, row.Status);
        Assert.Equal(Tone.None, row.StatusTone);
        Assert.False(row.ShowInstall);
        Assert.False(row.CanInstall);
        Assert.False(row.ShowSetUp);
        Assert.False(row.ShowRemove);
        Assert.Equal("Not installed · install it on this machine", row.Installation);
        Assert.Contains("Hooks: Not checked", row.Checks);
        Assert.DoesNotContain(words, row.Checks);
    }

    [Fact]
    public void A_failed_install_or_setup_blames_the_bridge_only_for_its_state_and_the_machine_for_what_it_could_not_do()
    {
        const string readOnly = "CLI installation is unavailable while this host is read-only: answer at the machine";

        Assert.Equal("this bridge is read-only", AgentWords.InstallFailure(readOnly));
        Assert.Equal("the machine couldn't install it", AgentWords.InstallFailure("something nobody foresaw"));
        Assert.Equal("Setup failed · this bridge is read-only", AgentWords.SetupFailed(false, null, readOnly));
        Assert.Equal("Setup failed · the machine couldn't finish it", AgentWords.SetupFailed(false, null, "something nobody foresaw"));
    }

    [Theory]
    [InlineData("Hook setup is unavailable while this host is read-only: this is a read-only comparison host (delivery.readOnly in its config); answer at the machine")]
    [InlineData("Version command not run while the host is read-only: this host's config.json has a problem, so it takes nothing from other devices; answer at the machine")]
    public void The_bridges_own_read_only_sentence_is_matched_but_never_shown_as_it_arrives(string wire)
    {
        var shown = AgentWords.Plain(wire);

        Assert.DoesNotContain("host", shown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("this bridge's settings", shown);
    }

    [Fact]
    public void A_check_whose_reason_the_status_line_gives_says_only_the_fact_and_others_keep_their_words()
    {
        const string why = "agent-ha-bridge is running for this user; answer at the machine";
        var readOnly = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Blocked, hooksDetail: $"Hook setup is unavailable while this host is read-only: {why}")
            with { VersionCheck = new(ReadinessState.Blocked, $"Version command not run while the host is read-only: {why}") });
        var olderHost = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, hooksDetail: "Explicit hook setup is needed.", setup: HookSetupState.Unknown));

        Assert.Equal("Read-only · this machine's bridge is older", readOnly.Status);
        Assert.StartsWith("Version: Not checked\nHooks: Not checked\n", readOnly.Checks, StringComparison.Ordinal);
        Assert.Equal("Can't check · this machine's bridge is older", olderHost.Status);
        Assert.Contains("Hooks: Explicit hook setup is needed.", olderHost.Checks);
    }

    [Fact]
    public void A_missing_CLI_is_not_installed_with_install_cli_where_it_can_be_and_says_where_to_install_it_where_not()
    {
        var offered = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, installation: ReadinessState.Missing), canInstall: true);
        var agency = new AgentReadinessRow(Agent("agency", "Agency", ReadinessState.NeedsAction, installation: ReadinessState.Missing), canInstall: true);
        var olderHost = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, installation: ReadinessState.Missing), canInstall: false, installOffered: false);

        Assert.Equal(("Not installed", true), (offered.Installation, offered.ShowInstall));
        Assert.Equal(("Not installed · install it on this machine", false), (agency.Installation, agency.ShowInstall));
        Assert.Equal(("Not installed · install it on this machine", false), (olderHost.Installation, olderHost.ShowInstall));
    }

    // The host removes only hooks this profile's owned record says it set up, and refuses the rest.
    [Theory]
    [InlineData("needsAction", NoRecordIntakeOff, "notSetUp", false)]
    [InlineData("unknown", NoRecordIntakeOn, "notSetUp", false)]
    [InlineData("unknown", RecordIntakeOn, "completed", true)]
    [InlineData("failed", DidNotComplete, "incomplete", true)]
    [InlineData("needsAction", RecordIntakeOff, "incomplete", true)]
    [InlineData("failed", UnknownRecord, "unknown", false)]
    [InlineData("blocked", "Another bridge profile owns this agent's hook setup. Do not overwrite its registrations.", "incomplete", false)]
    [InlineData("needsAction", NoRecordIntakeOff, null, false)]
    [InlineData("unknown", NoRecordIntakeOn, null, false)]
    // An older host can't say whether there's a setup of this profile's to remove (#784: no button
    // that can't work).
    [InlineData("unknown", RecordIntakeOn, null, false)]
    [InlineData("needsAction", RecordIntakeOff, null, false)]
    [InlineData("failed", DidNotComplete, null, false)]
    [InlineData("failed", UnknownRecord, null, false)]
    public void Remove_is_offered_only_for_hooks_this_profiles_owned_record_set_up(string hooks, string detail, string? hookSetup, bool canRemove)
    {
        var row = new AgentReadinessRow(FromWire(hooks, detail, hookSetup), canManage: true);

        Assert.Equal(canRemove, row.ShowRemove);
        Assert.Equal(canRemove, row.CanRemove);
    }

    // Hooks migration re-pointed have no owned record of this profile's, so the host's removal
    // refuses them (and still asks for a restart): no button that can't work.
    [Fact]
    public void Remove_is_not_offered_for_hooks_migration_re_pointed()
    {
        var row = new AgentReadinessRow(FromWire("unknown", RecordIntakeOn, "completed") with { HookMigrated = true }, canManage: true);

        Assert.False(row.ShowRemove);
        Assert.False(row.CanRemove);
    }

    [Fact]
    public void A_setup_that_did_not_finish_stays_repair_after_a_fresh_check_without_its_failure()
    {
        var row = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, hooksDetail: RecordIntakeOff), canManage: true, setup: HookSetup.Incomplete);

        Assert.Equal("Repair", row.SetUpVerb);
        Assert.False(row.Keeps(new("Hook setup incomplete: fixture partial work", Tone.Bad)));
    }

    [Fact]
    public void A_completed_setup_is_not_tested_yet_and_never_ready()
    {
        // Words the host may change: `hookSetup` decides, not the detail.
        var row = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Unknown, hooksDetail: "Setup completed; no hook observed yet."), canManage: true, setup: HookSetup.Completed);

        Assert.Null(row.SetUpVerb);
        Assert.True(row.NotTested);
        Assert.Equal("Not tested yet", row.Status);
        Assert.DoesNotContain("Ready", row.StatusName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Copilot_CLI_and_Agency_share_what_a_setup_left_of_their_hooks_through_a_fresh_check()
    {
        // Agency runs on Copilot CLI's hooks, which the host reports set up on both rows. Removing
        // them can leave Copilot CLI's owned record, which it then reads as a setup that didn't finish.
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow,
            [Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn), Agent("agency", "Agency", ReadinessState.Unknown, hooksDetail: RecordIntakeOn)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 2, "agent readiness");
        var outcome = new AgentSetupResult(true, "Removed this installation's hook registrations.", false);
        host.On(HostOps.AgentsSetup, _ =>
        {
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow,
                [Agent("copilot", "Copilot CLI", ReadinessState.Failed, hooksDetail: DidNotComplete), Agent("agency", "Agency", ReadinessState.Failed, hooksDetail: DidNotComplete)]) };
            return outcome;
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        AgentReadinessRow Row(string id) => settings.Agents.Single(a => a.Id == id);

        await settings.SetUpAgentAsync("copilot", remove: true);
        await settings.CheckAgentsAsync();

        Assert.Equal("Set up", Row("agency").SetUpVerb);
        Assert.Equal("", Row("agency").Status);
        Assert.Equal("Removed · sessions already running keep their hooks until they end", Row("copilot").Status);

        outcome = new AgentSetupResult(false, "Hook setup incomplete: fixture partial work", true);
        await settings.SetUpAgentAsync("agency");

        Assert.Equal("Setup failed · the machine couldn't finish it", Row("agency").Status);
        await settings.CheckAgentsAsync();
        Assert.Equal("Repair", Row("copilot").SetUpVerb);
        Assert.Equal("Repair", Row("agency").SetUpVerb);
        Assert.Equal("", Row("copilot").Status);
    }

    [Fact]
    public async Task A_removal_that_fails_part_way_is_scanned_afresh_so_its_row_offers_repair()
    {
        // The host's readiness is a cached report that only a scan renews: the failed removal left a
        // setup that didn't finish, which the cache doesn't show.
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("codex", "Codex", ReadinessState.Unknown, hooksDetail: RecordIntakeOn)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(false, "Removal incomplete: the Codex plugin is still installed.", false));
        host.On(HostOps.AgentsRefresh, _ =>
        {
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, [Agent("codex", "Codex", ReadinessState.Failed, hooksDetail: "Hook setup for this profile did not complete; its registrations may be partial. Repair setup.")]) };
            return host.Status.Agents;
        });
        Assert.Null(settings.Agents.Single().SetUpVerb);

        await settings.SetUpAgentAsync("codex", remove: true);

        Assert.Single(host.Sent(HostOps.AgentsRefresh));
        Assert.Equal("Repair", settings.Agents.Single().SetUpVerb);
        Assert.Equal("Removal failed · the machine couldn't finish it", settings.Agents.Single().Status);
        Assert.Equal("Removal incomplete: the Codex plugin is still installed.", settings.Error);
    }

    [Fact]
    public async Task A_removal_that_leaves_the_owned_record_offers_set_up_again_through_a_fresh_check()
    {
        // Copilot CLI's removal keeps its record when other entries share the file, and the host then
        // reads it as a setup that didn't finish.
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        host.On(HostOps.AgentsSetup, _ =>
        {
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.Failed, hooksDetail: DidNotComplete)]) };
            return new AgentSetupResult(true, "Removed this installation's hook registrations.", false);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        Assert.Null(settings.Agents.Single().SetUpVerb);

        await settings.SetUpAgentAsync("copilot", remove: true);
        await settings.CheckAgentsAsync();

        Assert.Equal("Set up", settings.Agents.Single().SetUpVerb);
        Assert.Equal("Removed · sessions already running keep their hooks until they end", settings.Agents.Single().Status);
    }

    [Fact]
    public void A_completed_setup_the_host_reports_after_a_removal_clears_the_removal()
    {
        var removed = new AgentSetupNote("Removed this installation's hook registrations.", Tone.Ok, Removed: true);
        var row = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: "An owned setup record exists and setup completed; registration and activation still need verification."),
            canManage: true, shared: removed, setup: HookSetup.Completed);

        Assert.Null(row.SetUpVerb);
        Assert.False(row.Keeps(removed));
    }

    [Fact]
    public void A_removal_the_host_reads_as_a_setup_that_did_not_finish_offers_set_up_not_repair()
    {
        var row = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.Failed), canManage: true,
            note: new("Removed this installation's hook registrations.", Tone.Ok, Removed: true), setup: HookSetup.Incomplete);

        Assert.Equal("Set up", row.SetUpVerb);
        Assert.True(row.Keeps(new("Removed.", Tone.Ok, Removed: true)));
    }

    [Fact]
    public void On_a_host_from_before_hook_setup_a_row_says_it_cant_check_and_offers_nothing_even_after_its_own_setup_failed()
    {
        var failed = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn, setup: HookSetupState.Unknown), canManage: true,
            note: new("Setup failed · the machine couldn't finish it", Tone.Bad));
        var quiet = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn, setup: HookSetupState.Unknown), canManage: true);

        Assert.Equal((null, false, false), (failed.SetUpVerb, failed.CanSetUp, failed.ShowRemove));
        Assert.Equal("Setup failed · the machine couldn't finish it", failed.Status);
        Assert.Equal((null, false, false), (quiet.SetUpVerb, quiet.CanSetUp, quiet.ShowRemove));
        Assert.Equal(OlderHost, quiet.Status);
        Assert.Equal(Tone.None, quiet.StatusTone);
        Assert.False(quiet.Keeps(new("Setup failed · the machine couldn't finish it", Tone.Bad)));
    }

    [Fact]
    public async Task A_setup_that_fails_after_saving_its_record_offers_repair_through_a_fresh_check()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction, hooksDetail: NoRecordIntakeOff)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        // The host saved the record, then failed to register: it reads as a setup that didn't finish.
        host.On(HostOps.AgentsSetup, _ =>
        {
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.Failed, hooksDetail: DidNotComplete)]) };
            return new AgentSetupResult(false, "Hook setup incomplete: fixture partial work", true);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);

        await settings.SetUpAgentAsync("copilot");
        Assert.Equal("Setup failed · the machine couldn't finish it", settings.Agents.Single().Status);
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
        await settings.CheckAgentsAsync();

        Assert.Equal("Repair", settings.Agents.Single().SetUpVerb);
        Assert.Equal("", settings.Agents.Single().Status);
    }

    [Fact]
    public void A_rows_status_is_named_for_its_agent_so_it_is_read_out_whose_it_is()
    {
        var failed = new AgentReadinessRow(Agent("claude", "Claude Code", ReadinessState.Failed), note: new("It took too long, and some hooks may have changed.", Tone.Bad));
        var untested = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.Unknown, hooksDetail: RecordIntakeOn));
        var quiet = new AgentReadinessRow(Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction));

        Assert.Equal("Claude Code: It took too long, and some hooks may have changed.", failed.StatusName);
        Assert.Equal("Codex: Not tested yet", untested.StatusName);
        Assert.Equal("", quiet.StatusName);
    }

    [Fact]
    public void A_setup_that_ends_before_its_progress_is_drawn_is_announced_once_with_its_result()
    {
        var announcements = new AgentAnnouncements();
        announcements.Begin("copilot");

        Assert.False(announcements.Take("copilot", "Setting up…", "Registered."));
        Assert.True(announcements.Take("copilot", "Registered.", "Registered."));
        Assert.False(announcements.Take("copilot", "Registered.", "Registered."));
    }

    [Fact]
    public void A_later_setup_with_the_same_result_is_announced_again()
    {
        var announcements = new AgentAnnouncements();
        announcements.Begin("claude");
        Assert.True(announcements.Take("claude", "Repairing…", "Repairing…"));
        Assert.True(announcements.Take("claude", "Repair incomplete.", "Repair incomplete."));

        announcements.Begin("claude");

        Assert.True(announcements.Take("claude", "Repair incomplete.", "Repair incomplete."));
        Assert.True(announcements.Take("copilot", "Registered.", "Registered."));
    }

    [Fact]
    public void Only_a_setup_that_did_not_finish_offers_repair_whatever_the_host_says_of_its_hooks()
    {
        var repair = (from state in Enum.GetValues<ReadinessState>()
                      from detail in new[] { NoRecordIntakeOff, RecordIntakeOff, NoRecordIntakeOn, RecordIntakeOn, UnknownRecord, DidNotComplete }
                      from setup in Enum.GetValues<HookSetupState>()
                      let row = new AgentReadinessRow(Agent("copilot", "Copilot CLI", state, hooksDetail: detail, setup: setup), canManage: true)
                      where row.SetUpVerb == "Repair"
                      select (state, row.Setup)).Distinct().ToList();

        Assert.NotEmpty(repair);
        Assert.All(repair, r => Assert.True(r.Setup == HookSetup.Incomplete || (r.state == ReadinessState.Failed && r.Setup != HookSetup.Unknown), $"{r}"));
    }

    [Fact]
    public void An_agent_that_is_not_installed_has_nothing_to_set_up()
    {
        var row = new AgentReadinessRow(Agent("codex", "Codex", ReadinessState.NeedsAction, installation: ReadinessState.Missing), canManage: true);

        Assert.Null(row.SetUpVerb);
        Assert.False(row.ShowSetUp);
    }

    // An agent installed after the bridge (#231; ui.md §6.9): a card at the top of Settings and a grey
    // dot on the way in, Set up the row's own, and Not now per agent and version.
    async Task WithAgents(AgentReadiness[] agents, string? readOnly = null, string? agentHaBridge = null)
    {
        await ConnectedWith(FakeHost.StatusOf(agentHaBridge: agentHaBridge) with { ReadOnly = readOnly, Agents = new(DateTimeOffset.UtcNow, agents) });
        await Wait.UntilAsync(() => settings.Agents.Count == agents.Length, "agent readiness");
    }

    static AgentReadiness NeverSetUp(string id, string label, string version = "1.2.3") =>
        Agent(id, label, ReadinessState.NeedsAction, hooksDetail: NoRecordIntakeOff) with { Version = version };

    // The host sends a new status, as it does when a check finds something changed.
    async Task HostNowSays(params AgentReadiness[] agents)
    {
        host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, agents) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.Agents.Select(a => a.Version).SequenceEqual(agents.Select(a => a.Version)), "the host's new readiness");
    }

    [Fact]
    public async Task An_agent_installed_after_the_bridge_is_offered_a_card_with_its_version_and_the_row_keeps_no_second_Set_up()
    {
        await WithAgents([NeverSetUp("claude", "Claude Code")]);

        var offer = Assert.Single(settings.AgentOffers);

        Assert.Equal("claude", offer.Id);
        Assert.Equal("Claude Code 1.2.3 is installed", offer.Name);
        Assert.Equal("Claude Code 1.2.3 is installed · Set it up to see its sessions in Slipgates", offer.Text);
        Assert.Equal(("Set up Claude Code", "Not now, Claude Code"), (offer.SetUpName, offer.NotNowName));
        // The dot is in the Settings item's name, and follows the card.
        Assert.True(settings.HasAgentOffers);
        Assert.Equal("Settings, new agent found", settings.AgentsNavName);
        // Nothing is drawn twice: the card holds the agent's only Set up while it shows.
        var row = settings.Agents.Single();
        Assert.Equal("Set up", row.SetUpVerb);
        Assert.False(row.ShowSetUp);
        // First run: the offer holds the Set up, so Get started points at it, not at "can't be changed".
        var hooks = settings.SetupSteps.Single(s => s.Id == "hooks");
        Assert.Equal("Next", hooks.Mark);
        Assert.DoesNotContain("can't be changed", hooks.Detail);
        Assert.Contains("Set up on Claude Code", hooks.Detail);
    }

    [Fact]
    public async Task A_first_install_opens_Get_started_once_when_no_agent_is_set_up()
    {
        prefs = prefs with { GuidePending = true };
        var wanted = 0;
        var first = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default") { OpenGuideAtFirstLaunch = true };
        first.GuideWanted += () => Interlocked.Increment(ref wanted);

        await WithAgents([NeverSetUp("claude", "Claude Code")]);
        await Wait.UntilAsync(() => wanted == 1, "Get started opened");
        // Taken: later reports, and a restart's new page, do not pull the person back.
        await HostNowSays(NeverSetUp("claude", "Claude Code", version: "1.2.4"));
        var restarted = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default") { OpenGuideAtFirstLaunch = true };
        var again = 0;
        restarted.GuideWanted += () => again++;
        restarted.Refresh();

        Assert.Equal(1, wanted);
        Assert.Equal(0, again);
        Assert.False(prefs.GuidePending);
        first.Detach();
        restarted.Detach();
    }

    [Fact]
    public async Task An_upgrader_a_background_start_or_a_set_up_agent_never_opens_Get_started()
    {
        var wanted = 0;
        // An upgrader: no first-run mark, so even a window that asks is not pulled to Settings.
        var upgrader = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default") { OpenGuideAtFirstLaunch = true };
        upgrader.GuideWanted += () => wanted++;
        await WithAgents([NeverSetUp("claude", "Claude Code")]);
        Assert.Equal(0, wanted);
        upgrader.Detach();

        // A start at sign-in does not ask, and leaves the mark for the launch that shows the window.
        prefs = prefs with { GuidePending = true };
        var background = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        background.GuideWanted += () => wanted++;
        background.Refresh();
        Assert.Equal(0, wanted);
        Assert.True(prefs.GuidePending);

        // Agents already set up: nothing to guide.
        await HostNowSays(Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "owned setup record") with { Version = "1.2.9" });
        var asked = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default") { OpenGuideAtFirstLaunch = true };
        asked.GuideWanted += () => wanted++;
        asked.Refresh();
        await Wait.UntilAsync(() => asked.SetupSteps.Single(s => s.Id == "hooks").Mark == "Done", "hooks connected");

        Assert.Equal(0, wanted);
        await HostNowSays(
            Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: "owned setup record") with { Version = "1.3.0" },
            NeverSetUp("codex", "Codex"));
        Assert.Equal(0, wanted);
        background.Detach();
        asked.Detach();
    }

    [Fact]
    public void Only_a_missing_settings_file_is_a_first_run()
    {
        var file = Path.Combine(app, "first-run-settings.json");
        Assert.True(AppPreferences.IsFirstRun(file));

        File.WriteAllText(file, "{ not json");
        Assert.False(AppPreferences.IsFirstRun(file));
        Assert.False(AppPreferences.Load(file).GuidePending);
    }

    [Fact]
    public void Saving_preferences_replaces_the_file_without_rewriting_a_readers_open_snapshot()
    {
        var file = Path.Combine(app, "atomic-settings.json");
        prefs.Save(file);
        var before = File.ReadAllText(file);
        using var snapshot = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));

        (prefs with { AutoUpdate = false }).Save(file);

        Assert.False(AppPreferences.Load(file).AutoUpdate);
        Assert.Equal(before, snapshot.ReadToEnd());
        Assert.Empty(Directory.GetFiles(app, "*.tmp"));
    }

    [Fact]
    public void Turning_off_automatic_crash_reports_is_kept_across_restarts_and_an_older_settings_file_defaults_on()
    {
        var file = Path.Combine(app, "crash-settings.json");
        File.WriteAllText(file, "{\"autoUpdate\":true}");
        Assert.True(AppPreferences.Load(file).AutoSendCrashReports);

        (prefs with { AutoSendCrashReports = false }).Save(file);

        Assert.False(AppPreferences.Load(file).AutoSendCrashReports);
    }

    [Theory]
    [InlineData("set up and not tested yet")]
    [InlineData("setup that did not finish")]
    [InlineData("not installed")]
    [InlineData("version not read")]
    [InlineData("older host")]
    [InlineData("agency")]
    public async Task Only_an_installed_agent_never_set_up_with_a_known_version_is_offered(string case_)
    {
        AgentReadiness agent = case_ switch
        {
            "set up and not tested yet" => Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: RecordIntakeOn),
            "setup that did not finish" => Agent("claude", "Claude Code", ReadinessState.Failed, hooksDetail: DidNotComplete),
            "not installed" => Agent("claude", "Claude Code", ReadinessState.NeedsAction, installation: ReadinessState.Missing, hooksDetail: NoRecordIntakeOff),
            "version not read" => NeverSetUp("claude", "Claude Code") with { Version = null },
            "older host" => Agent("claude", "Claude Code", ReadinessState.NeedsAction, hooksDetail: NoRecordIntakeOff, setup: HookSetupState.Unknown),
            _ => NeverSetUp("agency", "Agency"),
        };
        await WithAgents([agent]);

        Assert.Empty(settings.AgentOffers);
        Assert.False(settings.HasAgentOffers);
        Assert.Equal("Settings", settings.AgentsNavName);
        // With no card, the row keeps whatever verb it has.
        var row = settings.Agents.Single();
        Assert.Equal(row.SetUpVerb is not null, row.ShowSetUp);
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("beside agent-ha-bridge")]
    public async Task No_card_or_dot_is_offered_on_a_host_the_app_cannot_set_up(string why)
    {
        // The agent still reads as never set up, as a host from before these checks may send it.
        await WithAgents([NeverSetUp("claude", "Claude Code")],
            readOnly: why == "read-only" ? "this machine's bridge is older" : null,
            agentHaBridge: why == "read-only" ? null : "agent-ha-bridge is running for this user");

        Assert.Empty(settings.AgentOffers);
        Assert.False(settings.HasAgentOffers);
        Assert.Equal("Settings", settings.AgentsNavName);
        Assert.Equal(settings.Agents.Single().SetUpVerb is not null, settings.Agents.Single().ShowSetUp);
    }

    [Fact]
    public async Task Set_up_from_the_card_asks_for_the_agents_setup_by_id_exactly_as_the_row_does_and_takes_the_card_and_dot_away()
    {
        AgentReadiness[] now = [NeverSetUp("claude", "Claude Code"), NeverSetUp("codex", "Codex")];
        await WithAgents(now);
        host.On(HostOps.AgentsSetup, d =>
        {
            var request = d.Deserialize<AgentSetupRequest>(ProtocolJson.Options)!;
            now = [.. now.Select(a => a.Id == request.Agent ? Agent(a.Id, a.Label, ReadinessState.Unknown, hooksDetail: RecordIntakeOn) : a)];
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, now) };
            return new AgentSetupResult(true, "Hooks registered. Restart the host, then start a new session to check them.", true);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        settings.DismissAgentOffer("codex");

        // The card's button and the row's both ask for Set up by the agent's id, nothing else.
        var codexRow = settings.Agents.Single(a => a.Id == "codex");
        Assert.True(codexRow.ShowSetUp);
        await settings.SetUpAgentAsync(settings.AgentOffers.Single().Id);
        await settings.SetUpAgentAsync(codexRow.Id);

        var requests = host.Sent(HostOps.AgentsSetup).Select(d => d.Deserialize<AgentSetupRequest>(ProtocolJson.Options)!).ToList();
        Assert.Equal([("claude", "install"), ("codex", "install")], requests.Select(r => (r.Agent, r.Action)));
        Assert.Equal(settings.Agents.Single(a => a.Id == "codex").Status, settings.Agents.Single(a => a.Id == "claude").Status);
        Assert.Empty(settings.AgentOffers);
        Assert.False(settings.HasAgentOffers);
    }

    [Fact]
    public async Task Not_now_hides_the_card_and_dot_for_that_agent_at_that_version_across_restarts_and_returns_when_the_version_changes()
    {
        await WithAgents([NeverSetUp("claude", "Claude Code"), NeverSetUp("codex", "Codex", "0.48.0")]);
        var preferencesChanged = 0;
        settings.PreferencesChanged += () => preferencesChanged++;

        settings.DismissAgentOffer("claude");

        Assert.Equal(["codex"], settings.AgentOffers.Select(o => o.Id));
        Assert.True(settings.HasAgentOffers);
        // The row stays as it was, with its own Set up back.
        var claude = settings.Agents.Single(a => a.Id == "claude");
        Assert.Equal(("Set up", true), (claude.SetUpVerb, claude.ShowSetUp));
        // Saving it is not a change the update ticks and the cards follow.
        Assert.Equal(0, preferencesChanged);
        // It survives the app starting again, from the file the preferences are kept in.
        var file = Path.Combine(app, "preferences.json");
        prefs.Save(file);
        prefs = AppPreferences.Load(file);
        var restarted = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        try { Assert.Equal(["codex"], restarted.AgentOffers.Select(o => o.Id)); }
        finally { restarted.Detach(); }

        // Another version is a new offer; the other agent's choice stays its own.
        await HostNowSays(NeverSetUp("claude", "Claude Code", "1.3.0"), NeverSetUp("codex", "Codex", "0.48.0"));
        Assert.Equal(["claude", "codex"], settings.AgentOffers.Select(o => o.Id));
        Assert.Equal("Claude Code 1.3.0 is installed", settings.AgentOffers.First().Name);

        settings.DismissAgentOffer("claude");
        settings.DismissAgentOffer("codex");
        Assert.False(settings.HasAgentOffers);
        Assert.Equal("Settings", settings.AgentsNavName);
    }

    [Fact]
    public async Task The_cards_Set_up_is_disabled_while_a_setup_runs_so_a_second_press_cannot_start_another()
    {
        await WithAgents([NeverSetUp("claude", "Claude Code")]);
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(false, "Hook setup incomplete: fixture partial work", true));
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        Assert.True(settings.AgentOffers.Single().CanSetUp);
        // What the card would be drawn with each time the page is told its offers changed mid-setup.
        var drawn = new List<bool>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.AgentOffers) && settings.Busy && settings.AgentOffers.FirstOrDefault() is { } offer) { drawn.Add(offer.CanSetUp); }
        };

        await settings.SetUpAgentAsync("claude");

        Assert.NotEmpty(drawn);
        Assert.All(drawn, canSetUp => Assert.False(canSetUp));
        Assert.True(settings.AgentOffers.Single().CanSetUp);
    }

    [Fact]
    public async Task Removing_Agencys_connection_does_not_offer_back_Copilot_CLIs_card_whose_hooks_it_shares()
    {
        await WithAgents([Agent("copilot", "Copilot CLI", ReadinessState.Unknown, hooksDetail: RecordIntakeOn), Agent("agency", "Agency", ReadinessState.Unknown, hooksDetail: RecordIntakeOn)]);
        host.On(HostOps.AgentsSetup, _ =>
        {
            host.Status = host.Status with { Agents = new(DateTimeOffset.UtcNow, [NeverSetUp("copilot", "Copilot CLI"), NeverSetUp("agency", "Agency")]) };
            return new AgentSetupResult(true, "Removed this installation's hooks. Existing sessions keep theirs until they end.", true);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);

        await settings.SetUpAgentAsync("agency", remove: true);

        Assert.Empty(settings.AgentOffers);
        Assert.True(settings.Agents.Single(a => a.Id == "copilot").ShowSetUp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_whose_connection_the_person_removed_is_not_offered_back_at_that_version(bool holdStatus)
    {
        await WithAgents([Agent("claude", "Claude Code", ReadinessState.Unknown, hooksDetail: RecordIntakeOn)]);
        Assert.False(settings.Agents.Single().ShowSetUp);
        var removed = new AgentReadinessReport(Make.T0, [NeverSetUp("claude", "Claude Code")]);
        host.On(HostOps.AgentsSetup, _ =>
        {
            host.Status = host.Status with { Agents = removed };
            return new AgentSetupResult(true, "Removed this installation's hooks. Existing sessions keep theirs until they end.", true);
        });
        // Follow ConnectedWith's possibly still pending status with the scan's newer evidence.
        host.On(HostOps.AgentsRefresh, _ => new AgentBridge.Transport.ChannelReply(host.Status.Agents!,
            ch => host.SendAsync(HostOps.StatusEvent, host.Status)));

        if (holdStatus) { ui.Hold(); }
        try
        {
            await settings.SetUpAgentAsync("claude", remove: true);
            Assert.False(settings.HasError);
            if (holdStatus)
            {
                Assert.True(ui.QueuedCount > 0);
                Assert.NotEqual(removed.CheckedAt, connection.Status?.Agents?.CheckedAt);
            }
        }
        finally { ui.Release(); }

        // A completed request only posts its status; wait for that report, not the assertion.
        await Wait.UntilAsync(() => connection.Status?.Agents?.CheckedAt == removed.CheckedAt, "the removal's readiness on the UI",
            why: () => $"seen {connection.Status?.Agents?.CheckedAt:O}, expected {removed.CheckedAt:O}");
        Assert.Empty(settings.AgentOffers);
        Assert.True(settings.Agents.Single().ShowSetUp);
    }

    [Fact]
    public async Task A_setup_says_its_progress_and_result_on_its_own_row_and_not_on_the_others()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow,
            [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction), Agent("claude", "Claude Code", ReadinessState.Failed, hooksDetail: DidNotComplete)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 2, "agent readiness");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsSetup, async _ =>
        {
            await release.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return new AgentSetupResult(true, "Registered. Start new agent sessions to verify hooks.", true);
        });
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);
        AgentReadinessRow Row(string id) => settings.Agents.Single(a => a.Id == id);

        var pending = settings.SetUpAgentAsync("claude");
        try
        {
            Assert.Equal("Repairing…", Row("claude").Status);
            Assert.Equal(Tone.Progress, Row("claude").StatusTone);
            Assert.Equal("", Row("copilot").Status);
        }
        finally { release.TrySetResult(); await pending; }

        Assert.Equal("Repaired · restart the bridge, then start a new session to check it", Row("claude").Status);
        Assert.Equal(Tone.Ok, Row("claude").StatusTone);
        Assert.Equal("", Row("copilot").Status);
        Assert.Equal(Tone.None, Row("copilot").StatusTone);
    }

    [Fact]
    public async Task A_rows_setup_result_goes_with_a_fresh_check_or_the_host_that_ran_it()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(false, "Hook setup incomplete: fixture partial work", true));
        host.On(HostOps.AgentsRefresh, _ => host.Status.Agents);

        await settings.SetUpAgentAsync("copilot");
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
        await settings.CheckAgentsAsync();
        Assert.Equal("", settings.Agents.Single().Status);

        await settings.SetUpAgentAsync("copilot");
        Assert.NotEqual("", settings.Agents.Single().Status);
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "the host gone");
        host.Start();
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "the restarted host's agents");
        Assert.Equal("", settings.Agents.Single().Status);
        Assert.Equal(Tone.None, settings.Agents.Single().StatusTone);
    }

    [Fact]
    public async Task A_setup_the_host_never_answers_says_on_its_row_that_hooks_may_have_changed()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        var never = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsSetup, _ => never.Task);
        settings.SetupTimeout = TimeSpan.FromMilliseconds(200);

        await settings.SetUpAgentAsync("copilot");

        Assert.Contains("took too long, and some hooks may have changed", settings.Agents.Single().Status);
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
    }

    [Fact]
    public async Task A_setup_still_running_when_its_host_goes_says_nothing_on_the_host_that_comes_back()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsSetup, _ => { started.TrySetResult(); return never.Task; });

        // The setup's own continuation is held until the host has gone and come back, so its
        // failure lands after the app saw the host go, whichever thread would have been first.
        var held = new HeldContext();
        var ui = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(held);
        Task pending;
        try { pending = settings.SetUpAgentAsync("copilot"); }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        await started.Task;
        Assert.Equal("Setting up…", settings.Agents.Single().Status);
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "the host gone");
        host.Start();
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "the restarted host's agents");
        await Wait.UntilAsync(() => held.Waiting, "the old setup's failure");
        while (!pending.IsCompleted) { held.Release(); await Task.Delay(10); }
        await pending;

        Assert.Equal("", settings.Agents.Single().Status);
        Assert.Equal(Tone.None, settings.Agents.Single().StatusTone);
    }

    [Fact]
    public async Task A_setup_the_host_refuses_says_why_on_its_row()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.NeedsAction)]) });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        const string refused = "C:\\Users\\dana\\.copilot\\agent-bridge-owner.json belongs to another installation; it was left alone";
        host.On(HostOps.AgentsSetup, _ => throw new InvalidOperationException(refused));

        await settings.SetUpAgentAsync("copilot");

        // Why, from a known set: the refusal's own words name a path, so they stay off the row.
        Assert.Equal("Setup failed · another bridge profile owns its hooks", settings.Agents.Single().Status);
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
        Assert.Equal(refused, settings.Error);
    }

    [Fact]
    public async Task Settings_never_sends_setup_to_older_or_read_only_hosts()
    {
        await using var older = new FakeHost();
        older.Start();
        await using var olderConnection = older.Connect(ui);
        var oldPage = new SettingsViewModel(olderConnection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await Wait.UntilAsync(() => oldPage.HostRunning, "the older host");
        await oldPage.SetUpAgentAsync("claude");
        Assert.Contains("does not support agent setup", oldPage.Error);
        Assert.Empty(older.Sent(HostOps.AgentsSetup));
        await ConnectedWith(FakeHost.StatusOf() with { ReadOnly = "fixture legacy host" });
        await Wait.UntilAsync(() => connection.Status?.ReadOnly is not null, "read-only status");

        Assert.False(settings.CanManageAgents);
        await settings.SetUpAgentAsync("claude", remove: true);

        Assert.Contains("fixture legacy host", settings.Error);
        Assert.Empty(host.Sent(HostOps.AgentsSetup));
    }

    [Fact]
    public async Task A_press_the_app_refuses_ends_on_the_agents_own_row()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3"), ReadOnly = "fixture legacy host" });
        await Wait.UntilAsync(() => settings.Agents.Count == 1 && connection.Status?.ReadOnly is not null, "the read-only agent row");

        await settings.SetUpAgentAsync("claude");

        Assert.Equal("Setup failed · this bridge is read-only", settings.Agents.Single().Status);
        Assert.Equal(Tone.Bad, settings.Agents.Single().StatusTone);
        Assert.Contains("fixture legacy host", settings.Error);
        Assert.Empty(host.Sent(HostOps.AgentsSetup));
    }

    [Fact]
    public async Task A_press_the_host_calls_done_that_changes_nothing_says_so_on_the_row()
    {
        await ConnectedWith(FakeHost.StatusOf() with { Agents = Readiness("1.2.3") });
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "agent readiness");
        host.On(HostOps.AgentsSetup, _ => new AgentSetupResult(true, "Registered.", false));
        host.On(HostOps.AgentsRefresh, _ => new AgentBridge.Transport.ChannelReply(host.Status.Agents!, ch => host.SendAsync(HostOps.StatusEvent, host.Status)));

        await settings.SetUpAgentAsync("claude");

        await Wait.UntilAsync(() => settings.Agents.SingleOrDefault()?.Status.StartsWith("Nothing changed", StringComparison.Ordinal) == true, "the nothing-changed note",
            why: () => settings.Agents.SingleOrDefault()?.Status ?? "none");
        Assert.Equal(Tone.Warn, settings.Agents.Single().StatusTone);
    }

    [Theory]
    [InlineData(ReadinessState.Unknown, HookSetupState.NotSetUp, "Set up")]
    [InlineData(ReadinessState.NeedsAction, HookSetupState.NotSetUp, "Set up")]
    [InlineData(ReadinessState.Failed, HookSetupState.Incomplete, "Repair")]
    [InlineData(ReadinessState.Working, HookSetupState.Completed, null)]
    public void A_row_labels_its_button_for_what_the_host_reports(ReadinessState hooks, HookSetupState setup, string? verb)
    {
        var row = new AgentReadinessRow(Agent("claude", "Claude Code", hooks, setup: setup), canManage: true);

        Assert.Equal(verb, row.SetUpVerb);
    }

    [Fact]
    public async Task A_readiness_probe_failure_is_shown_instead_of_reporting_success()
    {
        host.On(HostOps.AgentsRefresh, _ => throw new InvalidOperationException("readiness scan refused"));
        await Connected();

        await settings.CheckAgentsAsync();

        Assert.Equal("readiness scan refused", settings.Error);
        Assert.False(settings.Busy);
    }

    // The same, for a save the host takes its time over: held by awaiting, not by a pool thread (#511).
    void SavesAsync(Func<System.Text.Json.JsonElement, Task<HostSettingsView>> save) => host.OnAsync(HostOps.Settings, async d =>
    {
        var saved = await save(d);
        host.Status = host.Status with { Settings = saved };
        return new SettingsResult(saved, false);
    });

    [Fact]
    public async Task Signing_in_asks_the_host_through_the_relay_named_and_shows_the_code_it_reports()
    {
        host.On(HostOps.SignIn, _ => new SignInStatus(SignInState.Pending));
        await Connected();
        Assert.Equal("https://relay.default", settings.RelayUrl);

        settings.RelayUrl = " https://relay.example ";
        await settings.SignInAsync();
        host.Status = FakeHost.StatusOf() with { SignIn = new SignInStatus(SignInState.Pending, "ABCD-1234", "https://github.com/login/device") };
        await host.SendAsync(HostOps.StatusEvent, host.Status);

        Assert.Equal("https://relay.example", Assert.Single(host.Sent(HostOps.SignIn)).GetProperty("relay").GetString());
        Assert.Equal("https://relay.example", prefs.Relay);
        await Wait.UntilAsync(() => settings.SignInCode == "ABCD-1234", "the device code");
        Assert.True(settings.SignInPending);
        Assert.False(settings.CanSignIn);
    }

    // There is one relay (owner, Dec 15): whatever relay was saved (an old production name, staging, self-hosted, a lookalike, or
    // text that is no address), a release build signs in to its own.
    [Theory]
    [InlineData("https://relay.bad-duck.com")]
    [InlineData("https://relay.slipgates.com")]
    [InlineData("https://staging.relay.example")]
    [InlineData("https://relay.slipgates.com.evil.example")]
    [InlineData("https://staging.relay.example:8443")]
    [InlineData("not an address")]
    public async Task A_release_build_signs_in_to_its_own_relay_whatever_was_saved(string saved)
    {
        host.On(HostOps.SignIn, _ => new SignInStatus(SignInState.Pending));
        prefs = prefs with { Relay = saved };
        var release = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.slipgates.com", relayEditable: false);
        await Connected();

        release.RelayUrl = "https://relay.typed";
        await release.SignInAsync();

        Assert.False(release.RelayEditable);
        Assert.Equal("https://relay.slipgates.com", Assert.Single(host.Sent(HostOps.SignIn)).GetProperty("relay").GetString());
    }

    // Nor does a host's relay.txt from a staging sign-in move a release build's next sign-in off its own relay.
    [Fact]
    public void A_release_build_signs_in_to_its_own_relay_whatever_the_host_last_used()
    {
        var folder = Path.Combine(host.Folder, "test");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "relay.txt"), "https://staging.relay.example:8443/\n");

        var release = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.slipgates.com", relayEditable: false);

        Assert.Equal("https://relay.slipgates.com", release.RelayUrl);
        Assert.Equal("Sign in with GitHub to relay.slipgates.com", release.SignInLabel);
    }

    [Fact]
    public async Task Turning_off_approval_from_other_devices_writes_it_through_the_host_and_offers_a_restart()
    {
        host.On(HostOps.Settings, _ => new SettingsResult(new HostSettingsView(false), RestartRequired: true));
        await Connected();
        Assert.True(settings.RemoteApproval);

        settings.RemoteApproval = false;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1, "host.settings");
        host.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(false), RestartRequired = true };
        await host.SendAsync(HostOps.StatusEvent, host.Status);

        Assert.False(host.Sent(HostOps.Settings)[0].GetProperty("remoteApproval").GetBoolean());
        await Wait.UntilAsync(() => settings.RestartRequired && !settings.RemoteApproval, "the restart offer");
    }

    [Fact]
    public async Task The_fleet_name_toggle_saves_through_the_host_and_refreshes_without_a_restart_or_status_event()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, FleetLaunchRule: "on") };
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.Settings, async data =>
        {
            saveStarted.TrySetResult();
            await release.Task;
            host.Status = host.Status with { Settings = host.Status.Settings with { FleetLaunchRule = data.GetProperty("fleetLaunchRule").GetString() } };
            return new SettingsResult(host.Status.Settings, RestartRequired: false);
        });
        await ConnectedWith(host.Status);
        Assert.True(settings.CanChangeFleetLaunchRule);
        Assert.True(settings.FleetLaunchNamesEnabled);
        var disabled = false;
        settings.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SettingsViewModel.CanChangeFleetLaunchRule)) { disabled |= !settings.CanChangeFleetLaunchRule; } };

        try
        {
            settings.FleetLaunchNamesEnabled = false;
            await saveStarted.Task.WaitAsync(FakeHost.Patience * Wait.Watchdog);
            Assert.True(disabled);
            Assert.True(settings.Busy);
            Assert.False(settings.FleetLaunchNamesSave.IsCompleted);
            Assert.False(settings.CanChangeFleetLaunchRule);
            Assert.True(settings.FleetLaunchNamesEnabled);
            Assert.Equal("off", Assert.Single(host.Sent(HostOps.Settings)).GetProperty("fleetLaunchRule").GetString());
        }
        finally { release.TrySetResult(); }

        await settings.FleetLaunchNamesSave;
        Assert.Null(settings.Error);
        Assert.False(settings.Busy);
        Assert.False(settings.FleetLaunchNamesEnabled);
        Assert.True(settings.CanChangeFleetLaunchRule);
        settings.FleetLaunchNamesEnabled = true;
        await settings.FleetLaunchNamesSave;
        Assert.Null(settings.Error);
        Assert.False(settings.Busy);
        Assert.True(settings.FleetLaunchNamesEnabled);
        Assert.True(settings.CanChangeFleetLaunchRule);
        Assert.Equal(2, host.Sent(HostOps.Settings).Count);
        Assert.Equal("on", host.Sent(HostOps.Settings)[1].GetProperty("fleetLaunchRule").GetString());
        Assert.False(settings.RestartRequired);
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    // #8877: the Copilot account picker saves launch.copilotAuth through the host and offers the restart it needs; an
    // older host, which does not report it, never receives a write.
    [Fact]
    public async Task The_copilot_account_picker_saves_through_the_host_and_offers_the_restart()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, CopilotAuth: "auto") };
        host.On(HostOps.Settings, data =>
        {
            host.Status = host.Status with { Settings = host.Status.Settings with { CopilotAuth = data.GetProperty("copilotAuth").GetString() }, RestartRequired = true };
            return new SettingsResult(host.Status.Settings, RestartRequired: true);
        });
        await ConnectedWith(host.Status);
        Assert.True(settings.CanChangeCopilotAuth);
        Assert.Equal(0, settings.CopilotAuthIndex);

        settings.CopilotAuthIndex = 2;
        await settings.CopilotAuthSave;

        Assert.Null(settings.Error);
        Assert.Equal("cli", Assert.Single(host.Sent(HostOps.Settings)).GetProperty("copilotAuth").GetString());
        Assert.Equal(2, settings.CopilotAuthIndex);
        await Wait.UntilAsync(() => settings.RestartRequired, "the restart offer");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public async Task An_older_host_never_receives_a_copilot_account_write(string? auth)
    {
        await using var older = new FakeHost { Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, CopilotAuth: auth) } };
        older.Start();
        await using var olderConnection = older.Connect(ui);
        var page = new SettingsViewModel(olderConnection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        try
        {
            await Wait.UntilAsync(() => page.HostRunning, "the older host");

            Assert.False(page.CanChangeCopilotAuth);
            page.CopilotAuthIndex = 1;
            await olderConnection.CallAsync(FakeHost.Barrier);

            Assert.Empty(older.Sent(HostOps.Settings));
        }
        finally { page.Detach(); }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("unknown", true)]
    [InlineData("on", false)]
    public async Task An_older_or_non_managing_host_never_receives_a_fleet_name_toggle_write(string? rule, bool manage)
    {
        await using var older = new FakeHost { Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, FleetLaunchRule: rule) } };
        if (!manage) { older.Capabilities.Remove(HostOps.Capability); }
        older.Start();
        await using var olderConnection = older.Connect(ui);
        var page = new SettingsViewModel(olderConnection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        try
        {
            await Wait.UntilAsync(() => page.HostRunning, "the older host");

            Assert.False(page.CanChangeFleetLaunchRule);
            page.FleetLaunchNamesEnabled = !page.FleetLaunchNamesEnabled;
            await olderConnection.CallAsync(FakeHost.Barrier);

            Assert.Empty(older.Sent(HostOps.Settings));
        }
        finally { page.Detach(); }
    }

    [Fact]
    public async Task A_refused_fleet_name_save_shows_the_error_and_keeps_the_hosts_rule()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, FleetLaunchRule: "on") };
        host.On(HostOps.Settings, _ => throw new InvalidOperationException("fixture refusal"));
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.CanChangeFleetLaunchRule, "the fleet name control");

        settings.FleetLaunchNamesEnabled = false;
        await Wait.UntilAsync(() => settings.HasError && !settings.Busy, "the refused fleet name save");

        Assert.Contains("fixture refusal", settings.Error);
        Assert.True(settings.FleetLaunchNamesEnabled);
    }

    [Fact]
    public async Task The_agent_messaging_toggle_saves_the_scope_through_the_host_and_reads_it_back_without_a_restart()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, AgentMessagingScope: "same-person") };
        host.On(HostOps.Settings, data =>
        {
            host.Status = host.Status with { Settings = host.Status.Settings with { AgentMessagingScope = data.GetProperty("agentMessagingScope").GetString() } };
            return new SettingsResult(host.Status.Settings, RestartRequired: false);
        });
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.CanChangeAgentMessaging, "the agent messaging control");
        Assert.True(settings.AgentMessagingSamePerson);
        settings.AgentMessagingSamePerson = true;
        await connection.CallAsync(FakeHost.Barrier);
        Assert.Empty(host.Sent(HostOps.Settings));

        settings.AgentMessagingSamePerson = false;
        await Wait.UntilAsync(() => !settings.Busy && !settings.AgentMessagingSamePerson, "the scope saved off");
        settings.AgentMessagingSamePerson = true;
        await Wait.UntilAsync(() => !settings.Busy && settings.AgentMessagingSamePerson, "the scope saved on");

        Assert.Equal("off", host.Sent(HostOps.Settings)[0].GetProperty("agentMessagingScope").GetString());
        Assert.Equal("same-person", host.Sent(HostOps.Settings)[1].GetProperty("agentMessagingScope").GetString());
        Assert.False(settings.RestartRequired);
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("everyone", true)]
    [InlineData("off", false)]
    public async Task An_older_or_non_managing_host_never_receives_an_agent_messaging_write(string? scope, bool manage)
    {
        await using var older = new FakeHost { Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, AgentMessagingScope: scope) } };
        if (!manage) { older.Capabilities.Remove(HostOps.Capability); }
        older.Start();
        await using var olderConnection = older.Connect(ui);
        var page = new SettingsViewModel(olderConnection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        try
        {
            await Wait.UntilAsync(() => page.HostRunning, "the older host");

            Assert.False(page.CanChangeAgentMessaging);
            if (manage) { Assert.Equal(scope == "off" ? "Off" : "Unknown", page.AgentMessagingStatus.Split(':')[0]); }
            page.AgentMessagingSamePerson = !page.AgentMessagingSamePerson;
            await olderConnection.CallAsync(FakeHost.Barrier);

            Assert.Empty(older.Sent(HostOps.Settings));
        }
        finally { page.Detach(); }
    }

    [Fact]
    public async Task A_kill_that_keeps_messaging_off_disables_the_toggle_and_names_why()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, AgentMessagingScope: "off", AgentMessagingOffBy: "kill") };
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.HostRunning, "the host");

        Assert.False(settings.CanChangeAgentMessaging);
        Assert.Contains("kill record", settings.AgentMessagingStatus);
    }

    // P1: a config.json problem the host says refuses the switch's write disables it with the reason, never a flip back.
    [Fact]
    public async Task A_config_problem_that_refuses_the_switch_disables_it_and_names_why()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, AgentMessagingScope: "off", AgentMessagingOffBy: "config") };
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.HostRunning, "the host");

        Assert.False(settings.CanChangeAgentMessaging);
        Assert.Contains("config.json has a problem", settings.AgentMessagingStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_agent_messaging_off_asks_first_and_writes_only_when_confirmed(bool confirmed)
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, AgentMessagingScope: "same-person") };
        host.On(HostOps.Settings, data =>
        {
            host.Status = host.Status with { Settings = host.Status.Settings with { AgentMessagingScope = data.GetProperty("agentMessagingScope").GetString() } };
            return new SettingsResult(host.Status.Settings, RestartRequired: false);
        });
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.CanChangeAgentMessaging, "the agent messaging control");
        var asked = 0;
        settings.ConfirmAgentMessagingOff = () => { asked++; return Task.FromResult(confirmed); };

        settings.AgentMessagingSamePerson = false;
        await Wait.UntilAsync(() => asked == 1 && !settings.Busy, "the question");
        await connection.CallAsync(FakeHost.Barrier);

        Assert.Equal(confirmed ? 1 : 0, host.Sent(HostOps.Settings).Count);
        Assert.Equal(!confirmed, settings.AgentMessagingSamePerson);
    }

    [Fact]
    public async Task A_refused_agent_messaging_save_shows_the_error_and_keeps_the_hosts_scope()
    {
        host.Status = host.Status with { Settings = new HostSettingsView(true, AgentMessagingScope: "off") };
        host.On(HostOps.Settings, _ => throw new InvalidOperationException("fixture refusal"));
        await ConnectedWith(host.Status);
        await Wait.UntilAsync(() => settings.CanChangeAgentMessaging, "the agent messaging control");

        settings.AgentMessagingSamePerson = true;
        await Wait.UntilAsync(() => settings.HasError && !settings.Busy, "the refused agent messaging save");

        Assert.Contains("fixture refusal", settings.Error);
        Assert.False(settings.AgentMessagingSamePerson);
    }

    [Fact]
    public async Task Sign_in_from_devices_is_off_until_turned_on_through_the_host_and_then_offers_a_restart()
    {
        host.On(HostOps.Settings, _ => new SettingsResult(new HostSettingsView(true, PhoneSignIn: true), RestartRequired: true));
        await Connected();
        Assert.False(settings.PhoneSignIn);

        settings.PhoneSignIn = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1, "host.settings");
        host.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, PhoneSignIn: true), RestartRequired = true };
        await host.SendAsync(HostOps.StatusEvent, host.Status);

        Assert.True(host.Sent(HostOps.Settings)[0].GetProperty("phoneSignIn").GetBoolean());
        await Wait.UntilAsync(() => settings.RestartRequired && settings.PhoneSignIn, "the restart offer");
    }

    // #972 slice 2, in Creative's words (6700914747): read-only, only while the running host has the
    // switch on, and nobody until the machine's roster lists someone.
    [Fact]
    public async Task Devices_that_can_sign_Copilot_in_are_listed_under_the_switch_only_while_the_host_has_it_on()
    {
        await Connected();
        Assert.False(settings.ShowSignInDevices);
        // Turned on, not yet applied: the running host says nobody, so nothing is listed.
        host.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, PhoneSignIn: true), RestartRequired = true };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.PhoneSignIn, "the switch");
        Assert.False(settings.ShowSignInDevices);

        host.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, PhoneSignIn: true), SignInDevices = new(SignInDeviceStates.None, []) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.ShowSignInDevices, "the list");
        Assert.Empty(settings.SignInDevices);
        Assert.Equal("No devices can sign Copilot in here yet.", settings.SignInDevicesEmpty);
        Assert.Equal("Adding a device comes in a later update.", settings.SignInDevicesNote);

        host.Status = host.Status with { SignInDevices = new(SignInDeviceStates.Ready, [new("iPhone", "phone", "iOS"), new("Work laptop", "app", "Windows", true), new("Kitchen", "pwa", "Windows")]) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.SignInDevices.Count == 3, "the devices");
        Assert.Equal(new SignInDeviceRow[] { new("iPhone", "Phone · iOS"), new("Work laptop (this device)", "App · Windows"), new("Kitchen", "Browser · Windows") }, settings.SignInDevices);
        Assert.Equal("", settings.SignInDevicesEmpty);
        Assert.Equal("Removing a single device comes later. To stop them all, turn this off.", settings.SignInDevicesNote);

        host.Status = host.Status with { SignInDevices = new(SignInDeviceStates.Unreadable, []) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.SignInDevicesEmpty == "Can't read the device list on this machine.", "unreadable");
        Assert.Empty(settings.SignInDevices);
        Assert.Equal("", settings.SignInDevicesNote);
    }
    [Fact]
    public async Task Keeping_a_Dev_Box_awake_is_offered_on_a_Dev_Box_only_and_turned_on_through_the_host()
    {
        Saves(d => new HostSettingsView(true, DevBoxKeepAwake: d.GetProperty("devBoxKeepAwake").GetBoolean()));
        await Connected();
        Assert.False(settings.ShowDevBox);
        // Not a Dev Box: nothing to offer, and nothing is sent.
        settings.DevBoxKeepAwake = true;
        Assert.Empty(host.Sent(HostOps.Settings));

        host.Status = FakeHost.StatusOf() with { DevBox = new DevBoxStatus(false, 15) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.ShowDevBox, "the Dev Box's setting");
        Assert.False(settings.DevBoxKeepAwake);
        Assert.StartsWith("Off:", settings.DevBoxText);

        settings.DevBoxKeepAwake = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "host.settings");
        Assert.True(host.Sent(HostOps.Settings)[0].GetProperty("devBoxKeepAwake").GetBoolean());
        // Acknowledged, but the host's status event has not come yet: the switch says on, and
        // turning it off then is a change, not lost as none.
        Assert.True(settings.DevBoxKeepAwake);
        settings.DevBoxKeepAwake = false;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2 && !settings.Busy, "the change back");
        Assert.False(host.Sent(HostOps.Settings)[1].GetProperty("devBoxKeepAwake").GetBoolean());
        // Turned on and straight back off before either is answered: off is what is kept.
        settings.DevBoxKeepAwake = true;
        settings.DevBoxKeepAwake = false;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 4 && !settings.Busy, "both changes");
        Assert.False(host.Sent(HostOps.Settings)[3].GetProperty("devBoxKeepAwake").GetBoolean());
        Assert.False(settings.DevBoxKeepAwake);

        // A pass that failed is said in words a person can act on.
        host.Status = FakeHost.StatusOf() with
        {
            Settings = new HostSettingsView(true, DevBoxKeepAwake: true),
            DevBox = new DevBoxStatus(true, 15, new DevBoxPass(Make.T0, "failed", "No Dev Center token. Run 'az login' as this user.", Alarming: true)),
        };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.DevBoxAlarm is not null, "the alarm");
        Assert.True(settings.DevBoxKeepAwake);
        Assert.Contains("az login", settings.DevBoxAlarm);
        Assert.Contains("Last pass at", settings.DevBoxText);

        // A Dev Box whose agent settings the host cannot use is still shown, with its alarm,
        // before any pass has run.
        host.Status = FakeHost.StatusOf() with
        {
            Settings = new HostSettingsView(true, DevBoxKeepAwake: true),
            DevBox = new DevBoxStatus(true, 15, Problem: "its devCenterUri is not a Dev Center address"),
        };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.DevBoxAlarm?.Contains("could not be used") == true, "the settings alarm");
        Assert.True(settings.ShowDevBox);
        Assert.Contains("not a Dev Center address", settings.DevBoxAlarm);
    }

    [Fact]
    public async Task A_keep_awake_change_made_elsewhere_after_this_apps_is_shown_even_when_its_own_status_event_was_missed()
    {
        Saves(d => new HostSettingsView(true, DevBoxKeepAwake: d.GetProperty("devBoxKeepAwake").GetBoolean()));
        host.Status = FakeHost.StatusOf() with { DevBox = new DevBoxStatus(false, 15) };
        await Connected();
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.ShowDevBox, "the Dev Box's setting");
        settings.DevBoxKeepAwake = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "host.settings");

        // Its status event never came; another app turned it off since, and this status says so.
        host.Status = FakeHost.StatusOf() with { DevBox = new DevBoxStatus(false, 15) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);

        await Wait.UntilAsync(() => !settings.DevBoxKeepAwake, "the host's word, read again");
        // And turning it on again is a change, not discarded as none.
        settings.DevBoxKeepAwake = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2, "host.settings again");
        Assert.True(host.Sent(HostOps.Settings)[1].GetProperty("devBoxKeepAwake").GetBoolean());
    }

    [Fact]
    public async Task Answering_folder_trust_from_devices_is_turned_on_here_with_this_app_approved_and_each_device_is_approved_here()
    {
        const string phone = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", gone = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(phone, "Dana's phone"));
        link.PeopleNow.Add(new FleetHost(link.DeviceId!, "This app, as the relay lists it"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true, RemoteFolderTrust: true,
            RemoteFolderTrustDevices: d.TryGetProperty("remoteFolderTrustDevices", out var l) ? [.. l.EnumerateArray().Select(e => e.GetString()!)] : null));
        await Connected();
        Assert.False(settings.RemoteFolderTrust);
        Assert.False(settings.ShowTrustDevices);

        settings.RemoteFolderTrust = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1, "host.settings");
        var first = host.Sent(HostOps.Settings)[0];
        Assert.True(first.GetProperty("remoteFolderTrust").GetBoolean());
        Assert.Equal([link.DeviceId], first.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
        await Wait.UntilAsync(() => !settings.Busy, "the change made");

        // Another device approved at the machine's terminal since.
        host.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [link.DeviceId!, gone]) };
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => settings.ShowTrustDevices && settings.TrustDevices.Count == 3, "the devices");
        Assert.Equal([$"This app ({Environment.MachineName}) · a1a1a1a1", "Dana's phone · b2b2b2b2", "A device not connected now · c3c3c3c3"], settings.TrustDevices.Select(d => d.Label));
        Assert.Equal([true, false, true], settings.TrustDevices.Select(d => d.Approved));

        var rows = settings.TrustDevices;
        settings.TrustDevices[1].Approved = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2, "the phone approved");
        Assert.Equal([link.DeviceId, gone, phone], host.Sent(HostOps.Settings)[1].GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
        Assert.False(host.Sent(HostOps.Settings)[1].TryGetProperty("remoteFolderTrust", out _));
        // A presence update keeps the rows on screen as they are.
        link.Raise();
        await Task.Delay(100);
        Assert.Same(rows, settings.TrustDevices);
    }

    [Fact]
    public async Task Settings_says_which_devices_may_approve_one_with_hidden_characters_and_why_whether_folder_trust_is_on_or_off()
    {
        const string phone = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
        var inherited = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [phone], EscapedApproval: EscapedApproval.Confirm);
        await ConnectedWith(FakeHost.StatusOf() with { Settings = inherited });
        await Wait.UntilAsync(() => settings.EscapedApprovalText.Contains("approved above for folder-trust questions"), "inherited while folder trust is on");

        // Folder trust off, the phone still listed and its row hidden: Approve is the machine's only.
        async Task Now(HostSettingsView view)
        {
            host.Status = FakeHost.StatusOf() with { Settings = view };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            await Wait.UntilAsync(() => Equals(connection.Status?.Settings, view), "the host's status");
            settings.Refresh();
        }
        await Now(inherited with { RemoteFolderTrust = false });
        Assert.False(settings.ShowTrustDevices);
        Assert.Contains("Approve only at this machine while folder-trust questions are answered only here", settings.EscapedApprovalText);

        // A list of config.json's own is shown either way, by short id.
        await Now(inherited with { RemoteFolderTrust = false, EscapedApprovalDevices = [phone] });
        Assert.Contains("1 device(s) listed in config.json (permissions.escapedApprovalDevices): a1a1a1a1", settings.EscapedApprovalText);
        await Now(inherited with { EscapedApproval = EscapedApproval.Machine });
        Assert.Contains("Approve only at this machine (permissions.escapedApproval)", settings.EscapedApprovalText);
    }

    [Fact]
    public async Task Two_quick_device_changes_go_one_after_the_other_so_neither_undoes_the_other()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true, RemoteFolderTrust: true,
            RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]));
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");

        // Revoke this app, then approve the phone, before any status event.
        settings.TrustDevices.Single(d => d.Id == a).Approved = false;
        settings.TrustDevices.Single(d => d.Id == b).Approved = true;

        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2, "both changes");
        var sent = host.Sent(HostOps.Settings).Select(s => s.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()).ToList()).ToList();
        Assert.Equal([], sent[0]);
        Assert.Equal([b], sent[1]);
    }

    [Fact]
    public async Task A_change_made_after_the_last_is_in_but_before_its_status_event_keeps_what_the_last_one_did()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true, RemoteFolderTrust: true,
            RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]));
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");

        // Revoked, and the host's reply is in; its status event is not.
        settings.TrustDevices.Single(d => d.Id == a).Approved = false;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "the revocation made");
        Assert.Equal([a], connection.Status!.Settings.RemoteFolderTrustDevices!);
        // Shown as the host acknowledged it, not as the status from before says.
        Assert.False(settings.TrustDevices.Single(d => d.Id == a).Approved);

        settings.TrustDevices.Single(d => d.Id == b).Approved = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2, "the phone approved");
        Assert.Equal([b], host.Sent(HostOps.Settings)[1].GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task A_status_that_arrives_while_a_change_is_on_its_way_is_checked_once_the_change_is_in()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        host.OnAsync(HostOps.Settings, async d =>
        {
            var saved = new HostSettingsView(true, RemoteFolderTrust: true,
                RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]);
            // Saved, then this app revoked at the machine's terminal before the reply went: that
            // status arrives first.
            host.Status = host.Status with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [b]) };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            return new SettingsResult(saved, false);
        });
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");

        settings.TrustDevices.Single(d => d.Id == b).Approved = true;

        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "the phone approved");
        await Wait.UntilAsync(() => !settings.TrustDevices.Single(d => d.Id == a).Approved && settings.TrustDevices.Single(d => d.Id == b).Approved, "what the host has now");
    }

    [Fact]
    public async Task Turned_on_with_none_approved_this_apps_box_is_ticked_once_the_change_is_in_and_a_refused_switch_shows_the_hosts_word()
    {
        var link = new FleetTests.FakeFleetLink();
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true,
            RemoteFolderTrust: d.TryGetProperty("remoteFolderTrust", out var t) ? t.GetBoolean() : host.Status.Settings.RemoteFolderTrust,
            RemoteFolderTrustDevices: d.TryGetProperty("remoteFolderTrustDevices", out var l) ? [.. l.EnumerateArray().Select(e => e.GetString()!)] : host.Status.Settings.RemoteFolderTrustDevices));
        await Connected();
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 1, "this app's row");

        // No status event follows: the row shows the host's reply once the change is in.
        settings.RemoteFolderTrust = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "the change made");
        await Wait.UntilAsync(() => settings.TrustDevices.Single().Approved, "this app's box ticked");

        // Refused: the switch is told the host's word again after the change it asked for.
        var told = new List<bool>();
        settings.PropertyChanged += (_, e) => { if (e.PropertyName is "" or nameof(SettingsViewModel.RemoteFolderTrust)) { lock (told) { told.Add(settings.RemoteFolderTrust); } } };
        host.On(HostOps.Settings, _ => throw new InvalidOperationException("the config file is locked"));
        settings.RemoteFolderTrust = false;
        await Wait.UntilAsync(() => settings.HasError && !settings.Busy, "the refusal");
        await Wait.UntilAsync(() => { lock (told) { return told.Count > 0 && told[^1]; } }, "the switch told it is still on");
        Assert.True(settings.RemoteFolderTrust);
    }

    [Fact]
    public async Task A_status_that_arrives_during_a_change_that_fails_is_still_checked()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true, RemoteFolderTrust: true,
            RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]));
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");
        // The phone approved; the reply is in and held, its status event never sent.
        settings.TrustDevices.Single(d => d.Id == b).Approved = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "the phone approved");

        // The next change fails, after the phone was revoked at the terminal and that status came.
        host.OnAsync(HostOps.Settings, async _ =>
        {
            host.Status = host.Status with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            throw new InvalidOperationException("the config file is locked");
        });
        settings.TrustDevices.Single(d => d.Id == a).Approved = false;

        await Wait.UntilAsync(() => settings.HasError && !settings.Busy, "the refusal");
        await Wait.UntilAsync(() => !settings.TrustDevices.Single(d => d.Id == b).Approved && settings.TrustDevices.Single(d => d.Id == a).Approved, "what the host has now");
    }

    [Fact]
    public async Task A_device_revoked_at_the_terminal_while_another_is_approved_here_stays_revoked()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", c = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        link.PeopleNow.Add(new FleetHost(c, "Dana's browser"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        static string[] List(System.Text.Json.JsonElement d, string name) => d.TryGetProperty(name, out var l) ? [.. l.EnumerateArray().Select(e => e.GetString()!)] : [];
        var calls = 0;
        // As the host does: a list made from one that is no longer saved changes nothing.
        host.On(HostOps.Settings, d =>
        {
            // The phone is revoked at the machine's terminal just as the first change goes.
            if (Interlocked.Increment(ref calls) == 1) { host.Status = host.Status with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) }; }
            var current = host.Status.Settings.RemoteFolderTrustDevices ?? [];
            if (d.TryGetProperty("remoteFolderTrustDevicesWas", out _) && !List(d, "remoteFolderTrustDevicesWas").ToHashSet().SetEquals(current)) { return new SettingsResult(host.Status.Settings, false, Conflict: true); }
            host.Status = host.Status with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: List(d, "remoteFolderTrustDevices")) };
            return new SettingsResult(host.Status.Settings, false);
        });
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a, b]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 3, "the devices");

        settings.TrustDevices.Single(d => d.Id == c).Approved = true;

        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2 && !settings.Busy, "the browser approved");
        Assert.Equal([a, c], List(host.Sent(HostOps.Settings)[1], "remoteFolderTrustDevices"));
        Assert.Equal([a, c], host.Status.Settings.RemoteFolderTrustDevices!);
        Assert.False(settings.HasError);
        await Wait.UntilAsync(() => !settings.TrustDevices.Single(d => d.Id == b).Approved && settings.TrustDevices.Single(d => d.Id == c).Approved, "the phone still revoked");
    }

    [Fact]
    public async Task A_device_that_connects_while_a_change_is_on_its_way_leaves_the_boxes_showing_what_was_asked()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", c = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SavesAsync(async d =>
        {
            await FakeHost.Until(gate.Task);
            return new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]);
        });
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2 && settings.TrustDevices.Single(d => d.Id == a).Approved, "the devices");

        try
        {
            settings.TrustDevices.Single(d => d.Id == b).Approved = true;
            await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1, "the phone's approval sent");
            // A browser connects while it is on its way: the rows are made again, the phone's still ticked.
            link.PeopleNow.Add(new FleetHost(c, "Dana's browser"));
            link.Raise();
            await Wait.UntilAsync(() => settings.TrustDevices.Count == 3, "the browser's row");
            Assert.Equal([true, true, false], settings.TrustDevices.Select(d => d.Approved));
        }
        finally { gate.TrySetResult(); }
        await Wait.UntilAsync(() => !settings.Busy, "the phone approved");
        Assert.Equal([true, true, false], settings.TrustDevices.Select(d => d.Approved));
    }

    [Fact]
    public async Task A_box_not_being_changed_shows_the_hosts_word_while_another_change_is_on_its_way()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SavesAsync(async d =>
        {
            await FakeHost.Until(gate.Task);
            return new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]);
        });
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: []) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");

        try
        {
            // A click runs on the UI thread, not concurrently with a posted redraw.
            ui.Post(() => settings.TrustDevices.Single(d => d.Id == b).Approved = true);
            await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1, "the phone's approval sent");
            // This app approved at the machine's terminal meanwhile: its box says so at once.
            host.Status = host.Status with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            await Wait.UntilAsync(() => settings.TrustDevices.Single(d => d.Id == a).Approved, "this app's box ticked");
            Assert.True(settings.TrustDevices.Single(d => d.Id == b).Approved);
        }
        finally { gate.TrySetResult(); }
    }

    [Fact]
    public async Task This_app_allowed_from_the_Launch_page_is_ticked_here_even_when_its_status_comes_before_the_reply()
    {
        var link = new FleetTests.FakeFleetLink();
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        host.OnAsync(HostOps.Settings, async d =>
        {
            var saved = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]);
            host.Status = host.Status with { Settings = saved };
            await host.SendAsync(HostOps.StatusEvent, host.Status);
            return new SettingsResult(saved, false);
        });
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: []) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 1, "this app's row");
        Assert.False(settings.TrustDevices.Single().Approved);

        // As the Launch page's "Allow answering from this app" does.
        await TrustEditor.For(connection).EditAsync(now => new SettingsRequest(RemoteFolderTrustDevices: [.. now.RemoteFolderTrustDevices ?? [], link.DeviceId!]));

        await Wait.UntilAsync(() => settings.TrustDevices.Single().Approved, "this app's box ticked");
    }

    [Fact]
    public async Task A_status_that_comes_while_the_host_is_read_again_is_checked_after_the_read()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true, RemoteFolderTrust: true,
            RemoteFolderTrustDevices: [.. d.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()!)]));
        var before = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) };
        await ConnectedWith(before);
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");
        // The phone approved; the reply is in and held, its status event not sent yet.
        settings.TrustDevices.Single(d => d.Id == b).Approved = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 1 && !settings.Busy, "the phone approved");
        var approved = host.Status;

        // A status from before arrives late, so the host is read again; that read is answered
        // from before the phone's status event, which comes while it is on its way.
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (Interlocked.Increment(ref reads) > 1) { return host.Status; }
            await host.SendAsync(HostOps.StatusEvent, approved);
            return before;
        });
        await host.SendAsync(HostOps.StatusEvent, before);

        await Wait.UntilAsync(() => Volatile.Read(ref reads) >= 1, "the host read again");
        // Its answer, older than the status that came meanwhile, has been taken in by now.
        await Task.Delay(300);
        await Wait.UntilAsync(() => settings.TrustDevices.Single(d => d.Id == b).Approved, "what the host has now");
    }
    [Fact]
    public async Task A_device_ticked_and_unticked_quickly_ends_unapproved_and_so_does_the_switch()
    {
        const string a = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", b = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var link = new FleetTests.FakeFleetLink();
        link.PeopleNow.Add(new FleetHost(b, "Dana's phone"));
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel(), settings);
        await using var fleet = new Fleet(link, main, ui, h => throw new InvalidOperationException("no machines"));
        Saves(d => new HostSettingsView(true,
            RemoteFolderTrust: d.TryGetProperty("remoteFolderTrust", out var t) ? t.GetBoolean() : host.Status.Settings.RemoteFolderTrust,
            RemoteFolderTrustDevices: d.TryGetProperty("remoteFolderTrustDevices", out var l) ? [.. l.EnumerateArray().Select(e => e.GetString()!)] : host.Status.Settings.RemoteFolderTrustDevices));
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [a]) });
        await Wait.UntilAsync(() => settings.TrustDevices.Count == 2, "the devices");

        var phone = settings.TrustDevices.Single(d => d.Id == b);
        phone.Approved = true;
        phone.Approved = false;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 2, "both clicks");
        Assert.Equal([a], host.Sent(HostOps.Settings)[1].GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
        Assert.False(phone.Approved);

        settings.RemoteFolderTrust = false;
        settings.RemoteFolderTrust = true;
        await Wait.UntilAsync(() => host.Sent(HostOps.Settings).Count == 4, "both switches");
        Assert.True(host.Sent(HostOps.Settings)[3].GetProperty("remoteFolderTrust").GetBoolean());
    }

    // Install updates beside running sessions: a copy of the app that is not an installation says why and stays off.
    [Fact]
    public async Task Slot_installs_switched_on_outside_an_installation_says_why_and_stays_off()
    {
        await Connected();
        await Wait.UntilAsync(() => !settings.Busy, "nothing under way");

        settings.SlotInstalls = true;
        await Wait.UntilAsync(() => !settings.Busy, "the switch answered");

        Assert.False(settings.SlotInstalls);
        Assert.Contains("not an installation", settings.Error, StringComparison.Ordinal);
    }

    // #8860: with slots off the hosts run from current\, where an older host admits only current\AgentBridge.exe. An app
    // still in a slot restarts onto it; one that cannot says to quit and start it from the Start menu.
    [Fact]
    public void Slots_off_moves_an_app_in_a_slot_onto_current_or_says_how()
    {
        var moved = new List<string>();
        Assert.Null(SettingsViewModel.AfterSlotsOff([], null, e => { moved.Add(e); return null; }));
        Assert.Empty(moved);

        Assert.Null(SettingsViewModel.AfterSlotsOff([], @"C:\i\current\AgentBridge.exe", e => { moved.Add(e); return null; }));
        Assert.Equal([@"C:\i\current\AgentBridge.exe"], moved);

        var refused = SettingsViewModel.AfterSlotsOff([], @"C:\i\current\AgentBridge.exe", _ => "access denied");
        Assert.Contains("access denied", refused, StringComparison.Ordinal);
        Assert.Contains("quit Slipgates and start it from the Start menu", refused, StringComparison.Ordinal);
        Assert.Contains("Start menu", SettingsViewModel.AfterSlotsOff([], @"C:\i\current\AgentBridge.exe", null), StringComparison.Ordinal);

        var both = SettingsViewModel.AfterSlotsOff(["profile work: no answer"], @"C:\i\current\AgentBridge.exe", _ => "access denied");
        Assert.Contains("profile work: no answer", both, StringComparison.Ordinal);
        Assert.Contains("Start menu", both, StringComparison.Ordinal);

        // #8945 (e): this profile's own host still runs from its slot, so the app is not moved: it stays open and says so.
        moved.Clear();
        var stayed = SettingsViewModel.AfterSlotsOff(["default: no answer"], @"C:\i\current\AgentBridge.exe", e => { moved.Add(e); return null; }, ownStayed: true);
        Assert.Empty(moved);
        Assert.Contains("its host was not restarted", stayed, StringComparison.Ordinal);
    }
    // #8886: the app moved onto current\ comes back as it ran, so one started in the background is not brought forward.
    [Fact]
    public void Slots_off_restarts_the_app_with_its_profile_and_keeps_it_in_the_background()
    {
        Assert.Equal(["--profile", "work", "--background"], SettingsViewModel.SlotsOffRestartArguments("work", background: true));
        Assert.Equal(["--profile", "default"], SettingsViewModel.SlotsOffRestartArguments("default", background: false));
    }
    [Fact]
    public async Task A_switch_set_to_what_it_already_says_installs_or_sends_nothing()
    {
        await Connected();
        await Wait.UntilAsync(() => !settings.Busy, "nothing under way");

        // What a binding does when it refreshes: the same values pushed back. A setter acts only
        // through RunAsync, which is busy from the moment it starts until its host call is
        // answered, so a page not busy now started nothing, and nothing is on its way.
        settings.StartAtSignIn = false;
        settings.AppStartsAtSignIn = false;
        settings.RemoteApproval = true;
        Assert.False(settings.Busy);

        Assert.Empty(tasks.Registered);
        Assert.Empty(atSignIn.Sets);
        Assert.Empty(host.Sent(HostOps.Settings));

        settings.StartAtSignIn = true;
        settings.AppStartsAtSignIn = true;
        await Wait.UntilAsync(() => tasks.Registered.Count == 1 && atSignIn.Sets.Count == 1, "the task and the Run entry");
        Assert.True(settings.StartAtSignIn);
    }

    [Fact]
    public async Task Restarting_a_host_installed_beside_the_app_goes_through_its_logon_task()
    {
        await Connected();
        settings.StartAtSignIn = true;
        await Wait.UntilAsync(() => tasks.Registered.Count == 1, "the task");
        tasks.OnRun = () => host.Start();

        await settings.RestartHostAsync();

        Assert.Null(settings.Error);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal([tasks.Registered.Keys.Single()], tasks.Ran);
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Fact]
    public async Task A_host_the_app_cannot_start_is_asked_to_restart_itself_as_a_persons_request()
    {
        await Connected();
        File.Delete(manager.Layout.HostExe);
        host.On(HostOps.Restart, _ => new { });

        await settings.RestartHostAsync();

        Assert.Null(settings.Error);
        Assert.True(Assert.Single(host.Sent(HostOps.Restart)).GetProperty("asked").GetBoolean());
    }

    [Fact]
    public async Task An_update_stops_the_host_before_the_app_restarts_into_the_new_version()
    {
        await Connected();
        var stoppedFirst = false;
        updater.OnApply = () => stoppedFirst = host.Sent(HostOps.Stop).Count == 1;

        await settings.CheckForUpdatesAsync();
        Assert.True(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is available.", settings.UpdateStatus);
        await settings.InstallUpdateAsync();

        Assert.Null(settings.Error);
        Assert.True(updater.Applied);
        Assert.True(stoppedFirst);
    }

    // #9043 Q2: Settings' Install is a person's press, so its stop asks to go over a turn past the person's wait;
    // the host still never installs over a keeper running past it (#10128).
    [Fact]
    public async Task Settings_install_is_a_persons_press_that_goes_over_turns_past_the_persons_wait()
    {
        await Connected();

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        Assert.True(updater.Applied);
        var stop = Assert.Single(host.Sent(HostOps.Stop));
        Assert.True(stop.TryGetProperty("overTurns", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True);
        Assert.Equal(HostStopRequest.PersonTurnWait,
            TimeSpan.Parse(stop.GetProperty("turnWait").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_check_GitHub_is_limiting_says_when_the_next_one_is_as_the_status_not_as_an_error_or_up_to_date()
    {
        await Connected();
        var limited = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException(
            "GitHub is limiting how often this network can check for updates.", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), limited: true);
        updater.CheckFails = limited;

        await settings.CheckForUpdatesAsync();

        Assert.Null(settings.Error);
        Assert.StartsWith("GitHub is limiting how often this network can check for updates.", settings.UpdateStatus);
        // Its times said here, in this machine's local time.
        Assert.Equal(limited.Message, settings.UpdateStatus);
        Assert.False(settings.UpdateAvailable);
    }

    [Fact]
    public async Task A_release_downloaded_in_the_background_is_offered_in_Settings_as_Restart_to_update_without_a_check_there()
    {
        await Connected();
        // The background download, through the updater Settings shares.
        await updater.DownloadAsync(_ => { });
        settings.UpdatesChanged();

        Assert.True(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);
        await settings.InstallUpdateAsync();

        Assert.Null(settings.Error);
        Assert.True(updater.Applied);
    }

    [Fact]
    public async Task Settings_Restart_to_update_takes_the_apps_own_path_and_says_why_it_was_refused()
    {
        await Connected();
        const string why = "another profile's host (pid 77) runs from this installation";
        var asked = 0;
        settings.RestartDownloaded = _ => { asked++; return Task.FromResult<string?>(why); };
        await updater.DownloadAsync(_ => { });

        await settings.InstallUpdateAsync();

        Assert.Equal(1, asked);
        // No banner shows it here, so this line does, once, as a status (Creative, 6677102646).
        Assert.Null(settings.Error);
        Assert.Equal(AppUpdateViewModel.DidNotInstall(why, again: true), settings.UpdateStatus);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    public async Task A_check_that_skipped_a_newer_pre_release_does_not_say_up_to_date()
    {
        await Connected();
        updater.Found = null;
        updater.SkippedPrerelease = "0.3.0";
        await settings.CheckForUpdatesAsync();
        Assert.Equal("Running 0.1.0; 0.3.0 is a pre-release, which this machine does not take while Include pre-releases is off.", settings.UpdateStatus);
    }

    // Copilot on 7d7c2e26: the no-update line a check here wrote follows a background check since, both ways, rather than
    // comparing its text with one computed from the newer check's answer.
    [Theory]
    [InlineData(null, "0.3.0", null, "skipped 0.3.0")]
    [InlineData("0.3.0", "0.4.0", null, "skipped 0.4.0")]
    [InlineData("0.3.0", null, null, "Up to date (0.1.0).")]
    [InlineData("0.3.0", null, "0.2.0", "Version 0.2.0 has been found since; check for updates again.")]
    public async Task A_no_update_line_from_a_check_here_follows_what_a_background_check_finds_since(string? before, string? after, string? found, string expected)
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        (updater.Found, updater.SkippedPrerelease) = (null, before);
        await page.CheckForUpdatesAsync();

        (updater.Found, updater.SkippedPrerelease) = (found, after);
        await observed.CheckAsync();
        page.UpdatesChanged();

        Assert.Equal(expected.StartsWith("skipped ") ? AppUpdateViewModel.SkippedLine("0.1.0", expected[8..]) : expected, page.UpdateStatus);
    }

    // Only while the line still says what the check here did: a later check here that failed keeps its own line.
    [Fact]
    public async Task A_failed_check_here_keeps_its_line_over_a_background_check_since()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        updater.Found = null;
        await page.CheckForUpdatesAsync();
        updater.CheckFails = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException("GitHub could not be reached.", DateTimeOffset.UtcNow, limited: false);
        await page.CheckForUpdatesAsync();

        (updater.CheckFails, updater.SkippedPrerelease) = (null, "0.3.0");
        await observed.CheckAsync();
        page.UpdatesChanged();

        Assert.StartsWith("GitHub could not be reached.", page.UpdateStatus);
    }

    // Copilot on 7d7c2e26: a check that fails after the release list was read keeps the last finished check's skipped
    // pre-release, as it keeps Found; either change of source drops it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_check_keeps_the_skipped_pre_release_the_last_finished_one_found_until_the_source_changes(bool feed)
    {
        var observed = new ObservedUpdater(updater);
        (updater.Found, updater.SkippedPrerelease) = (null, "0.3.0");
        await observed.CheckAsync();
        (updater.SkippedPrerelease, updater.CheckFails) = ("0.4.0", new IOException("the feed could not be read"));
        await Assert.ThrowsAsync<IOException>(() => observed.CheckAsync());
        Assert.Equal("0.3.0", observed.SkippedPrerelease);

        if (feed) { updater.Source = "elsewhere"; _ = observed.Source; } else { observed.SourceChanged(); }

        Assert.Null(observed.SkippedPrerelease);
    }

    [Fact]
    public async Task Up_to_date_from_an_earlier_check_gives_way_to_a_release_downloaded_in_the_background_since()
    {
        await Connected();
        updater.Found = null;
        await settings.CheckForUpdatesAsync();
        Assert.Equal("Up to date (0.1.0).", settings.UpdateStatus);

        await updater.DownloadAsync(_ => { });
        settings.UpdatesChanged();

        Assert.True(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);
    }

    [Fact]
    public async Task A_release_Settings_said_was_ready_and_replaced_in_the_background_since_is_no_longer_offered()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        await settings.CheckForUpdatesAsync();
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);

        // A background check found a newer release, whose download has not finished.
        updater.Ready = null;
        settings.UpdatesChanged();

        Assert.False(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is no longer the newest; check for updates again.", settings.UpdateStatus);
    }

    [Fact]
    public async Task A_release_the_person_said_Not_now_to_and_replaced_in_the_background_since_is_no_longer_offered()
    {
        await Connected();
        settings.RestartDownloaded = _ => Task.FromResult<string?>(AutoUpdater.NotNow);
        await updater.DownloadAsync(_ => { });
        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync(_ => Task.FromResult(false));

        updater.Ready = null;
        settings.UpdatesChanged();

        Assert.False(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is no longer the newest; check for updates again.", settings.UpdateStatus);
    }

    // Replaced while Settings was at work (here, while the person was asked): settled once it is idle.
    [Fact]
    public async Task A_release_replaced_while_Settings_was_busy_is_no_longer_offered_once_Settings_is_idle()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        settings.RestartDownloaded = _ =>
        {
            updater.Ready = null;
            settings.UpdatesChanged();
            return Task.FromResult<string?>(AutoUpdater.NotNow);
        };

        await settings.InstallUpdateAsync(_ => Task.FromResult(false));

        Assert.False(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is no longer the newest; check for updates again.", settings.UpdateStatus);
    }

    // The worst ordering (Copilot's review of 746a8616): Settings is at work on the release it saw
    // ready when a background check replaces it, and the replacement's download then fails, both
    // said while Settings is busy. Its progress stays until it is done, and the stale release goes
    // then. Gated, no sleeps.
    [Fact]
    public async Task A_replacement_whose_download_fails_while_Settings_is_busy_leaves_no_stale_release_once_Settings_is_idle()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        await settings.CheckForUpdatesAsync();
        var asked = new TaskCompletionSource<string?>();
        settings.RestartDownloaded = _ => asked.Task;
        var install = settings.InstallUpdateAsync(_ => Task.FromResult(true));
        Assert.True(settings.Busy);

        // The background check finds 0.3.0, dropping 0.2.0 (as Velopack's does) and saying so...
        updater.Ready = null;
        settings.UpdatesChanged();
        // ...then its download fails, and that is said too.
        updater.DownloadFails = new IOException("the connection was reset");
        await Assert.ThrowsAsync<IOException>(() => updater.DownloadAsync(_ => { }));
        settings.UpdatesChanged();
        Assert.Equal("Stopping the host to update it…", settings.UpdateStatus);

        asked.SetResult("the update downloaded has changed since (0.2.0 is no longer the newest for this machine): the newest is being downloaded now, so try again in a moment");
        await install;

        Assert.False(settings.UpdateAvailable);
        // Why the restart didn't install, never dropped (6677216492), then what Settings learned since.
        Assert.Equal(AppUpdateViewModel.DidNotInstall("the update downloaded has changed since (0.2.0 is no longer the newest for this machine): the newest is being downloaded now, so try again in a moment", again: false)
            + " Version 0.2.0 is no longer the newest; check for updates again.", settings.UpdateStatus);
        // And an event after Settings went idle changes nothing.
        settings.UpdatesChanged();
        Assert.False(settings.UpdateAvailable);
    }

    // Turning "Include pre-releases" off or on changes the updater's source, which drops what it
    // found and downloaded without a word (VelopackUpdater.Manager reads the choice when next used).
    [Fact]
    public async Task Changing_the_pre_release_choice_stops_offering_what_was_found_or_ready_on_the_old_source()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        await settings.CheckForUpdatesAsync();
        Assert.True(settings.UpdateAvailable);

        updater.Ready = null;
        settings.Prereleases = !settings.Prereleases;

        Assert.False(settings.UpdateAvailable);
        Assert.DoesNotContain("0.2.0", settings.UpdateStatus);
    }

    // Include pre-releases changed while Settings was busy with something else: the release a
    // check here found on the old source, never downloaded, is not offered once Settings is idle.
    [Fact]
    public async Task A_release_found_on_the_old_source_is_not_offered_after_the_pre_release_choice_changes_while_Settings_is_busy()
    {
        await Connected();
        await settings.CheckForUpdatesAsync();
        Assert.Equal("Version 0.2.0 is available.", settings.UpdateStatus);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            entered.SetResult();
            await FakeHost.Until(release.Task);
            return new AgentInstallResult(true, "Fixture executable installed.", "fixture.exe");
        });
        host.On(HostOps.AgentsRefresh, _ => Readiness("1.2.3"));
        var busy = settings.InstallAgentAsync("claude");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(settings.Busy);

        settings.Prereleases = !settings.Prereleases;
        release.SetResult();
        await busy;

        Assert.False(settings.Busy);
        Assert.False(settings.UpdateAvailable);
        Assert.DoesNotContain("0.2.0", settings.UpdateStatus);
    }

    // Copilot's review of ac778916: "Up to date" from a check here came back once a background
    // download since was gone, hiding the newer release a background check had found.
    [Fact]
    public async Task Up_to_date_from_a_check_here_never_hides_a_newer_release_found_in_the_background_since()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        updater.Found = null;
        await page.CheckForUpdatesAsync();
        Assert.Equal("Up to date (0.1.0).", page.UpdateStatus);

        // In the background: 0.2.0 found and downloaded, then 0.3.0 found, which drops it, and
        // whose download fails.
        updater.Found = "0.2.0";
        await observed.CheckAsync();
        await observed.DownloadAsync(_ => { });
        page.UpdatesChanged();
        updater.Found = "0.3.0";
        await observed.CheckAsync();
        updater.Ready = null;
        page.UpdatesChanged();

        Assert.DoesNotContain("Up to date", page.UpdateStatus);
        Assert.Contains("0.3.0", page.UpdateStatus);
    }

    // Copilot's review of ac778916: a check here that found nothing left "Up to date" standing
    // after Include pre-releases changed, though the new source was never asked.
    [Fact]
    public async Task Up_to_date_from_the_old_source_goes_when_the_pre_release_choice_changes()
    {
        await Connected();
        updater.Found = null;
        await settings.CheckForUpdatesAsync();
        Assert.Equal("Up to date (0.1.0).", settings.UpdateStatus);

        settings.Prereleases = !settings.Prereleases;

        Assert.DoesNotContain("Up to date", settings.UpdateStatus);
    }

    // Copilot's review of 9e1ee18f: a release a check here found, never downloaded, then replaced by
    // a background check whose own download fails, was still offered, and its Restart to update
    // could only fail. Through the ObservedUpdater the app shares, as App wires it.
    [Fact]
    public async Task A_release_found_here_and_replaced_by_a_background_check_whose_download_fails_is_no_longer_offered()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await page.CheckForUpdatesAsync();
        Assert.Equal("Version 0.2.0 is available.", page.UpdateStatus);
        page.UpdatesChanged();
        Assert.True(page.UpdateAvailable);

        updater.Found = "0.3.0";
        Assert.Equal("0.3.0", await observed.CheckAsync());
        updater.DownloadFails = new IOException("the connection was reset");
        await Assert.ThrowsAsync<IOException>(() => observed.DownloadAsync(_ => { }));
        page.UpdatesChanged();

        Assert.False(page.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is no longer the newest; check for updates again.", page.UpdateStatus);
    }

    // Copilot's summary of 5d32c599: what the last check found on the old source was still what the
    // machine reported as available to its devices after Include pre-releases changed.
    [Fact]
    public async Task Changing_the_pre_release_choice_stops_reporting_the_old_sources_find_and_says_so()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await page.CheckForUpdatesAsync();
        Assert.Equal("0.2.0", observed.Found);
        var changes = 0;
        observed.Changed += () => changes++;

        page.Prereleases = !page.Prereleases;

        Assert.Null(observed.Found);
        Assert.Null(observed.CheckedAt);
        Assert.True(changes > 0);
    }

    // Copilot's review of 35d9157a: the update line changes on its own, so it is announced, once
    // per change (ui.md §9.1 A6); what Settings' own Check says is not announced as such.
    [Fact]
    public async Task The_update_line_is_announced_once_when_it_changes_on_its_own_and_not_for_Settings_own_check()
    {
        await Connected();
        var said = 0;
        settings.UpdateStatusAnnounced += () => said++;

        await settings.CheckForUpdatesAsync();
        settings.UpdatesChanged();
        Assert.Equal(0, said);

        await updater.DownloadAsync(_ => { });
        settings.UpdatesChanged();
        settings.UpdatesChanged();

        Assert.Equal(1, said);
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);
    }

    // Copilot's review of 9039771d: a release downloaded in the background while Settings was busy
    // with something else was recorded as seen when it went idle, and never announced.
    [Fact]
    public async Task A_release_ready_while_Settings_is_busy_with_something_else_is_announced_once_when_it_is_idle()
    {
        await Connected();
        var said = 0;
        settings.UpdateStatusAnnounced += () => said++;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.AgentsInstall, async _ =>
        {
            entered.SetResult();
            await FakeHost.Until(release.Task);
            return new AgentInstallResult(true, "Fixture executable installed.", "fixture.exe");
        });
        host.On(HostOps.AgentsRefresh, _ => Readiness("1.2.3"));
        var busy = settings.InstallAgentAsync("claude");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await updater.DownloadAsync(_ => { });
        settings.UpdatesChanged();
        Assert.Equal(0, said);

        release.SetResult();
        await busy;
        Assert.Equal(1, said);
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);

        settings.UpdatesChanged();
        Assert.Equal(1, said);
    }

    [Fact]
    public async Task A_release_found_here_and_not_yet_downloaded_stays_available_when_the_updater_changes()
    {
        await Connected();
        await settings.CheckForUpdatesAsync();

        settings.UpdatesChanged();

        Assert.True(settings.UpdateAvailable);
        Assert.Equal("Version 0.2.0 is available.", settings.UpdateStatus);
    }

    [Fact]
    public async Task Settings_Restart_to_update_hands_the_warning_to_the_apps_path_and_Not_now_there_is_no_error()
    {
        await Connected();
        Func<string, Task<bool>>? given = null;
        settings.RestartDownloaded = confirm => { given = confirm; return Task.FromResult<string?>(AutoUpdater.NotNow); };
        await updater.DownloadAsync(_ => { });

        await settings.InstallUpdateAsync(_ => Task.FromResult(false));

        Assert.NotNull(given);
        Assert.Null(settings.Error);
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", settings.UpdateStatus);
        Assert.False(updater.Applied);
    }

    // A session that starts a turn while the release downloads is warned of: asked once it has
    // downloaded, just before the host stops.
    [Fact]
    public async Task Settings_asks_what_a_restart_would_interrupt_after_the_download_not_before()
    {
        await Connected();
        await settings.CheckForUpdatesAsync();
        var downloadedWhenAsked = false;
        string? warned = null;
        await host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Working));
        await Wait.UntilAsync(() => connection.Sessions.All.Count == 1, "the session");

        await settings.InstallUpdateAsync(warning => { (warned, downloadedWhenAsked) = (warning, updater.Ready == "0.2.0"); return Task.FromResult(false); });

        Assert.StartsWith("1 session here has a turn running.", warned);
        Assert.True(downloadedWhenAsked);
        Assert.Null(settings.Error);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    public async Task An_update_that_cannot_be_applied_starts_the_host_again_and_says_why()
    {
        await Connected();
        settings.StartAtSignIn = true;
        await Wait.UntilAsync(() => tasks.Registered.Count == 1, "the task");
        tasks.OnRun = () => host.Start();
        updater.ApplyFails = new InvalidOperationException("no downloaded update to install; check for updates again");

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        Assert.Equal(AppUpdateViewModel.DidNotInstall(updater.ApplyFails.Message, again: true), settings.Error);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Single(tasks.Ran);
        // Still downloaded, so still offered, for the person to try again (as the banner does).
        Assert.True(settings.UpdateAvailable);
        Assert.Null(prefs.UpdatedFrom);
    }

    [Fact]
    public async Task An_update_from_Settings_that_fails_is_reported_to_the_devices_and_leaves_their_press_to_the_app()
    {
        await Connected();
        prefs = prefs with { UpdateInstallPress = new("a-device-press") };
        updater.ApplyFails = new InvalidOperationException("no downloaded update to install; check for updates again");
        // The host the failed update stopped is started again, as its launcher would. Without
        // it, the start waited out its 5 s of wall time; its timeout is now on a clock that never moves.
        processes.OnStart = () => host.Start();

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        var last = prefs.LastUpdate!;
        Assert.Equal((UpdateOutcome.Failed, "0.1.0", "0.2.0", (string?)null), (last.Outcome, last.From, last.To, last.Request));
        Assert.StartsWith("no downloaded update to install", last.Reason);
        Assert.Equal(AppUpdateViewModel.DidNotInstall(last.Reason!, again: true), settings.Error);
        Assert.Null(prefs.UpdateRequest);
        Assert.Equal("a-device-press", prefs.UpdateInstallAsked);
    }

    [Fact]
    public async Task An_update_from_Settings_whose_download_fails_is_reported_to_the_devices()
    {
        await Connected();
        updater.DownloadFails = new HttpRequestException("The response ended prematurely.");

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        var last = prefs.LastUpdate!;
        Assert.Equal((UpdateOutcome.Failed, "0.2.0", "downloading 0.2.0 failed: The response ended prematurely."), (last.Outcome, last.To, last.Reason));
        Assert.Equal("The update didn't download; choose Restart to update to try again.", settings.Error);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // Creative on #719 (6643004091): an error names the next step in one sentence; with downloads
    // in the background, that is when it is tried again.
    [Fact]
    public async Task A_download_that_fails_says_when_it_is_tried_again_in_the_background()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        updater.DownloadFails = new HttpRequestException("The response ended prematurely.");

        await page.CheckForUpdatesAsync();
        await page.InstallUpdateAsync();

        Assert.Equal($"The update didn't download. {Product.Name} will try again at {observed.RetryAt!.Value.ToLocalTime():t}.", page.Error);
    }

    // When an update is ready (#689, 6674007815; owner, Dec 14 15:09): Install between turns unless this machine was set
    // otherwise, kept per machine and profile, each choice saying what it does.
    [Fact]
    public async Task When_an_update_is_ready_starts_at_Install_between_turns_and_keeps_Restart_to_update_once_chosen()
    {
        await Connected();
        Assert.Equal(1, settings.WhenReadyIndex);
        Assert.Equal(SettingsViewModel.WhenReadyBetweenTurns, settings.WhenReadyNote);
        Assert.Null(prefs.WhenUpdateReady);

        settings.WhenReadyIndex = 0;

        Assert.Equal(UpdateWhenReady.RestartToUpdate, prefs.WhenUpdateReady);
        Assert.Equal(SettingsViewModel.WhenReadyRestart, settings.WhenReadyNote);
    }

    // #4468 slice 2: when this machine installs by itself, per machine and profile: any time (the default; owner, Dec 13
    // 10:27 PT), the update window (02:00-05:00 Pacific Time as offered), or a hold. A person's own Restart to update is
    // never limited, and each choice says so.
    [Fact]
    public async Task The_default_installs_at_any_time_and_choosing_the_window_offers_02_to_05_Pacific_Time()
    {
        await Connected();

        Assert.Equal(1, settings.InstallWhenIndex);
        Assert.False(settings.InstallWindowEditable);
        Assert.Equal("Installs by itself at any hour. Restart to update is never limited.", settings.InstallWhenNote);
        Assert.Equal(((string?)null, (string?)null, false), (prefs.InstallWindowStart, prefs.InstallWindowEnd, prefs.InstallHold));

        settings.InstallWhenIndex = 0;

        Assert.True(settings.InstallWindowEditable);
        Assert.Equal(("02:00", "05:00"), (prefs.InstallWindowStart, prefs.InstallWindowEnd));
        Assert.Equal(new TimeSpan(2, 0, 0), settings.InstallWindowStartTime);
        Assert.Equal(new TimeSpan(5, 0, 0), settings.InstallWindowEndTime);
        Assert.Equal("Installs by itself only from 02:00 to 05:00 Pacific Time. Restart to update is never limited.", settings.InstallWhenNote);
    }

    [Fact]
    public async Task Each_install_choice_is_kept_for_the_machine_and_a_new_page_shows_it()
    {
        await Connected();
        settings.InstallWhenIndex = 0;

        settings.InstallWhenIndex = 1;
        Assert.Equal(((string?)null, (string?)null, false), (prefs.InstallWindowStart, prefs.InstallWindowEnd, prefs.InstallHold));
        Assert.True(InstallWindow.Of(prefs).IsOpen(Make.T0));
        Assert.False(settings.InstallWindowEditable);
        Assert.Equal("Installs by itself at any hour. Restart to update is never limited.", settings.InstallWhenNote);

        settings.InstallWhenIndex = 2;
        Assert.True(prefs.InstallHold);
        Assert.False(InstallWindow.Of(prefs).IsOpen(Make.T0));
        Assert.False(settings.InstallWindowEditable);
        Assert.Equal("Nothing installs by itself. Restart to update still works.", settings.InstallWhenNote);
        var again = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        Assert.Equal(2, again.InstallWhenIndex);

        // Back to the window: the offered hours, not the all day it was.
        settings.InstallWhenIndex = 0;
        Assert.Equal(("02:00", "05:00", false), (prefs.InstallWindowStart, prefs.InstallWindowEnd, prefs.InstallHold));
        Assert.Equal(0, settings.InstallWhenIndex);
        Assert.Equal(new TimeSpan(2, 0, 0), settings.InstallWindowStartTime);
    }

    [Theory]
    [InlineData("00:00", false)]
    [InlineData("12:34", false)]
    [InlineData("00:00", true)]
    public async Task Install_window_picker_round_trips_of_saved_all_day_preferences_never_recurse(string hour, bool held)
    {
        await Connected();
        var file = Path.Combine(app, "install-window-settings.json");
        (prefs with { InstallWindowStart = hour, InstallWindowEnd = hour, InstallHold = held }).Save(file);
        prefs = AppPreferences.Load(file);
        var before = prefs;
        var saves = 0;
        var rounds = 0;
        var page = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => { saves++; prefs = p; }, "0.1.0", "https://relay.default");
        void RoundTrip()
        {
            // Bound the old failure instead of overflowing the test runner's stack.
            Assert.True(++rounds <= 8, "Time picker write-back recursed.");
            page.InstallWindowStartTime = page.InstallWindowStartTime;
            page.InstallWindowEndTime = page.InstallWindowEndTime;
        }
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is "" or nameof(SettingsViewModel.InstallWindowStartTime) or nameof(SettingsViewModel.InstallWindowEndTime)) { RoundTrip(); }
        };
        try
        {
            RoundTrip();
            page.Refresh();
            Assert.Equal(2, rounds);
            Assert.Equal(0, saves);
            Assert.Equal(before, prefs);
            Assert.Equal(held ? 2 : 1, page.InstallWhenIndex);
        }
        finally { page.Detach(); }
    }

    [Fact]
    public async Task Install_window_picker_write_backs_cannot_change_any_time_or_hold()
    {
        await Connected();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is "")
            {
                settings.InstallWindowStartTime = settings.InstallWindowStartTime;
                settings.InstallWindowEndTime = settings.InstallWindowEndTime;
            }
        };
        settings.InstallWhenIndex = 1;
        var anytime = prefs;
        settings.InstallWindowStartTime = new TimeSpan(3, 0, 0);
        settings.InstallWindowEndTime = new TimeSpan(6, 0, 0);
        Assert.Equal(anytime, prefs);
        Assert.Equal(1, settings.InstallWhenIndex);

        settings.InstallWhenIndex = 0;
        settings.InstallWindowStartTime = new TimeSpan(1, 30, 0);
        settings.InstallWhenIndex = 2;
        var held = prefs;
        settings.InstallWindowStartTime = new TimeSpan(3, 0, 0);
        settings.InstallWindowEndTime = new TimeSpan(6, 0, 0);
        Assert.Equal(held, prefs);
        settings.InstallWhenIndex = 0;
        Assert.Equal(new TimeSpan(1, 30, 0), settings.InstallWindowStartTime);
    }

    [Theory]
    [InlineData("05:00", null)]
    [InlineData("00:00", "25:00")]
    [InlineData("garbage", "02:00")]
    public async Task Install_window_unreadable_saved_hours_can_be_shown_without_rewriting_preferences(string start, string? end)
    {
        await Connected();
        var file = Path.Combine(app, "unreadable-install-window-settings.json");
        (prefs with { InstallWindowStart = start, InstallWindowEnd = end, InstallWindowZone = "Nowhere/Never" }).Save(file);
        prefs = AppPreferences.Load(file);
        var before = prefs;
        var page = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        try
        {
            Assert.Equal(new TimeSpan(2, 0, 0), page.InstallWindowStartTime);
            Assert.Equal(new TimeSpan(5, 0, 0), page.InstallWindowEndTime);
            page.InstallWindowStartTime = page.InstallWindowStartTime;
            page.InstallWindowEndTime = page.InstallWindowEndTime;
            Assert.Equal(before, prefs);
            Assert.Equal(0, page.InstallWhenIndex);
        }
        finally { page.Detach(); }
    }

    [Fact]
    public async Task A_hold_keeps_the_hours_the_person_set_for_when_it_is_turned_off()
    {
        await Connected();
        settings.InstallWhenIndex = 0;
        settings.InstallWindowStartTime = new TimeSpan(1, 30, 0);
        settings.InstallWindowEndTime = new TimeSpan(4, 0, 0);
        Assert.Equal(("01:30", "04:00"), (prefs.InstallWindowStart, prefs.InstallWindowEnd));
        Assert.Equal(0, settings.InstallWhenIndex);

        settings.InstallWhenIndex = 2;
        settings.InstallWhenIndex = 0;

        Assert.Equal(("01:30", "04:00", false), (prefs.InstallWindowStart, prefs.InstallWindowEnd, prefs.InstallHold));
        Assert.Equal("Installs by itself only from 01:30 to 04:00 Pacific Time. Restart to update is never limited.", settings.InstallWhenNote);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(5, 0)]
    [InlineData(-1, 0)]
    [InlineData(24, 0)]
    public async Task A_window_time_that_is_the_other_end_or_not_a_time_of_day_is_refused_and_the_picker_told(int hours, int minutes)
    {
        await Connected();
        settings.InstallWhenIndex = 0;
        var told = new List<string?>();
        settings.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        var before = prefs;

        // The chosen window starts 02:00, so an end of 02:00 would make it all day, and 05:00 as a start the same.
        if (hours == 5) { settings.InstallWindowStartTime = new TimeSpan(hours, minutes, 0); } else { settings.InstallWindowEndTime = new TimeSpan(hours, minutes, 0); }

        Assert.Equal(before, prefs);
        Assert.Equal(0, settings.InstallWhenIndex);
        Assert.Contains(hours == 5 ? nameof(SettingsViewModel.InstallWindowStartTime) : nameof(SettingsViewModel.InstallWindowEndTime), told);
    }

    // The note says it where a person looks: a release ready and held back by the window or a hold, and when it goes.
    [Fact]
    public async Task A_ready_update_the_window_or_a_hold_keeps_waiting_says_so_and_when_it_installs()
    {
        await Connected();
        prefs = new() { WhenUpdateReady = UpdateWhenReady.InstallBetweenTurns };
        var clock = new FakeTimeProvider(Make.T0);
        var page = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default", time: clock);
        Assert.False(page.HasInstallWaitNote);

        // The default, any time: a ready update waits for nothing.
        updater.Ready = "0.2.0";
        Assert.Equal("", page.InstallWaitNote);
        updater.Ready = null;
        prefs = prefs with { InstallWindowStart = "02:00", InstallWindowEnd = "05:00" };

        // 21:00 Pacific, outside 02:00-05:00.
        updater.Ready = "0.2.0";
        Assert.True(page.HasInstallWaitNote);
        Assert.Equal("An update is ready; it installs at 02:00 Pacific Time.", page.InstallWaitNote);

        // 02:00 Pacific: inside the window, nothing is held back by it.
        clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal("", page.InstallWaitNote);
        Assert.False(page.HasInstallWaitNote);

        page.InstallWhenIndex = 2;
        Assert.Equal("An update is ready; it is held until you turn the hold off or choose Restart to update.", page.InstallWaitNote);

        // Restart to update mode, or downloads off: nothing installs by itself, so nothing is waiting for the window.
        prefs = prefs with { WhenUpdateReady = UpdateWhenReady.RestartToUpdate };
        Assert.Equal("", page.InstallWaitNote);
        prefs = prefs with { WhenUpdateReady = UpdateWhenReady.InstallBetweenTurns, AutoUpdate = false };
        Assert.Equal("", page.InstallWaitNote);
    }
    // Copilot on eae43827 (r4488279975): the app ticks its updater when a preference changes, so
    // the shared updater must already know the source changed when it hears Include pre-releases did.
    [Fact]
    public async Task Include_pre_releases_changes_the_shared_source_before_anyone_hears_of_it()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        var before = observed.Source;
        string? heard = null;
        page.PreferencesChanged += () => heard = observed.Source;

        page.Prereleases = !page.Prereleases;

        Assert.NotNull(heard);
        Assert.NotEqual(before, heard);
        Assert.Equal(observed.Source, heard);
    }

    // Engineering's second-family review of #719 (6676638175), Creative (6676653935): with a
    // release ready, a check GitHub refused or limited lost its words and its retry time behind the
    // offer. Both now show: the offer first, then #709's sentence, as a status, not an error.
    [Fact]
    public async Task A_check_GitHub_limits_with_a_release_ready_shows_the_offer_and_then_the_limit_not_as_an_error()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        var limited = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException(
            "GitHub is limiting how often this network can check for updates.", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), limited: true);
        updater.CheckFails = limited;

        await settings.CheckForUpdatesAsync();

        Assert.Null(settings.Error);
        Assert.Equal($"Version 0.2.0 is ready. Restart to update. {limited.Message}", settings.UpdateStatus);
        Assert.True(settings.UpdateAvailable);
    }

    // Creative (6677102646, principle 6): while the banner above Settings offers the same release,
    // Settings doesn't repeat the offer; #709's sentence, which the banner doesn't say, stays.
    [Fact]
    public async Task With_the_banner_offering_the_same_release_Settings_says_only_what_the_banner_doesnt()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        settings.ShareRestart(new AppUpdateViewModel(() => "0.2.0", _ => Task.FromResult<string?>(null)));
        Assert.Equal("", settings.UpdateStatus);
        var limited = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException(
            "GitHub is limiting how often this network can check for updates.", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), limited: true);
        updater.CheckFails = limited;

        await settings.CheckForUpdatesAsync();

        Assert.Equal(limited.Message, settings.UpdateStatus);
        Assert.True(settings.UpdateAvailable);
        Assert.Null(settings.Error);
    }

    // Engineering's second-family review of #719 (6676638175), Creative (6676653935): one restart,
    // with one state, whichever control starts it. Wired as App wires them: Settings' Restart to
    // update refused by another profile shows on the banner as a failure with Try again, and in
    // Settings' status line in the same words, never as an error.
    [Fact]
    public async Task A_restart_from_Settings_another_profile_refuses_shows_on_the_banner_with_Try_again_and_in_Settings_in_the_same_words()
    {
        await Connected();
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await observed.CheckAsync();
        await observed.DownloadAsync(_ => { });
        var auto = new AutoUpdater(observed, connection, manager, () => prefs, p => prefs = p, _ => { }, _ => "another profile's host (pid 77) runs from this installation");
        var banner = AppUpdateViewModel.For(auto);
        page.ShareRestart(banner);
        Assert.Equal("0.2.0", banner.Version);

        await page.InstallUpdateAsync(_ => Task.FromResult(true));

        var refused = "The update didn't install because another bridge profile is running from this installation. Details: another profile's host (pid 77) runs from this installation. " + AppUpdateViewModel.SlotInstallsHint;
        Assert.Equal((true, true, "Try again", refused), (banner.Shown, banner.Failed, banner.ActionLabel, banner.Message));
        // The banner above Settings says it; Settings doesn't repeat it (Creative, 6677102646),
        // and its Restart to update stays.
        Assert.Equal("", page.UpdateStatus);
        Assert.True(page.UpdateAvailable);
        Assert.Null(page.Error);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));

        // Engineering's second-family review (6677353697), MEDIUM: a check GitHub limits after the
        // refusal is Settings' own news, said here; the banner keeps the refusal.
        var limited = new AgentBridge.Host.Core.Updates.ReleaseDiscoveryException(
            "GitHub is limiting how often this network can check for updates.", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), limited: true);
        updater.CheckFails = limited;
        await page.CheckForUpdatesAsync();
        Assert.Equal(limited.Message, page.UpdateStatus);
        Assert.Equal((true, refused), (banner.Failed, banner.Message));
    }

    // Engineering's Claude-family review of #719 (6677216492), HIGH: wired as App wires them, with
    // the app's updater already running, a release Settings found and downloaded itself (downloads
    // off, so the background never took it) was never the banner's, and Settings' Restart to
    // update did nothing at all. It reaches the app's updater, which takes it and installs it.
    [Fact]
    public async Task With_the_apps_updater_running_Settings_Restart_to_update_installs_a_release_Settings_downloaded_itself()
    {
        await Connected();
        prefs = prefs with { AutoUpdate = false };
        var observed = new ObservedUpdater(updater);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        var auto = new AutoUpdater(observed, connection, manager, () => prefs, p => prefs = p, _ => { }, _ => null);
        var banner = AppUpdateViewModel.For(auto);
        page.ShareRestart(banner);
        Assert.Null(banner.Version);

        await page.CheckForUpdatesAsync();
        Assert.True(page.UpdateAvailable);
        await page.InstallUpdateAsync(_ => Task.FromResult(true));

        Assert.True(updater.Applied);
        Assert.False(banner.Failed);
        Assert.Null(page.Error);
    }

    // And a restart pressed here that failed and took the release with it is still said here, when
    // no banner says it: Settings never drops why (6677216492).
    [Fact]
    public async Task A_restart_from_Settings_that_failed_and_lost_the_release_is_still_said_in_Settings()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        settings.RestartDownloaded = _ => { updater.Ready = null; return Task.FromResult<string?>("installing 0.2.0 failed: the package is gone"); };

        await settings.InstallUpdateAsync(_ => Task.FromResult(true));

        Assert.StartsWith($"The update didn't install because the installer reported an error; {Product.Name} offers it again once it is downloaded.", settings.UpdateStatus);
        Assert.Null(settings.Error);
    }

    // And while it runs, the control pressed (Settings') shows its ring and says so, and the banner
    // shows it restarting.
    [Fact]
    public async Task A_restart_from_Settings_shows_on_Settings_button_and_on_the_banner_while_it_runs()
    {
        await Connected();
        await updater.DownloadAsync(_ => { });
        var held = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var banner = new AppUpdateViewModel(() => "0.2.0", _ => held.Task);
        settings.ShareRestart(banner);

        var press = settings.InstallUpdateAsync();
        Assert.Equal((true, "Restarting\u2026", true, "Restarting to update\u2026"), (settings.RestartingHere, settings.RestartStatus, banner.Restarting, banner.Message));
        held.SetResult(AutoUpdater.NotNow);
        await press;

        Assert.Equal((false, "", false), (settings.RestartingHere, settings.RestartStatus, banner.Restarting));
    }
    // Creative on #719 (6643004091): Settings' own download is said at most every quarter.
    [Fact]
    public async Task A_download_from_Settings_is_announced_at_most_every_quarter()
    {
        await Connected();
        var said = 0;
        settings.UpdateStatusAnnounced += () => said++;
        settings.RestartDownloaded = _ => Task.FromResult<string?>(AutoUpdater.NotNow);
        updater.Steps = [.. Enumerable.Range(0, 101)];

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        Assert.Equal(4, said);
    }

    [Fact]
    public async Task A_download_from_Settings_that_fails_leaves_what_another_install_recorded_for_its_restart()
    {
        await Connected();
        // The automatic update recorded its install (AutoUpdater.Record) while Settings downloaded.
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateNotes = "notes", UpdateRequest = "a-device-press" };
        updater.DownloadFails = new HttpRequestException("The response ended prematurely.");

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        Assert.Equal(("0.1.0", "notes", "a-device-press"), (prefs.UpdatedFrom, prefs.UpdateNotes, prefs.UpdateRequest));
    }

    [Fact]
    public async Task An_update_from_Settings_answers_the_install_a_device_pressed_and_the_app_had_not_yet_carried_out()
    {
        await Connected();
        prefs = prefs with { UpdateInstallPress = new("a-device-press") };

        await settings.CheckForUpdatesAsync();
        await settings.InstallUpdateAsync();

        Assert.True(updater.Applied);
        Assert.Equal("a-device-press", prefs.UpdateRequest);
    }

    [Fact]
    public async Task An_update_check_that_cannot_reach_the_network_says_so_on_the_page()
    {
        await Connected();
        updater.CheckFails = new HttpRequestException("No such host is known.");

        await settings.CheckForUpdatesAsync();

        Assert.Equal("No such host is known.", settings.Error);
        Assert.False(settings.Busy);
        Assert.False(settings.UpdateAvailable);

        updater.CheckFails = new TaskCanceledException();
        await settings.CheckForUpdatesAsync();
        Assert.Equal("it took too long; try again", settings.Error);
    }

    [Fact]
    public async Task A_host_of_another_version_than_the_app_is_pointed_out()
    {
        await Connected();
        Assert.False(settings.VersionSkew);

        await host.SendAsync(HostOps.StatusEvent, FakeHost.StatusOf() with { Version = "0.0.9" });

        await Wait.UntilAsync(() => settings.VersionSkew, "the skew");
    }
}
