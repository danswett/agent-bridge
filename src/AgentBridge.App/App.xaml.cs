using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AgentBridge.App;

public partial class App : Application
{
    public static int ExitCode { get; private set; }
    // The app Main starts once this one has closed and let go of its lock: an app that did not confirm the handover (one from before #8955), or null.
    public static string? RestartWith { get; private set; }
    // Slots off (#8860, #8945 d): the app from current is started while this one can still say why it did not; it waits for this one's lock.
    string? MoveOnto(string exe, DispatcherQueue queue)
    {
        if (quitting) { return "it is already closing"; }
        bool CloseThen(string? restart) => queue.TryEnqueueGuarded(() => { RestartWith = restart; AppLog.Write($"slots off: restart{(restart is null ? "ed" : "ing")} from {exe}"); Quit(); });
        var why = AppHandover.Start(exe, options.Profile, s => AppHandover.StartConfirmed(s, options.Profile),
            () => CloseThen(null), () => CloseThen(exe));
        if (why is not null) { AppLog.Write($"slots off: {exe} not restarted: {why}"); }
        return why;
    }

    readonly AppOptions options;
    // The UI thread's watchdog (#2869, a hang takes one minidump): the real app only, never the self-test or the demo.
    UiHangWatchdog? hangWatchdog;
    ResumeNotifier? resumeNotifier;
    readonly SingleInstance single;
    readonly bool installed;
    MainWindow? window;
    TrayIcon? tray;
    DispatcherTimer? timer;
    IdleRelaunch.Store? relaunchDrafts;
    const long RestoreWindowMs = 120_000;
    string? relaunchNoticeShown;
    AutoUpdater? autoUpdater;
    UpdateReporter? updateReporter;
    HostConnection? connection;
    DemoHost? demo;
    DemoHost? remoteDemo;
    Fleet? fleet;
    HostManager? manager;
    MainViewModel? main;
    ToastResponder? responder;
    RegisteredWaitHandle? showWait;
    EventWaitHandle? updateQuit;
    LaunchViewModel? launch;
    RegisteredWaitHandle? updateQuitWait;
    bool quitting;
    // #8499: a restart for an update is waiting for the new start; and when one may be tried again (Fable's condition (ii)).
    bool restarting;
    readonly RelaunchHandoff.Backoff restartBackoff = new(TimeProvider.System);
    DispatcherQueue? uiQueue;
    static readonly TimeSpan RestartProof = TimeSpan.FromSeconds(30);
    readonly UiExceptionGuard uiGuard = new(TimeProvider.System);
    readonly HttpClient feedbackHttp = BlobHttp.CreateClient();

    internal App(AppOptions options, SingleInstance single, bool installed)
    {
        this.options = options;
        this.single = single;
        this.installed = installed;
        SentThumbnails.Start();
        UnhandledException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            // A layout cycle is raised by the XAML layout pass with no managed frames, so record where the UI was instead.
            if (LayoutReset.IsLayoutCycle(e.Exception))
            {
                LogLayoutCycleState();
                if (options.SelfTest is null) { window?.LayoutCycled(); }
            }
            if (options.SelfTest is not null) { ExitCode = 2; }
            else if (uiGuard.Allow())
            {
                // Last chance: a few UI-thread exceptions are written down and survived; a storm ends the app as before.
                e.Handled = true;
                AppLog.Write($"UI exception survived: {e.Exception?.GetType().FullName} 0x{(uint)(e.Exception?.HResult ?? 0):X8}");
            }
        };
        InitializeComponent();
    }

    void LogLayoutCycleState()
    {
        try
        {
            var size = window?.AppWindow.Size;
            AppLog.Write($"layout cycle at window {size?.Width}x{size?.Height}, scale {window?.Content?.XamlRoot?.RasterizationScale:R}: "
                + UiStateReader.Read(window?.Content?.XamlRoot));
        }
        catch (Exception error) { AppLog.Write($"layout cycle state not read: {error.GetType().Name}"); }
    }

    internal static HostManager ManagerFor(string profile, string? dataRoot = null, ILogonTasks? tasks = null, IProcesses? processes = null, bool profileApps = false) =>
        new(new InstallLayout(AppContext.BaseDirectory, dataRoot ?? Paths.DataRoot, profile), tasks ?? new WindowsLogonTasks(), processes ?? new SystemProcesses())
        {
            Log = AppLog.Write,
            // Other same-account profiles' apps, quit for an update and started again after (#7004).
            ProfileApps = profileApps ? new ProfileApps(() => Paths.Exe, () => PackageProcesses.Apps(AppContext.BaseDirectory, Environment.ProcessId)) : null,
        };

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        uiQueue = queue;
        var ui = new QueueDispatcher(queue);
        if (options.SelfTest is null && !options.Demo)
        {
            var uiThreadId = Environment.CurrentManagedThreadId;
            hangWatchdog = new UiHangWatchdog(ui, new WindowsMiniDump(Path.Combine(Paths.DataRoot, "dumps"), TimeProvider.System), TimeProvider.System, AppLog.Write,
                uiState: () => UiStateReader.Read(window?.Content?.XamlRoot),
                recordHang: stalled => Program.Marker?.RecordHang(uiThreadId, stalled, AppLog.RecentLines()));
            hangWatchdog.Start();
            resumeNotifier = new ResumeNotifier(hangWatchdog.NoteResume);  // a sleep is not a hang
        }
        // As the host reports its own: the package version, without the SDK's "+<commit>".
        var version = (typeof(App).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0] ?? "0.0.0";

        // The demo is a pretend host on a pipe of its own, with its files in a scratch folder:
        // it never reaches the real host, its profile or the machine's registrations.
        string appData;
        if (options.Demo)
        {
            demo = DemoHost.Start(version);
            appData = demo.Folder;
            manager = ManagerFor("demo", demo.Folder, new NoLogonTasks(), new NoProcesses());
            var endpoint = demo.Endpoint;
            connection = new HostConnection(ct => LocalClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(2), ct), ui, AppLog.Write) { RetryDelay = TimeSpan.FromMilliseconds(500) };
        }
        else
        {
            appData = Paths.AppData;
            manager = ManagerFor(options.Profile, profileApps: options.SelfTest is null);
            connection = HostConnection.ForProfile(manager.Layout.ProfileFolder, ui, AppLog.Write);
        }

        var prefsFile = Path.Combine(appData, $"{options.Profile}-settings.json");
        // Before anything loads the saved layout: one a layout cycle ended the last run with would crash every start (#3782).
        if (options.SelfTest is null && !options.Demo && Program.Marker?.Previous is { } lastRun) { LayoutReset.Apply(lastRun, appData, options.Profile, AppLog.Write); }
        var firstInstall = installed && !options.Demo && options.SelfTest is null && AppPreferences.IsFirstRun(prefsFile);
        var prefs = AppPreferences.Load(prefsFile);
        if (firstInstall) { prefs = prefs with { GuidePending = true }; }
        AppPreferences Prefs() => prefs;
        void SavePrefs(AppPreferences next)
        {
            if (next.UpdateDownloadTarget != prefs.UpdateDownloadTarget)
            {
                next.Save(prefsFile);
                prefs = next;
                return;
            }
            prefs = next;
            try { next.Save(prefsFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"settings not saved: {e.Message}"); }
        }
        if (firstInstall) { SavePrefs(prefs); }

        // One updater for Settings and the automatic updates alike, observed so that what either
        // does is what the account's other devices are told (#51).
        var updater = new ObservedUpdater(new VelopackUpdater(() => prefs.Prereleases, ui, options.Profile, manager.Layout.ProfileFolder, AppLog.Write));
        IAppAtSignIn atSignIn = installed ? new RunKey(Paths.Exe) : new NoRunKey();
        var settings = new SettingsViewModel(connection, manager, updater, atSignIn, Prefs, SavePrefs, version, HostDefaults.Relay, relayEditable: !installed) { LogTo = AppLog.Write, MoveApp = installed ? exe => MoveOnto(exe, queue) : null, OpenGuideAtFirstLaunch = installed && !options.Demo && options.SelfTest is null && !options.Background && !options.ToastActivated };

        Action? setUp = null;
        if (installed)
        {
            // Task Scheduler COM and slot reads, run off the UI thread once the window is under way (StartupChores).
            var setUpBefore = prefs.SetUp;
            setUp = () =>
            {
                FirstRun(setUpBefore, atSignIn, () => ui.Post(() => SavePrefs(prefs with { SetUp = true })));
                // After a first commit, sign-in starts go through the root aliases (U3); before it, nothing changes.
                try { StableEntryRoutes.Route(manager!, atSignIn, AppLog.Write); }
                catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Write($"stable-entry routes not changed: {e.Message}"); }
            };
            try { ToastActivator.Register(Paths.Exe, Path.Combine(AppContext.BaseDirectory, AppAssets.Logo)); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { AppLog.Write($"toasts not registered: {e.Message}"); }
        }

        MainViewModel? self = null;
        var shrinker = new WinRtImageShrinker();
        IToastSink sink = installed ? new WindowsToastSink() : new NoToasts();

        // A machine's cards and toasts, whichever machine it is: everything they do goes to that
        // machine's own host.
        // signer: another machine's fleet link, which signs an escaped approval's confirmation for it
        // (#803); none for this machine, whose host never takes one through its pipe.
        Machine Build(string key, HostConnection conn, FoldStore folds, Func<string?> readOnlyWhy, IBlobStore? blobs = null, IFleetLink? signer = null)
        {
            Machine? m = null;
            var cards = new CardContext
            {
                Deliveries = new Deliveries(conn, ui),
                Folds = folds,
                Capabilities = () => conn.Capabilities,
                MachineName = () => m?.Name,
                ShowMachine = () => self?.ShowMachines == true,
                MachineNameOf = id => self?.MachineNameOf(id),
                ReadOnlyWhy = readOnlyWhy,
                ShowDetail = () => prefs.ShowDetail,
                ReturnSends = () => prefs.ReturnSends,
                Host = conn,
                Shrinker = shrinker,
                Blobs = blobs,
                BlobsFor = blobs is null ? null : key,
                MachineKey = key,
                FetchDetail = async id =>
                {
                    try { return await conn.ReadAsync<Session>(Ops.SessionGet, new { id }, TimeSpan.FromSeconds(15)); }
                    catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or JsonException) { return null; }
                },
                FetchDelegate = (id, agent) => Attribution.FetchDelegateAsync(conn, id, agent),
                Ui = ui,
                SignEscaped = signer is null ? null : (session, question, shown, request, pressed) => signer.SignEscapedApproval(conn.PeerKey, key, session, question, shown, request, pressed),
            };
            var planner = new ToastPlanner(sink)
            {
                Enabled = () => prefs.Toasts && installed,
                FinishedEnabled = () => prefs.FinishedToasts,
                WindowActive = () => window?.IsInFront == true,
                Quiet = FocusAssist.Quiet,
                Capabilities = () => conn.Capabilities,
                MachineName = () => m?.Name,
                MachineKey = key == Machine.LocalKey ? null : key,
                QuestionClosed = id => responder?.QuestionClosed(key == Machine.LocalKey ? null : key, id),
            };
            return m = new Machine(key, conn, cards, planner);
        }

        var localMachine = Build(Machine.LocalKey, connection, new FoldStore(Path.Combine(appData, $"{options.Profile}-folds.json")), () => self?.ReadOnlyWhy);
        // The list's order, pins and sort, kept beside the folds (#164): every machine's, not only this one's.
        // Usage kept between runs for the account (#172), beside them too.
        main = self = new MainViewModel(localMachine, new UsageViewModel(cache: new UsageCache(Path.Combine(appData, $"{options.Profile}-usage.json"))), settings, new SessionOrder(Path.Combine(appData, $"{options.Profile}-order.json")),
            recovery: options.SelfTest is null ? new SessionRecovery(Path.Combine(appData, $"{options.Profile}-reading.json"), AppLog.Write) : null);
        settings.PreferencesChanged += () => { foreach (var c in main.AllCards) { c.CapabilitiesChanged(); } };
        settings.FleetFlags.Follow(main);
        settings.AgentSwitches.Hosts = () => main.AllMachines.Select(m => (m.Name, m.Key, m.IsLocal, m.Host, !m.Offline && m.Host.State == LinkState.Connected));
        settings.AgentSwitches.Sign = (key, machine, args, request) => main.SignAgents(key, machine, args, request);
        responder = new ToastResponder(key => main.MachineOf(key)?.Deliveries, sink, (machine, id) => ShowWindow(machine, id))
        {
            SessionOf = (key, id) => main.MachineOf(key)?.Host.Sessions.Get(id),
        };
        main.MachineRemoved += responder.MachineGone;

        // The account's other machines, through the relay as a device of the app's own (the
        // demo's is a second pretend host). Remote folds are not kept across restarts.
        IFleetLink? link = null;
        DemoFleetLink? demoFleet = null;
        Machine Remote(FleetHost h) =>
            Build(h.Id, new HostConnection(ct => link!.OpenAsync(h.Id, ct), ui, AppLog.Write) { RetryDelay = TimeSpan.FromSeconds(options.Demo ? 0.5 : 5), RefusedRetryDelay = Fleet.RefusedRetryDelay }, new FoldStore(null), () => null, link!.Blobs, link);
        if (options.Demo)
        {
            remoteDemo = DemoHost.Start(version, remote: true);
            demoFleet = new DemoFleetLink(remoteDemo);
            link = demoFleet;
            fleet = new Fleet(link, main, ui, Remote);
            fleet.Start();
        }
        else { _ = StartFleetAsync(connection, ui, Remote, l => link = l); }
        var launch = this.launch = new LaunchViewModel(main, ui) { Prefs = Prefs, SavePrefs = SavePrefs };
        // Where the window was left, kept beside the settings (#180).
        window = new MainWindow(main, launch, options.SelfTest is not null, Path.Combine(appData, $"{options.Profile}-window.json"));
        if (options.SelfTest is null)
        {
            UiCallbacks.LayoutCycled = () => window?.LayoutCycled();
            LayoutCycleTrace.CorrectionCycled = LayoutCycleCapture.Cycled;
        }
        var feedbackMain = main;
        var feedbackFactory = new FeedbackSenderFactory(Prefs, () => (link as RelayFleetLink)?.Relay, feedbackHttp);
        // #742: marks the host crash offered once its dialog has opened (whether or not it can send), never while its
        // offer waits, so one never seen comes again.
        Action? hostCrashOffered = null;
        FeedbackDialog CreateFeedbackDialog(PreviousRun? recovery = null)
        {
            var dialog = NewFeedbackDialog(recovery);
            if (HostCrashOffer.IsComponent(recovery) && hostCrashOffered is { } offered) { dialog.Opened += (_, _) => offered(); }
            return dialog;
        }
        FeedbackDialog NewFeedbackDialog(PreviousRun? recovery)
        {
            if (options.SelfTest is not null || options.Demo || feedbackFactory.TryCreate() is not { } sender) { return new FeedbackDialog(recovery: recovery, availability: feedbackFactory.Availability); }
            // #742: a host or hook crash's report is built from its run, not read from the app's own custody store.
            if (HostCrashOffer.IsComponent(recovery))
            {
                return new FeedbackDialog(new RunRecoverySource(recovery!), sender, recovery: recovery, autoSend: prefs.AutoSendCrashReports);
            }
            if (recovery is not null)
            {
                return Program.Marker is { } marker ? new FeedbackDialog(marker.Reports, marker.Reports.Wrap(sender), recovery: recovery,
                    autoSend: prefs.AutoSendCrashReports, declined: report => marker.Reports.Discard(report))
                    : new FeedbackDialog(recovery: recovery);
            }
            var selected = feedbackMain.Selected;
            var sessionHost = selected is null ? null : feedbackMain.MachineOf(feedbackMain.KeyOf(selected).Split('\n', 2)[0])?.Host;
            var sources = new AppFeedbackSources(
                () => AppFeedbackSources.Describe(version, prefs.Prereleases ? "prerelease" : "stable",
                    feedbackMain.AllMachines.Select(m => m.Host.Hello?.Machine.HostVersion).OfType<string>().ToArray()),
                appData, prefsFile, _ => Task.FromResult(connection.Status?.Agents),
                (id, limit, ct) => sessionHost is null ? Task.FromResult<HistoryResult?>(null)
                    : ReadFeedbackHistoryAsync(sessionHost, id, limit, ct)) { Diagnostics = () => CrashLog.Journal.Value, WerFolders = WerFolders(), EventLog = WindowsEventLog.Read };
            return new FeedbackDialog(new FeedbackBundleSource(sources), sender, selected?.Id, selected?.Title, PickFeedbackScreenshotAsync, recovery);
        }
        // Where Windows Error Reporting keeps reports: the person's, then the machine's.
        static string[] WerFolders() => [.. new[] { System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolder.CommonApplicationData }
            .SelectMany(f => new[] { "ReportArchive", "ReportQueue" }.Select(k => Path.Combine(System.Environment.GetFolderPath(f), "Microsoft", "Windows", "WER", k)))];
        window.CreateFeedbackDialog = () => CreateFeedbackDialog();
        if (options.SelfTest is null && !options.Demo)
        {
            // #2756: an installed copy of the other architecture's build says so once a version (only from this
            // interactive app; the host, updates and headless starts never see it).
            var noticeFile = Path.Combine(appData, "architecture-notice.txt");
            if (Lifecycle.Installed && MachineArchitecture.Read() is { } machine
                && ArchitectureCheck.Check(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture, machine, version) is { } wrong
                && !ArchitectureCheck.Remembered(noticeFile, version))
            {
                window.OfferArchitectureNotice(wrong, () => ArchitectureCheck.Remember(noticeFile, version));
            }
            var previous = Program.Marker?.Previous;
            if (previous is not { Unclean: true } && Program.Marker?.RetryKeptReports == true
                && feedbackFactory.Availability is not (FeedbackAvailability.UploadOff or FeedbackAvailability.NoRecipientKey)) { previous = new(true); }
            window.OfferRecovery(previous, run => CreateFeedbackDialog(run), () => feedbackFactory.Availability);
            // #742: the host's newest crash not offered before, read once the host answers, unless the app's own run
            // is offered now (that one first; the host's waits for a later start).
            if (previous is not { Unclean: true })
            {
                var offeredFile = Path.Combine(appData, "runs", options.Profile, "host-crash-offered.txt");
                var asked = 0;
                async void AskHostCrashes()
                {
                    if (connection.State != LinkState.Connected || Interlocked.Exchange(ref asked, 1) == 1) { return; }
                    connection.Changed -= AskHostCrashes;
                    try
                    {
                        var crashes = await connection.CallAsync<HostCrashesResult>(HostOps.Crashes, timeout: TimeSpan.FromSeconds(10));
                        if (HostCrashOffer.Newest(crashes, HostCrashOffer.OfferedIds(offeredFile)) is { } newest)
                        {
                            hostCrashOffered = () => HostCrashOffer.Offered(offeredFile, newest.Incident);
                            window.OfferRecovery(newest.Run, run => CreateFeedbackDialog(run), () => feedbackFactory.Availability);
                        }
                    }
                    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { AppLog.Write($"host crashes not read: {e.GetType().Name}"); }
                }
                connection.Changed += AskHostCrashes;
                AskHostCrashes();
            }
        }
        // The panes' widths as their dividers were left, beside them too (#297); the self-test's are its own.
        window.Sessions.Widths = new PaneWidths(options.SelfTest is null ? Path.Combine(appData, $"{options.Profile}-panes.json") : null);
        window.CloseRequested += OnWindowClosing;
        connection.Start();

        if (options.SelfTest is not null)
        {
            _ = StartupChores.RunAsync(setUp, null, AppLog.Write);
            window.Activate();
            Action<int> finished = code => { ExitCode = code; Quit(); };
            if (options.BadSelfTestShard is { } bad)
            {
                AppLog.Write($"self-test: refused: --self-test-shard {bad} is not i/n with 1 <= i <= n <= 3");
                finished(2);
                return;
            }
            _ = options.LiveListReplay
                ? SelfTest.RunLiveListAsync(window, main, demo!, options.SelfTest, finished)
                : options.WheelNotch
                ? SelfTest.RunWheelNotchAsync(window, main, demo!, options.SelfTest, finished)
                : options.HistoryScrollPreserve
                ? SelfTest.RunHistoryScrollPreserveAsync(window, main, demo!, options.SelfTest, finished)
                : options.HistoryScrollBudget
                ? SelfTest.RunHistoryScrollBudgetAsync(window, main, demo!, options.SelfTest, finished)
                : SelfTest.RunAsync(window, main, launch, options.SelfTest, demo!, remoteDemo!, demoFleet!, finished, options.SelfTestShard);
            return;
        }

        tray = new TrayIcon(window.Handle, Path.Combine(AppContext.BaseDirectory, AppAssets.Icon), () => ShowWindow(null, null), window.FeedbackFromTray, Quit,
            () => main.AllCards.Select(c => c.Window).OfType<SessionWindowViewModel>().ToArray(),
            async session => tray?.ShowInfo(await session.PressAsync()));
        // #8272: after a restart for an update (only the start that carries its token), the reply words it kept go back
        // into their cards' empty boxes as those cards appear, for two minutes; what it could not keep is shown until
        // dismissed. With no saved file this reads nothing and says nothing. Read off the UI thread; the log has counts
        // and kinds only, never session titles.
        var profileFolder = manager.Layout.ProfileFolder;
        var relaunchToken = options.Relaunched;
        var restoreFrom = Environment.TickCount64;
        _ = Task.Run(() => new IdleRelaunch.Store(profileFolder, relaunchToken)).ContinueWith(read =>
        {
            if (read.Exception is { } failed) { AppLog.Write($"restart for an update: saved drafts not read: {failed.InnerException?.GetType().Name}"); return; }
            queue.TryEnqueueGuarded(() =>
            {
                var store = read.Result;
                if (store.Outcome is not IdleRelaunch.Reading.None || relaunchToken is not null)
                {
                    AppLog.Write($"restart for an update: saved drafts {store.Outcome}, {store.Pending.Count} to put back, {store.Lost.Count} not kept");
                }
                relaunchDrafts = store;
                ShowRelaunchNotice();
            });
        }, TaskScheduler.Default);
        tray.SetTip(MainViewModel.TrayTip(main.Waiting));
        main.TrayTipChanged += tip => tray?.SetTip(tip);
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += UiCallbacks.TimerTicks((_, _) =>
        {
            main.Tick();
            window.TryShowRecovery();
            if (relaunchDrafts?.Pending.Count > 0)
            {
                if (Environment.TickCount64 - restoreFrom < RestoreWindowMs)
                {
                    if (relaunchDrafts.Restore(main.AllCards) is > 0 and var put) { AppLog.Write($"restart for an update: {put} reply draft(s) put back"); }
                }
                else if (relaunchDrafts.EndRestore())
                {
                    AppLog.Write($"restart for an update: {relaunchDrafts.Lost.Count} not kept after the restore window");
                    ShowRelaunchNotice();
                }
            }
            if (link is RelayFleetLink relay)
            {
                _ = relay.ReportTimingsAsync(() => main.AllCards.SelectMany(c => c.Reply?.Turns.Drain() ?? []).ToArray());
            }
        });
        timer.Start();

        // A toast click: open its session, or answer it without opening anything.
        ToastActivator.Attach((arguments, inputs) => queue.TryEnqueueGuarded(() => _ = responder.HandleAsync(arguments, inputs)));
        WatchShow();
        // Another same-account profile's update asks this app to quit (#7004): answered on the UI thread.
        if (manager.ProfileApps is not null)
        {
            updateQuit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(options.Profile));
            // Unguarded on purpose, as the quit's close: a quit for an update that fails midway must end the process, never strand it.
            updateQuitWait = ThreadPool.RegisterWaitForSingleObject(updateQuit, (_, _) => queue.TryEnqueue(AnswerUpdateQuit), null, Timeout.Infinite, executeOnlyOnce: false);
        }

        // #8272: the window and tray are up; a restart for an update that started this one waits for this, and once it
        // has given up waiting and started its own version again, this one quits before it shows (RelaunchHandoff).
        try
        {
            if (!RelaunchHandoff.MayShow(options.Profile, options.Handoff))
            {
                AppLog.Write("restart for an update: the app that started this one stopped waiting; quitting without showing");
                Quit();
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { AppLog.Write($"ready signal not set: {e.GetType().Name}"); }
        if (!options.Background && !options.ToastActivated) { window.Activate(); }
        // Asked for now, though it runs after the setup: a Stop pressed meanwhile cancels it (StartAsync(stopsSeen)).
        var stopsSeen = manager.Stops;
        _ = StartupChores.RunAsync(setUp, options.Demo ? null : () => StartHostAsync(stopsSeen), AppLog.Write);

        // How a sign-in ended, in the journal a feedback report carries (#7608); not the demo's pretend host.
        if (!options.Demo && options.SelfTest is null)
        {
            var signInJournal = new SignInJournal(CrashLog.Journal.Value);
            connection.Changed += () => { if (connection.Status is { } status) { signInJournal.Observe(status.SignIn, status.StartedAt); } };
        }
        // Updates without being asked (AutoUpdater): any installed copy of the real app, whatever
        // its profile, never the demo or a development copy. The first start after one says what
        // changed.
        if (!options.Demo && updater.InstalledVersion is not null)
        {
            var announced = AutoUpdater.Announce(Prefs, SavePrefs, updater, sink, AppLog.Write, blockers: InstallBlockers.Find);
            MainWindow shownIn = window;
            autoUpdater = new AutoUpdater(updater, connection, manager, Prefs, SavePrefs, AppLog.Write, pid => PackageProcesses.Others(options.Profile, pid, manager.Participants, appsJoin: manager.ProfileApps is not null), ui: ui, preflight: InstallBlockers.Find)
            {
                WindowOpen = () => shownIn.IsOpen,
                ClientsEnded = most => PackageProcesses.ClientsEndedAsync(most),
                Journal = CrashLog.Journal.Value,
                SaveTaken = next => { next.Save(prefsFile); prefs = next; },
                // After an update that took, the new host is watched for ten minutes (#1308).
                Watch = announced is { Took: true }
                    ? new HostWatch(() => connection.Status?.Relay.State, () => manager.StartFailures,
                        HostWatch.Healthz(() => connection.Status?.Relay.Url, new HttpClient { Timeout = TimeSpan.FromSeconds(10) }))
                    : null,
            };
            _ = autoUpdater.WatchHostAsync();
            // The banner's Restart to update, and Settings' (#516): the updater's changes come on
            // whichever thread made them. #7990: an installation running from a slot whose startup files predate the
            // updater is looked at once in the background, and again after the person's Update startup files.
            SlotMigration? startup = null;
            string? slotRoot = null;
            try { if (SlotInstall.RunsFromSlot(Environment.ProcessPath) && SlotEntry.RootForPayload(AppContext.BaseDirectory) is { } r) { slotRoot = r; startup = new(r, CoordinatorHandoff.RuntimeTarget); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { AppLog.Write($"startup files not looked at: {e.Message}"); }
            var installedHostw = Path.Combine(AppContext.BaseDirectory, "agent-bridge-hostw.exe");
            var olderBootstrap = false;
            var appUpdate = AppUpdateViewModel.For(autoUpdater, () => olderBootstrap, startup is null ? null : async () =>
            {
                var why = await Task.Run(() => startup.Rebootstrap(() => PackageProcesses.StateHolder(slotRoot!)));
                olderBootstrap = await Task.Run(() => startup.Older(installedHostw));
                AppLog.Write(why is null ? "startup files updated from the active slot" : $"startup files not updated: {why}");
                return why;
            });
            if (startup is not null) { _ = Task.Run(() => { olderBootstrap = startup.Older(installedHostw); ui.Post(appUpdate.Changed); }); }
            autoUpdater.StateChanged += () => ui.Post(appUpdate.Changed);
            updater.Changed += () => ui.Post(settings.UpdatesChanged);
            main.AppUpdate = appUpdate;
            // How the update went (#1167): where the window was open for it, it opens again and says
            // so; an install that didn't take is said in the window either way, with Try again.
            if (announced is { } a)
            {
                if (a.WindowOpen) { window.Activate(); }
                if (a.WindowOpen || !a.Took) { appUpdate.Show(a); }
            }
            // One restart, with one state, whichever control starts it (Creative, 6676653935).
            settings.ShareRestart(appUpdate);
            // When an update is ready, changed in Settings, is acted on and said to the devices at once.
            var updates = autoUpdater;
            settings.PreferencesChanged += () => _ = updates.TickAsync();
            autoUpdater.StartClock();
            _ = autoUpdater.TickAsync();
        }
        // What this machine's updater is doing, for the account's other devices to see, and their
        // presses of Check and Install (#51). A copy the updater cannot update says so.
        if (!options.Demo) { updateReporter = new UpdateReporter(connection, autoUpdater, AppLog.Write); }
        if (autoUpdater is { } auto)
        {
            // A press is saved before it is taken: a local Check that can't be saved is not run.
            main.CheckLocal = () =>
            {
                try { _ = auto.Ask(UpdateAskKind.Check, Guid.NewGuid().ToString()); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"update: the check was not run, as it could not be saved: {e.Message}"); }
            };
        }
    }

    // The app starts the host when it is not running: at first run, after an update, or after
    // someone stopped it and opened the app again. Also while agent-ha-bridge runs: the host
    // then only watches, and says why.
    async Task StartHostAsync(int stopsSeen)
    {
        if (manager is null || !manager.HostInstalled) { return; }
        try { await manager.StartAsync(stopsSeen); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"the host did not start: {e.Message}");
        }
    }

    static async Task<HistoryResult?> ReadFeedbackHistoryAsync(HostConnection host, string id, int limit, CancellationToken ct) =>
        await host.ReadAsync<HistoryResult>(HistoryProtocol.Op, new HistoryRequest { Id = id, Limit = limit }, ct: ct);

    static async Task<byte[]?> PickFeedbackScreenshotAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.CurrentHandle);
        picker.FileTypeFilter.Add(".png");
        if (await picker.PickSingleFileAsync() is not { } file) { return null; }
        using var stream = await file.OpenStreamForReadAsync();
        var bytes = new byte[FeedbackLimits.MaxScreenshotBytes + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length > FeedbackLimits.MaxScreenshotBytes) { throw new InvalidDataException("Screenshot too large"); }
        return bytes[..length];
    }

    // The installed app's first run: start at sign-in, both the host and the app, which is what
    // makes it a background service at all. Once; turning either off afterwards sticks.
    // Off the UI thread: saved is posted back to it.
    void FirstRun(bool setUp, IAppAtSignIn atSignIn, Action saved)
    {
        if (setUp) { return; }
        try
        {
            if (manager!.HostInstalled && !manager.StartsAtSignIn) { manager.SetStartAtSignIn(true); }
            atSignIn.Set(true);
            saved();
        }
        // Any failure: COM maps HRESULTs onto many exception types, and an escape would skip the
        // stable-entry routes after it.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"first run: start at sign-in not set up: {e.Message}");
        }
    }

    void ShowWindow(string? machine, string? sessionId)
    {
        if (window is null) { return; }
        window.ShowInFront();
        // Keyboard focus with it, on its question's heading (#484), as Needs you's open does.
        if (sessionId is not null) { main?.Open(machine, sessionId, focus: true); }
    }

    // The account's other machines through the relay: the app's own device key (kept like the
    // host's, in the TPM or with DPAPI, in the app's folder), and the account this machine's host
    // signed in to, which the host hands to the app alone (host.relay.account). Loading a TPM
    // key can take a moment, so it is not done on the UI thread.
    async Task StartFleetAsync(HostConnection local, IUiDispatcher ui, Func<FleetHost, Machine> remote, Action<IFleetLink> made)
    {
        Identity identity;
        try
        {
            // The same person starting the app for the first time in two Windows sessions at once
            // would create two keys, and the reference file would name only one of them. The
            // first copy creates it; the other waits, then loads the same one. Off the UI thread: a
            // TPM can take a moment, and the window and this machine's connection need not wait.
            var root = Path.Combine(Paths.AppData, "device");
            identity = await Task.Run(() =>
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, options.Profile)).FullName;
                return UserLock.RunAsync(Path.Combine(folder, "init.lock"), () => Identity.Load(options.Profile, root: root), TimeSpan.FromSeconds(60), AppLog.Write);
            });
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"other machines are off: this app's device key could not be loaded: {e.Message}");
            return;
        }
        // The account last read, for reconnecting to the relay while this machine's host is away:
        // the other machines need not wait for it. Dropped when the relay refuses it, and read
        // again whenever the host is back.
        RelayAccount? last = null;
        var link = new RelayFleetLink(async ct =>
        {
            if (local.State != LinkState.Connected && Volatile.Read(ref last) is { } kept) { return kept; }
            await local.WhenConnectedAsync(ct);
            RelayAccount? now = null;
            if (local.Can(HostOps.Capability))
            {
                // Says this app's own device id, so its host refuses that key through the relay
                // (#801): this app manages its own machine from Settings.
                try { now = await local.CallAsync<RelayAccount>(HostOps.RelayAccount, new RelayAccountRequest(Wire.DeviceId(identity.Key.Public)), ct: ct); }
                catch (HostErrorException) { }
            }
            Volatile.Write(ref last, now);
            return now;
        }, identity.Key, Product.DeviceName(Environment.MachineName), AppLog.Write, () => ClaimRelay(identity.Folder));
        link.Changed += () => { if (link.State == FleetState.Refused) { Volatile.Write(ref last, null); } };
        ui.Post(() =>
        {
            if (quitting || main is null) { _ = link.DisposeAsync().AsTask(); return; }
            made(link);
            // A sign-in (or a different account) on this machine's host: the app follows it now.
            // The relay too: the same account signed in through another relay moves the app with it.
            // And the host coming back: what it says now is checked against the account in use.
            // And a sign-in that finished, even to the same account: see LocalAccountWatch.
            var watch = new LocalAccountWatch(local.Status, local.State == LinkState.Connected);
            local.Changed += () => { if (watch.Next(local.Status, local.State == LinkState.Connected)) { link.Poke(); } };
            fleet = new Fleet(link, main, ui, remote);
            fleet.Start();
        });
    }

    // One relay link per person, not per Windows session: the same person signed in twice runs the
    // app twice, both with this key, and the relay keeps one connection per device, so the two
    // would take it from each other every second. Held while the app runs (UserLock).
    FileStream? relayLock;

    bool ClaimRelay(string folder)
    {
        if (relayLock is not null) { return true; }
        try
        {
            relayLock = UserLock.TryTake(Path.Combine(folder, "relay.lock"));
            return relayLock is not null;
        }
        // Not one that another copy holds: the lock cannot be had at all, so go without it.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"the relay lock could not be opened, so it is not kept: {e.Message}");
            return true;
        }
    }

    // Closing the window keeps the app in the notification area, where its toasts come from.
    void OnWindowClosing(Microsoft.UI.Windowing.AppWindowClosingEventArgs e)
    {
        if (!quitting && tray is not null)
        {
            e.Cancel = true;
            window?.HideToTray();
            return;
        }
        CompleteRun();
    }

    void CompleteRun() => Program.CompleteRun();

    // #7004: quits only when nothing typed or on its way would be cut (UpdateQuit), answering first,
    // then at once on this thread, so nothing can be typed between the answer and the quit.
    void AnswerUpdateQuit()
    {
        if (quitting || manager is null) { return; }
        var folder = manager.Layout.ProfileFolder;
        if (ProfileApps.TakeRequest(folder) is not { } request) { return; }
        var why = main is null ? "it is still starting"
            : UpdateQuit.Refusal(main.AllCards, main.AllMachines.Select(m => m.Deliveries), window?.EditorOpen == true || launch?.HasDraft == true || main.Settings?.HasDraft == true ? ["something is being edited in it (Launch, Settings, a dialog or a text box)"] : null);
        // What was sent: an acceptance its asker can no longer see is a refusal, and nothing quits.
        why = ProfileApps.Answer(folder, request, why);
        AppLog.Write(why is null ? "update: closing for another profile's update of this installation" : $"update: not closing for another profile's update: {why}");
        if (why is null) { Program.EndingForUpdate(); Quit(); }
    }

    // The notice of what a restart for an update did not keep: a balloon with its start, the window's dialog in full.
    void ShowRelaunchNotice()
    {
        if (relaunchDrafts is not { Notice: { } notice } store || notice == relaunchNoticeShown) { return; }
        relaunchNoticeShown = notice;
        tray?.ShowInfo(store.Balloon ?? notice, "Restarted for an update");
        window?.OfferRelaunchNotice(notice, store.Dismiss);
    }

    // A second start's signal shows the window; while a restart for an update has let the lock go, nothing listens.
    void WatchShow() =>
        showWait = ThreadPool.RegisterWaitForSingleObject(single.Show, (_, _) => uiQueue?.TryEnqueueGuarded(() => ShowWindow(null, null)), null, Timeout.Infinite, executeOnlyOnce: false);

    // #8272/#8499: the restart for an update (its caller is the supervisor, #8401). This app stays up, shown as it was
    // and usable, while the stable entry starts and says it is up (RelaunchHandoff); only then does it quit. With no
    // sign of it in time, or once it has ended, the start is stood down and this app takes its lock back and carries
    // on: the window comes forward, the person is told once, and no restart is tried again before the backoff allows.
    // Only the lock is let go meanwhile, so the new start is not turned away as a second one. On the UI thread.
    internal async Task<bool> RestartForUpdateAsync(string stable, bool shown, string? token)
    {
        if (quitting || restarting || !restartBackoff.MayTry(stable)) { return false; }
        restarting = true;
        var outcome = RelaunchHandoff.Outcome.Exited;
        var started = false;
        try
        {
            showWait?.Unregister(null);
            showWait = null;
            single.Release();
            List<string> args = ["--profile", options.Profile];
            if (token is not null) { args.AddRange(["--relaunched", token]); }
            if (!shown) { args.Add("--background"); }
            var profile = options.Profile;
            var result = await Task.Run(() => Relaunch(stable, args, profile));
            started = result is not null;
            outcome = result ?? RelaunchHandoff.Outcome.Exited;
        }
        catch (Exception e) { AppLog.Write($"restart for an update failed: {e.GetType().Name}"); }
        AppLog.Write($"restart for an update: the new start {(started ? outcome.ToString() : "NotStarted")}");
        // Quit meanwhile (by the person, or another update): it goes on ending, whatever the new start did.
        if (quitting) { return false; }
        if (started && outcome is RelaunchHandoff.Outcome.Ready)
        {
            restartBackoff.Succeeded();
            Program.EndingForUpdate();
            Quit();
            return true;
        }
        bool back;
        try { back = single.Reclaim(besideStoodDown: outcome is RelaunchHandoff.Outcome.StoodDown); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { AppLog.Write($"restart for an update: lock not taken back: {e.GetType().Name}"); back = false; }
        if (!back)
        {
            // Another start took the lock meanwhile, and it shows itself: this one goes, so two never run.
            AppLog.Write("restart for an update: another start holds the lock; this one quits");
            Quit();
            return false;
        }
        WatchShow();
        restartBackoff.Failed(stable);
        restarting = false;
        if (quitting) { return false; }
        if (shown) { window?.Activate(); }
        tray?.ShowInfo("The update's new version did not start. This version is still running; the update is tried again later.", "Restart for an update");
        return false;
    }

    // How the started app's handover went (RelaunchHandoff.Waiter.Await) within RestartProof; null when not started.
    static RelaunchHandoff.Outcome? Relaunch(string exe, IReadOnlyList<string> args, string profile)
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        System.Diagnostics.Process? started;
        try { started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, [.. args, "--handoff", handoff.Id]) { UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Write($"restart for an update not started: {e.GetType().Name}");
            return null;
        }
        if (started is null) { return null; }
        using (started)
        using (var exited = new ProcessExit(started))
        {
            return handoff.Await(exited, RestartProof);
        }
    }

    // A started process as a handle to wait on: signalled when it ends. The process keeps its own handle.
    sealed class ProcessExit : WaitHandle
    {
        public ProcessExit(System.Diagnostics.Process process) => SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(process.Handle, ownsHandle: false);
    }

    void Quit()
    {
        if (quitting) { return; }
        quitting = true;
        timer?.Stop();
        autoUpdater?.StopClock();
        // What was seen since the last tick's flush (SessionOrder.MarkSeen).
        main?.Order.Flush();
        window?.SavePlacement();
        // Quit while an update stops the host, or before it is applied: the host comes back now, not
        // at the next sign-in, and no update stops it from here on. (Killed instead, the app's next
        // start does it.)
        manager?.Quit(TimeSpan.FromSeconds(25), AppLog.Write);
        showWait?.Unregister(null);
        updateQuitWait?.Unregister(null);
        updateQuit?.Dispose();
        tray?.Dispose();
        tray = null;
        var c = connection;
        var d = demo;
        var f = fleet;
        _ = Task.Run(async () =>
        {
            if (f is not null) { await f.DisposeAsync(); }
            if (c is not null) { await c.DisposeAsync(); }
            if (d is not null) { await d.DisposeAsync(); }
        });
        if (options.SelfTest is not null) { AppLog.Write("self-test: closing the window and exiting"); }
        if (window is null) { CompleteRun(); Exit(); return; }
        // Window.Close disconnects UI Automation, and that cross-apartment call pumps messages: a
        // window-position message still waiting is then handled by a window already half torn down,
        // and WinUI faults in CWindowChrome::UpdateBridgeWindowSizePosition (0xC0000005, #1537, seen
        // after a passing self-test). Hidden first and closed once the queue has run down, nothing is
        // left waiting to be delivered mid-close.
        var closing = window;
        closing.AppWindow.Hide();
        // Unguarded on purpose: a Close that throws while quitting must still end the process, never leave it running unseen.
        if (!closing.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { closing.Close(); CompleteRun(); Exit(); }))
        {
            closing.Close();
            CompleteRun();
            Exit();
        }
    }
}

// The relay the app offers to sign in to, until the person names another.
static class HostDefaults
{
    public const string Relay = "https://relay.slipgates.com";
}

// Stand-ins where the real thing would touch the machine: a development copy and the demo
// register nothing, start nothing and show no toasts.
sealed class NoLogonTasks : ILogonTasks
{
    public bool Exists(string name) => false;
    public void Register(string name, string xml) => throw new InvalidOperationException("the demo does not install anything");
    public void Delete(string name) { }
    public void Run(string name) { }
    public bool IsRunning(string name) => false;
    public void Stop(string name) { }
}

sealed class NoProcesses : IProcesses
{
    public int Start(string path, IReadOnlyList<string> arguments) => throw new InvalidOperationException("the demo does not start a host");
    public bool IsRunning(int pid) => false;
    public void Kill(int pid) { }
    public bool Adopt(int pid, long startedTicks) => false;
}

sealed class NoRunKey : IAppAtSignIn
{
    public bool Enabled => false;
    public void Set(bool on)
    {
        if (on) { throw new InvalidOperationException("only the installed app starts at sign-in"); }
    }
}

sealed class NoToasts : IToastSink
{
    public void Show(ToastNotice notice) { }
    public void Withdraw(string tag) { }
}
